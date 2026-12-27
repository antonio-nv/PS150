/*
 * SPDX-FileCopyrightText: 2025-2026 Espressif Systems (Shanghai) CO LTD
 *
 * SPDX-License-Identifier: Apache-2.0
 *
 */
#include <stdio.h>
#include <string.h>
#include <stdlib.h>
#include <math.h>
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
#define UDP_PORT 3333
#define AUDIO_PRIME_THRESHOLD 512   // ctvrtina bufferu, ~46ms pri 11025Hz - rezerva pred startem/restartem

// --- Ctyrkanalova vyhybka (Verze B) ---
// Linkwitz-Riley 4. radu, lomovy kmitocet 1kHz. LR4 = kaskada dvou
// Butterworthovych filtru 2. radu se stejnym mezním kmitoctem - to je
// standardni zpusob, jak se LR4 vyhybky delaji (soucet pásem dá zpet
// plochou charakteristiku, na rozdil od proste kaskady Butterworthu).
#define CROSSOVER_FC_HZ 1000.0f

#define GPIO_LEFT_LOW    2   // levy kanal, hloubky
#define GPIO_LEFT_HIGH   6   // levy kanal, vysky
#define GPIO_RIGHT_LOW   32  // pravy kanal, hloubky
#define GPIO_RIGHT_HIGH  23  // pravy kanal, vysky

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

#define AUDIO_RINGBUF_SIZE 2048   // stereo páry (vstup z PS150 je porad obecny stereo), mocnina dvou kvůli masce indexu

typedef struct {
    int8_t left;
    int8_t right;
} audio_sample_t;

static audio_sample_t audio_ringbuf[AUDIO_RINGBUF_SIZE];
static volatile uint32_t audio_head = 0;   // zapisuje protocol_task (příjem UDP)
static volatile uint32_t audio_tail = 0;   // čte timer callback (přehrávání)

// --- Biquad filtr (Direct Form I), pouzivany jako stavebni blok LR4 vyhybky ---
typedef struct {
    float b0, b1, b2, a1, a2;
    float x1, x2, y1, y2;
} biquad_t;

static inline float biquad_process(biquad_t *f, float x)
{
    float y = f->b0 * x + f->b1 * f->x1 + f->b2 * f->x2 - f->a1 * f->y1 - f->a2 * f->y2;
    f->x2 = f->x1;
    f->x1 = x;
    f->y2 = f->y1;
    f->y1 = y;
    return y;
}

// Butterworth 2. radu (RBJ audio-eq-cookbook vzorce), Q = 1/sqrt(2)
static void biquad_init_lowpass(biquad_t *f, float fs, float fc)
{
    float w0 = 2.0f * (float)M_PI * fc / fs;
    float cos_w0 = cosf(w0);
    float sin_w0 = sinf(w0);
    float Q = 0.70710678f;
    float alpha = sin_w0 / (2.0f * Q);
    float a0 = 1.0f + alpha;

    f->b0 = ((1.0f - cos_w0) / 2.0f) / a0;
    f->b1 = (1.0f - cos_w0) / a0;
    f->b2 = ((1.0f - cos_w0) / 2.0f) / a0;
    f->a1 = (-2.0f * cos_w0) / a0;
    f->a2 = (1.0f - alpha) / a0;
    f->x1 = f->x2 = f->y1 = f->y2 = 0.0f;
}

static void biquad_init_highpass(biquad_t *f, float fs, float fc)
{
    float w0 = 2.0f * (float)M_PI * fc / fs;
    float cos_w0 = cosf(w0);
    float sin_w0 = sinf(w0);
    float Q = 0.70710678f;
    float alpha = sin_w0 / (2.0f * Q);
    float a0 = 1.0f + alpha;

    f->b0 = ((1.0f + cos_w0) / 2.0f) / a0;
    f->b1 = (-(1.0f + cos_w0)) / a0;
    f->b2 = ((1.0f + cos_w0) / 2.0f) / a0;
    f->a1 = (-2.0f * cos_w0) / a0;
    f->a2 = (1.0f - alpha) / a0;
    f->x1 = f->x2 = f->y1 = f->y2 = 0.0f;
}

// LR4 = dve kaskadovane Butterworthovy sekce 2. radu se stejnym fc
typedef struct {
    biquad_t stage1;
    biquad_t stage2;
} lr4_filter_t;

static inline float lr4_process(lr4_filter_t *f, float x)
{
    float y1 = biquad_process(&f->stage1, x);
    float y2 = biquad_process(&f->stage2, y1);
    return y2;
}

static void lr4_init_lowpass(lr4_filter_t *f, float fs, float fc)
{
    biquad_init_lowpass(&f->stage1, fs, fc);
    biquad_init_lowpass(&f->stage2, fs, fc);
}

static void lr4_init_highpass(lr4_filter_t *f, float fs, float fc)
{
    biquad_init_highpass(&f->stage1, fs, fc);
    biquad_init_highpass(&f->stage2, fs, fc);
}

static lr4_filter_t filter_left_low;
static lr4_filter_t filter_left_high;
static lr4_filter_t filter_right_low;
static lr4_filter_t filter_right_high;

static inline int8_t clamp_to_int8(float v)
{
    if (v > 127.0f) return 127;
    if (v < -128.0f) return -128;
    return (int8_t)v;
}

static sdm_channel_handle_t sdm_left_low   = NULL;  // GPIO2  - levy, hloubky
static sdm_channel_handle_t sdm_left_high  = NULL;  // GPIO6  - levy, vysky
static sdm_channel_handle_t sdm_right_low  = NULL;  // GPIO32 - pravy, hloubky
static sdm_channel_handle_t sdm_right_high = NULL;  // GPIO23 - pravy, vysky
static esp_timer_handle_t audio_playback_timer = NULL;
static volatile bool audio_primed = false;

// Mereni skutecneho taktu prehravaciho timeru - diagnostika periodickych vypadku
static volatile int64_t last_callback_time_us = 0;
static volatile int64_t max_callback_gap_us = 0;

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

    if (audio_tail != audio_head) {
        audio_sample_t s = audio_ringbuf[audio_tail & (AUDIO_RINGBUF_SIZE - 1)];
        audio_tail++;

        // Prevod na float (-1..1), filtrace, zpet na int8 pro SDM
        float left_in  = (float)s.left  / 127.0f;
        float right_in = (float)s.right / 127.0f;

        float left_low   = lr4_process(&filter_left_low,   left_in);
        float left_high  = lr4_process(&filter_left_high,  left_in);
        float right_low  = lr4_process(&filter_right_low,  right_in);
        float right_high = lr4_process(&filter_right_high, right_in);

        sdm_channel_set_pulse_density(sdm_left_low,   clamp_to_int8(left_low   * 127.0f));
        sdm_channel_set_pulse_density(sdm_left_high,  clamp_to_int8(left_high  * 127.0f));
        sdm_channel_set_pulse_density(sdm_right_low,  clamp_to_int8(right_low  * 127.0f));
        sdm_channel_set_pulse_density(sdm_right_high, clamp_to_int8(right_high * 127.0f));
    } else {
        audio_primed = false;      // uplne vycerpano -> znovu pockat na rezervu
    }
}

static void audio_playback_init(void)
{
    sdm_config_t cfg_left_low = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = GPIO_LEFT_LOW };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_left_low, &sdm_left_low));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_left_low));

    sdm_config_t cfg_left_high = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = GPIO_LEFT_HIGH };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_left_high, &sdm_left_high));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_left_high));

    sdm_config_t cfg_right_low = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = GPIO_RIGHT_LOW };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_right_low, &sdm_right_low));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_right_low));

    sdm_config_t cfg_right_high = { .clk_src = SDM_CLK_SRC_DEFAULT, .sample_rate_hz = SDM_SAMPLE_RATE_HZ, .gpio_num = GPIO_RIGHT_HIGH };
    ESP_ERROR_CHECK(sdm_new_channel(&cfg_right_high, &sdm_right_high));
    ESP_ERROR_CHECK(sdm_channel_enable(sdm_right_high));

    lr4_init_lowpass(&filter_left_low,   (float)AUDIO_SAMPLE_RATE_HZ, CROSSOVER_FC_HZ);
    lr4_init_highpass(&filter_left_high, (float)AUDIO_SAMPLE_RATE_HZ, CROSSOVER_FC_HZ);
    lr4_init_lowpass(&filter_right_low,  (float)AUDIO_SAMPLE_RATE_HZ, CROSSOVER_FC_HZ);
    lr4_init_highpass(&filter_right_high,(float)AUDIO_SAMPLE_RATE_HZ, CROSSOVER_FC_HZ);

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
            case MSG_AUDIO: {
                static int audio_pkt_count = 0;
                static uint32_t last_audio_seq = 0;
                static bool have_last_seq = false;

                audio_pkt_count++;

                if (have_last_seq && hdr->seq != last_audio_seq + 1) {
                    ESP_LOGW(TAG, "MSG_AUDIO: VYPADEK! ocekavano seq=%u, prislo seq=%u (chybi %u paketu)",
                             (unsigned)(last_audio_seq + 1), (unsigned)hdr->seq, (unsigned)(hdr->seq - (last_audio_seq + 1)));
                }
                last_audio_seq = hdr->seq;
                have_last_seq = true;

                if (audio_pkt_count % 50 == 1) {
                    ESP_LOGI(TAG, "MSG_AUDIO #%d, payload=%d bajtu, max_mezera_timeru=%lld us",
                             audio_pkt_count, len - (int)sizeof(packet_header_t), (long long)max_callback_gap_us);
                }

                int payload_len = len - sizeof(packet_header_t);
                const int8_t *payload = (const int8_t *)(rx_buffer + sizeof(packet_header_t));
                int num_pairs = payload_len / 2;

                for (int i = 0; i < num_pairs; i++) {
                    uint32_t next_head = (audio_head + 1) & (AUDIO_RINGBUF_SIZE - 1);
                    if (next_head == (audio_tail & (AUDIO_RINGBUF_SIZE - 1))) break; // buffer plný -> zahodit zbytek
                    audio_ringbuf[audio_head & (AUDIO_RINGBUF_SIZE - 1)].left  = payload[i*2 + 0];
                    audio_ringbuf[audio_head & (AUDIO_RINGBUF_SIZE - 1)].right = payload[i*2 + 1];
                    audio_head++;
                }
                break;
            }
            default:
                ESP_LOGW(TAG, "Neznámý typ zprávy: %d", hdr->msg_type);
                break;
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
    xTaskCreate(protocol_task, "protocol_task", 4096, NULL, 5, NULL);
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
