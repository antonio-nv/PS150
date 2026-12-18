# PS150 – Chování systému (BDD)

> Scénáře popisují, jak se má PS150 chovat z pohledu uživatele – ne jak je to uvnitř
> implementované (to je v `ADR.md`). Účel: při budoucí (zejména nárazové, viz
> `README.md`) práci na projektu mít po ruce srozumitelný popis toho, co dnes FUNGUJE
> a nemá se to při dalších úpravách rozbít. Psáno v neformálním Gherkin stylu
> (Vlastnost / Scénář / Dáno-Když-Pak), bez konkrétního BDD frameworku (Core zatím
> nemá automatizované testy nad tímhle – scénáře slouží jako lidsky čitelná
> specifikace a checklist pro ruční ověření po každé větší změně).
>
> Vznikl 2026-12-17 asistovaně s Claude (Anthropic), ze stejného podkladu jako
> `ADR.md`. Číslo kroku u scénáře odkazuje na komentář `krokNN` v kódu, kde scénář
> vznikl nebo byl naposledy opraven.

---

## Vlastnost: Ladění a transpozice přehrávaného zvukového souboru

### Scénář: Transpozice `.mp3`/`.wav`/`.flac` mění výšku i rychlost společně (varispeed)
- **Dáno** přehrává se zvukový soubor (ne `.mid`)
- **Když** uživatel zvýší hodnotu pole „T“ (transpozice) nebo „A4“ (referenční kmitočet)
- **Pak** se přehrávání zrychlí/zpomalí a výška tónu se zvýší/sníží o stejný poměr
  (jako gramofonová deska), beze změny barvy zvuku

### Scénář: Transpozice `.mid` mění jen výšku, tempo zůstává stejné
- **Dáno** přehrává se `.mid` soubor
- **Když** uživatel změní pole „T“ nebo „A4“
- **Pak** se změní výška znějících i nových tónů, ale tempo skladby zůstane beze změny

### Scénář: Plynulá změna ladění `.mp3` za chodu bez přerušení zvuku (krok120)
- **Dáno** přehrává se zvukový soubor a hraje
- **Když** uživatel mění „T“ nebo „A4“ (i opakovaně, rychle za sebou)
- **Pak** přehrávání se nikdy slyšitelně nezasekne ani na zlomek sekundy, bez ohledu na
  typ zvukové karty/ovladače počítače

### Scénář: Držený tón v `.mid` správně následuje změnu ladění i přes hranici půltónu (krok109)
- **Dáno** v `.mid` souboru zní podržený tón (sustain)
- **Když** se transpozice za chodu změní tak, že se změní CELOČÍSELNÁ část transpozice
  (např. T: 0,5 → 1,0)
- **Pak** podržený tón hladce přejde na novou výšku bez slyšitelného „skoku o půltón
  a zpět“

### Scénář: Pole „T“ a „A4“ se dají vrátit na výchozí hodnotu
- **Dáno** je nastavená libovolná transpozice/A4
- **Když** uživatel stiskne „*“ (nebo Delete) na zaostřeném poli
- **Pak** se pole vrátí na výchozí hodnotu (T=0, A4=440 Hz)

---

## Vlastnost: Konec souboru a chybné soubory

### Scénář: Po dohrání se automaticky pustí další soubor (krok121)
- **Dáno** přehrává se `.mp3`, `.wav`, `.flac` nebo `.mid`
- **Když** soubor dohraje do skutečného konce
- **Pak** začne od začátku další soubor, a to i když zobrazená celková délka nesedí

### Scénář: Živé hraní mezi dvěma soubory neproblikne (krok121)
- **Dáno** je připojené rozhraní USB-MIDI a přehrává se soubor
- **Když** soubor dohraje a začíná další
- **Pak** se panel živého hraní (rejstříky, banky) vůbec nerozsvítí

### Scénář: Živé hraní je k dispozici při pauze
- **Dáno** je připojené rozhraní USB-MIDI a přehrává se soubor
- **Když** uživatel dá pauzu
- **Pak** se zobrazí panel živého hraní

### Scénář: Vadný soubor přehrávání zastaví (krok121)
- **Dáno** na řadě je soubor, který nejde přečíst, `.mid` bez not nebo soubor bez zvuku
- **Když** se ho přehrávač pokusí přehrát
- **Pak** zůstane na něm stát, vypíše červeně důvod a na další soubor sám NEPŘEJDE;
  s připojeným USB-MIDI se zpřístupní živé hraní
- **A** na další soubor může uživatel přejít ručně (PageDown)

### Scénář: Celková délka některých MP3 je jen orientační
- **Dáno** přehrává se MP3 s proměnným datovým tokem bez hlavičky Xing
- **Když** uživatel sleduje celkovou délku nebo převíjí šipkami
- **Pak** délka i velikost skoku mohou být nepřesné – vědomě přijaté omezení (ADR-0014)

---

## Vlastnost: Výběr banky/enginu pro přehrávání `.mid`

### Scénář: Nezávislá banka pro melodii a pro bicí
- **Dáno** přehrává se `.mid` soubor
- **Když** uživatel změní pole „MidB“ (banka pro melodické kanály) nebo „DrmB“ (banka
  pro bicí, kanál 10)
- **Pak** se změní jen daná část zvuku, druhá strana hraje dál beze změny

### Scénář: Univerzální rejstřík vynutí jeden nástroj na všech melodických kanálech
- **Dáno** přehrává se `.mid` soubor s více různými nástroji
- **Když** uživatel nastaví pole „UniR“ na nenulovou hodnotu
- **Pak** všechny melodické (netbicí) kanály hrají JEDNÍM vynuceným nástrojem/rejstříkem
  bez ohledu na Program Change v souboru; nastavení zpět na 0 vrátí skutečné nástroje
  ze souboru

### Scénář: Totéž pro bicí sadu (DrmR)
- **Dáno** přehrává se `.mid` soubor
- **Když** uživatel nastaví pole „DrmR“ na nenulovou hodnotu
- **Pak** kanál D10 hraje vynucenou bicí sadou/kitem bez ohledu na obsah souboru

### Scénář: Výběr banky GM Wavetable (2) nemá EQ/měřidlo
- **Dáno** uživatel vybere banku 2 (Windows GM Wavetable)
- **Když** zkusí zapnout EQ nebo sledovat VU metr/spektrální analyzér pro tuhle banku
- **Pak** tyto funkce nejsou dostupné – je to trvalé, přijaté omezení externího
  zařízení Windows (ne chyba, viz `ADR.md` ADR-0006), zvuk jde přímo z OS mimo mixpult

### Scénář: Druhý zájemce o banku GM Wavetable (2) tiše přebírá handle
- **Dáno** banka 2 právě hraje (např. přehrávač souboru)
- **Když** uživatel zapne banku 2 i pro živé hraní z klávesnice (nebo naopak)
- **Pak** se zařízení tiše přehraje novému zájemci (bez chybové hlášky), předchozí
  přehrávání se ztiší samo

---

## Vlastnost: Živé hraní z MIDI klávesnice (CASIO)

### Scénář: Program Change z klávesnice se běžně ignoruje
- **Dáno** je připojená MIDI klávesnice a živé hraní NEPOUŽÍVÁ banku GM (2)
- **Když** klávesnice pošle Program Change (např. změna zvuku na klávesnici samotné)
- **Pak** se zvuk PS150 nijak nezmění – výběr nástroje řídí výhradně rejstřík
  nastavený v PS150 (`ToneEngine`), ne klávesnice

### Scénář: Náhled příchozích MIDI událostí ukazuje, co klávesnice posílá
- **Dáno** je otevřený panel s náhledem MIDI vstupu
- **Když** uživatel hraje na klávesnici (noty, Program Change, Bank Select, pedál…)
- **Pak** se v scrollujícím seznamu zobrazí poslední události (nejnovější žlutě,
  starší tmavě zeleně) – čistě informační log bez vlivu na zvuk

### Scénář: Adaptivní čisté ladění (AJI) za chodu podle dosavadního hraní
- **Dáno** je zapnuté AJI pro živé hraní
- **Když** uživatel hraje melodii
- **Pak** se tónina/odchylky automaticky dopočítávají jen z toho, co už bylo odehráno
  (ne dopředu), a znějící tóny se hladce („glissando“) doladí při změně odhadu

---

## Vlastnost: Univerzální textová pole (myš, klávesnice, kolečko)

### Scénář: Kolečko myši mění jen hodnotu právě zaostřeného pole
- **Dáno** je zaostřené (kliknutím nebo Tabem) libovolné číselné pole
- **Když** uživatel točí kolečkem myši KDEKOLIV v okně
- **Pak** se mění jen hodnota zaostřeného pole, nikdy nic jiného zároveň

### Scénář: Bez zaostřeného pole kolečko nedělá nic
- **Dáno** žádné pole není zaostřené
- **Když** uživatel točí kolečkem
- **Pak** se nic nestane (hlasitost se kolečkem NEMĚNÍ – na to jsou šipky)

### Scénář: Šipky nahoru/dolů vždy ovládají celkovou hlasitost
- **Dáno** cokoliv hraje nebo je zaostřené jakékoliv pole
- **Když** uživatel stiskne šipku nahoru/dolů
- **Pak** se změní celková hlasitost, bez ohledu na to, co je právě zaostřené

### Scénář: Pole lze zaostřit myší i klávesou Tab rovnocenně
- **Dáno** je zobrazený formulář s poli (Vol, T, A4, AJI, MidB, UniR, DrmB, DrmR…)
- **Když** uživatel klikne myší přímo na pole NEBO se do něj dostane přes Tab/Shift+Tab
- **Pak** se pole zaostří a reaguje na kolečko, +/-, zadání čísla stejně, ať použil
  myš nebo klávesnici

### Scénář: Hrubý a jemný krok podle Shift/Ctrl
- **Dáno** je zaostřené číselné pole
- **Když** uživatel mění hodnotu s podrženým Shift (hrubý krok) nebo Ctrl (jemný krok)
- **Pak** se velikost kroku odpovídajícím způsobem změní

---

## Vlastnost: Zobrazení notových osnov pro `.mid` soubor

### Scénář: Štítek osnovy ukazuje číslo nástroje, ne číslo kanálu
- **Dáno** přehrává se `.mid` soubor s více melodickými kanály
- **Když** se vykresluje notová osnova pro netbicí kanál
- **Pak** štítek ukazuje číslo PRÁVĚ ZNĚJÍCÍHO nástroje/programu (např. „N062“), ne
  bezvýznamné číslo kanálu

### Scénář: Bicí kanál má vždy štítek D10
- **Dáno** přehrává se `.mid` soubor
- **Když** se vykresluje notová osnova pro kanál 10 (bicí)
- **Pak** štítek je vždy „D10“, bez ohledu na cokoliv jiného

### Scénář: Víc osnov se stejným nástrojem je v pořádku
- **Dáno** skladba používá stejný nástroj na víc kanálech
- **Když** se vykreslí notové osnovy
- **Pak** víc osnov může mít stejný štítek nástroje – to není chyba

### Scénář: Štítek nástroje odpovídá SKUTEČNĚ znějícímu zvuku, ne jen souboru
- **Dáno** je zapnutý univerzální rejstřík (UniR) pro netbicí kanály
- **Když** se vykresluje štítek osnovy
- **Pak** ukazuje vynucený nástroj (podle UniR), ne originální Program Change ze
  souboru, který se v tu chvíli ignoruje

---

## Vlastnost: Robustnost a diagnostika

### Scénář: Nezachycená výjimka se zapíše do crash.log
- **Dáno** aplikace běží
- **Když** nastane nezachycená výjimka kdekoliv v aplikaci
- **Pak** se zapíše do `crash.log` vedle `PS150.exe` před ukončením aplikace

### Scénář: OPL3 čip se ztiší teprve po prokazatelném doznění
- **Dáno** hraje banka OPL3 (8)
- **Když** dozní poslední nota (NoteOff)
- **Pak** se čip neumlčí okamžitě, ale až když výstup prokazatelně klesne pod úroveň
  vlastního šumu čipu – respektuje se autentické (nedokonalé) chování hardwaru

### Scénář: Mimo rozsah u filtrů se neshodí celá zvuková smyčka
- **Dáno** EQ nebo jiný biquad filtr dostane parametr mimo platný rozsah
- **Když** se přepočítávají koeficienty
- **Pak** se hodnota ořízne do platného rozsahu, zvukové vlákno nikdy nevyhodí výjimku

---

## Co v BDD záměrně NENÍ (otevřené body, viz také `ADR.md`, ADR-0012)

- Reálné ovládání hracího stolu na `PS150.Raspi` (čtení kláves/sklopek přes MCP23016,
  LED zpětná vazba) – zatím skeleton bez chování k ověření.
- `SyntheticMidiSynth` je označený jako první verze s vědomými zjednodušeními –
  očekávej, že se jeho chování bude časem ještě měnit.
- Parametry fyzikálních modelů (dozvuk, „chiff“ filtr elektrického piana) jsou
  exportované jen jako odhad – vyžadují doladění sluchem, ne jen podle čísel.
