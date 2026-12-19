# Plán: bare-metal hardware (Teensy 4.1 a dál) – stav k 2026-12-19

> **Status: rozpracovaná úvaha, zatím nic nebylo objednáno ani implementováno.**
> Tenhle dokument shrnuje diskuzi o budoucím hardwaru pro skutečnou varhanní
> elektroniku (mimo ASRock/Raspberry Pi testovací větev, kde teď běží pokusy
> s mikrofonním Room efektem a RT plánováním – viz `PS150.Asrock`), aby se
> nemuselo vymýšlet znovu od začátku, až se k tomu vrátíme. Je to zápis
> uvažování, ne hotové rozhodnutí – až se něco skutečně objedná/odzkouší,
> patří to jako nový ADR do `docs/ADR.md`.

## 1. Motivace a směr

Dlouhodobý cíl: vlastní elektronika pro ovládání/ozvučení varhan (manuály,
pedály, rejstříkové sklopky, píšťalové ventily, případně i reprodukovaný
zvuk), postavená na bare-metal mikrokontroléru místo plnohodnotného Linuxu.

Důvody pro odklon od Raspberry Pi 5:

- RPi5 nemá onboard flash/eMMC, spoléhá na microSD kartu – to je přesně ten
  typ problému, který jsme řešili na ASRocku s `overlayroot`/read-only
  rootem (viz `docs/ADR.md` k ASRock testům). Bare-metal MCU s vlastní
  onboard flash pamětí tohle riziko úplně odstraňuje.
- Chceme mít komunikaci (I2S, případně I2C/Ethernet) psanou natvrdo
  v instrukcích, bez režie obecného OS – deterministické chování je pro
  ovládání varhanní mechaniky důležitější než pohodlí Linuxu.

Zároveň odklon od HifiBerry (nesymetrické, spotřebitelská úroveň) směrem
k vlastnímu plošnému spoji s profesionálnější symetrizací I/O pro delší
kabelové tahy v kostele.

## 2. Volba mikrokontroléru

Zvažované varianty:

| MCU | Jádro | Ethernet | Poznámka |
|---|---|---|---|
| **Teensy 4.1** | NXP i.MX RT1062, Cortex-M7 @ 600 MHz, FPU | vestavěný ENET MAC, mluví **RMII** k externí PHY/switchi | 1 MB RAM, až 8 MB QSPI flash, vestavěný microSD slot |
| **ESP32-P4** | dual-core (aplikační procesor) | vestavěný EMAC, ESP-IDF podporuje výhradně **RMII** | levnější, ale jiný toolchain (ESP-IDF/Arduino) než Teensy |
| **RP2350(A)** | dual Cortex-M33/RISC-V @ 150 MHz, PIO | **žádný vestavěný Ethernet MAC** – nutný SPI-Ethernet čip (W5500) nebo exotická softwarová PIO implementace | nejlevnější, ale jiné (složitější) připojení k síti než předchozí dvě |

Závěr zatím: pro uzly, které potřebují Ethernet přímo, dává smysl Teensy 4.1
nebo ESP32-P4 (obě mluví nativně RMII, stejné zapojení k switch čipu).
RP2350 je zajímavé jako levný periferní uzel, ale síťové připojení by bylo
architektonicky jiné (SPI, ne RMII) – buď přes centrální uzel bez vlastního
Ethernetu, nebo přes extra SPI-Ethernet čip.

Otevřená otázka k vyřešení: jestli má smysl mít **jednotný** MCU napříč
všemi uzly (jednodušší kód/toolchain, ale dražší na "hloupých" uzlech),
nebo **Teensy 4.1 jen na uzlech, co opravdu potřebují výkon/DSP** (konzole,
hlavní zpracování zvuku) a levnější MCU na periferiích (čtení kláves,
rejstříkových sklopek).

## 3. Vlastní plošný spoj – síťový switch

Místo PJRC oficiálního Ethernet modulu: vlastní deska s vlastním switch
čipem na každém uzlu, umožňující **daisy-chain topologii** (konzole →
skříň 1 → skříň 2 → ...) bez centrálního switche – stejný vzorec jako
u profesionálních systémů řízení varhan/AV techniky.

Zvažované čipy (Microchip rodina KSZ):

- **KSZ8863RLL** – 2 porty + **RMII** k hostiteli → přímý, bezglue match
  k Teensy 4.1 i ESP32-P4 (obě mluví RMII). **Výchozí volba pro běžný
  "řetězový" uzel** (vstup z předchozího uzlu, výstup do dalšího, třetí
  port do lokálního MCU).
- **KSZ8863MLL** – stejné 2 porty, ale **MII** (víc pinů) – potřeboval by
  extra převodník/jiné zapojení, zbytečná komplikace oproti RLL variantě.
- **KSZ8795CLX** – 5 portů, pro uzly, které se větví na víc než dvě strany
  (centrální rozbočovač konzole apod.).

Reálný precedens: na fóru NXP existuje příklad vlastní desky s
RT1062/1064 procesorem zapojeným na switch KSZ8895 přes RMII, kde switch
dodává 50 MHz referenční hodiny – stejná architektura, jen jiný konkrétní
switch z Microchipí rodiny.

## 4. A/D a D/A převodníky, I/O expandéry

- **PCM1681** (TI, 8kanálový DAC) a **PCM1808** (TI, stereo ADC) – solidní,
  zavedené čipy pro vlastní zvukové rozhraní místo HifiBerry.
- Vlastní symetrizace/nesymetrizace vstupů/výstupů – kvůli delším kabelovým
  tahům v kostele (HifiBerry je jen nesymetrický, konzumní úroveň).
- **I2C GPIO expandér pro klávesy/sklopky**: `MCP23016` je teď (prosinec
  2026) skladem v GME, `MCP23017` dočasně ne v kusovém množství.
  - `MCP23016` je u výrobce (Microchip) označený "Not Recommended for New
    Designs" a má **jinou, nekompatibilní registrovou mapu** než zbytek
    rodiny MCP23x1y.
  - `MCP23017` je dnes běžný, dobře zdokumentovaný standard (lepší
    přerušení, širší podpora knihoven).
  - Rozhodnutí zatím odloženo na dostupnost při skutečném nákupu – do
    teoretických úvah/kódu psát oba jako možnost.

## 5. Port DSP jádra (RoomSimulator atd.) na Teensy 4.1

Existuje zavedená **Teensy Audio Library** – hotový, vzorkově přesný audio
graf (I2S vstup/výstup, mixování), takže nejotravnější nízkoúrovňová vrstva
(I2S ovladač, audio fronta) nemusí vznikat od nuly.

Co se musí reálně udělat:

- Port `RoomSimulator` / `OrganVoice` / `VoicePreset` (a dalších DSP tříd
  z `PS150.Core/08_Effects`) z C# do C/C++ (Arduino/Teensyduino nebo
  PlatformIO toolchain). Samotná DSP matematika (comb filtry, allpassy,
  LFO modulace) se překládá +/- mechanicky, algoritmus zůstává stejný.
- Co se mění kvůli jinému prostředí:
  - žádný garbage collector → statické/předalokované buffery (Teensy 4.1
    má 1 MB RAM, případně externí PSRAM),
  - pravděpodobně `double` → `float` (FPU na Cortex-M7 je optimalizované
    na jednoduchou přesnost),
  - žádné třídy s virtuální dispatch režií v hot loopu, spíš POD struktury
    kvůli výkonu.
- Hrubý odhad práce: **několik večerů až pár víkendů** na port DSP jádra –
  není to redesign, ale ani prosté "zkopíruj a přelož".

## 6. Umístění v repozitáři a build

- Nový adresář vedle ostatních projektů, **mimo** `PS150.slnx`
  (Visual Studio): např. `PS150.Teensy/`.
- Uvnitř `README.md` vysvětlující, že se staví přes **PlatformIO**
  (doporučeno před holým Arduino IDE – lepší správa verzí knihoven, dá se
  spouštět z příkazové řádky/CI, funguje i jako rozšíření VS Code).
- `.gitignore` pro PlatformIO build artefakty (`.pio/`, `build/`).
- Git samotný tohle nijak neřeší jinak než běžné soubory – jen sleduje
  obsah, je jedno, jestli se něco kompiluje přes MSBuild nebo PlatformIO.

## 7. Síťový protokol mezi Teensy a PS150 (PC)

Cíl: Teensy se má k PS150 chovat univerzálně jako externí virtuální
ethernetová zvuková karta, s vlastním (nebo zavedeným) ethernetovým
protokolem.

- **Dante** – **není otevřený protokol**, je to uzavřená technologie
  Audinate. Bez licence od Audinate (a typicky jejich čipu/modulu Ultimo
  nebo Brooklyn) se nedá naprogramovat vlastní implementace – jen hotový
  licencovaný hardware.
- **AES67** – skutečně otevřený, publikovaný standard, postavený na
  RTP/UDP/IP transportu, vyžadující **PTPv2 (IEEE 1588-2008)** pro
  synchronizaci času mezi zařízeními. Implementovatelný bez licence,
  existují i otevřené implementace. Cena za to: vlastní PTP klient/master
  na obou stranách, RTP zapouzdření, SDP ohlašování streamu – výbava
  navržená pro interoperabilitu s cizími profi mixpulty/DAW, ne pro
  spojení dvou vlastních zařízení.
- **Vlastní jednoduchý UDP protokol** (navazuje na dnešní `--receive`
  z `PS150.Asrock/Program.cs`, krok128) – **doporučeno pro tenhle účel**:
  jeden Teensy ↔ jedna instance PS150 na PC, obě strany vlastní. Ušetří
  se celá PTP/RTP/SDP mašinérie, nižší latence, menší komplexita.

AES67 by dávalo smysl, jen kdyby mělo zařízení komunikovat i s cizím
profi vybavením (mixpult, jiný AoIP systém) – pokud to není cíl, je to
"kanón na vrabce".

## 8. Otevřené otázky pro příště

- **PoE** pro napájení distribuovaných uzlů po stejném ethernetovém kabelu.
- **Deterministický pollovací protokol** (ne jen "pošli UDP, až se něco
  změní") pro skenování kláves/rejstříkových sklopek – tam záleží hlavně
  na konzistentní, ne jen průměrně nízké latenci.
- Poučení z dnešních RT experimentů na ASRocku (SCHED_FIFO, praktický práh
  7–8 ms na onboard zvukovce, nezávislý na RT plánování) – na bare-metal
  MCU bez OS tohle konkrétní omezení odpadá, ale stojí za to mít na paměti
  obecný princip: nejdřív změřit skutečný hardwarový strop, než se honí
  software/scheduling optimalizace, které na něj nemají vliv.
- Finální volba MCU (jednotný Teensy 4.1 vs. levnější MCU na periferiích)
  a finální volba `MCP23016` vs. `MCP23017` – obojí čeká na to, co bude
  reálně na skladě při objednávce.
