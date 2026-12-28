/*
 * SPDX-FileCopyrightText: 2025-2026 Espressif Systems (Shanghai) CO LTD
 *
 * SPDX-License-Identifier: Apache-2.0
 *
 */
#include <stdio.h>
#include <string.h>
#include <stdlib.h>
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "esp_netif.h"
#include "esp_eth.h"
#include "esp_event.h"
#include "esp_log.h"
#include "esp_check.h"
#include "esp_timer.h"
#include "driver/gpio.h"
#include "driver/sdm.h"
#include "lwip/ip4_addr.h"
#include "lwip/sockets.h"
#include "sdkconfig.h"
#include "esp_adc/adc_oneshot.h"
#include "esp_adc/adc_cali.h"
#include "esp_adc/adc_cali_scheme.h"

static const char *TAG = "eth_basic_example";

#define DAC_MSB_GPIO          6
#define DAC_LSB_GPIO          2
#define SDM_SAMPLE_RATE_HZ    1000000   // vnitřní modulační kmitočet SDM (1 MHz)
#define AUDIO_SAMPLE_RATE_HZ   11025      // jak často aktualizujeme hodnotu (perioda přesně 20us)
#define SAWTOOTH_FREQ_HZ      500
#define PROTO_MAGIC    0xA5
#define PROTO_VERSION  1
#define MY_NODE_ID     1
#define UDP_PORT 3333   // ridici kanal (Esp32Protocol): HANDSHAKE/HEARTBEAT, pozdeji I2C/UART/diagnostika - zvuk uz NE
#define AUDIO_PRIME_THRESHOLD 512   // ctvrtina bufferu, ~46ms pri 11025Hz - rezerva pred startem/restartem
#define AUDIO_NET_PORT 5150   // univerzalni zvukovy protokol (AudioPacket/AudioDiscovery) - stejny jako pouziva ASROCK
#define AUDIO_LATENCY_MS ((AUDIO_PRIME_THRESHOLD * 1000) / AUDIO_SAMPLE_RATE_HZ + 20)   // hlasime PC v discovery odpovedi (~66ms)
#define NET_RX_BUFFER_SIZE 1500   // vejde se pod MTU, i se zvukovym paketem 128 snimku/stereo/float32 (1052 bajtu)

// Pořadí přesně podle fyzického headeru: levý sloupec shora dolů, pak pravý sloupec shora dolů
static const int gpio_test_pins[] = {
    54, 19, 18, 17, 16, 15, 14, 6, 5, 4, 3, 2, 8, 7, 24, 25,
    20, 21, 22, 23, 26, 27, 32, 33, 46, 47, 48
};

// Seznam vstupů ke čtení - stejné pořadí jako test výstupů,
// bez GPIO24/25 (rezervováno na displej) a bez GPIO46/47/48 (nižší napěťová doména VDD_HP_3)
static const int gpio_input_pins[] = {
    54, 19, 18, 17, 16, 15, 14, 6, 5, 4, 3, 2, 8, 7,
    20, 21, 22, 23, 26, 27, 32, 33
};

// --- Protokol ESP32 <-> CPU ---
typedef enum {
    MSG_HANDSHAKE = 0,
    MSG_HEARTBEAT = 1,
    MSG_AUDIO     = 2,
    MSG_TIMESYNC  = 3,
} msg_type_t;

typedef enum {
    NODE_TYPE_ESP32_PERIPHERAL = 0,
    NODE_TYPE_PS150_WINDOWS    = 1,
    NODE_TYPE_PS150_RASPI      = 2,
    NODE_TYPE_PS150_CM5        = 3,
} node_type_t;

typedef struct {
    uint8_t  magic;
    uint8_t  version;
    uint8_t  msg_type;
    uint8_t  node_id;
    uint32_t seq;
} __attribute__((packed)) packet_header_t;

typedef struct {
    uint8_t  node_id;
    uint8_t  node_type;
    uint8_t  has_audio_dac;
    uint8_t  dac_bit_depth;
    uint32_t sample_rate_hz;
    uint8_t  num_gpio_inputs;
    uint8_t  num_gpio_outputs;
    uint8_t  diag_status;
} __attribute__((packed)) node_capabilities_t;



static const node_capabilities_t my_capabilities = {
    .node_id          = MY_NODE_ID,
    .node_type        = NODE_TYPE_ESP32_PERIPHERAL,
    .has_audio_dac    = 0,
    .dac_bit_depth    = 0,
    .sample_rate_hz   = 0,
    .num_gpio_inputs  = 22,
    .num_gpio_outputs = 27,
    .diag_status      = 0,
};

#define AUDIO_RINGBUF_SIZE 2048   // stereo páry, mocnina dvou kvůli masce indexu

typedef struct {
    int8_t left;
    int8_t right;
} audio_sample_t;

static audio_sample_t audio_ringbuf[AUDIO_RINGBUF_SIZE];
static volatile uint32_t audio_head = 0;   // zapisuje protocol_task (příjem UDP)
static volatile uint32_t audio_tail = 0;   // čte timer callback (přehrávání)

static sdm_channel_handle_t sdm_left  = NULL;  // GPIO2
static sdm_channel_handle_t sdm_right = NULL;  // GPIO6
static esp_timer_handle_t audio_playback_timer = NULL;
static volatile bool audio_primed = false;

// Mereni skutecneho taktu prehravaciho timeru - diagnostika periodickych vypadku
static volatile int64_t last_callback_time_us = 0;
static volatile int64_t max_callback_gap_us = 0;

// Casova synchronizace s masterem (PC) - viz TimeSyncBeacon.cs / TimeSyncMaster.cs
// na strane PC a zpracovani zpravy 'P','T' v audio_network_task nize.
// master_offset_us = vyhlazeny odhad (master_cas - nas_cas) v mikrosekundach;
// kladny = master je pred nami (musime zrychlit), zaporny = predbihame (zpomalit).
// Korekce je ZAMERNE pozvolna (viz audio_playback_timer_callback) - nejvys
// jeden vzorek navic/mene za tik, nikdy skokem.
static volatile int64_t master_offset_us = 0;
static volatile bool have_master_offset = false;
// Referencni bod z prvni prijate TIMESYNC zpravy (viz audio_network_task) -
// PC pocita cas od spusteni PS150.exe, ESP32 od sveho bootu, takze surovy
// rozdil mezi nimi je v radu sekund a sam o sobe nic neznamena. master_offset_us
// vyse pak uz sleduje jen odchylku OD tohohle bodu (= skutecny drift hodin).
static volatile int64_t baseline_offset_us = 0;
static volatile bool correction_hold_sample = false;   // tenhle tik jen zopakovat posledni vzorek
static audio_sample_t last_played = {0, 0};

static IRAM_ATTR void audio_playback_timer_callback(void *arg)
{
    int64_t now = esp_timer_get_time();
    if (last_callback_time_us != 0) {
        int64_t gap = now - last_callback_time_us;
        if (gap > max_callback_gap_us) {
            max_callback_gap_us = gap;
        }
    }
    last_callback_time_us = now;

    uint32_t available = (audio_head - audio_tail) & (AUDIO_RINGBUF_SIZE - 1);

    if (!audio_primed) {
        if (available >= AUDIO_PRIME_THRESHOLD) {
            audio_primed = true;   // nabuffrovano dost rezervy, muzeme zacit/pokracovat
        } else {
            return;                // jeste pockame, drzime ticho
        }
    }

    if (audio_tail == audio_head) {
        audio_primed = false;      // uplne vycerpano -> znovu pockat na rezervu
        return;
    }

    // Jemna korekce tempa podle casove synchronizace s masterem (viz vyse
    // a TIMESYNC log v audio_network_task). Nejvys jeden vzorek za tik.
    const int64_t SAMPLE_PERIOD_US = 1000000 / AUDIO_SAMPLE_RATE_HZ;
    if (have_master_offset) {
        if (master_offset_us > SAMPLE_PERIOD_US && available > 2) {
            audio_tail++;                       // tise zahodime jeden vzorek navic (dohanime master)
            master_offset_us -= SAMPLE_PERIOD_US;
        } else if (master_offset_us < -SAMPLE_PERIOD_US) {
            correction_hold_sample = true;      // tenhle tik zopakujeme posledni vzorek (zpomalujeme)
            master_offset_us += SAMPLE_PERIOD_US;
        }
    }

    if (correction_hold_sample) {
        correction_hold_sample = false;
        sdm_channel_set_pulse_density(sdm_left,  last_played.left);
        sdm_channel_set_pulse_density(sdm_right, last_played.right);
        return;
    }

    audio_sample_t s = audio_ringbuf[audio_tail & (AUDIO_RINGBUF_SIZE - 1)];
    audio_tail++;
    last_played = s;
    sdm_channel_set_pulse_density(sdm_left,  s.left);
    sdm_channel_set_pulse_density(sdm_right, s.right);
}

static void audio_playback_init(void)
{
    sdm_config_t cfg_left  = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = DAC_LSB_GPIO };  // GPIO2 = levý
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_left, &sdm_left));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_left));

    sdm_config_t cfg_right = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = DAC_MSB_GPIO };  // GPIO6 = pravý
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_right, &sdm_right));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_right));

    const esp_timer_create_args_t timer_args = { .callback = &audio_playback_timer_callback, .name = "audio_playback" };
    ESP_ERROR_CHECK(esp_timer_create(&timer_args, &audio_playback_timer));
    ESP_ERROR_CHECK(esp_timer_start_periodic(audio_playback_timer, 1000000 / AUDIO_SAMPLE_RATE_HZ));
}


static void protocol_task(void *pvParameters)
{
    char rx_buffer[512];
    struct sockaddr_in dest_addr = {
        .sin_addr.s_addr = htonl(INADDR_ANY),
        .sin_family = AF_INET,
        .sin_port = htons(UDP_PORT),
    };

    int sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_IP);
    bind(sock, (struct sockaddr *)&dest_addr, sizeof(dest_addr));
    ESP_LOGI(TAG, "Protokol server naslouchá na portu %d", UDP_PORT);

    while (1) {
        struct sockaddr_in source_addr;
        socklen_t socklen = sizeof(source_addr);
        int len = recvfrom(sock, rx_buffer, sizeof(rx_buffer) - 1, 0,
                            (struct sockaddr *)&source_addr, &socklen);

        if (len < (int)sizeof(packet_header_t)) {
            continue;
        }

        packet_header_t *hdr = (packet_header_t *)rx_buffer;
        if (hdr->magic != PROTO_MAGIC) {
            continue;
        }

        switch (hdr->msg_type) {
            case MSG_HANDSHAKE: {
                ESP_LOGI(TAG, "Prijat HANDSHAKE od node_id=%d", hdr->node_id);
                uint8_t tx_buffer[sizeof(packet_header_t) + sizeof(node_capabilities_t)];
                packet_header_t tx_hdr = {
                    .magic = PROTO_MAGIC, .version = PROTO_VERSION,
                    .msg_type = MSG_HANDSHAKE, .node_id = MY_NODE_ID, .seq = hdr->seq,
                };
                memcpy(tx_buffer, &tx_hdr, sizeof(tx_hdr));
                memcpy(tx_buffer + sizeof(tx_hdr), &my_capabilities, sizeof(my_capabilities));
                sendto(sock, tx_buffer, sizeof(tx_buffer), 0, (struct sockaddr *)&source_addr, socklen);
                break;
            }
            case MSG_HEARTBEAT: {
                uint8_t tx_buffer[sizeof(packet_header_t) + 1];
                packet_header_t tx_hdr = {
                    .magic = PROTO_MAGIC, .version = PROTO_VERSION,
                    .msg_type = MSG_HEARTBEAT, .node_id = MY_NODE_ID, .seq = hdr->seq,
                };
                memcpy(tx_buffer, &tx_hdr, sizeof(tx_hdr));
                tx_buffer[sizeof(tx_hdr)] = 0; // diag_status = OK
                sendto(sock, tx_buffer, sizeof(tx_buffer), 0, (struct sockaddr *)&source_addr, socklen);
                break;
            }
            // MSG_AUDIO: ZRUSENO - zvuk uz nejde pres tenhle (ridici) kanal,
            // viz audio_network_task (univerzalni AudioPacket/AudioDiscovery
            // protokol na portu AUDIO_NET_PORT, stejny jako pouziva ASROCK).
            default:
                ESP_LOGW(TAG, "Neznámý typ zprávy: %d", hdr->msg_type);
                break;
        }
    }
}



// --- Univerzalni zvukovy protokol (AudioPacket/AudioDiscovery), port AUDIO_NET_PORT ---
// Stejny format jako pouziva PS150.Core.Network na strane PC (puvodne pro
// ASROCK) - diky tomu PS150 strana nepotrebuje zadny novy kod, jen misto
// ASROCKu nastavi jako cil tohle ESP32. Rozlozeni viz PS150.Core/30_Network/
// AudioPacket.cs a AudioDiscovery.cs (28B hlavicka 'P','S'..., probe 'P','Q',
// odpoved 'P','A').

typedef struct {
    uint8_t  magic0;    // 'P'
    uint8_t  magic1;    // 'S'
    uint8_t  version;   // 1
    uint8_t  format;    // 0 = float32, 1 = int16
    uint8_t  channels;
    uint8_t  flags;     // rezervovano, 0
    uint16_t frame_count;
    int32_t  sample_rate;
    uint32_t stream_id;
    uint32_t sequence;
    int64_t  first_frame;
} __attribute__((packed)) audio_packet_header_t;   // 28 bajtu

static void audio_network_task(void *pvParameters)
{
    char rx_buffer[NET_RX_BUFFER_SIZE];
    struct sockaddr_in dest_addr = {
        .sin_addr.s_addr = htonl(INADDR_ANY),
        .sin_family = AF_INET,
        .sin_port = htons(AUDIO_NET_PORT),
    };

    int sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_IP);
    bind(sock, (struct sockaddr *)&dest_addr, sizeof(dest_addr));
    ESP_LOGI(TAG, "Audio server (AudioPacket/AudioDiscovery) naslouchá na portu %d", AUDIO_NET_PORT);

    uint32_t current_stream_id = 0;
    bool have_stream = false;
    uint32_t last_seq = 0;
    bool have_last_seq = false;
    int audio_pkt_count = 0;

    while (1) {
        struct sockaddr_in source_addr;
        socklen_t socklen = sizeof(source_addr);
        int len = recvfrom(sock, rx_buffer, sizeof(rx_buffer) - 1, 0,
                            (struct sockaddr *)&source_addr, &socklen);
        if (len <= 0) continue;

        // Discovery dotaz "jsi tam?" (8 bajtu: 'P','Q', verze, 0, nonce u32)
        if (len == 8 && rx_buffer[0] == 'P' && rx_buffer[1] == 'Q' && (uint8_t)rx_buffer[2] == 1) {
            uint32_t nonce;
            memcpy(&nonce, rx_buffer + 4, 4);

            uint8_t reply[16];
            reply[0] = 'P'; reply[1] = 'A'; reply[2] = 1; reply[3] = 0;
            memcpy(reply + 4, &nonce, 4);
            int32_t sr = AUDIO_SAMPLE_RATE_HZ;
            memcpy(reply + 8, &sr, 4);
            reply[12] = 2;   // kanaly (zatim vzdy stereo na vstupu, i u Verze B - vyhybka je az uvnitr ESP)
            reply[13] = 0;
            uint16_t latency = AUDIO_LATENCY_MS;
            memcpy(reply + 14, &latency, 2);

            sendto(sock, reply, sizeof(reply), 0, (struct sockaddr *)&source_addr, socklen);
            continue;
        }

        // Casova synchronizace master->slave (viz TimeSyncBeacon.cs/TimeSyncMaster.cs
        // na PC strane): 16 bajtu 'P','T', verze, 0, poradove cislo (u32),
        // cas mastera v mikrosekundach (i64). Posila se pravidelne, nezavisle
        // na zvukovych paketech - pouzivame ji jen k jemnemu dolad'ovani tempa
        // prehravani (viz audio_playback_timer_callback), nijak jinak.
        if (len == 16 && rx_buffer[0] == 'P' && rx_buffer[1] == 'T' && (uint8_t)rx_buffer[2] == 1) {
            uint32_t ts_seq;
            int64_t master_time_us;
            memcpy(&ts_seq, rx_buffer + 4, 4);
            memcpy(&master_time_us, rx_buffer + 8, 8);

            int64_t local_now_us = esp_timer_get_time();
            int64_t raw_offset = master_time_us - local_now_us;

            if (!have_master_offset) {
                // Prvni zprava: ulozime si surovy rozdil jako referencni bod.
                // Je to v radu sekund (zavisi jen na tom, kdy byl spusten
                // PS150.exe vs. kdy nabootovalo tohle ESP32) a sam o sobe
                // nic neznamena - korigovat ho by znamenalo prehravat ticho,
                // dokud by se nedohnal (presne tenhle bug jsme chytili).
                baseline_offset_us = raw_offset;
                master_offset_us = 0;   // zatim zadna znama odchylka od referencniho bodu
                have_master_offset = true;
                ESP_LOGI(TAG, "TIMESYNC: prvni zprava, baseline_offset=%lld us (ocekavane v radu sekund, v poradku)",
                         (long long)baseline_offset_us);
            } else {
                // Skutecny drift hodin = jak moc se surovy rozdil od ted
                // posunul oproti referencnimu bodu. Tohle uz je rozumne
                // male cislo, ktere ma smysl tlumene (EMA, alfa = 1/8)
                // dohanet - nereagujeme naplno na kazdou zasumenou zpravu.
                int64_t raw_drift = raw_offset - baseline_offset_us;
                master_offset_us += (raw_drift - master_offset_us) / 8;

                static uint32_t timesync_log_count = 0;
                timesync_log_count++;
                if (timesync_log_count % 10 == 1) {
                    ESP_LOGI(TAG, "TIMESYNC #%u: surovy_drift=%lld us, vyhlazeny_drift=%lld us",
                             (unsigned)ts_seq, (long long)raw_drift, (long long)master_offset_us);
                }
            }
            continue;
        }

        // Zvukovy paket (hlavicka 28 bajtu: 'P','S', verze, ...)
        if (len < (int)sizeof(audio_packet_header_t) ||
            rx_buffer[0] != 'P' || rx_buffer[1] != 'S' || (uint8_t)rx_buffer[2] != 1) {
            continue;
        }

        audio_packet_header_t hdr;
        memcpy(&hdr, rx_buffer, sizeof(hdr));

        if (hdr.channels != 2 || hdr.frame_count == 0) continue;   // zatim jen stereo vstup

        int bytes_per_sample = (hdr.format == 0) ? 4 : 2;   // 0 = float32, 1 = int16
        int expected_len = (int)sizeof(audio_packet_header_t) + hdr.frame_count * hdr.channels * bytes_per_sample;
        if (len != expected_len) continue;

        if (!have_stream || hdr.stream_id != current_stream_id) {
            current_stream_id = hdr.stream_id;
            have_stream = true;
            have_last_seq = false;
            audio_primed = false;   // novy zdroj (restart PC, zmena skladby...) - zacneme znovu s rezervou
            ESP_LOGI(TAG, "Novy zvukovy proud, stream_id=%u", (unsigned)hdr.stream_id);
        }

        if (have_last_seq && hdr.sequence != last_seq + 1) {
            ESP_LOGW(TAG, "AUDIO: VYPADEK! ocekavano seq=%u, prislo seq=%u (chybi %u paketu)",
                     (unsigned)(last_seq + 1), (unsigned)hdr.sequence, (unsigned)(hdr.sequence - (last_seq + 1)));
        }
        last_seq = hdr.sequence;
        have_last_seq = true;

        audio_pkt_count++;
        if (audio_pkt_count % 200 == 1) {
            ESP_LOGI(TAG, "AUDIO #%d, format=%s, max_mezera_timeru=%lld us",
                     audio_pkt_count, hdr.format == 0 ? "float32" : "int16", (long long)max_callback_gap_us);
        }

        const uint8_t *payload = (const uint8_t *)(rx_buffer + sizeof(audio_packet_header_t));

        for (int i = 0; i < hdr.frame_count; i++) {
            int8_t l8, r8;

            if (hdr.format == 0) {   // float32, -1..1
                float lf, rf;
                memcpy(&lf, payload + (size_t)(i * 2 + 0) * 4, 4);
                memcpy(&rf, payload + (size_t)(i * 2 + 1) * 4, 4);
                if (lf > 1.0f) lf = 1.0f; else if (lf < -1.0f) lf = -1.0f;
                if (rf > 1.0f) rf = 1.0f; else if (rf < -1.0f) rf = -1.0f;
                l8 = (int8_t)(lf * 127.0f);
                r8 = (int8_t)(rf * 127.0f);
            } else {   // int16
                int16_t li, ri;
                memcpy(&li, payload + (size_t)(i * 2 + 0) * 2, 2);
                memcpy(&ri, payload + (size_t)(i * 2 + 1) * 2, 2);
                l8 = (int8_t)(li >> 8);
                r8 = (int8_t)(ri >> 8);
            }

            uint32_t next_head = (audio_head + 1) & (AUDIO_RINGBUF_SIZE - 1);
            if (next_head == (audio_tail & (AUDIO_RINGBUF_SIZE - 1))) break;   // buffer plný -> zahodit zbytek
            audio_ringbuf[audio_head & (AUDIO_RINGBUF_SIZE - 1)].left  = l8;
            audio_ringbuf[audio_head & (AUDIO_RINGBUF_SIZE - 1)].right = r8;
            audio_head++;
        }
    }
}



static sdm_channel_handle_t sdm_msb = NULL;
static sdm_channel_handle_t sdm_lsb = NULL;
static esp_timer_handle_t dds_timer = NULL;

static volatile uint32_t phase = 0;
static uint32_t phase_increment;

#define BATTERY_ADC_UNIT     ADC_UNIT_1
#define BATTERY_ADC_CHANNEL  ADC_CHANNEL_4   // GPIO20
#define BATTERY_ADC_ATTEN    ADC_ATTEN_DB_12 // plný rozsah 0-3300 mV
#define BATTERY_ADC_SAMPLES  64

static void IRAM_ATTR dds_timer_callback(void *arg)
{
    phase += phase_increment;   // 32bitový akumulátor - přetečení samo vytvoří pilu

    uint16_t value16 = (uint16_t)(phase >> 16);  // horních 16 bitů = efektivní 16bitová amplituda

    uint8_t msb_byte = (uint8_t)(value16 >> 8);
    uint8_t lsb_byte = (uint8_t)(value16 & 0xFF);

    sdm_channel_set_pulse_density(sdm_msb, (int8_t)(msb_byte - 128));
    sdm_channel_set_pulse_density(sdm_lsb, (int8_t)(lsb_byte - 128));
}

static void sawtooth16_init(void)
{
    sdm_config_t cfg_msb = {
        .clk_src = SDM_CLK_SRC_DEFAULT,
        .sample_rate_hz = SDM_SAMPLE_RATE_HZ,
        .gpio_num = DAC_MSB_GPIO,
    };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_msb, &sdm_msb));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_msb));

    sdm_config_t cfg_lsb = {
        .clk_src = SDM_CLK_SRC_DEFAULT,
        .sample_rate_hz = SDM_SAMPLE_RATE_HZ,
        .gpio_num = DAC_LSB_GPIO,
    };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_lsb, &sdm_lsb));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_lsb));

    // DDS: phase_increment = pozadovany_kmitocet * 2^32 / vzorkovaci_kmitocet
    phase_increment = (uint32_t)(((uint64_t)SAWTOOTH_FREQ_HZ << 32) / AUDIO_SAMPLE_RATE_HZ);

    const esp_timer_create_args_t timer_args = {
        .callback = &dds_timer_callback,
        .name = "sawtooth16_dds",
    };
    ESP_ERROR_CHECK(esp_timer_create(&timer_args, &dds_timer));
    ESP_ERROR_CHECK(esp_timer_start_periodic(dds_timer, 1000000 / AUDIO_SAMPLE_RATE_HZ)); // 20 us
}


static void adc_battery_test_task(void *pvParameters)
{
    adc_oneshot_unit_handle_t adc_handle;
    adc_oneshot_unit_init_cfg_t init_cfg = {
        .unit_id = BATTERY_ADC_UNIT,
    };
    ESP_ERROR_CHECK(adc_oneshot_new_unit(&init_cfg, &adc_handle));

    adc_oneshot_chan_cfg_t chan_cfg = {
        .atten = BATTERY_ADC_ATTEN,
        .bitwidth = ADC_BITWIDTH_DEFAULT,
    };
    ESP_ERROR_CHECK(adc_oneshot_config_channel(adc_handle, BATTERY_ADC_CHANNEL, &chan_cfg));

    adc_cali_handle_t cali_handle = NULL;
    adc_cali_curve_fitting_config_t cali_cfg = {
        .unit_id = BATTERY_ADC_UNIT,
        .chan = BATTERY_ADC_CHANNEL,
        .atten = BATTERY_ADC_ATTEN,
        .bitwidth = ADC_BITWIDTH_DEFAULT,
    };
    esp_err_t cali_ok = adc_cali_create_scheme_curve_fitting(&cali_cfg, &cali_handle);

    while (1) {
        int raw_sum = 0;
        for (int i = 0; i < BATTERY_ADC_SAMPLES; i++) {
            int raw;
            ESP_ERROR_CHECK(adc_oneshot_read(adc_handle, BATTERY_ADC_CHANNEL, &raw));
            raw_sum += raw;
        }
        int raw_avg = raw_sum / BATTERY_ADC_SAMPLES;

        if (cali_ok == ESP_OK) {
            int voltage_mv = 0;
            ESP_ERROR_CHECK(adc_cali_raw_to_voltage(cali_handle, raw_avg, &voltage_mv));
            ESP_LOGI(TAG, "GPIO20 ADC: raw=%d, napeti=%d mV", raw_avg, voltage_mv);
        } else {
            ESP_LOGI(TAG, "GPIO20 ADC: raw=%d (bez kalibrace)", raw_avg);
        }

        vTaskDelay(pdMS_TO_TICKS(500));
    }
}



static void gpio_blink_test_task(void *pvParameters)
{
    const int num_pins = sizeof(gpio_test_pins) / sizeof(gpio_test_pins[0]);

    while (1) {
        for (int i = 0; i < num_pins; i++) {
            int pin = gpio_test_pins[i];
            ESP_LOGI(TAG, "=== Testuji GPIO%d ===", pin);

            gpio_reset_pin(pin);
            gpio_set_direction(pin, GPIO_MODE_OUTPUT);

            for (int blink = 0; blink < 4; blink++) {
                gpio_set_level(pin, 1);
                vTaskDelay(pdMS_TO_TICKS(1000)); // 1s nahoře
                gpio_set_level(pin, 0);
                vTaskDelay(pdMS_TO_TICKS(1000)); // 1s dole -> perioda 2s = 0,5Hz
            }

            vTaskDelay(pdMS_TO_TICKS(500)); // krátká pauza před dalším pinem
        }
        ESP_LOGI(TAG, "=== Konec cyklu, začínám znovu od začátku ===");
    }
}




static void gpio_input_test_task(void *pvParameters)
{
    const int num_pins = sizeof(gpio_input_pins) / sizeof(gpio_input_pins[0]);

    // Všechny piny jako vstup s interním pull-downem -
    // nezapojený pin se tak čte bezpečně jako 0, místo náhodného "plovoucího" stavu
    for (int i = 0; i < num_pins; i++) {
        gpio_reset_pin(gpio_input_pins[i]);
        gpio_set_direction(gpio_input_pins[i], GPIO_MODE_INPUT);
        gpio_set_pull_mode(gpio_input_pins[i], GPIO_PULLDOWN_ONLY);
    }

    char line[512];

    while (1) {
        int pos = 0;
        for (int i = 0; i < num_pins; i++) {
            int level = gpio_get_level(gpio_input_pins[i]);
            pos += snprintf(line + pos, sizeof(line) - pos, "%d %c%s",
                             gpio_input_pins[i],
                             level ? 'I' : '0',
                             (i < num_pins - 1) ? ", " : "");
        }
        ESP_LOGI(TAG, "%s", line);
        vTaskDelay(pdMS_TO_TICKS(500));
    }
}



#if CONFIG_EXAMPLE_ETH_PHY_YT8531_INIT
/**
 * @brief Initialize YT8531 PHY specific configuration
 *
 * @note This function demonstrates how to configure PHY specific registers needed for proper
 *       operation of the PHY without specific PHY driver by just using the esp_eth_ioctl API.
 *       This example is YT8531 specific but you can use it as a template to configure other PHYs.
 *
 * @param eth_handle Ethernet handle
 * @return ESP_OK on success, ESP_FAIL on failure
 */
static esp_err_t eth_phy_yt8531_specific_init(esp_eth_handle_t eth_handle)
{
    /* When the YT8531 PHY is reset during the Generic 802.3 PHY driver initialization, it disables auto negotiation.
     * So we need to enable it again. This is undocumented but observed behavior.
     */
    bool auto_nego_en = true;
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_S_AUTONEGO, &auto_nego_en), TAG, "set auto negotiation failed");

    /*
    * RGMII requires Tx and Rx paths clock delays to be configured.
    *
    * Target delay: ~2 ns on both Tx and Rx.
    */
    esp_eth_phy_reg_rw_data_t phy_reg = {.reg_value_p = NULL};
    uint32_t reg_val;
    phy_reg.reg_value_p = &reg_val;

    // --- Configure RX ~2 ns coarse delay (EXT_CHIP_CONFIG 0xA001, bit[8]) ---
    reg_val = 0xA001;
    phy_reg.reg_addr = 0x1E;  // EXT address register
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_WRITE_PHY_REG, &phy_reg), TAG, "write EXT addr reg (Chip_Config) failed");
    phy_reg.reg_addr = 0x1F;  // EXT data register
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_READ_PHY_REG, &phy_reg), TAG, "read Chip_Config failed");
    reg_val |= (1U << 8);     // set rxc_dly_en
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_WRITE_PHY_REG, &phy_reg), TAG, "write Chip_Config failed");

    // --- Configure TX ~2 ns delay (EXT_RGMII_CONFIG1 0xA003, bits[7:0]) ---
    reg_val = 0xA003;
    phy_reg.reg_addr = 0x1E;  // EXT address register
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_WRITE_PHY_REG, &phy_reg), TAG, "write EXT addr reg (RGMII_Config1) failed");
    phy_reg.reg_addr = 0x1F;  // EXT data register
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_READ_PHY_REG, &phy_reg), TAG, "read RGMII_Config1 failed");
    // Clear tx_delay_sel [3:0] and tx_delay_sel_fe [7:4], then set both to 13 (~1.95 ns)
    reg_val = (reg_val & ~0x00FFU) | (13U << 4) | (13U << 0);
    ESP_RETURN_ON_ERROR(esp_eth_ioctl(eth_handle, ETH_CMD_WRITE_PHY_REG, &phy_reg), TAG, "write RGMII_Config1 failed");

    ESP_LOGI(TAG, "RGMII PHY delays configured: Rx ~2 ns (coarse), Tx ~2 ns (13 steps x 150 ps)");
    return ESP_OK;
}
#endif // CONFIG_EXAMPLE_ETH_PHY_YT8531_INIT

/**
 * @brief Initialize Ethernet driver with generic PHY (all IEEE 802.3 compliant PHYs)
 *
 *
 * @param[out] eth_handle_out initialized Ethernet driver handle
 * @return
 *          - ESP_OK on success
 *          - ESP_ERR_INVALID_ARG when passed invalid pointer
 *          - ESP_FAIL on any other failure
 */
static esp_err_t eth_init(esp_eth_handle_t *eth_handle_out)
{
    if (eth_handle_out == NULL) {
        ESP_LOGE(TAG, "invalid argument: eth_handle_out cannot be NULL");
        return ESP_ERR_INVALID_ARG;
    }

    // Init common MAC and PHY configs to default
    eth_mac_config_t mac_config = ETH_MAC_DEFAULT_CONFIG();
    eth_phy_config_t phy_config = ETH_PHY_DEFAULT_CONFIG();

    // Update PHY config based on board specific configuration
    phy_config.phy_addr = CONFIG_EXAMPLE_ETH_PHY_ADDR;
    phy_config.reset_gpio_num = CONFIG_EXAMPLE_ETH_PHY_RST_GPIO;
#if CONFIG_EXAMPLE_ETH_PHY_RST_TIMING_EN
    phy_config.hw_reset_assert_time_us = CONFIG_EXAMPLE_ETH_PHY_RST_ASSERT_TIME_US;
    phy_config.post_hw_reset_delay_ms = CONFIG_EXAMPLE_ETH_PHY_RST_DELAY_MS;
#endif // CONFIG_EXAMPLE_ETH_PHY_RST_TIMING_EN

    // Init vendor specific MAC config to default
    eth_esp32_emac_config_t esp32_emac_config = ETH_ESP32_EMAC_DEFAULT_CONFIG();
    // Update vendor specific MAC config based on board configuration
    esp32_emac_config.smi_gpio.mdc_num = CONFIG_EXAMPLE_ETH_MDC_GPIO;
    esp32_emac_config.smi_gpio.mdio_num = CONFIG_EXAMPLE_ETH_MDIO_GPIO;

#if CONFIG_EXAMPLE_ETH_PHY_INTERFACE_RMII
    // Configure RMII based on Kconfig when non-default configuration selected
    esp32_emac_config.interface = EMAC_DATA_INTERFACE_RMII;

    // Configure RMII clock mode and GPIO
#if CONFIG_EXAMPLE_ETH_RMII_CLK_INPUT
    esp32_emac_config.clock_config.rmii.clock_mode = EMAC_CLK_EXT_IN;
#else // CONFIG_EXAMPLE_ETH_RMII_CLK_OUTPUT
    esp32_emac_config.clock_config.rmii.clock_mode = EMAC_CLK_OUT;
#endif
    esp32_emac_config.clock_config.rmii.clock_gpio = CONFIG_EXAMPLE_ETH_RMII_CLK_GPIO;

#if CONFIG_EXAMPLE_ETH_RMII_CLK_EXT_LOOPBACK_EN
    esp32_emac_config.clock_config_out_in.rmii.clock_gpio = CONFIG_EXAMPLE_ETH_RMII_CLK_EXT_LOOPBACK_IN_GPIO;
    esp32_emac_config.clock_config_out_in.rmii.clock_mode = EMAC_CLK_EXT_IN;
#endif

#if SOC_EMAC_USE_MULTI_IO_MUX
    // Configure RMII datapane GPIOs
    esp32_emac_config.emac_dataif_gpio.rmii.tx_en_num = CONFIG_EXAMPLE_ETH_RMII_TX_EN_GPIO;
    esp32_emac_config.emac_dataif_gpio.rmii.txd0_num = CONFIG_EXAMPLE_ETH_RMII_TXD0_GPIO;
    esp32_emac_config.emac_dataif_gpio.rmii.txd1_num = CONFIG_EXAMPLE_ETH_RMII_TXD1_GPIO;
    esp32_emac_config.emac_dataif_gpio.rmii.crs_dv_num = CONFIG_EXAMPLE_ETH_RMII_CRS_DV_GPIO;
    esp32_emac_config.emac_dataif_gpio.rmii.rxd0_num = CONFIG_EXAMPLE_ETH_RMII_RXD0_GPIO;
    esp32_emac_config.emac_dataif_gpio.rmii.rxd1_num = CONFIG_EXAMPLE_ETH_RMII_RXD1_GPIO;
#endif // SOC_EMAC_USE_MULTI_IO_MUX
#endif // CONFIG_EXAMPLE_ETH_PHY_INTERFACE_RMII

#if CONFIG_EXAMPLE_ETH_PHY_INTERFACE_RGMII
    // Configure RGMII interface
    esp32_emac_config.interface = EMAC_DATA_INTERFACE_RGMII;

    // Configure RGMII clock GPIOs
    esp32_emac_config.clock_config.rgmii.clock_rx_gpio = CONFIG_EXAMPLE_ETH_RGMII_RX_CLK_GPIO;
    esp32_emac_config.clock_config.rgmii.clock_tx_gpio = CONFIG_EXAMPLE_ETH_RGMII_TX_CLK_GPIO;
    esp32_emac_config.clock_config.rgmii.clock_phy_ref_gpio = CONFIG_EXAMPLE_ETH_RGMII_PHY_REF_CLK_GPIO;

#if SOC_EMAC_USE_MULTI_IO_MUX
    // Configure RGMII dataplane GPIOs
    esp32_emac_config.emac_dataif_gpio.rgmii.tx_ctl_num = CONFIG_EXAMPLE_ETH_RGMII_TX_CTL_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.txd0_num = CONFIG_EXAMPLE_ETH_RGMII_TXD0_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.txd1_num = CONFIG_EXAMPLE_ETH_RGMII_TXD1_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.txd2_num = CONFIG_EXAMPLE_ETH_RGMII_TXD2_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.txd3_num = CONFIG_EXAMPLE_ETH_RGMII_TXD3_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.rx_ctl_num = CONFIG_EXAMPLE_ETH_RGMII_RX_CTL_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.rxd0_num = CONFIG_EXAMPLE_ETH_RGMII_RXD0_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.rxd1_num = CONFIG_EXAMPLE_ETH_RGMII_RXD1_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.rxd2_num = CONFIG_EXAMPLE_ETH_RGMII_RXD2_GPIO;
    esp32_emac_config.emac_dataif_gpio.rgmii.rxd3_num = CONFIG_EXAMPLE_ETH_RGMII_RXD3_GPIO;
#endif // SOC_EMAC_USE_MULTI_IO_MUX
#endif // CONFIG_EXAMPLE_ETH_PHY_INTERFACE_RGMII

    // Create new ESP32 Ethernet MAC instance
    esp_eth_mac_t *mac = esp_eth_mac_new_esp32(&esp32_emac_config, &mac_config);
    if (mac == NULL) {
        ESP_LOGE(TAG, "create MAC instance failed");
        return ESP_FAIL;
    }

    // Create new generic PHY instance
    esp_eth_phy_t *phy = esp_eth_phy_new_generic(&phy_config);
    if (phy == NULL) {
        ESP_LOGE(TAG, "create PHY instance failed");
        mac->del(mac);
        return ESP_FAIL;
    }

    // Init Ethernet driver to default and install it
    esp_eth_handle_t eth_handle = NULL;
    esp_eth_config_t config = ETH_DEFAULT_CONFIG(mac, phy);
    if (esp_eth_driver_install(&config, &eth_handle) != ESP_OK) {
        ESP_LOGE(TAG, "Ethernet driver install failed");
        mac->del(mac);
        phy->del(phy);
        return ESP_FAIL;
    }

#if CONFIG_EXAMPLE_ETH_PHY_YT8531_INIT
    ESP_RETURN_ON_ERROR(eth_phy_yt8531_specific_init(eth_handle), TAG, "YT8531 PHY specific initialization failed");
#endif // CONFIG_EXAMPLE_ETH_PHY_YT8531_INIT

    *eth_handle_out = eth_handle;

    return ESP_OK;
}

#if CONFIG_EXAMPLE_ETH_DEINIT_AFTER_S >= 0
/**
 * @brief De-initialize Ethernet driver
 * @note Ethernet driver must be stopped prior calling this function.
 *
 * @param[in] eth_handle Ethernet driver to be de-initialized
 * @return
 *          - ESP_OK on success
 *          - ESP_ERR_INVALID_ARG when passed invalid pointer
 */
static esp_err_t eth_deinit(esp_eth_handle_t eth_handle)
{
    ESP_RETURN_ON_FALSE(eth_handle != NULL, ESP_ERR_INVALID_ARG, TAG, "Ethernet handle cannot be NULL");

    esp_eth_mac_t *mac = NULL;
    esp_eth_phy_t *phy = NULL;
    esp_eth_get_mac_instance(eth_handle, &mac);
    esp_eth_get_phy_instance(eth_handle, &phy);
    ESP_RETURN_ON_ERROR(esp_eth_driver_uninstall(eth_handle), TAG, "Ethernet %p uninstall failed", eth_handle);

    if (mac != NULL) {
        mac->del(mac);
    }
    if (phy != NULL) {
        phy->del(phy);
    }

    return ESP_OK;
}
#endif // CONFIG_EXAMPLE_ETH_DEINIT_AFTER_S >= 0

/** Event handler for Ethernet events */
static void eth_event_handler(void *arg, esp_event_base_t event_base,
                              int32_t event_id, void *event_data)
{
    uint8_t mac_addr[6] = {0};
    /* we can get the ethernet driver handle from event data */
    esp_eth_handle_t eth_handle = *(esp_eth_handle_t *)event_data;

    switch (event_id) {
    case ETHERNET_EVENT_CONNECTED:
        esp_eth_ioctl(eth_handle, ETH_CMD_G_MAC_ADDR, mac_addr);
        ESP_LOGI(TAG, "Ethernet Link Up");
        ESP_LOGI(TAG, "Ethernet HW Addr %02x:%02x:%02x:%02x:%02x:%02x",
                 mac_addr[0], mac_addr[1], mac_addr[2], mac_addr[3], mac_addr[4], mac_addr[5]);

        eth_speed_t speed;
        esp_eth_ioctl(eth_handle, ETH_CMD_G_SPEED, &speed);
        eth_duplex_t duplex;
        esp_eth_ioctl(eth_handle, ETH_CMD_G_DUPLEX_MODE, &duplex);
        ESP_LOGI(TAG, "Ethernet Speed: %iMbps, %s duplex", speed == ETH_SPEED_10M ? 10 : speed == ETH_SPEED_100M ? 100 : 1000,
                 duplex == ETH_DUPLEX_HALF ? "half" : "full");
        break;
    case ETHERNET_EVENT_DISCONNECTED:
        ESP_LOGI(TAG, "Ethernet Link Down");
        break;
    case ETHERNET_EVENT_START:
        ESP_LOGI(TAG, "Ethernet Started");
        break;
    case ETHERNET_EVENT_STOP:
        ESP_LOGI(TAG, "Ethernet Stopped");
        break;
    default:
        break;
    }
}

/** Event handler for IP_EVENT_ETH_GOT_IP */
static void got_ip_event_handler(void *arg, esp_event_base_t event_base,
                                 int32_t event_id, void *event_data)
{
    ip_event_got_ip_t *event = (ip_event_got_ip_t *) event_data;
    const esp_netif_ip_info_t *ip_info = &event->ip_info;

    ESP_LOGI(TAG, "Ethernet Got IP Address");
    ESP_LOGI(TAG, "~~~~~~~~~~~");
    ESP_LOGI(TAG, "ETHIP:" IPSTR, IP2STR(&ip_info->ip));
    ESP_LOGI(TAG, "ETHMASK:" IPSTR, IP2STR(&ip_info->netmask));
    ESP_LOGI(TAG, "ETHGW:" IPSTR, IP2STR(&ip_info->gw));
    ESP_LOGI(TAG, "~~~~~~~~~~~");
}



static void udp_echo_task(void *pvParameters)
{
    char rx_buffer[256];
    struct sockaddr_in dest_addr = {
        .sin_addr.s_addr = htonl(INADDR_ANY),
        .sin_family = AF_INET,
        .sin_port = htons(UDP_PORT),
    };

    int sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_IP);
    bind(sock, (struct sockaddr *)&dest_addr, sizeof(dest_addr));
    ESP_LOGI(TAG, "UDP echo server listening on port %d", UDP_PORT);

    while (1) {
        struct sockaddr_in source_addr;
        socklen_t socklen = sizeof(source_addr);
        int len = recvfrom(sock, rx_buffer, sizeof(rx_buffer) - 1, 0,
                            (struct sockaddr *)&source_addr, &socklen);
        if (len > 0) {
            rx_buffer[len] = 0;
            ESP_LOGI(TAG, "Received %d bytes: %s", len, rx_buffer);
            sendto(sock, rx_buffer, len, 0, (struct sockaddr *)&source_addr, socklen);
        }
    }
}



void app_main(void)
{
    // Initialize Ethernet driver
    esp_eth_handle_t eth_handle;

    //test vstupů
    //xTaskCreate(gpio_blink_test_task, "gpio_blink_test", 4096, NULL, 5, NULL);
    //test výstupů
    //xTaskCreate(gpio_input_test_task, "gpio_input_test", 4096, NULL, 5, NULL);
    //test analogového vstupu
    //xTaskCreate(adc_battery_test_task, "adc_battery_test", 4096, NULL, 5, NULL);
    //sawtooth16_init();

    ESP_ERROR_CHECK(eth_init(&eth_handle));


    // Initialize TCP/IP network interface aka the esp-netif (should be called only once in application)
    ESP_ERROR_CHECK(esp_netif_init());
    // Create default event loop that running in background
    ESP_ERROR_CHECK(esp_event_loop_create_default());

    // Create instance of esp-netif for Ethernet
    // Use ESP_NETIF_DEFAULT_ETH when just one Ethernet interface is used and you don't need to modify
    // default esp-netif configuration parameters.
    esp_netif_config_t cfg = ESP_NETIF_DEFAULT_ETH();
    esp_netif_t *eth_netif = esp_netif_new(&cfg);

    ESP_ERROR_CHECK(esp_netif_dhcpc_stop(eth_netif));

    //Přechod z DHCP na statickou IP
    esp_netif_ip_info_t ip_info;
    IP4_ADDR(&ip_info.ip,      192, 168, 150, 10);   // podle konkrétního ESP32 uzlu (10, 11, ...)
    IP4_ADDR(&ip_info.gw,      192, 168, 150, 10);   // gateway nepotřebuješ, dej stejnou jako IP
    IP4_ADDR(&ip_info.netmask, 255, 255, 255, 0);
    ESP_ERROR_CHECK(esp_netif_set_ip_info(eth_netif, &ip_info));



    esp_eth_netif_glue_handle_t eth_netif_glue = esp_eth_new_netif_glue(eth_handle);
    // Attach Ethernet driver to TCP/IP stack
    ESP_ERROR_CHECK(esp_netif_attach(eth_netif, eth_netif_glue));

    // Register user defined event handlers
    ESP_ERROR_CHECK(esp_event_handler_register(ETH_EVENT, ESP_EVENT_ANY_ID, &eth_event_handler, NULL));
    ESP_ERROR_CHECK(esp_event_handler_register(IP_EVENT, IP_EVENT_ETH_GOT_IP, &got_ip_event_handler, NULL));

    // Start Ethernet driver state machine
    ESP_ERROR_CHECK(esp_eth_start(eth_handle));

    //xTaskCreate(udp_echo_task, "udp_echo", 4096, NULL, 5, NULL); // uloženo - jednoduchý echo test
    xTaskCreate(protocol_task, "protocol_task", 4096, NULL, 5, NULL);         // ridici kanal (port UDP_PORT)
    xTaskCreate(audio_network_task, "audio_network", 4096, NULL, 5, NULL);    // zvuk (port AUDIO_NET_PORT)
    audio_playback_init();

#if CONFIG_EXAMPLE_ETH_DEINIT_AFTER_S >= 0
    // For demonstration purposes, wait and then deinit Ethernet network
    vTaskDelay(pdMS_TO_TICKS(CONFIG_EXAMPLE_ETH_DEINIT_AFTER_S * 1000));
    ESP_LOGI(TAG, "stop and deinitialize Ethernet network...");
    // Stop Ethernet driver state machine and destroy netif
    ESP_ERROR_CHECK(esp_eth_stop(eth_handle));
    ESP_ERROR_CHECK(esp_eth_del_netif_glue(eth_netif_glue));
    esp_netif_destroy(eth_netif);
    esp_netif_deinit();
    ESP_ERROR_CHECK(eth_deinit(eth_handle));
    ESP_ERROR_CHECK(esp_event_handler_unregister(IP_EVENT, IP_EVENT_ETH_GOT_IP, got_ip_event_handler));
    ESP_ERROR_CHECK(esp_event_handler_unregister(ETH_EVENT, ESP_EVENT_ANY_ID, eth_event_handler));
    ESP_ERROR_CHECK(esp_event_loop_delete_default());
#endif // EXAMPLE_ETH_DEINIT_AFTER_S > 0
}
