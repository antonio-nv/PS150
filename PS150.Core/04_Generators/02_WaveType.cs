namespace PS150.Core.Generators
{
    public enum WaveType
    {
        Sine,       // Čistý sinus (základní tón)
        Sawtooth,   // Pila (bohatá na sudé i liché harmonické - smyčce, žestě)
        Square,     // Čtverec (liché harmonické - klarinet, 8-bit zvuky)
        Triangle,   // Trojúhelník (jemný tón, flétna)
        WhiteNoise  // Bílý šum (perkuse, fuk varhan)
    }

    // Který "zvukový engine" má preset použít. Výchozí je Organ, takže všechny
    // dosavadní presety (Bombard, Piano...) zůstávají beze změny funkční.
    public enum InstrumentType
    {
        Organ,
        Piano,
        Cembalo,
        // krok107: elektrické piano (Rhodes/Wurlitzer-like). NENÍ struna -
        // je to kovový "tine"/jazýček (tuhý nosník), proto nejede na
        // KarplusStrongString jako Piano/Cembalo, ale na vlastní modální
        // model (viz 13_ElectricPianoVoice.cs), postavený po vzoru
        // BellVoice - stejná rodina fyziky (vlastní kmity tuhého tělesa,
        // ne napjatá struna) jako zvon, jen s jinými poměry partiálů a
        // nelinearitou snímače (viz PickupBarkAmount níž).
        ElectricPiano,
        Bell,
        AdditiveString, // Provizorní aditivní (alikvotová) struna - viz AdditiveStringVoice.cs
        Drums,          // Bicí GM (35-81) - viz DrumVoice.cs a DrumParameter níž
        Sample,         // krok17: vzorky ze SF2 - viz SampleVoice.cs
        External        // krok58: banka 8 (OPL3) - skutečný zvuk hraje MIMO ToneEngine
                         // (živý OplMidiSynth, viz AudioEngine.AttachLiveOpl a
                         // RegisterExclusiveBank), tenhle hlas (SilentVoice) jen drží místo
                         // v _activeNotes, ať jde rejstřík zapnout/vypnout a zobrazit
                         // stejně jako ostatní. krok102: dřívější druhé použití (banka 2,
                         // Windows GM) bylo zrušeno.
    }

    // Kterou ze dvou metod má DrumVoice použít pro daný bicí zvuk (viz DrumParameter).
    public enum DrumNoiseMethod
    {
        WideBandpass,   // Bílý šum -> dolní propust (LowHz) + horní propust (HighHz) v sérii - široké, "kartáčovité" pásmo (činely, hi-hat, virbl...)
        NarrowBandpass  // Bílý šum -> rezonanční úzkopásmový filtr (CenterHz, Q) - tónově rozeznatelný "bouchanec" (bubny, tomy, konga...)
    }

    // Jeden bicí zvuk v rámci bicího rejstříku (viz VoicePreset.DrumParameters
    // a krok40: 03_Percussion/_001_Drums.cs, banka 9 - Banky.cs
    // _009_SynteticBici). GmNoteNumber je to, PODLE ČEHO se v DrumVoice vybírá
    // (číslo MIDI noty na kanálu D10, 35-81), ne podle frekvence noty -
    // bicí totiž nemají výšku tónu jako ostatní nástroje, číslo noty přímo
    // VYBÍRÁ zvuk (kopák/virbl/hi-hat...), nepřepočítává se na kmitočet.
    public struct DrumParameter
    {
        public int GmNoteNumber;      // 35-81, viz General MIDI Percussion Key Map
        public string Name;           // Krátký název pro zobrazení, např. "Ac Bass Drum"
        public string Abbreviation;   // 4 znaky pro úzké zobrazení (např. notová osnova v přehrávači souborů) - např. "LoTo" pro Low Tom
        public DrumNoiseMethod Method;

        // Pro Method == WideBandpass:
        public double LowHz;
        public double HighHz;

        // Pro Method == NarrowBandpass:
        public double CenterHz;
        public double Q;

        // Společná hlasitost výsledného zvuku (obě metody), 0.0-1.0+.
        public double Amplitude;
    }

    public class VoicePreset
    {
        public string Name { get; set; } = "Default";

        // Číslo rejstříku odpovídající fyzickému číslování na hracím stole
        // (viz štítky na klapkách skutečného nástroje, např. "68 - Dolce 8'").
        // 0 = zatím nepřiřazeno.
        public int Number { get; set; } = 0;

        // krok17b: preset o bance nic neví. Dvojici (banka, číslo) tvoří klíč v registru ToneEngine:
        // syntetické presety jdou do banky 001, samplované banky se zapisují pod svým číslem (RegisterSf2Bank).

        // krok116: Sf2Preset se přestěhoval do SamplePreset (viz Sample níž) -
        // byl to jediný údaj tohohle presetu, co dává smysl jen pro
        // InstrumentType.Sample, tak ať VoicePreset nenese cizí datový typ
        // (PS150.Core.Sampler.Sf2Preset) přímo ve svých polích. SustainPedal
        // ZŮSTÁVÁ tady beze změny - čte ho ToneEngine.NoteOn napříč
        // InstrumentType.Piano i InstrumentType.Sample (živé klavíry ze SF2
        // bank, viz RegisterSf2Bank), je to průřezový příznak, ne čistě
        // klavírní/vzorková záležitost.
        public bool SustainPedal { get; set; } = false;

        // Který nástroj/engine preset používá.
        public InstrumentType Instrument { get; set; } = InstrumentType.Organ;

        // Ladění (temperatura) tohoto konkrétního rejstříku - viz Temperament.cs.
        // Výchozí je obyčejná rovnoměrná temperatura (Equal), stejná pro
        // všechny tóny/rejstříky jako doteď. Každý rejstřík si ale teď může
        // nést svou VLASTNÍ temperaturu (Temperament.QuarterCommaMeantone,
        // Temperament.MelzerGeorgKratkyI, nebo si klidně napiš vlastní) -
        // viz ToneEngine.NoteOn, kde se používá per-rejstřík, ne globálně.
        public Temperament Temperament { get; set; } = Temperament.Equal;

        // SJEDNOCENÁ tabulka alikvót pro VŠECHNY nástroje (Organ/Bell/
        // AdditiveString) - poměr kmitočtu, hlasitost, a volitelně rychlost
        // doznívání toho konkrétního alikvotu.
        //
        // PartialDecayRates je NEPOVINNÉ (smí zůstat null) - použij ho jen
        // tam, kde KAŽDÝ alikvot doznívá svou vlastní rychlostí i během
        // "sustain" (úder/brnknutí/zvon - BellVoice, AdditiveStringVoice).
        // OrganVoice ho ignoruje úplně, protože foukaná píšťala hraje na
        // konstantní hlasitosti, dokud se drží klávesa - celý tón zhasne
        // najednou přes ADSR Release, ne alikvot po alikvotu.
        //
        // PianoVoice a CembaloVoice nečtou ani jedno z těchhle polí - mají
        // svou barvu zadrátovanou přímo ve fyzikálním modelu strun
        // (Karplus-Strong). krok107: ElectricPianoVoice naopak tahle pole
        // ČTE, stejně jako BellVoice - elektrické piano je fyzikálně tuhý
        // nosník (tine/jazýček), ne struna, takže sedí do stejné modální
        // rodiny jako zvon (viz 13_ElectricPianoVoice.cs pro výchozí poměry,
        // když preset vlastní tabulku nenastaví).
        public double[] PartialRatios { get; set; } = null;
        public double[] PartialAmplitudes { get; set; } = null;
        public double[] PartialDecayRates { get; set; } = null;

        // krok23: NEPOVINNÁ obálka síly alikvot NAPŘÍČ KLAVIATUROU (OrganVoice).
        // Místo jedné pevné PartialAmplitudes pro celý rejstřík jde zadat pár
        // "uzlů" (typicky nejhlubší/prostřední/nejvyšší hraná nota) - mezi nimi
        // OrganVoice lineárně interpoluje KAŽDOU alikvotu zvlášť podle čísla
        // hrané MIDI noty. PartialRatios zůstává jedno společné pole (poměry
        // jsou celočíselné násobky bez ohledu na notu); mění se jen jejich síla.
        // Necháš-li null, OrganVoice použije jako dřív jednotné PartialAmplitudes
        // pro celý rejstřík (zpětná kompatibilita, nic se nerozbije).
        public PartialBreakpoint[] AmplitudeEnvelope { get; set; } = null;

        // Parametry Šumu / Chiffu / Úderu (Organ)
        public double ChiffNoiseGain { get; set; } = 0.2;
        public double ChiffFilterFreqHz { get; set; } = 800.0;
        public double ChiffFilterQ { get; set; } = 1.0;
        public double ChiffDurationSec { get; set; } = 0.030; // 30ms

        // Modulace (Vibrato / Tremolo) - kmitající v čase, viz OrganVoice/BellVoice.
        public ModulationType ModType { get; set; } = ModulationType.None;
        public double ModSpeedHz { get; set; } = 5.5;
        public double ModDepth { get; set; } = 0.08;

        // krok140: tvar LFO modulátoru (viz SynthVoice.ModulatorValue) - dřív byl
        // natvrdo jen sinus, teď na výběr i harmonicky bohatší tvary. Žádný nový
        // parametr navíc - ModSpeedHz/ModDepth platí beze změny pro všechny tvary.
        // U AM se tím "zadarmo" přidají další postranní pásma podle harmonické
        // řady zvoleného tvaru (čím bohatší tvar, tím bohatší pásma - viz Sawtooth/
        // Square); u FM to zbohatne ještě víc, ale nepředvídatelněji (FM je
        // nelineární i s čistým sinusem, s bohatším tvarem modulátoru se to jen
        // ještě namíchá).
        public ModWaveform ModWaveform { get; set; } = ModWaveform.Sine;

        // Statický chór (rozladění druhé kopie celé alikvotní řady, v CENTECH) -
        // viz OrganVoice.cs. 0 = vypnuto (jeden hlas, jako doteď). Tohle je ta
        // "STATICKÁ" varianta chóru (dvě pevné, nekmitající frekvence blízko
        // sebe) - přesně to, co bylo naměřeno u Casio STRINGS (zdvojené,
        // těsně u sebe ležící spektrální čáry). NENÍ to totéž jako ModType=AM/FM
        // (ty kmitají v čase, tady se jen jednou provždy rozladí druhá kopie).
        public double ChorusDetuneCents { get; set; } = 0.0;

        // Poměr hlasitosti mezi hlasem A (základní) a hlasem B (rozladěná
        // kopie), 0.0 = jen hlas A (chór fakticky vypnutý), 1.0 = oba stejně
        // hlasitě. Výchozí 0.5 dá vyrovnaný dvouhlasý chór.
        public double ChorusMix { get; set; } = 0.5;

        // NEPOVINNÉ: rozladění NEZÁVISLE pro každou harmonickou zvlášť (v
        // centech), stejně dlouhé pole jako PartialRatios. Když je vyplněné,
        // MÁ PŘEDNOST před jednotným ChorusDetuneCents - skutečné analogové
        // ensemble stroje totiž nerozlaďují celé spektrum jedním pevným
        // poměrem, ale každý oscilátor/harmonickou zvlášť, nezávisle (viz
        // naměřená data z Casio STRINGS - rozladění tam kolísalo od ~7 do
        // ~96 centů podle harmonické, ne jedna konstanta). Necháš-li null,
        // použije se jednotné ChorusDetuneCents jako doteď.
        public double[] PartialDetuneCentsB { get; set; } = null;

        // Volitelné přepsání ADSR obálky (útok/pokles/sustain/dozvuk) - funguje
        // pro JAKÝKOLIV Instrument (Organ/Piano/Cembalo/Bell). Když necháš null,
        // každý hlas použije své vestavěné výchozí hodnoty (jako dosud).
        public AdsrEnvelope Envelope { get; set; } = null;

        // --- Parametry pro Instrument == Drums (viz DrumVoice.cs) - jeden
        // rejstřík (krok40: typicky vlastní bicí banka, viz Banky.cs
        // _009_SynteticBici) nese CELOU bicí soupravu, zvuk se vybírá podle
        // GmNoteNumber (35-81), ne podle frekvence/noty jako u ostatních
        // nástrojů. ---
        public DrumParameter[] DrumParameters { get; set; } = null;

        // krok116: pole pro Piano/Cembalo (StringDecaySeconds/StringBrightness/
        // PickPosition/ExcitationNoiseAmount/StringStiffness), pro ElectricPiano
        // (PickupBarkAmount) a pro Sample/SF2 (Sf2Preset) se odsud přestěhovala
        // do samostatných typů níž (PianoPreset/ElectricPianoPreset/SamplePreset) -
        // uživatel to označil jako "smetí", které se netýká varhan/zvonů (ty
        // zůstávají postavené na PartialRatios/PartialAmplitudes/PartialDecayRates
        // + ModType AM/FM výš). Piano/Cembalo samotné se zatím NEMAŽE, jen se
        // přesunulo do vlastního pole - viz Piano níž.
        public PianoPreset Piano { get; set; } = new PianoPreset();

        // krok116: viz komentář u Piano výš - stejný důvod přesunu.
        public ElectricPianoPreset ElectricPiano { get; set; } = new ElectricPianoPreset();

        // krok116: viz komentář u Piano výš - Sf2Preset (bývalé pole přímo tady)
        // se přestěhovalo sem, SustainPedal zůstal na VoicePreset (viz výš).
        public SamplePreset Sample { get; set; } = new SamplePreset();
    }

    /// <summary>
    /// krok116: parametry fyzikálního modelu struny (Karplus-Strong - viz
    /// KarplusStrongString.cs), čtou PianoVoice i CembaloVoice (CembaloVoice
    /// záměrně ignoruje StringStiffness - viz komentář u CembaloVoice.cs).
    /// Organ/Bell/ElectricPiano tenhle typ vůbec nepoužívají.
    /// </summary>
    public class PianoPreset
    {
        // Za kolik sekund doznívá ZÁKLADNÍ tón o -60 dB. Vyšší harmonické
        // doznívají samy rychleji, netřeba nastavovat zvlášť.
        public double StringDecaySeconds { get; set; } = 8.0;

        // 0.0-0.98: síla dolní propusti ve zpožďovací smyčce struny.
        // Nižší = jasnější/ostřejší zvuk (cembalo), vyšší = tmavší/plnější (klavír).
        public double StringBrightness { get; set; } = 0.5;

        // 0.02-0.5: poloha úderu/drnknutí jako podíl délky struny od kraje
        // (viz KarplusStrongString.Excite). Blíž kraji = jasnější/"kovovější"
        // tón (cembalo), blíž středu (0.5) = měkčí, temnější tón (klavír).
        public double PickPosition { get; set; } = 0.125;

        // 0.0-1.0: kolik šumu se přimíchá k deterministickému tvaru výchylky
        // (textura úderu/drnknutí). Základní tón vždy nese ten deterministický
        // tvar, ne šum - tohle je jen na "dech"/špínu zvuku navrch.
        public double ExcitationNoiseAmount { get; set; } = 0.15;

        // krok107: 0.0-0.95: síla disperzní (tuhostní) all-pass kaskády ve
        // struně (viz KarplusStrongString.Excite, bod 7) - skutečná klavírní
        // struna je slyšitelně tuhá, což roztahuje vyšší harmonické nad
        // jejich ideální celočíselné násobky. Výchozí hodnota je míněná pro
        // PianoVoice; CembaloVoice toto pole záměrně IGNORUJE (čembalové
        // struny jsou tak tenké a málo napjaté, že tuhost prakticky
        // nepotřebuje řešit) a používá vlastní malou pevnou konstantu - viz
        // CembaloVoice.cs.
        public double StringStiffness { get; set; } = 0.35;
    }

    /// <summary>
    /// krok116: parametr fyzikálního modelu elektrického piana (Rhodes/
    /// Wurlitzer-like, tine/jazýček - viz 13_ElectricPianoVoice.cs). Ostatní
    /// nástroje ho ignorují.
    /// </summary>
    public class ElectricPianoPreset
    {
        // krok107: 0.0-1.0: síla nelinearity snímače ("bark") - u Rhodese
        // napětí indukované do pickupu závisí nelineárně na vzdálenosti
        // kmitajícího hrotu (tine) od pólu snímače, což při silném úhozu dá
        // charakteristický, rychle odeznívající "bark" o oktávu výš. 0 =
        // vypnuto (čistý modální tón bez snímačové nelinearity).
        public double PickupBarkAmount { get; set; } = 0.35;
    }

    /// <summary>
    /// krok116: preset ze SF2 banky (jen u InstrumentType.Sample) - viz
    /// SampleVoice.cs a ToneEngine.RegisterSf2Bank/CreateVoice.
    /// </summary>
    public class SamplePreset
    {
        public PS150.Core.Sampler.Sf2Preset? Sf2Preset { get; set; } = null;
    }

    public enum ModulationType
    {
        None,
        AM, // Amplitudová modulace (Tremolo)
        FM  // Frekvenční modulace (Vibrato)
    }

    /// <summary>
    /// krok140: tvar LFO modulátoru pro AM/FM - viz SynthVoice.ModulatorValue pro
    /// přesné vzorce. Triangle a TrapezoidClipped mají jen liché harmonické,
    /// Sawtooth všechny, Square jen liché (ale na rozdíl od trojúhelníku/lichoběžníku
    /// pomaleji klesající, 1/k misto 1/k²).
    /// </summary>
    public enum ModWaveform
    {
        Sine,
        Triangle,
        TrapezoidClipped, // "ořezaný trojúhelník" - čtvrtperiody: rampa/plocha/rampa/plocha
        Sawtooth,
        Square,

        // krok141: u těchhle dvou ModSpeedHz neznamená kmitočet LFO (šum žádný
        // nemá), ale mezní kmitočet jednopólového vyhlazovacího filtru, kterým
        // se surový šum prohání - tím se z něj stane pomalu bloumající náhodný
        // "vibrátor/tremolo", ne ostrý širokopásmový šum. Čím větší ModSpeedHz,
        // tím rychlejší/ostřejší kolísání (až po surový nevyhlazený šum při
        // vysokých hodnotách). ModDepth funguje beze změny.
        WhiteNoise, // rovnoměrné spektrum
        PinkNoise   // -3dB/oktávu, viz PinkNoiseGenerator
    }

    // krok23: jeden uzel ve VoicePreset.AmplitudeEnvelope - viz komentář tam.
    // Note = MIDI číslo noty (stejné číslování jako všude v projektu, 60 =
    // střední C), Amplitudes = síla jednotlivých alikvot v tomhle uzlu, musí
    // mít stejnou délku jako VoicePreset.PartialRatios.
    public readonly record struct PartialBreakpoint(int Note, double[] Amplitudes);

}
