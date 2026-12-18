# PS150 – Architektonická rozhodnutí (ADR)

> Tento dokument shrnuje klíčová architektonická rozhodnutí projektu PS150 a jejich
> zdůvodnění – aby se při budoucí (zejména nárazové, viz README) práci na projektu
> nemuselo znovu objevovat totéž, a hlavně aby se nezačínalo znovu u chyb, které už
> byly jednou vyřešené.
>
> Vznikl 2026-12-17 asistovaně s Claude (Anthropic) – kombinací rozhovoru s autorem
> projektu a průzkumu celého gitového repozitáře (komentáře tvaru `krokNN`/`krokNNoprava`
> v kódu, které v PS150 odjakživa dokumentují chronologii změn). Číslo kroku u každého
> rozhodnutí odkazuje na tyto komentáře – přesné místo v kódu dohledáš např.
> `grep -rn "krokNN" .` z kořene repozitáře.
>
> Formát každého záznamu: krátce Kontext → Rozhodnutí → Důsledky/poučení. Nejde o
> úplný MADR formát se Statusem/Alternativami u všeho – u drobnějších věcí je to
> zkráceně. Úplná chronologická tabulka VŠECH kroků v repozitáři je v příloze na konci.

## Jak dokument udržovat

Při další větší architektonické změně přidej nový záznam `ADR-00NN` na konec hlavní
části a řádek do chronologické tabulky v příloze. Staré záznamy nepřepisuj – pokud
rozhodnutí později zrušíš nebo nahradíš něčím jiným, přidej nové ADR a u toho starého
dopiš větu „nahrazeno ADR-00NN“.

---

## ADR-0001: Vlastní textová/ASCII konzole místo nativních WPF ovládacích prvků

**Kontext:** Aplikace cílí nejen na Windows desktop, ale i na budoucí hardwarový hrací
stůl (Raspberry Pi, viz `PS150.Raspi`) a na vzdálený textový přístup přes SSH (viz
`README.md`). Potřeba jednotného ovládání myší, klávesnicí i kolečkem napříč Windows
a budoucí Linux/terminálovou variantou (`PS150.UI.Linux`).

**Rozhodnutí:** Celé UI se kreslí do vlastní textové mřížky (`TextGridControl` v
`PS150.UI.Windows`), ne pomocí standardních WPF ovládacích prvků (`TextBox`, `Slider`…).
Všechna číselná/přepínací pole (hlasitost, ladění, banka, rejstřík, EQ…) jsou instance
univerzálního, platformně nezávislého systému `Parameter`/`FieldForm`
(`PS150.Core.Parameters`) – stejná logika `HitTest`, `Wheel`, `Click`, Tab/Shift+Tab má
fungovat identicky na Windows i na plánované terminálové variantě.

**Důsledky:** Jednotné chování napříč platformami, snadné přidávání nových polí. Cena:
při vykreslení musí UI vrstva formuláři korektně nahlásit `Row`/`Col`/`Width` přes
`FieldForm.Place(...)` – to musí přesně odpovídat SKUTEČNÉ pozici na obrazovce, protože
`Click`/`Wheel` počítají pozici myši z reálných pixelů. Natvrdo zapsaný/nesprávný
řádek v `Place()` způsobí, že myš pole nikdy netrefí a funguje jen Tab (viz **krok119**
– konstanta `3` neodpovídala skutečnému `_grid.CursorY`). **Poučení:** řádek/sloupec
do `Place()` vždy brát ze skutečné pozice kresby (`_grid.CursorY`/`_grid.CursorX`) v
okamžiku vykreslení, nikdy nezapisovat natvrdo.

## ADR-0002: `RegisterId` (banka, číslo) jako jednoznačná identita rejstříku

**Kontext:** (krok15–18, krok40) Aplikace potřebuje rozlišit desítky/stovky rejstříků
napříč zcela odlišnými technologiemi (vlastní syntéza, SoundFont, OPL3, Windows GM).

**Rozhodnutí:** Jednoznačná identita rejstříku je vždy dvojice **(banka, číslo)**, ne
pouhé číslo. Číslování bicí sady bylo od banky melodických rejstříků odděleno úplně
(krok40 – bicí dostaly vlastní banku 9, `_009_SynteticBici`), aby nekolidovalo s
číslováním banky 1. Banky samy jsou buď `Synthetic` (živá syntéza přes `ToneEngine`),
nebo `SoundFont` (SF2 vzorky), nebo `Planned`.

**Důsledky:** Přidání nové banky/technologie neovlivní číslování stávajících. Cena:
každé nové UI pole/engine musí počítat s tím, že „totéž číslo“ ve dvou bankách
znamená dva úplně jiné rejstříky.

## ADR-0003: Oddělené enginy pro melodii a bicí (`DualEngineMidiOut`)

**Kontext:** (krok30–39) Přehrávání `.mid` potřebuje nezávisle volit zvukovou banku
pro běžné kanály a pro bicí (kanál 10, MIDI standard), protože uživatel chce
kombinovat např. kvalitní bicí sadu s jinou melodickou bankou.

**Rozhodnutí:** `DualEngineMidiOut` spojuje dva nezávislé `IMidiOut` enginy do jednoho –
kanál D10 jde vždy na „bicí“ engine, zbytek kanálů na „melodický“. Obě strany mají
vlastní banku, vlastní „univerzální rejstřík“ (vynucení jednoho nástroje/sady na
všech kanálech dané strany, krok31/krok37) a vlastní sledování toho, zda si engine
řídí rejstřík sám (`TonalSelfTracksMelodicRegister`/`DrumSelfTracksDrumRegister`) –
to se ukázalo nutné kvůli enginům, které si vlastní stav NEHLÍDAJÍ (viz ADR-0006).

**Důsledky:** Čistá kombinovatelnost bank. Past, do které jsme už jednou spadli: dotaz
„umí engine sledovat svůj rejstřík sám“ se MUSÍ ptát `DualEngineMidiOut` (přes jeho
vlastní `TonalSelfTracksMelodicRegister`/`DrumSelfTracksDrumRegister`), ne testovat
`_outputDevice is ISupportsMelodicRegister` – to by u `DualEngineMidiOut` vracelo vždy
true bez ohledu na skutečný podengine.

## ADR-0004: Jednotný mixpultový řetězec napříč živým hraním i přehrávačem souborů

**Kontext:** (krok85–89, krok103–105) Potřeba stejného zpracování zvuku (Gain → HPF →
Gate/Compressor → parametrické EQ → 32pásmový grafický EQ → spektrální analyzér) jak
pro živé hraní (`AudioEngine`), tak pro přehrávání `.mp3`/`.wav` (`AudioPlayer`) i
`.mid` (`GmPianoMidiPlayer`).

**Rozhodnutí:** `MonoChannel` (`PS150.Core`, `05_*` podsložky) je základní, znovupoužitelný
stavební kámen kanálového pásu. `IStereoDspSource` (krok104–105) je společné rozhraní,
které `AudioPlayer` i `GmPianoMidiPlayer` implementují stejně, takže `FileBrowserWindow`
může ovládat mixpult/EQ/analyzér nad oběma přehrávači stejným kódem
(`FileBrowserWindow.ActiveStereoSource`). Pravý a levý kanál jsou záměrně dva zcela
NEZÁVISLÉ mono kanály (krok106), ne stereo pár se společnými parametry – na výslovné
přání uživatele.

**Důsledky:** Nové zvukové zdroje (budoucí enginy) stačí napojit přes `IStereoDspSource`
a automaticky získají mixpult, EQ i analyzér zdarma.

## ADR-0005: Dva nezávislé systémy ladění – varispeed (soubory) vs. posun noty+bend (MIDI)

**Kontext:** `.mp3`/`.wav`/`.flac` nemají pojem „nota“ – transpozice tu může jedině
změnit rychlost přehrávání (výška a tempo se mění SPOLEČNĚ, jako gramofon). `.mid` má
diskrétní čísla not (0–127) – transpozici lze udělat přesně (posun čísla noty) jen po
celých půltónech, zbytek (desetiny/čtvrttóny) musí jít přes pitch bend kanálu.

**Rozhodnutí:** `PlayerTuning` (immutable hodnotový objekt – transpozice v půltónech +
referenční A4 v Hz) je společný pro oba světy, ale aplikuje se jinak: `AudioPlayer`
z něj spočítá `SpeedFactor` (viz ADR-0008), `GmPianoMidiPlayer` z něj spočítá celé
půltóny (posun čísla noty) + zbytek v centech (pitch bend). Ladění pro ŽIVÉ hraní
(`App.OrganEngine.Live*`) je úmyslně NEZÁVISLÉ na ladění přehrávače souborů
(krok67) – jsou to oddělené situace s jiným očekáváním uživatele.

**Důsledky – nejvýznamnější chyba v historii projektu (krok109):** Dřívější
implementace měnila u ZNĚJÍCÍCH (podržených) not jen pitch bend, číslo noty si
nechávala z okamžiku NoteOn. Při překročení hranice půltónu (např. T: 0,5 → 1,0) se
celočíselná část transpozice změnila, ale podržená nota svoje číslo nezměnila – proto
bylo slyšet skok o půltón nahoru a hned zpátky o čtvrttón (jen na směru „+“, protože
zaokrouhlování `Math.Round(..., AwayFromZero)` láme asymetricky kolem nuly). **Oprava:**
při změně celočíselné části transpozice se všechny PRÁVĚ ZNĚJÍCÍ sledované noty
přetriggerují (NoteOff starého čísla + NoteOn nového se stejnou velocitou), ne jen
ohnou pitch bendem. Při jakékoliv budoucí úpravě ladění `.mid`: nezapomenout, že
„held note“ je jiný případ než „new note“.

## ADR-0006: Windows GM Wavetable (banka 2) – trvale přijaté omezení, ne bug k opravě

**Kontext:** (krok64 → krok102 → krok114, nejdelší tahanice v historii projektu)
„Microsoft GS Wavetable Synth“ je externí zařízení operačního systému: PS150 do něj
jen posílá syrové MIDI zprávy (NoteOn/Off, Program Change, CC), výběr konkrétního
nástroje dělá Windows sám – PS150 u této banky NEMÁ žádnou vlastní logiku výběru
nástroje (viz `GsWavetableFileSynth`, „úmyslně hloupý průchod“). Důsledky: žádné EQ,
žádné měření úrovně (není `ISampleProvider`, zvuk jde přímo do zařízení OS), a
zařízení povoluje jen JEDNOHO vlastníka najednou.

**Rozhodnutí:** Krok64/102 banku kvůli těmto omezením zcela odstranily. Krok114 ji na
výslovné přání uživatele vrátil zpět – VEDLE SF2 banky (MuseScore_General), ne místo
ní – jako vědomě přijatou referenční/testovací banku s horšími vlastnostmi, ne jako
něco, co se má časem „doopravit“. `GsWavetableHandle` řeší exkluzivní přístup: místo
tvrdého odmítnutí druhého zájemce (živé hraní vs. přehrávač souborů) se handle TICHE
přehodí poslednímu zájemci („zdvořilá eviction“, krok114oprava2 – uživateli vadily
„jedovatě červené“ chybové hlášky při tvrdém odmítnutí) a předchozí vlastník dostane
callback `onYield`, aby se sám ztišil. Veškerý zápis na nativní handle jde VÝHRADNĚ
přes `GsWavetableHandle.Send()` pod zámkem s ověřením aktuálního vlastníka
(krok114oprava3 – dřívější přímý zápis ze dvou vláken bez zámku způsoboval tvrdé
pády appky beze stopy v logu).

**Poučení pro budoucí sdílené HW zdroje (relevantní i pro `PS150.Raspi`/`PS150.Asrock`):**
vzor „handle s jedním vlastníkem + zdvořilá eviction + veškerý přístup pod zámkem“ je
znovupoužitelný pro jakýkoliv budoucí sdílený hardware s jedním vlastníkem najednou.

## ADR-0007: Enginy pro `.mid` jsou vzájemně zaměnitelné přes společná rozhraní

**Kontext:** Čtyři zcela odlišné technologie přehrávání `.mid` (SF2 vzorky, OPL3 čip,
vlastní syntéza, Windows GM) musí jít vybírat za chodu stejným UI kódem.

**Rozhodnutí:** Společné rozhraní `IMidiOut` + volitelná rozhraní
`ISupportsMelodicRegister`/`ISupportsDrumRegister`/`ISupportsSyntheticRegister` (pro
vynucení univerzálního rejstříku) a `IProvidesAudioMeter` (sjednocené VU metry). OPL3
engine (`OplMidiSynth`) má navíc explicitní komentář „památková ochrana“ –
autentický, nedokonalý zvuk čipu (včetně dozvuku po doznění poslední noty, krok62) je
ZÁMĚR, ne chyba k vyladění.

**Důsledky:** Nová banka/engine = implementace `IMidiOut` (+ volitelně výše uvedená
rozhraní) a nic jiného v UI se nemusí měnit.

## ADR-0008: `SwappableSampleProvider` – vzor pro „za chodu vyměnitelný“ zvukový řetězec

**Kontext:** (krok120, nejnovější zásadní oprava) Každá změna transpozice/ladění
`.mp3`/`.wav` dřív volala `RebuildKeepingState()` → `BuildOutput()`, což zahazovalo a
ZNOVU OTEVÍRALO CELOU zvukovku (`WasapiRoute`). Otevření WASAPI zařízení je
OS/ovladačová operace citlivá na konkrétní HW a správu napájení – na některém HW (typicky
novějším, s hybridní architekturou jader) to trvalo znatelně (až ~0,5 s), což bylo
slyšet jako zaseknutí přehrávání. Na jiném (staré) HW stejný kód „jel plynule“ – šlo
tedy o HW/ovladačovou vlastnost, ne o pomalost CPU.

**Rozhodnutí:** Varispeed resampling řetězec sedí za `SwappableSampleProvider` –
zdroj vzorků, jehož VNITŘNÍ zdroj lze vyměnit za běhu pod krátkým zámkem, aniž by si
toho cokoliv po proudu (metering, kanálový pás, EQ, samotná zvukovka) všimlo –
podmínkou je, že `WaveFormat` (vzorkovací kmitočet + počet kanálů) zůstává pro
VŠECHNY možné vnitřní zdroje stejný (zde to platí vždy – `WdlResamplingSampleProvider`
vždy resampluje zpátky na `originalRate`). `SetSpeedFactor` tak dnes jen vymění vnitřní
zdroj, zvukovka se nikdy nezavírá. Síťový výstup (`SetNetworkTarget`) dál používá
PŮVODNÍ plné přestavění trasy (`RebuildKeepingState`) – tam to dává smysl, protože se
mění samotné cílové zařízení.

**Poučení/znovupoužitelnost:** kdykoliv příště vznikne potřeba měnit NĚJAKOU vnitřní
součást zvukového řetězce za chodu BEZ slyšitelného přerušení (a výstupní formát
zůstává stejný), je tohle hotový, osvědčený vzor – nevynalézat znovu.

## ADR-0009: Kolečko myši mění VÝHRADNĚ hodnotu zaostřeného pole, nikdy hlasitost zároveň

**Kontext:** (krok117–118) Dřívější návrh (krok117) zkoušel rozpoznávat „myš stojí nad
polem“ čistě podle přesné pixelové pozice kurzoru v okamžiku události kolečka, s
„lepivostí“ (krátké podržení posledního trefeného pole), protože fyzická myš/touchpad
posílá při jednom „cvaknutí“ kolečka víc rychlých událostí po sobě a mezi nimi se
pozice kurzoru o pixel zachvěje u hranice buňky – bez lepivosti to vypadalo jako
„mění to dvě hodnoty naráz“ (pole i celkovou hlasitost).

**Rozhodnutí (krok118, nahrazuje krok117):** Řešení bylo zjednodušeno úplně jinak, na
výslovné přání uživatele: kolečko myši NEOVLÁDÁ celkovou hlasitost vůbec (na to jsou
šipky nahoru/dolů) – mění vždy jen hodnotu právě ZAOSTŘENÉHO pole (`_form.Focused`),
bez ohledu na přesnou pozici myši. Pokud není zaostřené žádné pole, kolečko nedělá nic.

**Poučení – zamítnutá cesta:** nezkoušet znovu „rozpoznávání podle pozice myši +
lepivost/hystereze“ pro tenhle konkrétní problém – bylo to zvažováno a zavrženo jako
zbytečně složité řešení něčeho, co uživatel ve skutečnosti nechtěl mít na pozici
myši závislé vůbec.

## ADR-0010: AJI (čisté ladění) – dva nezávislé implementace pro dva různé časové rámce

**Kontext:** (krok69, `AjiPlanner` vs. `LiveAji`) Adaptivní čisté ladění (just
intonation – korekce odchylek jednotlivých tónů od rovnoměrně temperované stupnice
podle tóniny) potřebuje úplně jiný přístup pro soubor (dá se analyzovat celý dopředu)
a pro živé hraní (nic dopředu neznáme, jen historii už odehraných tónů).

**Rozhodnutí:** `AjiPlanner` (`PS150.Core/10_File_Viewer`) analyzuje celou `.mid`
skladbu PŘEDEM (detekce tóniny/modulací, rozdělení kanálů podle odchylky v centech) a
vytvoří pevný plán ladění. `LiveAji` (`PS150.Core/02_ToneEngine`) dělá totéž za chodu,
s auto-detekcí tóniny jen z toho, co už bylo odehráno, a glissando efektem při změně
ladění znějících tónů (stejný princip jako krok68 u obyčejné transpozice).

**Důsledky:** Nejde o duplicitní kód ke sloučení – jde o dvě inherentně odlišné úlohy
(offline analýza vs. online adaptace) se společnou hudební teorií, ale nutně odlišnou
implementací.

## ADR-0011: Fyzikální model struny (`KarplusStrongString`) – iterativní ladění, ne jednorázový návrh

**Kontext:** (krok107, krok109–112) Model strunového nástroje (Karplus-Strong s
disperzní all-pass kaskádou) se laboval přes několik kroků: buzení závislé na
velocity, kompenzace zpoždění kaskády (nejdřív nadhodnocená, krok110 oprava), omezení
disperze u vysokých tónů („taper stiffness“, krok111), a nakonec zásadní oprava
doznívání – dolní propust ve smyčce a `_loopGain` se MUSÍ dopočítávat SPOLEČNĚ, aby
skutečný (ne naivně předpokládaný) decay odpovídal nastavené hodnotě (krok112).

**Poučení:** u fyzikálních modelů zvuku v tomhle projektu nelze parametry (decay,
brightness…) nastavit nezávisle jeden po druhém a čekat přesné chování – vzájemně se
ovlivňují (filtr ve smyčce mění efektivní dobu doznívání) a je potřeba je přepočítávat
dohromady. Při jakékoliv další úpravě generátorů v `04_Generators`: ověřit poslechem
PO změně, ne jen matematicky.

## ADR-0012: `PS150.Asrock` jako laboratorní mezistupeň před `PS150.Raspi`

**Kontext:** Cílová platforma (elektronické varhany) je Raspberry Pi s GPIO/I2C
ovládáním hracího stolu – ale vývoj/ladění signálové trasy (výhybka, mixpult,
syntezátor, síťový příjem zvuku) přímo na cílovém HW je pomalé a nepohodlné.

**Rozhodnutí:** `PS150.Asrock` je samostatná konzolová aplikace pro běžné PC
(ASRock ION 330 HT), sdílí s `PS150.Raspi` stejné jádro (`PS150.Core`, hlavně
`30_Network` pro přenos zvuku PC→hardware a `05_Filters` pro reproduktorovou výhybku
Linkwitz-Riley), ale BEZ reálného GPIO/I2C ovládání hracího stolu. Slouží k odladění
zvukové/síťové trasy, než se nasadí na skutečný Raspi.

**Stav `PS150.Raspi` k 2026-12-17:** `OrganHardwareManager`
(`UpdateHardwareState`/`ApplyFreeCombination`) je zatím jen skeleton/prototyp –
obsahuje komentáře typu „Dekódování bitů na tóny / sklopky“ bez skutečné
implementace čtení/zápisu bitů MCP23016 na konkrétní klávesy/rejstříky a LED zpětnou
vazbu. Tohle je otevřený bod pro navazující práci, ne regrese.

## ADR-0013: Proces – jak bezpečně navazovat na rozpracovanou práci v gitu (poučení z vlastní chyby)

**Kontext:** Během asistované práce na krok109 (oprava ladění) došlo k tomu, že
klon repozitáře použitý jako podklad pro opravu měl `HEAD` zaseknutý na starším
commitu, než byl skutečný `origin/master` – uživatel mezitím lokálně udělal vlastní
samostatnou práci (krok114, návrat GM banky), o které klon nevěděl. Výsledná
hromadná náhrada celého souboru (doručená jako ZIP) tak při nasazení uživatelem TICHE
SMAZALA jeho vlastní, novější práci – objevilo se to až dodatečně, jako zdánlivá
„nová chyba“.

**Poučení pro kohokoliv (člověka i AI asistenta), kdo bude v budoucnu navazovat
na tento repozitář:** před jakoukoliv větší úpravou vždy nejdřív `git fetch origin` a
ověřit, že lokální/klonovaná kopie odpovídá SKUTEČNÉMU `origin/master` (ne jen tomu,
co klon tvrdí, že je `HEAD`) – zvlášť pokud se pracuje z dříve staženého/cachovaného
klonu. Při jakékoliv nejistotě nejdřív `git status` (necommitnuté změny) a `git log origin/master..HEAD`
(neodeslané commity), pak `git pull --ff-only` – PŘED začátkem práce, ne až po nahlášení
"záhadné" regrese. NEPOUŽÍVAT `git reset --hard`: nenávratně maže necommitnutou práci.

## ADR-0014: Konec souboru určuje skutečný konec zvuku; chyba znamená STOP

**Kontext:** (krok121) Přechod na další soubor se řídil zbývajícím časem
(`CurrentTime >= TotalTime - 300 ms`). `TotalTime` je ale u MP3 s proměnným datovým
tokem (VBR) bez hlavičky Xing jen ODHAD – naměřeno např. 465 s místo skutečných 324 s.
Zvuk skončil, hranice se nikdy nedosáhlo a přehrávač zůstal stát. S připojeným USB-MIDI
se navíc rozsvítil panel živého hraní, takže to vypadalo jako chyba MIDI – to ale
problém jen zviditelnilo.

**Rozhodnutí:**
- Konec zvukového souboru hlásí sama výstupní trasa, když jí dojdou data
  (`AudioPlayer.ReachedEnd`). Na `TotalTime` přechod nezávisí a soubory dohrají celé.
- Živý panel se řídí podle `AudioPlayer.IsActive` (platí i v mezeře mezi dvěma soubory),
  ne podle `IsPlaying`.
- Vadný soubor (nečitelný, `.mid` bez not, soubor bez zvuku) nebo chyba výstupu =
  STOP s červenou hláškou (`FileBrowserWindow.FileError`) a povolené živé hraní. Na další
  soubor se NEPŘECHÁZÍ – na výslovné přání uživatele, jinak by se přes víc chybných
  souborů tiše přeskákalo a problém by nikdo nepoznal.

**Vědomě ponecháno:** nepřesná celková délka na displeji a nepřesné převíjení u MP3 bez
hlavičky Xing. Přesná délka by šla spočítat projitím všech rámců, uživatel to nepovažuje
za potřebné. Částečně poškozený `.mid`, ve kterém se najdou noty, se dál přehraje
(tolerantní čtení, krok51–52).

**Poučení:** `TotalTime` používat jen k zobrazení, nikdy k řízení přehrávání.

---

## Příloha: úplná chronologická tabulka kroků (krok15–krok121)

Zhuštěný přehled všech čísel kroků nalezených v repozitáři ke dni 2026-12-17, pro
rychlé dohledání kontextu (`grep -rn "krokNN" .` pro detail). Řada čísel chybí
záměrně – buď nebyla v repozitáři nalezena, nebo šlo o drobnost bez dalšího významu.

| Kroky | Co řešily (stručně) |
|---|---|
| krok15–18 | Základ: `RegisterId` (banka+číslo), bicí vždy na kanálu 10, první SF2 banka, společné `IMidiOut`. |
| krok19–22 | SF2 banky se načítají na pozadí; diagnostický render do WAV; GC bez dlouhých pauz; `audio_diag.txt`. |
| krok23 | Volitelná `AmplitudeEnvelope` (síla alikvot); parabolická interpolace FFT vrcholu v Analyzeru. |
| krok24–29 | Analyzer: anglická notace, MIDI číslo z noty, plánování víc bodů (SNAP), export presetů; `PlayerTuning` jako immutable hodnota (T=0/A4=440 = vypnuto). |
| krok30–39 | `DualEngineMidiOut` (nezávislé banky melodie/bicí); univerzální rejstřík i pro bicí sadu; banka 8 OPL3/`.op2`; bicí do vlastního namespace. |
| krok40 | Bicí definitivně do samostatné banky 9 – konec kolize číslování s bankou 1. |
| krok41–49 | `SyntheticMidiSynth` (1. verze, vědomá zjednodušení); sémantika univerzálního rejstříku 0–999; sjednocené VU metry; oprava přebuzení klavíru ze SF2. |
| krok50–53 | OPL3 „památková ochrana“ autentického zvuku; zkrácení jmen bank pro budoucí živé hraní. |
| krok55–57 | Zrušení samostatných polí Zap/vyp (odvozeno z čísla); sjednocení pole bicí banky s melodickou. |
| krok58 | Banka 8 (OPL3) hraje i při ŽIVÉM hraní, mimo `ToneEngine`/mixpult. |
| krok59–60 | Špatně pochopené zadání pro tutti rejstříků + jeho oprava. |
| krok61–62 | „Exkluzivní banky“ (jen jeden program najednou); umlčení OPL3 čipu až po prokazatelném doznění. |
| krok63 | Globální zachytávání výjimek → `crash.log`. |
| krok64 | Zrušení Windows GM Wavetable (banka 2) – omezení externího zařízení (viz ADR-0006). |
| krok65–66 | NoteOn pro banku 8 jen když aktivní; „tvrdé přepnutí“ banky/rejstříku (`KillRegister`). |
| krok67–69 | Nezávislé ladění pro živé hraní; „glissando“ při změně ladění znějících tónů; `LiveAji`. |
| krok70 | `OnStepCommit` – okamžitý commit kroku hodnoty bez Enter. |
| krok71–74 | VU metry: log/exp stupnice, formulářový styl s legendou, barevná oprava. |
| krok76–78 | Prototyp mixpultu v UI (Fader/Pan/Gain, zatím kosmetika). |
| krok79–82 | 32pásmový EQ: velká tercie místo ISO řady, rozsah, `GraphicEqualizer32Band` (peaking Q=√2). |
| krok83 | Stereo EQ – dvě nezávislé kolony L/P. |
| krok84 | `AudioMeter` přesunut z Core do UI vrstvy. |
| krok85–89 | Reálný kanálový pás `MonoChannel` (Gain→HPF→Gate→Comp→EQ); dynamika; napojení do `AudioPlayer`; skutečný 32pásmový EQ. |
| krok90 | Ošetření mimo rozsah u biquad filtrů (oříznutí místo výjimky na audio vlákně). |
| krok91–95 | Kompaktnost okna; napojení Gain/EQ na skutečný `MonoChannel`; E.Fr v Hz; přepínatelná viditelnost EQ. |
| krok96–99 | `SpectrumAnalyzer32Band` s vlastní balistikou; Q nezávislé na EQ; přepínatelná kmitočtová tabulka (velká tercie / ISO). |
| krok100–101 | Zhuštěný popisek nejbližšího tónu; přepínatelné místo odběru analyzéru (pre/post EQ). |
| krok102 | Dočasné zrušení GM Wavetable (viz ADR-0006, později revidováno krok114). |
| krok103 | Mixpult+EQ+analyzér i pro živé hraní (`AudioEngine.Live*`). |
| krok104–105 | Sdílený zvukový výstup napříč enginy `.mid`; `IStereoDspSource` sjednocuje `AudioPlayer`/`GmPianoMidiPlayer`. |
| krok106–108 | Pravý/levý kanál jako dva nezávislé mono pulty; práce na fyzikálních modelech strun; přejmenování/drobnosti (video přípony). |
| krok109 | **Oprava skoku o čtvrttón** – retrigger znějících not při změně celočíselné transpozice (viz ADR-0005). |
| krok110–112 | Fyzikální model struny: oprava kompenzace zpoždění, taper stiffness, společný dopočet filtru+`_loopGain` pro správné doznívání. |
| krok114 | **Návrat GM Wavetable** vedle SF2 (ne místo), `GsWavetableHandle` (viz ADR-0006). |
| krok114oprava2 | Zdvořilá eviction místo tvrdého odmítnutí druhého zájemce o banku 2. |
| krok114oprava3 | Oprava tichých pádů appky – veškerý zápis na handle výhradně pod zámkem. |
| krok115 | Oprava mylného předpokladu o dynamice ze SF2 zóny (krok17); ruční zpětné sloučení s krok109 po nehodě se zastaralým klonem (viz ADR-0013). |
| krok116 | Refaktor `Sf2Preset`/`VoicePreset` do vnořených tříd podle nástroje; sledování znějícího programu na kanálu (`_channelProgram`) pro zobrazení v UI (štítky osnov `N0xx`). |
| krok117 | Zavržený pokus o „lepivost“ kolečka myši podle pozice kurzoru (viz ADR-0009). |
| krok118 | Kolečko myši mění jen zaostřené pole, nikdy hlasitost zároveň (nahrazuje krok117). |
| krok119 | Oprava natvrdo zapsaného řádku v `FieldForm.Place()` – myš konečně trefí pole Vol/T/A4/AJI/MidB/UniR/DrmB/DrmR (viz ADR-0001). |
| krok120 | `SwappableSampleProvider` – ladění `.mp3` za chodu bez zasekávání zvukovky (viz ADR-0008). |
| krok121 | Přechod na další soubor podle skutečného konce zvuku, ne podle odhadu délky; živé hraní mezi soubory neproblikne; vadný soubor = STOP s hláškou (viz ADR-0014). |
