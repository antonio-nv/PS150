using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PS150.Core;
using PS150.Core.VUMeters;     // krok84: AudioMeter/MeterCellColor přestěhováno z PS150.Core sem
using PS150.Core.Parameters;   // NOVÉ: Parameter, FieldForm
using PS150.Core.Banks;        // krok16: banky (BankTable)
using TE = PS150.Core.ToneEngine.ToneEngine;   // krok16: registr rejstříků
using PS150.Core.Input;
using PS150.Core.Network;
using PS150.UI.Windows.Audio;   // NOVÉ: LoopbackBridge
using PS150.Core.Tones;
using PS150.Core.Mixers;       // krok92: MonoChannel (meze Gain/EQ pro skutečně napojený mixpult)
using PS150.Core.Equalizers;   // krok105: GraphicEqualizer32Band, SpectrumAnalyzer32Band (Active*Eq32/Active*Analyzer32)
using PS150.Core.Generators;   // krok130: TestWaveform (zkušební generátor signálu, viz TestSignalPlayer)

namespace PS150.UI.Windows
{
    /// <summary>
    /// Náhrada za dřívější VgaEngine (textová konzole) - stejný obsah,
    /// barvy i klávesové zkratky, ale jako normální WPF okno místo
    /// Windows konzole. Důvod přepisu: konzole měla "fantomové" zalomení
    /// posledního znaku na řádku (delayed line wrap), které při pevné
    /// výšce bufferu rozjíždělo všechny absolutní souřadnice kurzoru -
    /// viz historické komentáře, které pro srovnání zůstaly u
    /// odpovídajících metod i tady. Reálné WPF okno title bar,
    /// minimalizaci, zákaz maximalizace i tažení myší dostane zadarmo od
    /// systému - nic z toho se tu ručně neřeší (na rozdíl od dřívějška).
    /// </summary>
    public partial class FileBrowserWindow : Window
    {
        // Pevný počet sloupců mřížky. Přehrávač je široký a placatý (cesta i jméno
        // souboru se mají vejít na jeden řádek bez zalomení): 121 znaků odpovídá
        // šířce mixážního pultu z návrhu. Po otočení o 90 stupňů (klávesa r) je
        // to naopak vysoký úzký pruh.
        private const int Cols = 121;

        // Záhlaví má pevných osm řádků:
        //   0 titulek okna (vlastní) + transportní tlačítka + [_] [X]
        //   1 cesta a jméno souboru (jeden řádek, bez zalomení)
        //   2 horní legenda VU metru(ů) (krok73)
        //   3 nápovědná dB stupnice VU metru(ů) (krok74, čistě dekorativní)
        //   4 VU metry L a P (krok46: teď VŽDY, i u .mid souborů - dřív se tu
        //     u .mid souborů kreslil řádek "MIDI (engine)...", VU metry se
        //     tím pádem vůbec nezobrazily, i když se peak už dávno měřil)
        //   5 dolní legenda VU metru(ů) (krok73)
        //   6 "MIDI (engine), kanálů: N" (jen u .mid souborů, jinak prázdné)
        //   7 čas, hlasitost, ladění, AJI, výstup
        // Vše další (zadávání ladění, varhanní panel, MIDI osnovy) se kreslí pod ně.
        private const int HeaderRows = 8;

        // Sloupec, kde v titulku začínají transportní tlačítka [<<] [►] [▄] [>>].
        private const int TransportCol = 20;

        private int _lastDesiredRows = -1;

        // NOVÉ: je okno aktivní? (řídí barvu titulku, viz Activated/Deactivated)
        private bool _windowActive = true;
        private DispatcherTimer _positionSaveTimer = null!;   // NOVÉ: odložené ukládání polohy okna
        // NOVÉ: ukládání polohy se zapne až po prvním vykreslení okna - ať se
        // neuloží nějaká přechodná poloha z doby, kdy se okno teprve zobrazuje.
        private bool _positionTracking = false;

        // NOVÉ: diagnostický zápis polohy okna do souboru poloha.log vedle exe
        // (pro hledání chyby; po ověření půjde smazat).
        private static void PosLog(string text)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "poloha.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {text}{Environment.NewLine}");
            }
            catch { /* log nesmí shodit program */ }
        }
        private const int StaffColumns = 4;   // NOVÉ: kanálů MIDI osnov vedle sebe v jednom řádku

        private readonly TextGridControl _grid;
        private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };

        private readonly DirectoryNavigator _navigator = new();
        private readonly AudioPlayer _audioPlayer = new();
        private AppSettings _settings = AppSettings.Load();

        // Přehrávač .mid souborů na PC (natvrdo klavír přes Microsoft GS
        // Wavetable Synth) - viz GmPianoMidiPlayer.cs. Úmyslně NEpoužívá
        // PS150.Core.
        private readonly GmPianoMidiPlayer _midiPlayer = new();

        // NOVÉ: hlídá, jestli je na síti ESP32. AudioPlayer sám o sobě na
        // ESP neposílá (viz komentář u OnReceiverChanged) - _receiverWatcher
        // tu teď jen spouští/zastavuje univerzální _loopbackBridge a řídí
        // stavový text v konzoli.
        private AudioReceiverWatcher? _receiverWatcher;

        // NOVÉ: univerzální zvukový most PC -> ESP32 (WASAPI loopback) -
        // zachytává VŠECHNO, co jede na zvukovku počítače (tenhle přehrávač,
        // GM banku, Operu, VLC...), dokud ESP32 odpovídá. Viz
        // PS150.UI.Windows.Audio.LoopbackBridge pro podrobnosti.
        private readonly LoopbackBridge _loopbackBridge = new();

        // NOVÉ: časová synchronizace master(PC)->slave(ESP32) - PC pravidelně
        // posílá svůj Stopwatch čas, ESP si podle něj tlumeně doladí tempo
        // přehrávání. Viz PS150.Core.Network.TimeSyncMaster/TimeSyncBeacon a
        // audio_playback_timer_callback ve firmwaru (tam i log "TIMESYNC").
        // Prototyp: zatím natvrdo stejný cíl jako _receiverWatcher.
        private readonly TimeSyncMaster _timeSyncMaster = new();

        // krok130: zkušební generátor signálu (klávesa G) - viz TestSignalPlayer.
        // Hraje mimo kanálový pás/EQ, vždy na zvukovku počítače; na ESP32 i do
        // VU metru ho posílá univerzální _loopbackBridge stejně jako
        // .mp3/.mid (viz komentář u OnReceiverChanged).
        private readonly TestSignalPlayer _signalGenerator = new();
        private bool _generatorActive = false;

        private readonly object _midiNotesLock = new object();
        private readonly Dictionary<(int Channel, int Note), double> _midiActiveNotes = new();
        private int[] _midiUsedChannels = Array.Empty<int>();
        private bool _midiFinishedNaturally = false;
        private string? _fileErrorMessage = null;   // krok121: chyba načtení/přehrání souboru (dřív jen .mid)

        private double _leftDb = -120.0;
        private double _rightDb = -120.0;
        private int _volume = 80;
        private bool _isPaused = false;
        private bool _isMidiMode = false;

        // ==================================================================
        // krok105: sjednocený mixpult/EQ/analyzér - funguje stejně pro živé
        // hraní (App.OrganEngine, mono), .mid soubory (_midiPlayer, stereo od
        // kroku 104) i .mp3/ostatní zvuky (_audioPlayer, stereo). Dřív tahle
        // pole mířila NATVRDO na _audioPlayer, takže živé hraní i .mid
        // zůstávaly úplně bez mixpultu/EQ v obrazovce (i když vzadu v DSP už
        // od kroku 103/104 fungovaly) - viz ApplyActiveBandTable/
        // RenderWidgetPreview níž pro skutečné použití.
        // ==================================================================

        /// <summary>Stejná podmínka, jakou si dřív RenderDashboard/RenderWidgetPreview počítaly zvlášť pro sebe - .mid soubor hraje, dokud není na pauze; cokoliv jiného (.mp3) podle AudioPlayer.IsActive (krok121: dřív IsPlaying, to ale mezi dvěma soubory na chvíli spadlo na false a s připojeným MIDI probliklo živé hraní).</summary>
        private bool IsActuallyPlaying => FileError == null && (_isMidiMode ? !_midiPlayer.IsPaused : _audioPlayer.IsActive);

        /// <summary>krok121: proč aktuální soubor nehraje (null = bez chyby). Po chybě se STOJÍ (nepřechází se na další soubor, ať je problém vidět) a s připojeným MIDI je k dispozici živé hraní.</summary>
        private string? FileError
        {
            get
            {
                lock (_midiNotesLock)
                {
                    return _fileErrorMessage ?? (_isMidiMode ? null : _audioPlayer.ErrorMessage);
                }
            }
        }

        /// <summary>Živé hraní je AKTIVNÍ REŽIM mixpultu/EQ přesně tehdy, kdy se dřív zobrazoval varhanní panel (showOrganPanel v RenderDashboard) - připojená MIDI klávesnice a zrovna nehraje žádný soubor.</summary>
        private bool IsLiveModeActive => (App.Input?.IsLiveDeviceConnected ?? false) && !IsActuallyPlaying;

        /// <summary>.mid soubory jedou přes GmPianoMidiPlayer (stereo, od kroku 104), cokoliv jiného (dnes .mp3) přes AudioPlayer - obojí implementuje IStereoDspSource stejně (viz ten soubor).</summary>
        private IStereoDspSource ActiveStereoSource => _isMidiMode ? _midiPlayer : _audioPlayer;

        /// <summary>
        /// Mono/stereo zdroj mixpultu/EQ/analyzéru PODLE AKTUÁLNÍHO REŽIMU: při
        /// živém hraní ActiveLeft i ActiveRight míří na STEJNOU instanci
        /// (App.OrganEngine.LiveChannel - je to jen jeden mono kanál), takže
        /// zápis "stejná hodnota na levý i pravý" (viz mixpultová pole níž) v
        /// živém režimu jen dvakrát (neškodně) nastaví to samé. Při přehrávání
        /// souboru jde o dvě SKUTEČNĚ nezávislé instance (ActiveStereoSource.
        /// Left/RightChannelStrip).
        /// </summary>
        private MonoChannel? ActiveLeft => IsLiveModeActive ? App.OrganEngine?.LiveChannel : ActiveStereoSource.LeftChannelStrip;
        private MonoChannel? ActiveRight => IsLiveModeActive ? App.OrganEngine?.LiveChannel : ActiveStereoSource.RightChannelStrip;
        private GraphicEqualizer32Band? ActiveLeftEq32 => IsLiveModeActive ? App.OrganEngine?.LiveEq32 : ActiveStereoSource.LeftEq32;
        private GraphicEqualizer32Band? ActiveRightEq32 => IsLiveModeActive ? App.OrganEngine?.LiveEq32 : ActiveStereoSource.RightEq32;
        private SpectrumAnalyzer32Band? ActiveLeftAnalyzer32 => IsLiveModeActive ? App.OrganEngine?.LiveAnalyzer32 : ActiveStereoSource.LeftAnalyzer32;
        private SpectrumAnalyzer32Band? ActiveRightAnalyzer32 => IsLiveModeActive ? App.OrganEngine?.LiveAnalyzer32 : ActiveStereoSource.RightAnalyzer32;

        // krok95: viditelnost 32pásmového ekvalizéru (mono i stereo formulář)
        // přepíná klávesa E (viz HandleInput) - ve výchozím stavu schovaný, ať
        // okno zůstane kompaktní (viz krok91: oba formuláře dohromady berou 82
        // řádků navíc, což dřív natáhlo okno pod dolní okraj obrazovky). Skuteční
        // napojení na GraphicEqualizer32Band (krok89) se zapnutím/vypnutím nijak
        // nemění - pole dál fungují i když se zrovna nekreslí.
        private bool _showEqBands = false;

        // NOVÉ: ladění / transpozice (klávesa t nebo pole v řádku 3).
        // _tuning je neměnný objekt (viz PlayerTuning) - při změně se celý vymění.
        private PlayerTuning _tuning = PlayerTuning.Off;

        // NOVÉ: formulář s textovými poli (hlasitost, ladění, AJI...) - ovládání
        // myší (klik, kolečko), Tab, +/- a zadáním čísla. Logika je v Core
        // (PS150.Core.Parameters), tady se jen kreslí a předává vstup. INSERT se zrušil.
        private readonly FieldForm _form = new FieldForm();
        private FormField _fVolume = null!;
        private FormField _fDrums = null!;
        // krok29: pole "Lad zap/vyp" zrušeno - "vypnuto" je teď prostě T=0 a A4=440.
        private FormField _fTranspose = null!;

        // krok29: paměť pro rychlé přepnutí klávesou T (viz ToggleTuning) -
        // NEUKLÁDÁ SE do settings.json, žije jen po dobu běhu okna.
        private PlayerTuning? _tuningMemory = null;
        private FormField _fA4 = null!;
        private FormField _fAji = null!;
        private FormField _fMidiBank = null!;   // krok28: banka pro přehrávání .mid (netbicí kanály) - nezávislá na živém hraní
        private FormField _fDrumBank = null!;   // krok30: banka jen pro kanál D10 (bicí) u .mid - nezávislá na _fMidiBank i na živém hraní
        private FormField _fMelodicRegister = null!;   // krok31: univerzální tónový rejstřík (1-128 u SF2/OPL, krok44: přímo číslo rejstříku 1-999 u syntetiky), 0 = skutečné nástroje ze souboru
        private FormField _fDrumRegister = null!;   // krok37: totéž, ale bicí sada (kit) na kanálu D10, 0 = skutečná sada ze souboru

        // krok130: pole zkušebního generátoru signálu (klávesa G) - viz
        // RenderDashboard (řádek 7 v generátorovém režimu) a CreateFormFields.
        private FormField _fGenWaveform = null!;
        private FormField _fGenFreq = null!;
        private FormField _fGenAmpl = null!;
        private FormField _fGenPhase = null!;
        private FormField _fGenPulseWidth = null!;

        // krok136: 0 = zvukovka i ESP32 (dosavadní/výchozí chování), 1 = jen
        // zvukovka (ESP32 se neposílají UDP pakety - viz LoopbackBridge.
        // NetworkMuted). "Jen ESP32 bez zvukovky" NEJDE, viz komentář tam.
        private FormField _fGenTarget = null!;

        // krok135: NEGENERÁTOROVÉ pole - výběr reprobedny (L/P) pro
        // NetworkOutputMode.SplitBandsPerCabinet, viz CreateFormFields a
        // RenderDashboard (sdílená, ne generátorová část řádku 7).
        private FormField _fCabinetChannel = null!;

        // krok16: rejstřík = banka + číslo, stejná pole jako všechno ostatní (Tab, kolečko, +/-, číslice, Enter).
        // Pole jsou přidána AŽ ZA ostatní, aby pořadí Tab odpovídalo pořadí na obrazovce.
        // krok55: tohle byl dřív JEDEN sdílený řádek pro libovolnou banku (melodickou
        // i bicí dohromady, přepínalo se ručně v poli Banka). Teď je z něj melodický
        // řádek (Banka je omezená na nebicí banky, viz DrumBankNumber níž) a vedle
        // něj přibyl úplně stejný, ale nezávislý řádek jen pro bicí banku/rejstřík.
        // krok56: samostatné pole Zap zmizelo - zapnutí/vypnutí je teď jen "číslo +
        // Enter" (OnTypedCommit, jako dřív), a jestli je rejstřík aktivní se pozná
        // podle podbarvení v seznamu rejstříků za polem Rej (viz WrapRegisterNames).
        private FormField _fRegBank = null!;
        private FormField _fRegNumber = null!;
        private int _selBank = 1;      // vybraná MELODICKÁ banka (zatím nemusí být zapnutá)
        private int _selNumber = 1;    // vybraný rejstřík v ní

        // krok67: ladění/transpozice PRO ŽIVÉ HRANÍ - nezávislé na _fTranspose/_fA4
        // výš (to je ladění přehrávače .mid, PlayerTuning). Hodnoty samotné žijí
        // v App.OrganEngine (AudioEngine -> ToneEngine), tahle pole jsou jen UI.
        private FormField _fLiveTranspose = null!;
        private FormField _fLiveA4 = null!;

        // krok69: AJI pro ŽIVÉ hraní - viz PS150.Core.ToneEngine.LiveAjiSettings.
        // Hodnoty žijí v App.OrganEngine.LiveAji, tahle pole jsou jen UI (+ uložení
        // do settings.json, viz ApplyLiveAji*).
        private FormField _fLiveAjiMode = null!;
        private FormField _fLiveAjiTemperament = null!;
        private FormField _fLiveAjiTonic = null!;
        private FormField _fLiveAjiMinor = null!;
        private FormField _fLiveAjiWindow = null!;
        private FormField _fLiveAjiHop = null!;
        private FormField _fLiveAjiMargin = null!;
        private FormField _fLiveAjiMinHops = null!;

        // krok69: jména pro čísla výš (jen pro vykreslení, viz RenderLiveAjiRows).
        private static readonly string[] LiveAjiModeNames = { "Vyp", "Pevna", "Auto" };
        private static readonly string[] LiveAjiTemperamentNames = { "JI-5", "Stredot.", "Pythag." };
        private static readonly string[] LiveAjiTonicNames =
            { "C", "Cis", "D", "Es", "E", "F", "Fis", "G", "As", "A", "B", "H" };

        private FormField _fLiveDrmBank = null!;
        private FormField _fLiveDrmNumber = null!;
        private int _selLiveDrmBank = PS150.Core.Banks._009_SynteticBici.Number;   // vybraná BICÍ banka
        private int _selLiveDrmNumber = 1;                                        // vybraný rejstřík v ní

        // krok77/78: zkušební zadávací pole pro náhled mixpultu (viz RenderWidgetPreview) -
        // BEZ vazby na reálný zvuk, jen k vyzkoušení vzhledu a ovládání (klik/kolečko/+-/
        // zadání čísla) přímo přes pruhy metru/faderu. Hodnoty žijí jen v paměti okna,
        // nic se neukládá.
        // krok78: označení vstupu/matrixu (_demoMixerInput) NENÍ zadávací pole - jen
        // zobrazovaný text vedle skutečného metru (viz DrawMeterBar v RenderWidgetPreview),
        // proto k němu NENÍ žádný FormField.
        private double _demoMixerInput = 1.0;
        private double _demoFaderDb = -6.0;

        // krok92: pole je teď NAPOJENÉ na skutečný MonoChannel (viz CreateFormFields
        // níž) - kromě Pan (ten u nezávislého L/P zapojení nedává smysl, zůstává
        // čistě kosmetický). Hodnoty tady slouží jako "poslední zadaná" paměť pro
        // chvíle, kdy zrovna nehraje žádný stereo soubor (LeftChannelStrip je null) -
        // výchozí hodnoty odpovídají vypnutému/neutrálnímu stavu každého parametru
        // (ne nule, viz Gate/E.Q), aby pole hned po startu neukazovalo zavádějící
        // "zapnuto" dřív, než si uživatel něco skutečně nastaví.
        // Pořadí: Gain, Pan, Gate, Comp, HPF, E.Ga, E.Q, E.Fr (E.Fr je záměrně
        // POSLEDNÍ - jediné pole s kmitočtem v kHz, co se nemusí vejít do
        // čtyřznakového sloupečku, viz RenderWidgetPreview).
        private readonly double[] _demoMixerField = { 0.0, 0.0, -120.0, 0.0, 0.0, 0.0, 1.0, 1000.0 };

        private FormField _fDemoFader = null!;
        private readonly FormField[] _fDemoMixerFields = new FormField[8];
        private static readonly string[] DemoMixerFieldNames = { "Gain", "Pan", "Gate", "Comp", "HPF", "E.Ga", "E.Q", "E.Fr" };

        // krok106: na uživatelovo přání PRAVÝ kanál jako DRUHÝ, nezávislý
        // mixpultový pás (dřív jeden řádek vždycky nastavoval L i P najednou -
        // "na zkoušení, ukazování a vývoj" teď existují doopravdy DVA mono
        // pásy vedle sebe, viz RenderWidgetPreview). Stejný princip/stejná pole
        // jako u levého kanálu výš, jen napojené na ActiveRight místo ActiveLeft.
        private double _demoFaderDbR = -6.0;
        private readonly double[] _demoMixerFieldR = { 0.0, 0.0, -120.0, 0.0, 0.0, 0.0, 1.0, 1000.0 };
        private FormField _fDemoFaderR = null!;
        private readonly FormField[] _fDemoMixerFieldsR = new FormField[8];

        // krok80: 32 pásem ekvalizéru - PŮVODNĚ (krok79) ISO třetinooktávová řada
        // (decimální "pěkná čísla" 20, 25, 31.5, 40... - průmyslový akustický standard
        // pro kalibraci reproduktorů růžovým šumem), ale ta nemá s hudební temperovanou
        // stupnicí nic společného (je založená na desítkové "preferred number" řadě,
        // poměr sousedních kmitočtů 10^(1/10) ≈ 1,259), takže nejbližší tóny vycházely
        // náhodně na D/G/B - prostý souběh dvou nesouvisejících číselných řad.
        // krok80: nahrazeno SKUTEČNOU temperovanou velkou tercií (4 půltóny, poměr
        // přesně 2^(1/3) ≈ 1,2599 - nápadně blízko tomu ISO poměru, ale tentokrát
        // doopravdy hudební), odvozenou od komorního A4 = 440Hz, přesně podle
        // uživatelovy tabulky C♯/F/A. Vychází z toho rovných 32 pásem (C♯0 = 17,3Hz
        // až F10 = 22350,6Hz), což se navíc dělí na 4 stejné skupiny po osmi
        // (8+8+8+8), ještě hezčí než předchozích 8+8+8+7.
        // krok82: kmitočty se už NEPOČÍTAJÍ tady - berou se z PS150.Core.Equalizers.
        // GraphicEqBands, což je teď JEDINÉ místo pravdy, sdílené s doopravdy
        // filtrujícím GraphicEqualizer32Band (viz PS150.Core/05_Equalizers), aby se
        // zobrazený kmitočet pásma nemohl nikdy rozejít s tím, co se skutečně filtruje.
        // krok99: EqBandFreqHz už NENÍ napevno - přepíná se živě mezi hudební (velká
        // tercie, výchozí) a ISO třetinooktávovou tabulkou (viz _useIsoBands/
        // ApplyActiveBandTable/klávesa I). Obě tabulky mají stejný počet pásem
        // (32), takže EqBandCount zůstává konstantou beze změny.
        private double[] EqBandFreqHz = PS150.Core.Equalizers.GraphicEqBands.CenterFreqHz;
        private const int EqBandCount = PS150.Core.Equalizers.GraphicEqBands.Count;   // = 32, viz RenderEqBands

        // krok99: false = hudební velká tercie (C♯/F/A), true = ISO/IEC
        // třetinooktávová řada (16,20,25,31.5...Hz) - viz ApplyActiveBandTable.
        private bool _useIsoBands = false;

        // krok101: false (výchozí, dosavadní chování) = analyzér měří ZA
        // ekvalizérem, true = PŘED ekvalizérem - viz ApplyActiveBandTable/klávesa P.
        private bool _analyzerPreEq = false;

        private readonly double[] _eqBandGainDb = new double[EqBandCount];
        private readonly FormField[] _fEqBandGain = new FormField[EqBandCount];

        // krok83: stereo verze ekvalizéru (viz RenderEqBandsStereo) - mono verze výš
        // (_eqBandGainDb/_fEqBandGain) zůstává beze změny jako samostatná forma,
        // tohle je NEZÁVISLÁ vlastní sada 32+32 zadávacích polí pro levý a pravý kanál.
        private readonly double[] _eqBandGainDbL = new double[EqBandCount];
        private readonly double[] _eqBandGainDbR = new double[EqBandCount];
        private readonly FormField[] _fEqBandGainL = new FormField[EqBandCount];
        private readonly FormField[] _fEqBandGainR = new FormField[EqBandCount];

        // krok55: jediná banka, co dnes hraje bicí - melodický řádek ji ze svého
        // výběru vylučuje, bicí řádek se naopak drží jen jí. Až vznikne druhá
        // bicí banka, přibude sem.
        private const int DrumBankNumber = PS150.Core.Banks._009_SynteticBici.Number;

        // Odložené ukládání nastavení: kolečko dělá desítky změn za sekundu,
        // settings.json se zapíše až po chvíli klidu (a při zavření okna).
        private DispatcherTimer _settingsSaveTimer = null!;

        // Nastaveno, pokud navigace (PageUp/PageDown i automatické doehrání
        // skladby) "přejede" na soubor, který vyjde jako VIDEO - okno se
        // samo zavře a MediaLauncher podle tohohle pozná, že má pokračovat
        // spuštěním MainWindow na tomhle souboru. Stejný vzor jako
        // MainWindow.HandoffFile, jen obráceně (odsud do videa).
        public string? HandoffFile { get; private set; }

        private string? _pendingFilePath;

        public FileBrowserWindow()
        {
            InitializeComponent();

            _volume = _settings.Volume;

            // NOVÉ: otočení o 90 stupňů uložené z minula (klávesa r).
            ApplyRotation(_settings.Rotated90);

            // NOVÉ: změna barvy titulku podle aktivity okna
            Activated += (s, e) => { _windowActive = true; RenderDashboard(); _grid.Redraw(); };
            Deactivated += (s, e) => { _windowActive = false; RenderDashboard(); _grid.Redraw(); };

            // NOVÉ: polohu okna (zvlášť pro vodorovný / svislý režim) obnovujeme už
            // tady, PŘED zobrazením okna - dřív se okno ukázalo na výchozím místě
            // a teprve v Loaded se přesunulo. Ukládá se průběžně (LocationChanged,
            // s odkladem), ne jen při zavření: když se otevře další soubor a
            // předchozí instance PS150 se násilně ukončí (KillPreviousInstances),
            // Window_Closing se vůbec nezavolá a poloha by se ztratila.
            WindowStartupLocation = WindowStartupLocation.Manual;
            RestoreWindowPosition();

            _positionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _positionSaveTimer.Tick += (s, e) =>
            {
                _positionSaveTimer.Stop();
                StoreWindowPosition();
                _settings.Save();
            };
            LocationChanged += (s, e) =>
            {
                if (!_positionTracking) return;
                _positionSaveTimer.Stop();
                _positionSaveTimer.Start();
            };
            ContentRendered += (s, e) =>
            {
                PosLog($"ContentRendered: Left={Left} Top={Top} W={ActualWidth} H={ActualHeight} rotated={_settings.Rotated90}");
                _positionTracking = true;
            };

            // NOVÉ: ladění uložené z minula (settings.json) se hned použije,
            // než se načte první soubor.
            // krok29: bez Active - uložené T/A4 se použijí přímo.
            _tuning = new PlayerTuning(
                _settings.TuningTransposeSemitones,
                _settings.TuningReferenceA4Hz);
            _midiPlayer.SetTuning(_tuning);
            _audioPlayer.SetSpeedFactor(_tuning.SpeedFactor);

            // NOVÉ: AJI uložené z minula (klávesa a).
            _midiPlayer.SetAjiEnabled(_settings.AjiEnabled);

            // krok67: ladění pro ŽIVÉ hraní uložené z minula - nezávislé na _tuning výš.
            if (App.OrganEngine != null)
            {
                App.OrganEngine.LiveTransposeSemitones = _settings.LiveTransposeSemitones;
                App.OrganEngine.LiveReferenceA4Hz = _settings.LiveReferenceA4Hz;

                // krok69: totéž pro AJI (živé hraní) - viz CreateFormFields.
                var liveAji = App.OrganEngine.LiveAji;
                liveAji.Mode = (PS150.Core.ToneEngine.LiveAjiMode)_settings.LiveAjiMode;
                liveAji.Temperament = (PS150.Core.AjiTemperament)_settings.LiveAjiTemperament;
                liveAji.FixedTonicPc = _settings.LiveAjiFixedTonicPc;
                liveAji.FixedIsMinor = _settings.LiveAjiFixedIsMinor;
                liveAji.WindowSeconds = _settings.LiveAjiWindowSeconds;
                liveAji.HopSeconds = _settings.LiveAjiHopSeconds;
                liveAji.SwitchMargin = _settings.LiveAjiSwitchMargin;
                liveAji.MinSwitchHops = _settings.LiveAjiMinSwitchHops;
                App.OrganEngine.ResetLiveAjiDetector();
            }

            // krok28: přehrávací banka pro .mid soubory uložená z minula -
            // nezávislá na bankách živého hraní. Když uložené číslo mezitím
            // přestalo být dostupné (např. jsme banku zatím nedoimplementovali),
            // tiše se vrátíme na první dostupnou, ať se nenačte ticho/záloha
            // bez vysvětlení.
            int savedPlaybackBank = GmPianoMidiPlayer.AvailablePlaybackBanks.Contains(_settings.MidiPlaybackBank)
                ? _settings.MidiPlaybackBank
                : GmPianoMidiPlayer.AvailablePlaybackBanks[0];
            _midiPlayer.SetMidiPlaybackBank(savedPlaybackBank);

            // krok30: totéž pro kanál D10 (bicí), zvlášť od banky výš.
            int savedDrumBank = GmPianoMidiPlayer.AvailableDrumBanks.Contains(_settings.MidiDrumBank)
                ? _settings.MidiDrumBank
                : GmPianoMidiPlayer.AvailableDrumBanks[0];
            _midiPlayer.SetMidiDrumBank(savedDrumBank);

            // krok31: univerzální tónový rejstřík uložený z minula (0-999,
            // viz pole UniR). Tady se netřeba hlídat proti nedostupné hodnotě
            // jako u bank výš - u SF2/OPL je celý rozsah 1-128 vždycky platný
            // (případně se sám nahradí výchozím rejstříkem, když v souboru SF2
            // zrovna není - viz Sf2MidiSynth.Create), u syntetiky se přichytí
            // na nejbližší definovaný (krok45) - a uloženou hodnotu rovnou
            // opravíme, kdyby se uložilo číslo platné jen pro jinou banku.
            _settings.MidiMelodicRegister = _midiPlayer.SetMidiMelodicRegister(_settings.MidiMelodicRegister);

            // krok37: totéž, ale pro bicí sadu (kit) na kanálu D10 - viz pole DrmR.
            _midiPlayer.SetMidiDrumRegister(_settings.MidiDrumRegister);

            // krok36: cesta k .op2/GENMIDI bance pro SoundBlaster (banku 8) je
            // teď natvrdo odvozená v GmPianoMidiPlayer (OP2\GENMIDI.op2 vedle
            // PS150.exe) - žádné nastavení přes settings.json.

            // NOVÉ: zjišťování externí zvukovky na síti (adresa je natvrdo v
            // NetworkDefaults). Chyba tady nesmí shodit start přehrávače.
            try
            {
                _receiverWatcher = new AudioReceiverWatcher(NetworkDefaults.ReceiverAddress, NetworkDefaults.Port);
                _receiverWatcher.Changed += OnReceiverChanged;
                _receiverWatcher.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FileBrowserWindow] Hlídání zvukovky se nespustilo: {ex.Message}");
                _receiverWatcher = null;
            }

            // krok123: metrová trasa loopbacku (VU metr) - VŽDY zapnutá, bez
            // ohledu na to, jestli je ESP32 zrovna na síti (na rozdíl od
            // OnReceiverChanged/_loopbackBridge.IsActive výš, co řeší jen
            // posílání na ESP). Chyba tady nesmí shodit start přehrávače -
            // viz StartMetering, při selhání zůstane MeteringActive=false a
            // Tick() se vrátí k dřívějšímu zdroji (_audioPlayer/_midiPlayer).
            _loopbackBridge.StartMetering();

            // NOVÉ: časová synchronizace - viz pole _timeSyncMaster výše.
            // Prototyp: posíláme na stejnou adresu/port jako zvuk (ESP si
            // "P","T" zprávy čte ve stejné smyčce jako AudioPacket, jen na
            // jiný magic bajt - viz audio_network_task ve firmwaru).
            try
            {
                _timeSyncMaster.AddTarget(new System.Net.IPEndPoint(
                    System.Net.IPAddress.Parse(NetworkDefaults.ReceiverAddress), NetworkDefaults.Port));
                _timeSyncMaster.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FileBrowserWindow] Časová synchronizace se nespustila: {ex.Message}");
            }

            _grid =new TextGridControl(Cols, 20);
            Canvas.SetLeft(_grid, 0);
            Canvas.SetTop(_grid, 0);
            RootCanvas.Children.Add(_grid);
            RootCanvas.Width = _grid.Cols * _grid.CellWidth;
            RootCanvas.Height = _grid.Rows * _grid.CellHeight;

            AddTransportButtons();
            WireMidiPlayerEvents();

            // NOVÉ: znaky zadávané do textových polí se berou z události
            // TextInput, ne z KeyDown - TextInput dostane skutečný znak podle
            // rozložení klávesnice (na české klávesnici třeba "+" nebo číslice
            // přes Shift), kdežto KeyDown zná jen fyzickou klávesu.
            TextInput += Window_TextInput;

            _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _settingsSaveTimer.Tick += (s, e) =>
            {
                _settingsSaveTimer.Stop();
                _settings.Save();
            };

            CreateFormFields();

            _tickTimer.Tick += (s, e) => Tick();
        }

        /// <summary>Obdoba MainWindow.PlayFile - volá se z MediaLauncher po Loaded, ať je okno (a tedy i mřížka) už zaručeně připravené.</summary>
        public void LoadFile(string filePath)
        {
            _pendingFilePath = filePath;
            if (IsLoaded) StartWithPendingFile();
        }

        private void StartWithPendingFile()
        {
            string filePath = _pendingFilePath ?? "";
            if (File.Exists(filePath))
            {
                _navigator.LoadDirectory(filePath);
                UpdateFileTypeState();
            }

            RenderDashboard();
            _tickTimer.Start();
        }

        private void WireMidiPlayerEvents()
        {
            _midiPlayer.NoteOnRaised += (channel, note, bendCents) =>
            {
                lock (_midiNotesLock) { _midiActiveNotes[(channel, note)] = bendCents; }
            };
            _midiPlayer.NoteOffRaised += (channel, note) =>
            {
                lock (_midiNotesLock) { _midiActiveNotes.Remove((channel, note)); }
            };
            _midiPlayer.ChannelsDetected += channels =>
            {
                lock (_midiNotesLock) { _midiUsedChannels = channels; }
            };
            _midiPlayer.PlaybackFinishedNaturally += () =>
            {
                lock (_midiNotesLock) { _midiFinishedNaturally = true; }
            };
            _midiPlayer.PlaybackFailed += ex =>
            {
                lock (_midiNotesLock) { _fileErrorMessage = ex.Message; }
            };
        }

        /// <summary>
        /// Neviditelná (průhledná) tlačítka přesně nad textem "[&lt;&lt;] [►] [▄] [&gt;&gt;]"
        /// vykresleným v mřížce - sloupcové rozsahy odpovídají 1:1 dřívějšímu
        /// IsOnTransportButton z VgaEngine. Použití reálných WPF Button
        /// prvků místo ručního přepočtu pixel->znak je jednodušší a
        /// spolehlivější (a nezávisí na tom, jestli se nakonec použil
        /// PxPlus font, nebo některý ze záložních).
        /// </summary>
        private void AddTransportButtons()
        {
            AddTransportButton(TransportCol, TransportCol + 3, (s, e) => _audioPlayer.Seek(-5.0));
            AddTransportButton(TransportCol + 5, TransportCol + 7, (s, e) => { if (_isPaused) TogglePlayPause(); RenderDashboard(); });
            AddTransportButton(TransportCol + 9, TransportCol + 11, (s, e) => { if (!_isPaused) TogglePlayPause(); RenderDashboard(); });
            AddTransportButton(TransportCol + 13, TransportCol + 16, (s, e) => _audioPlayer.Seek(5.0));
        }

        private void AddTransportButton(int colStart, int colEndInclusive, RoutedEventHandler onClick)
        {
            var button = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Focusable = false,
                Width = (colEndInclusive - colStart + 1) * _grid.CellWidth,
                Height = _grid.CellHeight
            };
            button.Click += onClick;
            button.Click += (s, e) => RenderDashboard();
            Canvas.SetLeft(button, colStart * _grid.CellWidth);
            Canvas.SetTop(button, 0);   // tlačítka jsou v titulku (řádek 0)
            RootCanvas.Children.Add(button);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            PosLog($"Loaded: Left={Left} Top={Top} W={ActualWidth} H={ActualHeight}");
            StartWithPendingFile();   // poloha okna je už obnovená v konstruktoru

            // OPRAVA: tady se dřív volalo KeepOnScreen(). Okno ale při startu
            // bývá chvíli vyšší (výchozí počet řádků mřížky, po načtení souboru
            // se zmenší), takže ho to posunulo nahoru od spodního okraje a
            // posunutá poloha se pak uložila. Poloha z minula se proto už
            // nijak "nesráží" - kontrolu monitorů dělá RestoreWindowPosition.
        }

        // ------------------------------------------------------------------
        // NOVÉ: vlastní titulek (řádek 0 mřížky) a otáčení o 90 stupňů
        // ------------------------------------------------------------------

        /// <summary>
        /// Klik myší: v řádku titulku [_] minimalizuje, [X] zavře, jinde se za
        /// titulek okno tahá. Souřadnice se berou přímo v prostoru mřížky
        /// (GetPosition(RootCanvas)), takže to funguje stejně i po otočení.
        /// Transportní tlačítka jsou skutečná tlačítka a událost si vezmou sama.
        /// </summary>
        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Point p = e.GetPosition(RootCanvas);
            if (p.X < 0 || p.Y < 0) return;

            int col = (int)(p.X / _grid.CellWidth);
            int row = (int)(p.Y / _grid.CellHeight);

            if (row != 0)
            {
                // NOVÉ: klik na textové pole formuláře (mimo pole se zaostření zruší)
                if (_form.Click(row, col))
                {
                    RenderDashboard();
                    e.Handled = true;
                }
                return;
            }

            if (col >= Cols - 8 && col <= Cols - 6)
            {
                WindowState = WindowState.Minimized;
                return;
            }

            if (col >= Cols - 4 && col <= Cols - 2)
            {
                Close();
                return;
            }

            try
            {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            }
            catch (InvalidOperationException)
            {
                // tlačítko myši mezitím povolili - tažení se nekoná
            }
        }

        /// <summary>
        /// Otočí celý obsah o 90 stupňů (o -90 stupňů, proti směru hodinových ručiček - sloupce VU metrů pak rostou zespodu nahoru). LayoutTransform
        /// otočí i rozměry, takže se okno samo přizpůsobí (SizeToContent se po
        /// přepnutí na Manual a zpět přepočítá).
        /// </summary>
        private void ApplyRotation(bool rotated)
        {
            RotationHost.LayoutTransform = rotated ? new RotateTransform(-90) : Transform.Identity;

            SizeToContent = SizeToContent.Manual;
            SizeToContent = SizeToContent.WidthAndHeight;

            // KeepOnScreen se volá jen při ručním přepnutí klávesou r (viz HandleInput)
        }

        /// <summary>Po změně tvaru okna ho posune tak, aby celé zůstalo na obrazovce.</summary>
        private void KeepOnScreen()
        {
            UpdateLayout();

            double left = SystemParameters.VirtualScreenLeft;
            double top = SystemParameters.VirtualScreenTop;
            double right = left + SystemParameters.VirtualScreenWidth;
            double bottom = top + SystemParameters.VirtualScreenHeight;

            PosLog($"KeepOnScreen: Left={Left} Top={Top} W={ActualWidth} H={ActualHeight} limit={right}x{bottom}");
            if (Left + ActualWidth > right) Left = Math.Max(left, right - ActualWidth);
            if (Top + ActualHeight > bottom) Top = Math.Max(top, bottom - ActualHeight);
        }

        /// <summary>Uloží polohu okna do položky pro aktuální (vodorovný / svislý) režim.</summary>
        private void StoreWindowPosition()
        {
            // Minimalizované okno má souřadnice kolem -32000 - takové neukládáme.
            if (WindowState != WindowState.Normal || Left < -10000 || Top < -10000) return;
            PosLog($"Store: rotated={_settings.Rotated90} Left={Left} Top={Top}");

            if (_settings.Rotated90)
            {
                _settings.RotatedWindowX = (int)Left;
                _settings.RotatedWindowY = (int)Top;
            }
            else
            {
                _settings.WindowX = (int)Left;
                _settings.WindowY = (int)Top;
            }
        }

        /// <summary>Vrací true, když se uložená poloha použila.</summary>
        private bool RestoreWindowPosition()
        {
            // NOVÉ: poloha se pamatuje zvlášť pro vodorovný a svislý režim.
            int? posX = _settings.Rotated90 ? _settings.RotatedWindowX : _settings.WindowX;
            int? posY = _settings.Rotated90 ? _settings.RotatedWindowY : _settings.WindowY;
            PosLog($"Restore: rotated={_settings.Rotated90} ulozeno={posX},{posY} (W={_settings.WindowX},{_settings.WindowY} R={_settings.RotatedWindowX},{_settings.RotatedWindowY}) obrazovka={SystemParameters.VirtualScreenLeft},{SystemParameters.VirtualScreenTop} {SystemParameters.VirtualScreenWidth}x{SystemParameters.VirtualScreenHeight}");
            if (!posX.HasValue || !posY.HasValue) return false;

            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vWidth = SystemParameters.VirtualScreenWidth;
            double vHeight = SystemParameters.VirtualScreenHeight;

            // Necháváme aspoň kousek okna viditelný, ať je za co ho příště
            // chytit - stejná kontrola jako dřív ve VgaEngine.Run().
            const int minVisible = 50;
            bool withinBounds =
                posX.Value >= vLeft - minVisible &&
                posX.Value <= vLeft + vWidth - minVisible &&
                posY.Value >= vTop &&
                posY.Value <= vTop + vHeight - minVisible;

            PosLog($"Restore: withinBounds={withinBounds}");
            if (withinBounds)
            {
                Left = posX.Value;
                Top = posY.Value;
            }

            return withinBounds;
        }

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _tickTimer.Stop();
            _positionSaveTimer.Stop();
            _settingsSaveTimer.Stop();   // nastavení se uloží níž tak jako tak

            StoreWindowPosition();

            string? lastFile = HandoffFile ?? _navigator.CurrentFile;
            if (!string.IsNullOrEmpty(lastFile))
            {
                _settings.LastFilePath = lastFile;
                _settings.LastFolderPath = Path.GetDirectoryName(lastFile);
            }
            _settings.Save();

            // NOVÉ: nejdřív zastavit hlídání sítě, ať už nic nesahá na přehrávač.
            _receiverWatcher?.Dispose();
            _receiverWatcher = null;

            _timeSyncMaster.Dispose();

            _loopbackBridge.Dispose();

            _signalGenerator.Dispose();   // krok130

            _audioPlayer.Stop();
            _audioPlayer.Dispose();
            _midiPlayer.Stop();
        }

        /// <summary>
        /// NOVÉ: ESP32 se objevilo (info) nebo zmizelo (null) na síti.
        /// Přichází z vlákna hlídače, proto se přepíná přes Dispatcher.
        ///
        /// ZMĚNA: AudioPlayer už svůj vlastní přímý síťový výstup NEPOUŽÍVÁ
        /// (SetNetworkTarget se sem záměrně nevolá) - vždycky hraje jen na
        /// zvukovku počítače. Zvuk na ESP32 teď univerzálně posílá
        /// _loopbackBridge (WASAPI loopback - zachytí doslova všechno, co
        /// jede na zvukovku, včetně tohohle přehrávače, GM banky, Opery,
        /// VLC...). Kdyby AudioPlayer POSÍLAL na ESP přímo A ZÁROVEŇ
        /// _loopbackBridge zachytával tu samou zvukovku, mluvili by na ESP
        /// dva nezávislí odesílatelé najednou - proto je tahle cesta teď
        /// záměrně mrtvá.
        /// </summary>
        private void OnReceiverChanged(ReceiverInfo? info)
        {
            _loopbackBridge.OnReceiverChanged(info);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                _grid.Clear();
            }));
        }

        // krok118: kolečko myši už NEOVLÁDÁ celkovou hlasitost (na to jsou
        // šipky nahoru/dolu, viz Window_KeyDown) - kolečko teď mění VÝHRADNĚ
        // hodnotu právě zaostřeného pole (Tab), a nic jiného, nikdy najednou.
        // Žádná závislost na přesné poloze myšího kurzoru vůči buňkám mřížky
        // (to byl zdroj té nestability předtím, viz zrušené krok117) - bereme
        // rovnou _form.Focused, takže pokud není zaostřené žádné pole, kolečko
        // nedělá vůbec nic.
        private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;

            var focused = _form.Focused;
            if (focused == null) return;

            int notches = e.Delta / 120;
            if (notches == 0) notches = Math.Sign(e.Delta);

            if (_form.Wheel(focused.Row, focused.Col, notches, CurrentStepSize()))
            {
                RenderDashboard();
            }
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            // Alt+F4 - stejná hláška jako v MainWindow.xaml.cs. Bez týhle
            // výjimky by ho spolykalo e.Handled = true níž (nastavuje se
            // po každé klávese, ať HandleInput nemusí řešit e.Handled samo) -
            // tím by se systémový příkaz na zavření okna nikdy nedostal dál.
            if (e.Key == Key.System && e.SystemKey == Key.F4)
            {
                Close();
                return;
            }

            // NOVÉ: textová pole formuláře. Řídicí klávesy (Tab, Enter, Esc, Backspace,
            // Ctrl+PgUp/PgDn) vyřídí formulář. ZNAKOVÉ klávesy se u zaostřeného pole
            // záměrně NEoznačí jako vyřízené (e.Handled zůstane false) - jedině tak
            // WPF vyvolá událost TextInput, která znak doručí do Window_TextInput níž.
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            // ZMĚNA: velikost kroku podle Shift (hrubý) / Ctrl (jemný). Ctrl + numerické +/-
            // nebo Ctrl + minus = jemný krok (znak z nich TextInput nedoručí, proto tady).
            bool fineKey = ctrl && _form.HasFocus && !_form.Editing
                && (e.Key == Key.Add || e.Key == Key.Subtract || e.Key == Key.OemPlus || e.Key == Key.OemMinus);
            if (fineKey)
            {
                bool up = e.Key == Key.Add || e.Key == Key.OemPlus;
                _form.HandleKey(up ? FormKey.NudgeUp : FormKey.NudgeDown, StepSize.Fine);
                e.Handled = true;
                RenderDashboard();
                return;
            }

            bool handledByForm = e.Key switch
            {
                Key.Tab => _form.HandleKey(shift ? FormKey.ShiftTab : FormKey.Tab),
                Key.Enter => _form.HandleKey(FormKey.Enter),
                Key.Escape => _form.HandleKey(FormKey.Escape),
                Key.Back => _form.HandleKey(FormKey.Backspace),
                Key.PageUp when ctrl => _form.HandleKey(FormKey.NudgeUp, shift ? StepSize.Coarse : StepSize.Normal),
                Key.PageDown when ctrl => _form.HandleKey(FormKey.NudgeDown, shift ? StepSize.Coarse : StepSize.Normal),
                Key.Delete => _form.HandleKey(FormKey.Reset),
                _ => false
            };

            if (handledByForm)
            {
                e.Handled = true;
                RenderDashboard();
                return;
            }

            if (_form.HasFocus)
            {
                if (IsFieldCharKey(e.Key)) return;   // znak doručí TextInput

                if (_form.Editing)
                {
                    e.Handled = true;                // při zadávání čísla nic jiného nefunguje
                    return;
                }
            }

            bool keepRunning = HandleInput(e.Key);
            RenderDashboard();
            e.Handled = true;

            if (!keepRunning) Close();
        }

        /// <summary>Obdoba hlavní smyčky v dřívějším VgaEngine.Run() - jen bez čtení vstupu (to teď řeší Window_KeyDown/MouseWheel/tlačítka výše).</summary>
        private void Tick()
        {
            // krok121: konec souboru se pozná podle toho, že výstupu opravdu došla
            // data (ReachedEnd), ne podle zbývajícího času. TotalTime je u MP3 bez
            // hlavičky Xing jen odhad: když vyšel delší než skutečnost, čekalo se tu
            // na konec, který nikdy nepřišel (a s připojeným MIDI se rozsvítilo živé
            // hraní); když kratší, skladba se uťala. Soubory teď dohrají celé.
            if (!_isMidiMode && !_isPaused)
            {
                if (_audioPlayer.ReachedEnd)
                {
                    AdvanceToNextFile();
                    if (HandoffFile != null) { Close(); return; }
                }
            }
            else if (_isMidiMode)
            {
                bool finishedNaturally;
                lock (_midiNotesLock)
                {
                    finishedNaturally = _midiFinishedNaturally;
                    _midiFinishedNaturally = false;
                }

                if (finishedNaturally)
                {
                    AdvanceToNextFile();
                    if (HandoffFile != null) { Close(); return; }
                }
            }

            // krok46: L/R VU metr - u normálních souborů z AudioPlayer, u .mid
            // souborů teď z _midiPlayer (Sf2MidiSynth/OplMidiSynth/
            // SyntheticMidiSynth přes DualEngineMidiOut - viz
            // IProvidesAudioMeter). Dřív se u .mid souborů měření přeskakovalo
            // úplně - to byl ještě komentář z dob, kdy .mid hrálo čistě přes
            // Windows GS Wavetable Synth (externí, nepřístupné vzorky) a
            // doopravdy nebylo co měřit. Teď vlastní vzorky máme, takže se
            // měří pořád, jen ze dvou různých zdrojů podle režimu.
            // krok123: metrová trasa loopbacku (LoopbackBridge.MeteringActive/
            // ReadPeakLevels) běží VŽDY, nezávisle na tom, jestli je ESP32 na
            // síti (na rozdíl od dřívějšího IsActive, co řešilo jen posílání
            // na ESP) - viz StartMetering, volané jednou při startu okna.
            // Hlavní stereo VU metr tedy ukazuje skutečný post-mix signál
            // celé zvukovky (PS150 + GM banka + Opera + cokoliv jiného), ne
            // jen vlastní dekódovaný soubor - viz komentář v LoopbackBridge.
            // cs. Fallback na _audioPlayer/_midiPlayer zůstává jen pro
            // nepravděpodobný případ, že by se WASAPI loopback capture
            // vůbec nepodařilo nastartovat (MeteringActive=false).
            float leftPeak, rightPeak;
            if (_loopbackBridge.MeteringActive)
            {
                (leftPeak, rightPeak) = _loopbackBridge.ReadPeakLevels();
            }
            else
            {
                var (peakL, peakR) = _isMidiMode ? _midiPlayer.ReadPeakLevels() : _audioPlayer.ReadPeakLevels();
                float organPeakForLR = App.OrganEngine?.ReadPeak() ?? 0f;
                leftPeak = Math.Max(peakL, organPeakForLR);
                rightPeak = Math.Max(peakR, organPeakForLR);
            }
            _leftDb = AudioMeter.LinearToDecibels(leftPeak);
            _rightDb = AudioMeter.LinearToDecibels(rightPeak);

            // Záhlaví (včetně VU metrů) se kreslí až po změření úrovní výše.
            RenderDashboard();
            RenderStatusArea();

            _grid.Redraw();
        }

        /// <summary>Nastaví HandoffFile a přepne/aktualizuje aktuální soubor - použito jak z Tick() (doehrání), tak z HandleInput (PageUp/PageDown).</summary>
        private void AdvanceToNextFile(bool forward = true)
        {
            string? nextFile = forward ? _navigator.GetNextFile() : _navigator.GetPreviousFile();
            if (nextFile == null) return;

            if (MediaKind.IsVideo(nextFile))
            {
                HandoffFile = nextFile;
                return;
            }

            UpdateFileTypeState();
            _grid.Clear();
        }

        private void TogglePlayPause()
        {
            _isPaused = !_isPaused;

            if (_isMidiMode)
            {
                if (_isPaused) _midiPlayer.Pause();
                else _midiPlayer.Resume();
            }
            else
            {
                if (_isPaused) _audioPlayer.Pause();
                else _audioPlayer.Play();
            }
        }

        /// <summary>
        /// krok130: zapne/vypne zkušební generátor signálu (klávesa G). Při
        /// zapnutí se přehrávaný soubor jen POZASTAVÍ (stejně jako normální
        /// pauza, ne Stop()) - poloha v souboru zůstane zachovaná, ať oba
        /// výstupy nehrají na zvukovku najednou. Generátor běží SOUBĚŽNĚ s
        /// _loopbackBridge (ten je nezávislý na tom, co zrovna hraje) - na
        /// ESP32 i do VU metru jde automaticky, bez zvláštního zapojení (viz
        /// TestSignalPlayer).
        /// </summary>
        private void ToggleGenerator()
        {
            _generatorActive = !_generatorActive;

            if (_generatorActive)
            {
                _isPaused = true;
                if (_isMidiMode) _midiPlayer.Pause(); else _audioPlayer.Pause();

                _signalGenerator.Play();
            }
            else
            {
                _signalGenerator.Stop();

                // krok136: při vypnutí generátoru se "Cíl" vždycky vrátí na
                // "zvukovka i ESP32" - jinak by normální přehrávání souboru/
                // MIDI po přepnutí z generátoru mohlo zůstat omylem umlčené
                // na síti, aniž by to bylo z obrazovky vůbec vidět (pole
                // "Cíl" se zobrazuje jen v generátorovém režimu).
                _loopbackBridge.NetworkMuted = false;
            }

            // Mění se obsah/šířka řádku 7 - stejný důvod jako u ostatních
            // přepínačů (A/E/I/P), viz jejich komentáře.
            _grid.Clear();
        }

        /// <summary>krok130: krátký popisek tvaru pro řádek 7 v generátorovém režimu (viz RenderDashboard).</summary>
        private static string GeneratorWaveformAbbrev(TestWaveform waveform) => waveform switch
        {
            TestWaveform.PinkNoise => "Růž šum",
            TestWaveform.WhiteNoise => "Bíl šum",
            TestWaveform.Sine => "Sinus",
            TestWaveform.Sawtooth => "Pila",
            TestWaveform.Triangle => "Trojúh",
            TestWaveform.TrapezoidTriangle => "Lom.troj",
            TestWaveform.Pulse => "Puls",
            TestWaveform.Square => "Obdélník",
            _ => "?"
        };

        /// <summary>krok135: krátký popisek vybrané reprobedny (0=L/1=P) pro řádek 7 (viz RenderDashboard).</summary>
        private static string CabinetChannelAbbrev(int channel) => channel == 0 ? "Levý" : "Pravý";

        private void ChangeVolume(int delta)
        {
            SetVolume(_volume + delta);
        }

        private void SetVolume(int volume)
        {
            _volume = Math.Clamp(volume, 0, 100);
            _audioPlayer.Volume = _volume / 100.0f;
            _midiPlayer.SetVolume(_volume);

            _settings.Volume = _volume;
            ScheduleSettingsSave();
        }

        private void ScheduleSettingsSave()
        {
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        }

        /// <summary>krok121: PlayAsync se nečeká, takže výjimka mimo jeho vlastní ošetření by se tiše ztratila - tady se z ní stane viditelná chyba souboru.</summary>
        private async System.Threading.Tasks.Task PlayMidiFileAsync(string filePath)
        {
            try
            {
                await _midiPlayer.PlayAsync(filePath);
            }
            catch (Exception ex)
            {
                if (_navigator.CurrentFile != filePath) return;   // mezitím se hraje jiný soubor
                lock (_midiNotesLock) { _fileErrorMessage = ex.Message; }
            }
        }

        private void UpdateFileTypeState()
        {
            string currentFile = _navigator.CurrentFile ?? "";
            string ext = Path.GetExtension(currentFile).ToLowerInvariant();

            _isMidiMode = (ext == ".mid" || ext == ".midi" || ext == ".kar");
            lock (_midiNotesLock) { _fileErrorMessage = null; }

            if (_isMidiMode)
            {
                _audioPlayer.Stop();
                _isPaused = false;

                lock (_midiNotesLock)
                {
                    _midiActiveNotes.Clear();
                    _midiUsedChannels = Array.Empty<int>();
                    _midiFinishedNaturally = false;
                }

                if (File.Exists(currentFile))
                {
                    // Hlasitost se musí nastavit i PŘED PlayAsync: nový přehrávač
                    // má výchozích 100 % a PlayAsync z něj při startu rozešle
                    // hlasitost všem kanálům - první noty by tak mohly zaznít
                    // naplno, než dojde na SetVolume níž.
                    _midiPlayer.SetVolume(_volume);
                    _ = PlayMidiFileAsync(currentFile);
                    _midiPlayer.SetVolume(_volume);
                    _midiPlayer.SetDrumsEnabled(_settings.DrumsEnabled);

                    // krok105: stejný důvod jako u _audioPlayer.Load() níž -
                    // PlayAsync vytváří StereoMonoChannelSampleProvider (a tedy
                    // i LeftEq32/RightEq32/LeftAnalyzer32/RightAnalyzer32) úplně
                    // ZNOVA při každém spuštění .mid souboru. Bez tohohle
                    // volání by ekvalizér/analyzér vždycky naskočily zpátky na
                    // výchozí hudební tabulku, i kdyby uživatel předtím přepnul
                    // na ISO (PlayAsync do bodu, kde se mixpult sestavuje, běží
                    // čistě synchronně - viz komentář u GmPianoMidiPlayer.
                    // PlayAsync - takže je tu hned bezpečné volat).
                    ApplyActiveBandTable();
                }
            }
            else
            {
                _midiPlayer.Stop();

                if (File.Exists(currentFile))
                {
                    _isPaused = false;

                    // krok121: vadný soubor dřív shodil celou appku (výjimka z Load).
                    // Teď se jen zastaví s hláškou, stejně jako u .mid.
                    try
                    {
                        _audioPlayer.Load(currentFile);
                        _audioPlayer.Volume = _volume / 100.0f;
                        _audioPlayer.Play();
                    }
                    catch (Exception ex)
                    {
                        _audioPlayer.Stop();
                        lock (_midiNotesLock) { _fileErrorMessage = ex.Message; }
                        return;
                    }

                    // krok99: Load() vytváří StereoMonoChannelSampleProvider (a tedy i
                    // LeftEq32/RightEq32/LeftAnalyzer32/RightAnalyzer32) úplně ZNOVA -
                    // bez tohohle volání by po každém novém souboru ekvalizér i
                    // analyzér vždycky naskočily zpátky na výchozí hudební tabulku,
                    // i kdyby uživatel předtím přepnul na ISO.
                    ApplyActiveBandTable();
                }
            }
        }

        /// <summary>
        /// krok99/101/105: pošle AKTUÁLNĚ vybranou tabulku kmitočtů (hudební/ISO,
        /// viz _useIsoBands) a aktuální místo odběru analyzéru (za/před
        /// ekvalizérem, viz _analyzerPreEq) do VŠECH živých DSP objektů - .mp3
        /// (_audioPlayer), .mid (_midiPlayer, od kroku 104) i živé hraní
        /// (App.OrganEngine, od kroku 103) - ekvalizér i analyzér, oba kanály
        /// (u živého hraní je to jen jeden mono pár). Volá se jak při přepnutí
        /// klávesou I/P, tak po načtení/spuštění nového souboru (viz
        /// UpdateFileTypeState výš - StereoMonoChannelSampleProvider se
        /// vytváří úplně znovu při každém Load()/PlayAsync(), takže by jinak
        /// vždy naskočilo zpátky na výchozí nastavení). Bezpečné volat i když
        /// zrovna nic z toho nehraje - LeftEq32/RightEq32/LeftAnalyzer32/
        /// RightAnalyzer32/LiveEq32/LiveAnalyzer32 jsou pak null a ?. volání/
        /// AnalyzerTapPreEq setter se jen beze změny přeskočí.
        /// </summary>
        private void ApplyActiveBandTable()
        {
            EqBandFreqHz = _useIsoBands
                ? PS150.Core.Equalizers.IsoThirdOctaveBands.CenterFreqHz
                : PS150.Core.Equalizers.GraphicEqBands.CenterFreqHz;

            _audioPlayer.LeftEq32?.UseFrequencyTable(EqBandFreqHz);
            _audioPlayer.RightEq32?.UseFrequencyTable(EqBandFreqHz);
            _audioPlayer.LeftAnalyzer32?.UseFrequencyTable(EqBandFreqHz);
            _audioPlayer.RightAnalyzer32?.UseFrequencyTable(EqBandFreqHz);
            _audioPlayer.AnalyzerTapPreEq = _analyzerPreEq;

            _midiPlayer.LeftEq32?.UseFrequencyTable(EqBandFreqHz);
            _midiPlayer.RightEq32?.UseFrequencyTable(EqBandFreqHz);
            _midiPlayer.LeftAnalyzer32?.UseFrequencyTable(EqBandFreqHz);
            _midiPlayer.RightAnalyzer32?.UseFrequencyTable(EqBandFreqHz);
            _midiPlayer.AnalyzerTapPreEq = _analyzerPreEq;

            if (App.OrganEngine != null)
            {
                App.OrganEngine.LiveEq32.UseFrequencyTable(EqBandFreqHz);
                App.OrganEngine.LiveAnalyzer32.UseFrequencyTable(EqBandFreqHz);
                App.OrganEngine.LiveAnalyzerTapPreEq = _analyzerPreEq;
            }
        }

        /// <returns>false = má se okno zavřít (stejná konvence jako dřívější HandleInput(ConsoleKey) : bool v VgaEngine).</returns>
        private bool HandleInput(Key key)
        {
            // krok16: číslice bez zaostřeného pole jdou rovnou do pole Rejstřík ("85 Enter" funguje jako dřív)
            if ((key >= Key.D0 && key <= Key.D9) || (key >= Key.NumPad0 && key <= Key.NumPad9))
            {
                char digit = (char)('0' + (key >= Key.NumPad0 ? key - Key.NumPad0 : key - Key.D0));
                _form.FocusAndType(_fRegNumber, digit);
                return true;
            }

            switch (key)
            {
                case Key.Escape:
                    return false;

                case Key.Space:
                case Key.X:
                case Key.C:
                case Key.V:
                    TogglePlayPause();
                    break;

                case Key.PageDown:
                case Key.B:
                    AdvanceToNextFile(forward: true);
                    if (HandoffFile != null) return false;
                    break;

                case Key.PageUp:
                case Key.Z:
                    AdvanceToNextFile(forward: false);
                    if (HandoffFile != null) return false;
                    break;

                case Key.Right:
                    if (_isMidiMode) _midiPlayer.Seek(5.0);
                    else _audioPlayer.Seek(5.0);
                    break;

                case Key.Left:
                    if (_isMidiMode) _midiPlayer.Seek(-5.0);
                    else _audioPlayer.Seek(-5.0);
                    break;

                case Key.D:
                    if (_isMidiMode)
                    {
                        bool newState = !_midiPlayer.DrumsEnabled;
                        _midiPlayer.SetDrumsEnabled(newState);
                        _settings.DrumsEnabled = newState;
                        _settings.Save();
                    }
                    break;

                case Key.Up:
                    ChangeVolume(5);
                    break;

                case Key.Down:
                    ChangeVolume(-5);
                    break;

                case Key.T:
                    // krok29: ladění zapnout/vypnout beze ztráty hodnot - viz ToggleTuning.
                    ToggleTuning();
                    break;

                case Key.A:
                    // NOVÉ: AJI (adaptivní čisté ladění) zapnout/vypnout za chodu.
                    // Týká se jen .mid souborů; nastavení se uloží.
                    _midiPlayer.SetAjiEnabled(!_midiPlayer.AjiEnabled);
                    _settings.AjiEnabled = _midiPlayer.AjiEnabled;
                    _settings.Save();
                    _grid.Clear();
                    break;

                case Key.E:
                    // krok95: zobrazit/schovat 32pásmový ekvalizér (mono+stereo) -
                    // _grid.Clear() kvůli tomu, že se tím mění celkový počet řádků
                    // (viz EnsureRows/WidgetPreviewRows), stejně jako u klávesy A.
                    _showEqBands = !_showEqBands;
                    _grid.Clear();
                    break;

                case Key.I:
                    // krok99: živě přepnout mezi hudební (velká tercie, C♯/F/A) a ISO/IEC
                    // třetinooktávovou (16,20,25,31.5...Hz) tabulkou kmitočtů - ekvalizéru
                    // I analyzéru najednou (viz ApplyActiveBandTable). Gain jednotlivých
                    // 32 pásem zůstává zachovaný (svázaný s pozicí/slotem, ne s
                    // kmitočtem) - podle výslovného přání uživatele. _grid.Clear() kvůli
                    // tomu, že se mění délka popisků (název tónu u ISO kmitočtů může mít
                    // jinak dlouhou oktávu než u hudební řady), stejně jako u klávesy A.
                    _useIsoBands = !_useIsoBands;
                    ApplyActiveBandTable();
                    _grid.Clear();
                    break;

                case Key.P:
                    // krok101/105: živě přepnout místo odběru SPEKTRÁLNÍHO ANALYZÉRU - před
                    // ekvalizérem (nezpracovaný signál) / za ekvalizérem (výsledek EQ) -
                    // viz StereoMonoChannelSampleProvider.AnalyzerTapPreEq. DŮLEŽITÉ: tohle
                    // NEMĚNÍ, co HRAJE (výstup je vždycky za ekvalizérem) - jen co se
                    // MĚŘÍ/zobrazuje na metrech u jednotlivých pásem. Uživatel chtěl vidět
                    // u "hrůzostrašných" nastavení ekvalizéru i to, jak vypadal signál
                    // předtím. krok105: ApplyActiveBandTable() nastaví přepínač na VŠECH
                    // třech zdrojích (_audioPlayer/_midiPlayer/App.OrganEngine) najednou -
                    // dřív se tu nastavoval jen _audioPlayer (.mp3), takže klávesa P u
                    // živého hraní/.mid souborů fakticky nic neudělala.
                    // _grid.Clear() pro jistotu (stejně jako u ostatních přepínačů).
                    _analyzerPreEq = !_analyzerPreEq;
                    ApplyActiveBandTable();
                    _grid.Clear();
                    break;

                case Key.G:
                    // krok130: zapnout/vypnout zkušební generátor signálu (šumy/
                    // sinus/pila/trojúhelník/lomený trojúhelník/puls/obdélník) -
                    // viz ToggleGenerator.
                    ToggleGenerator();
                    break;

                case Key.R:
                    // NOVÉ: otočit okno o 90 stupňů / zpět (nastavení se pamatuje)
                    StoreWindowPosition();                 // poloha starého režimu
                    _settings.Rotated90 = !_settings.Rotated90;
                    ApplyRotation(_settings.Rotated90);
                    if (!RestoreWindowPosition())          // poloha nového režimu (je-li uložená)
                    {
                        KeepOnScreen();                    // jinak aspoň nevyčnívat z obrazovky
                    }
                    _settings.Save();
                    break;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // NOVÉ: ladění / transpozice
        // ------------------------------------------------------------------

        /// <summary>
        /// Použije nové ladění všude, kde se projeví: u MIDI přes pitch bend,
        /// u zvukových souborů změnou rychlosti. Uloží ho do settings.json
        /// a vymaže mřížku, protože se tím mění počet řádků na obrazovce.
        /// </summary>
        private void ApplyTuning(PlayerTuning tuning)
        {
            _tuning = tuning;

            _midiPlayer.SetTuning(tuning);
            _audioPlayer.SetSpeedFactor(tuning.SpeedFactor);

            _settings.TuningTransposeSemitones = tuning.TransposeSemitones;
            _settings.TuningReferenceA4Hz = tuning.ReferenceA4Hz;
            ScheduleSettingsSave();
        }

        /// <summary>
        /// krok67: totéž jako ApplyTuning výš, ale pro ŽIVÉ hraní (App.OrganEngine) -
        /// úmyslně nezávislé na _tuning/ApplyTuning (přehrávač .mid). Hodnoty žijí
        /// přímo v AudioEngine/ToneEngine, tady se jen zapíšou + uloží do settings.json.
        /// </summary>
        private void ApplyLiveTuning(double transposeSemitones, double referenceA4Hz)
        {
            if (App.OrganEngine == null) return;

            App.OrganEngine.LiveTransposeSemitones = transposeSemitones;
            App.OrganEngine.LiveReferenceA4Hz = referenceA4Hz;

            _settings.LiveTransposeSemitones = transposeSemitones;
            _settings.LiveReferenceA4Hz = referenceA4Hz;
            ScheduleSettingsSave();
        }

        /// <summary>
        /// krok69: po jakékoliv změně AJI nastavení pro ŽIVÉ hraní (App.OrganEngine.
        /// LiveAji.* se upraví přímo v setteru pole - viz CreateFormFields) tohle
        /// uloží settings.json a hlavně přepočítá právě podržené tóny (ApplyLiveAji),
        /// ať se to projeví okamžitě - stejný "glissando" princip jako krok68.
        /// resetDetector: true u všeho, co mění, JAK se AutoDetect dívá na minulost
        /// (mód, okno, krok, práh, minKroků) - ať nezůstane napůl rozkoukaný podle
        /// starých pravidel.
        /// </summary>
        private void ApplyLiveAjiAndSave(bool resetDetector)
        {
            if (resetDetector) App.OrganEngine?.ResetLiveAjiDetector();
            App.OrganEngine?.ApplyLiveAji();
            ScheduleSettingsSave();
        }

        /// <summary>
        /// krok29: náhrada za starý samostatný přepínač "Lad zap/vyp".
        /// Když je ladění zrovna nastavené na něco (T!=0 nebo A4!=440),
        /// zapamatuje si to a přepne na neutrál (0 st / 440 Hz).
        /// Když je zrovna neutrál a něco je zapamatované z dřívějška v tomhle
        /// běhu okna, vrátí to zpátky. Jinak (neutrál a nic v paměti) nedělá nic.
        /// </summary>
        private void ToggleTuning()
        {
            if (!_tuning.IsNeutral)
            {
                _tuningMemory = _tuning;
                ApplyTuning(PlayerTuning.Off);
            }
            else if (_tuningMemory != null)
            {
                ApplyTuning(_tuningMemory);
            }
        }

        // ------------------------------------------------------------------
        // NOVÉ: textová pole formuláře (hlasitost, bicí, ladění, AJI)
        // ------------------------------------------------------------------

        private void CreateFormFields()
        {
            _fVolume = _form.Add(Parameter.Number(
                "Vol", "%", 0, 100, 0, new[] { 1.0, 5.0, 10.0},
                () => _volume,
                v => SetVolume((int)Math.Round(v))));

            _fDrums = _form.Add(Parameter.Toggle(
                "Bicí",
                () => _midiPlayer.DrumsEnabled,
                on =>
                {
                    _midiPlayer.SetDrumsEnabled(on);
                    _settings.DrumsEnabled = on;
                    ScheduleSettingsSave();
                }));

            // krok29: samostatné pole "Lad zap/vyp" zrušeno - stačí dát T na 0
            // (a A4 na 440), viz PlayerTuning.IsNeutral. Klávesa T dál dělá
            // rychlé přepnutí tam a zpátky, viz ToggleTuning().
            _fTranspose = _form.Add(Parameter.Number(
                "T", "st",
                -PlayerTuning.MaxTransposeSemitones, PlayerTuning.MaxTransposeSemitones, 2,
                new[] { 0.01, 0.5, 1.0 },
                () => _tuning.TransposeSemitones,
                v => ApplyTuning(new PlayerTuning(v, _tuning.ReferenceA4Hz)),
                showSign: true,
                defaultValue: 0.0));   // '*' vrátí transpozici na nulu

            _fA4 = _form.Add(Parameter.Number(
                "A4", "Hz",
                PlayerTuning.MinReferenceA4Hz, PlayerTuning.MaxReferenceA4Hz, 1,
                new[] { 0.1, 1.0, 5.0 },
                () => _tuning.ReferenceA4Hz,
                v => ApplyTuning(new PlayerTuning(_tuning.TransposeSemitones, v)),
                defaultValue: 440.0));   // '*' vrátí A4 na 440 Hz

            _fAji = _form.Add(Parameter.Toggle(
                "AJI",
                () => _midiPlayer.AjiEnabled,
                on =>
                {
                    _midiPlayer.SetAjiEnabled(on);
                    _settings.AjiEnabled = on;
                    ScheduleSettingsSave();
                }));

            // krok28: banka (engine) pro přehrávání NETBICÍCH kanálů .mid souborů -
            // nezávislá na bankách živého hraní (pole "Banka"/"Rej" výš jsou pro
            // App.OrganEngine). Projeví se od příštího spuštění souboru, ne za běhu.
            var pMidiBank = Parameter.Number(
                "MidB", "", 0, 999, 0, new[] { 1.0, 1.0, 1.0 },
                () => _settings.MidiPlaybackBank,
                v =>
                {
                    int bank = (int)Math.Round(v);
                    _midiPlayer.SetMidiPlaybackBank(bank);
                    _settings.MidiPlaybackBank = bank;
                    ScheduleSettingsSave();
                },
                zeroPad: 3);
            pMidiBank.Stepper = (cur, dir) => StepInList(GmPianoMidiPlayer.AvailablePlaybackBanks, cur, dir);
            _fMidiBank = _form.Add(pMidiBank);

            // krok31: univerzální tónový rejstřík pro netbicí kanály .mid souboru -
            // u SF2/OPL bank "lidské" GM číslování 1-128 (1 = Acoustic Grand
            // Piano, staré natvrdo zapsané chování). 0 = žádný univerzální
            // rejstřík - hrají skutečné nástroje podle Program Change v souboru
            // (viz Sf2MidiSynth).
            // krok37: pole UniR teď navazuje hned na MidB (banka + její rejstřík
            // pohromadě), DrmB/DrmR mají stejnou dvojici hned za sebou níž.
            // krok44: rozsah rozšířen na 0-999 - u syntetické banky (MidB=001)
            // totiž tohle pole neznamená GM program, ale PŘÍMO číslo rejstříku
            // z ToneEngine (200 = Piano Petrof, 300 = Cembalo, 600 = Strings...
            // viz ISupportsSyntheticRegister/SyntheticMidiSynth) - 0-128 by na
            // taková čísla nestačilo a zadání by skončilo červeně jako chyba.
            var pMelodicRegister = Parameter.Number(
                "UniR", "", 0, 999, 0, new[] { 1.0, 1.0, 10.0 },
                () => _settings.MidiMelodicRegister,
                v =>
                {
                    int program = (int)Math.Round(v);
                    // krok45: SetMidiMelodicRegister vrací efektivně použité číslo -
                    // u syntetiky se zadání může "přichytit" na nejbližší skutečně
                    // definovaný rejstřík (viz komentář u metody), takže se do pole/
                    // settings uloží TOHLE, ne to, co se doslova naťukalo.
                    int effective = _midiPlayer.SetMidiMelodicRegister(program);
                    _settings.MidiMelodicRegister = effective;
                    ScheduleSettingsSave();
                },
                zeroPad: 3,
                defaultValue: 1.0);   // '*' vrátí na výchozí rejstřík č. 1 (Acoustic Grand Piano u SF2/OPL, Bombard16 u syntetiky)
            _fMelodicRegister = _form.Add(pMelodicRegister);

            // krok30: totéž, ale jen pro kanál D10 (bicí) - viz DualEngineMidiOut.
            // Stejný princip jako MidB, úplně nezávislé pole/nastavení.
            var pDrumBank = Parameter.Number(
                "DrmB", "", 0, 999, 0, new[] { 1.0, 1.0, 1.0 },
                () => _settings.MidiDrumBank,
                v =>
                {
                    int bank = (int)Math.Round(v);
                    _midiPlayer.SetMidiDrumBank(bank);
                    _settings.MidiDrumBank = bank;
                    ScheduleSettingsSave();
                },
                zeroPad: 3);
            pDrumBank.Stepper = (cur, dir) => StepInList(GmPianoMidiPlayer.AvailableDrumBanks, cur, dir);
            _fDrumBank = _form.Add(pDrumBank);

            // krok37: bicí rejstřík (kit) pro kanál D10 u .mid souboru - stejná
            // logika jako UniR výš, jen pro bicí sadu (viz Sf2MidiSynth.
            // SetDrumProgram/ISupportsDrumRegister). "Lidské" GM/GS číslování
            // 1-128 (1 = Standard kit, staré natvrdo zapsané chování P000). 0 =
            // žádný vynucený rejstřík - hraje skutečná sada podle Program
            // Change na kanálu D10 v souboru. U OPL (SoundBlaster) banky se
            // tohle pole neprojeví - formát .op2 má jen jednu univerzální bicí
            // mapu, žádné přepínání sad v něm není (viz OplMidiSynth).
            var pDrumRegister = Parameter.Number(
                "DrmR", "", 0, 128, 0, new[] { 1.0, 1.0, 10.0 },
                () => _settings.MidiDrumRegister,
                v =>
                {
                    int program = (int)Math.Round(v);
                    _midiPlayer.SetMidiDrumRegister(program);
                    _settings.MidiDrumRegister = program;
                    ScheduleSettingsSave();
                },
                zeroPad: 3,
                defaultValue: 1.0);   // '*' vrátí na výchozí Standard kit
            _fDrumRegister = _form.Add(pDrumRegister);

            // ---- krok67: ladění/transpozice pro ŽIVÉ hraní - vlastní řádek, nezávislý
            // na ladění přehrávače .mid (_fTranspose/_fA4 výš). Hodnoty žijí přímo
            // v App.OrganEngine, pole je jen čtou/zapisují (viz ApplyLiveTuning). ----
            var pLiveTranspose = Parameter.Number(
                "T", "st",
                -PlayerTuning.MaxTransposeSemitones, PlayerTuning.MaxTransposeSemitones, 2,
                new[] { 0.01, 0.5, 1.0 },
                () => App.OrganEngine?.LiveTransposeSemitones ?? 0.0,
                v => ApplyLiveTuning(v, App.OrganEngine?.LiveReferenceA4Hz ?? 440.0),
                showSign: true,
                defaultValue: 0.0);   // '*' vrátí transpozici na nulu
            _fLiveTranspose = _form.Add(pLiveTranspose);

            var pLiveA4 = Parameter.Number(
                "A4", "Hz",
                PlayerTuning.MinReferenceA4Hz, PlayerTuning.MaxReferenceA4Hz, 1,
                new[] { 0.1, 1.0, 5.0 },
                () => App.OrganEngine?.LiveReferenceA4Hz ?? 440.0,
                v => ApplyLiveTuning(App.OrganEngine?.LiveTransposeSemitones ?? 0.0, v),
                defaultValue: 440.0);   // '*' vrátí A4 na 440 Hz
            _fLiveA4 = _form.Add(pLiveA4);

            // ---- krok69: AJI pro ŽIVÉ hraní - "čím víc nastavování, tím líp" ----
            // krok69: NEukládat App.OrganEngine?.LiveAji do proměnné tady nahoře -
            // volá se to znovu při KAŽDÉM čtení/zápisu (stejně jako u ostatních polí
            // výš, např. LiveTransposeSemitones), aby se nezatuhlo na null, kdyby
            // tahle metoda náhodou proběhla dřív, než se App.OrganEngine vůbec stihl
            // nastavit.
            PS150.Core.ToneEngine.LiveAjiSettings? Aji() => App.OrganEngine?.LiveAji;

            var pLiveAjiMode = Parameter.Number(
                "Mod", "", 0, 2, 0, new[] { 1.0, 1.0, 1.0 },
                () => (double)(Aji()?.Mode ?? PS150.Core.ToneEngine.LiveAjiMode.Off),
                v =>
                {
                    if (Aji() == null) return;
                    Aji().Mode = (PS150.Core.ToneEngine.LiveAjiMode)(int)Math.Round(v);
                    _settings.LiveAjiMode = (int)Aji().Mode;
                    ApplyLiveAjiAndSave(resetDetector: true);
                },
                defaultValue: 0.0);
            _fLiveAjiMode = _form.Add(pLiveAjiMode);

            var pLiveAjiTemperament = Parameter.Number(
                "Lad", "", 0, 2, 0, new[] { 1.0, 1.0, 1.0 },
                () => (double)(Aji()?.Temperament ?? PS150.Core.AjiTemperament.JustIntonation5Limit),
                v =>
                {
                    if (Aji() == null) return;
                    Aji().Temperament = (PS150.Core.AjiTemperament)(int)Math.Round(v);
                    _settings.LiveAjiTemperament = (int)Aji().Temperament;
                    ApplyLiveAjiAndSave(resetDetector: false);
                },
                defaultValue: 0.0);
            _fLiveAjiTemperament = _form.Add(pLiveAjiTemperament);

            var pLiveAjiTonic = Parameter.Number(
                "Ton", "", 0, 11, 0, new[] { 1.0, 1.0, 1.0 },
                () => Aji()?.FixedTonicPc ?? 0,
                v =>
                {
                    if (Aji() == null) return;
                    Aji().FixedTonicPc = (int)Math.Round(v);
                    _settings.LiveAjiFixedTonicPc = Aji().FixedTonicPc;
                    ApplyLiveAjiAndSave(resetDetector: false);
                },
                defaultValue: 0.0);
            _fLiveAjiTonic = _form.Add(pLiveAjiTonic);

            var pLiveAjiMinor = Parameter.Toggle(
                "Moll",
                () => Aji()?.FixedIsMinor ?? false,
                on =>
                {
                    if (Aji() == null) return;
                    Aji().FixedIsMinor = on;
                    _settings.LiveAjiFixedIsMinor = on;
                    ApplyLiveAjiAndSave(resetDetector: false);
                });
            _fLiveAjiMinor = _form.Add(pLiveAjiMinor);

            // ---- krok69: parametry AutoDetect - "ať se v tom teoretici můžou šťourat" ----
            var pLiveAjiWindow = Parameter.Number(
                "Okno", "s", 1.0, 60.0, 1, new[] { 0.5, 1.0, 5.0 },
                () => Aji()?.WindowSeconds ?? PS150.Core.AjiPlanner.WindowSeconds,
                v =>
                {
                    if (Aji() == null) return;
                    Aji().WindowSeconds = v;
                    _settings.LiveAjiWindowSeconds = v;
                    ApplyLiveAjiAndSave(resetDetector: true);
                },
                defaultValue: PS150.Core.AjiPlanner.WindowSeconds);
            _fLiveAjiWindow = _form.Add(pLiveAjiWindow);

            var pLiveAjiHop = Parameter.Number(
                "Krok", "s", 0.2, 10.0, 1, new[] { 0.1, 0.5, 2.0 },
                () => Aji()?.HopSeconds ?? PS150.Core.AjiPlanner.HopSeconds,
                v =>
                {
                    if (Aji() == null) return;
                    Aji().HopSeconds = v;
                    _settings.LiveAjiHopSeconds = v;
                    ApplyLiveAjiAndSave(resetDetector: true);
                },
                defaultValue: PS150.Core.AjiPlanner.HopSeconds);
            _fLiveAjiHop = _form.Add(pLiveAjiHop);

            var pLiveAjiMargin = Parameter.Number(
                "Prah", "", 0.0, 1.0, 2, new[] { 0.01, 0.05, 0.1 },
                () => Aji()?.SwitchMargin ?? PS150.Core.AjiPlanner.SwitchMargin,
                v =>
                {
                    if (Aji() == null) return;
                    Aji().SwitchMargin = v;
                    _settings.LiveAjiSwitchMargin = v;
                    ApplyLiveAjiAndSave(resetDetector: true);
                },
                defaultValue: PS150.Core.AjiPlanner.SwitchMargin);
            _fLiveAjiMargin = _form.Add(pLiveAjiMargin);

            var pLiveAjiMinHops = Parameter.Number(
                "MinKr", "", 1, 20, 0, new[] { 1.0, 1.0, 5.0 },
                () => Aji()?.MinSwitchHops ?? PS150.Core.AjiPlanner.MinSwitchHops,
                v =>
                {
                    if (Aji() == null) return;
                    Aji().MinSwitchHops = (int)Math.Round(v);
                    _settings.LiveAjiMinSwitchHops = Aji().MinSwitchHops;
                    ApplyLiveAjiAndSave(resetDetector: true);
                },
                defaultValue: PS150.Core.AjiPlanner.MinSwitchHops);
            _fLiveAjiMinHops = _form.Add(pLiveAjiMinHops);

            // ---- krok16/krok55: banka, rejstřík, zap/vyp - melodický řádek ----
            // Banka smí být jen NEBICÍ (DrumBankNumber vyřazen) - bicí má svůj vlastní
            // řádek kus níž, ať se živé hraní neplete melodii s bicí soupravou.
            var melBanks = TE.Banks.Where(b => b != DrumBankNumber).ToList();
            _selBank = melBanks.Count > 0 ? melBanks[0] : 1;
            var nums = TE.NumbersInBank(_selBank);
            _selNumber = nums.Count > 0 ? nums[0] : 0;

            var pBank = Parameter.Number(
                "Banka", "", 0, 999, 0, new[] { 1.0, 1.0, 10.0 },
                () => _selBank,
                v => SelectBank((int)Math.Round(v)),
                zeroPad: 3);
            pBank.Stepper = (cur, dir) => StepInList(melBanks, cur, dir);   // +/- procházejí jen melodické banky
            _fRegBank = _form.Add(pBank);

            var pNum = Parameter.Number(
                "Rej", "", 0, 99999, 0, new[] { 1.0, 1.0, 10.0 },   // krok17: až 99999 (čísla z SF2 bank, např. 8040)
                () => _selNumber,
                v => _selNumber = (int)Math.Round(v),
                zeroPad: 3);
            pNum.Stepper = (cur, dir) => StepInList(TE.NumbersInBank(_selBank), cur, dir);   // +/- další existující rejstřík
            pNum.OnTypedCommit = v => ToggleTypedRegister((int)Math.Round(v));               // "85 Enter" přepne rejstřík
            pNum.OnStepCommit = v => StepRegister(_selBank, (int)Math.Round(v));             // krok70: +/- přepne rovnou, bez Enter
            _fRegNumber = _form.Add(pNum);

            // ---- krok55: úplně stejná dvojice polí, ale nezávislá a jen pro bicí banku ----
            var drmBanks = TE.Banks.Where(b => b == DrumBankNumber).ToList();
            _selLiveDrmBank = drmBanks.Count > 0 ? drmBanks[0] : DrumBankNumber;
            var drmNums = TE.NumbersInBank(_selLiveDrmBank);
            _selLiveDrmNumber = drmNums.Count > 0 ? drmNums[0] : 0;

            var pDrmBank = Parameter.Number(
                "Banka", "", 0, 999, 0, new[] { 1.0, 1.0, 10.0 },
                () => _selLiveDrmBank,
                v => SelectDrmBank((int)Math.Round(v)),
                zeroPad: 3);
            pDrmBank.Stepper = (cur, dir) => StepInList(drmBanks, cur, dir);
            _fLiveDrmBank = _form.Add(pDrmBank);

            var pDrmNum = Parameter.Number(
                "Rej", "", 0, 99999, 0, new[] { 1.0, 1.0, 10.0 },
                () => _selLiveDrmNumber,
                v => _selLiveDrmNumber = (int)Math.Round(v),
                zeroPad: 3);
            pDrmNum.Stepper = (cur, dir) => StepInList(TE.NumbersInBank(_selLiveDrmBank), cur, dir);
            pDrmNum.OnTypedCommit = v => ToggleTypedDrmRegister((int)Math.Round(v));
            pDrmNum.OnStepCommit = v => StepRegister(_selLiveDrmBank, (int)Math.Round(v));   // krok70: +/- přepne rovnou, bez Enter
            _fLiveDrmNumber = _form.Add(pDrmNum);

            // ---- krok130: zkušební generátor signálu (klávesa G) - viz
            // TestSignalPlayer a RenderDashboard (řádek 7 v generátorovém
            // režimu). Pole míří přímo na _signalGenerator, ne na settings -
            // nastavení se zatím NEUKLÁDÁ mezi spuštěními (je to kalibrační
            // nástroj, ne přehrávač). ----
            var pGenWaveform = Parameter.Number(
                "Tvar", "", 0, 7, 0, new[] { 1.0, 1.0, 1.0 },
                () => (double)_signalGenerator.Waveform,
                v => _signalGenerator.Waveform = (TestWaveform)(int)Math.Round(v),
                defaultValue: 2.0);   // '*' vrátí na sinus
            _fGenWaveform = _form.Add(pGenWaveform);

            var pGenFreq = Parameter.Number(
                "Kmit", "Hz", 1.0, 20000.0, 1, new[] { 0.1, 1.0, 100.0 },
                () => _signalGenerator.FrequencyHz,
                v => _signalGenerator.FrequencyHz = v,
                defaultValue: 1000.0);
            _fGenFreq = _form.Add(pGenFreq);

            // krok133: na uživatelovo přání rozsah až 1000 % (= 10.0 = +20dB) -
            // záměrné přebuzení nad 0dBFS, k pozorování přetížení/klipování
            // na osciloskopu i na VU metru (viz TestSignalSampleProvider.Amplitude).
            var pGenAmpl = Parameter.Number(
                "Ampl", "%", 0, 1000, 0, new[] { 1.0, 10.0, 100.0 },
                () => _signalGenerator.Amplitude * 100.0,
                v => _signalGenerator.Amplitude = v / 100.0,
                defaultValue: 50.0);   // '*' vrátí na polovinu rozsahu (bezpečnější výchozí než naplno)
            _fGenAmpl = _form.Add(pGenAmpl);

            // krok130: u periodických tvarů stupně (-180..+180, fázový posuv P
            // vůči L), u šumů STEJNÉ pole jako ms zpoždění P vůči L (viz
            // TestSignalSampleProvider.PhaseOrDelay a RenderDashboard, kde se
            // podle aktuálního tvaru mění jen popisek/jednotka, ne rozsah pole).
            var pGenPhase = Parameter.Number(
                "Fáz", "", -180.0, 180.0, 1, new[] { 0.1, 1.0, 10.0 },
                () => _signalGenerator.PhaseOrDelay,
                v => _signalGenerator.PhaseOrDelay = v,
                showSign: true,
                defaultValue: 0.0);
            _fGenPhase = _form.Add(pGenPhase);

            var pGenPulseWidth = Parameter.Number(
                "Šíř", "ms", 0.0, 500.0, 1, new[] { 0.1, 1.0, 10.0 },
                () => _signalGenerator.PulseWidthMs,
                v => _signalGenerator.PulseWidthMs = v,
                defaultValue: 10.0);
            _fGenPulseWidth = _form.Add(pGenPulseWidth);

            // krok136: kam generátor posílá výstup - viz _fGenTarget výš a
            // LoopbackBridge.NetworkMuted. Zámerně JEN v generátorovém
            // režimu (ToggleGenerator při vypnutí vrací NetworkMuted zpátky
            // na false, ať normální přehrávání souboru/MIDI vždycky jde na
            // ESP32 beze změny).
            var pGenTarget = Parameter.Number(
                "Cíl", "", 0, 1, 0, new[] { 1.0, 1.0, 1.0 },
                () => _loopbackBridge.NetworkMuted ? 1.0 : 0.0,
                v => _loopbackBridge.NetworkMuted = v >= 0.5,
                defaultValue: 0.0);   // 0 = zvukovka i ESP32
            _fGenTarget = _form.Add(pGenTarget);

            // krok135: VÝHYBKA/SMĚROVÁNÍ SE Z GENERÁTORU ODSTRANILA - teď je to
            // vlastnost celé výstupní (síťové) trasy v LoopbackBridge
            // (NetworkOutputMode, natvrdo v kódu), platí tedy stejně pro
            // generátor i pro přehrávaný soubor i pro cokoliv jiného, co
            // Windows zrovna hraje. Jediná část té volby, co zůstává
            // zadávacím polem (ne natvrdo), je "Repro" níž - který kanál
            // (reprobednu) posíláme na JEDINÉ fyzicky dostupné ESP32, dokud
            // nemáme druhé (viz NetworkOutputMode.SplitBandsPerCabinet).
            var pCabinetChannel = Parameter.Number(
                "Repro", "", 0, 1, 0, new[] { 1.0, 1.0, 1.0 },
                () => (double)_loopbackBridge.CabinetChannel,
                v => _loopbackBridge.CabinetChannel = (int)Math.Round(v),
                defaultValue: 0.0);   // 0 = levý
            _fCabinetChannel = _form.Add(pCabinetChannel);

            // ---- krok77/78: zkušební pole pro náhled mixpultu - jen Fader/8 kanálových
            // polí jsou SKUTEČNÁ zadávací pole, označení vstupu/matrixu zůstává jen
            // zobrazovaný text (viz DrawMeterBar v RenderWidgetPreview), proto pro ně
            // žádný Parameter/FormField není. ----
            var pDemoFader = Parameter.Number(
                "Fader", "dB", -60, 10, 1, new[] { 0.1, 0.5, 1.0 },
                () => _demoFaderDb,
                v => _demoFaderDb = v,
                showSign: true,
                defaultValue: -6.0);
            _fDemoFader = _form.Add(pDemoFader);

            // ---- krok92/106: napojení na skutečný MonoChannel (AudioPlayer/
            // GmPianoMidiPlayer.LeftChannelStrip - krok88/104, App.OrganEngine.
            // LiveChannel při živém hraní - krok105). Tohle je LEVÝ kanál - PRAVÝ
            // má svou vlastní, NEZÁVISLOU sadu polí níž (_fDemoMixerFieldsR), na
            // uživatelovo výslovné přání "opravdu dva mono, na zkoušení,
            // ukazování a vývoj" (krok106) - dřív jeden řádek nastavoval L i P
            // najednou, teď každý kanál svoje. Dokud nehraje žádný stereo zdroj
            // ani živé hraní, je ActiveLeft null - pole se pak chovají jako dřív,
            // jen si pamatují poslední zadanou hodnotu (_demoMixerField). ----

            var pGain = Parameter.Number(
                "Gain", "dB", MonoChannel.MinGainDb, MonoChannel.MaxGainDb, 0, new[] { 1.0, 1.0, 5.0 },
                () => ActiveLeft?.GainDb ?? _demoMixerField[0],
                v =>
                {
                    _demoMixerField[0] = v;
                    if (ActiveLeft != null) ActiveLeft.GainDb = v;
                },
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFields[0] = _form.Add(pGain);

            // krok78/92: Pan zůstává ČISTĚ KOSMETICKÝ - u dvou nezávislých MonoChannel
            // (levý/pravý kanál zpracovávané zvlášť, viz StereoMonoChannelSampleProvider)
            // panorama nedává smysl, to patří jen tam, kde se JEDEN mono signál
            // rozhoduje, jak moc jít doleva/doprava (MonoToStereoChannel). Hodnota se
            // nikam dál neposílá.
            var pPan = Parameter.Number(
                "Pan", "", -99, 99, 0, new[] { 1.0, 1.0, 10.0 },
                () => _demoMixerField[1],
                v => _demoMixerField[1] = v,
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFields[1] = _form.Add(pPan);

            var pGate = Parameter.Number(
                "Gate", "dB", -120, 0, 0, new[] { 1.0, 1.0, 10.0 },
                () => ActiveLeft?.GateThresholdDb ?? _demoMixerField[2],
                v =>
                {
                    _demoMixerField[2] = v;
                    if (ActiveLeft != null) ActiveLeft.GateThresholdDb = v;
                },
                showSign: true,
                defaultValue: -120.0);   // '*' vrátí na vypnuto
            _fDemoMixerFields[2] = _form.Add(pGate);

            var pComp = Parameter.Number(
                "Comp", "dB", -40, 0, 0, new[] { 1.0, 1.0, 10.0 },
                () => ActiveLeft?.CompThresholdDb ?? _demoMixerField[3],
                v =>
                {
                    _demoMixerField[3] = v;
                    if (ActiveLeft != null) ActiveLeft.CompThresholdDb = v;
                },
                showSign: true,
                defaultValue: 0.0);   // '*' vrátí na vypnuto
            _fDemoMixerFields[3] = _form.Add(pComp);

            var pHpf = Parameter.Number(
                "HPF", "Hz", 0, MonoChannel.MaxHpfCutoffHz, 0, new[] { 1.0, 5.0, 20.0 },
                () => ActiveLeft?.HpfCutoffHz ?? _demoMixerField[4],
                v =>
                {
                    _demoMixerField[4] = v;
                    if (ActiveLeft != null) ActiveLeft.HpfCutoffHz = v;
                },
                showSign: false,
                defaultValue: 0.0);   // '*' vrátí na vypnuto (0 = beze změny, viz MonoChannel.HpfCutoffHz)
            _fDemoMixerFields[4] = _form.Add(pHpf);

            var pEqGain = Parameter.Number(
                "E.Ga", "dB", MonoChannel.MinEqGainDb, MonoChannel.MaxEqGainDb, 0, new[] { 1.0, 1.0, 5.0 },
                () => ActiveLeft?.EqGainDb ?? _demoMixerField[5],
                v =>
                {
                    _demoMixerField[5] = v;
                    if (ActiveLeft != null) ActiveLeft.EqGainDb = v;
                },
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFields[5] = _form.Add(pEqGain);

            var pEqQ = Parameter.Number(
                "E.Q", "", 0.1, 10.0, 1, new[] { 0.1, 0.1, 1.0 },
                () => ActiveLeft?.EqQ ?? _demoMixerField[6],
                v =>
                {
                    _demoMixerField[6] = v;
                    if (ActiveLeft != null) ActiveLeft.EqQ = v;
                },
                showSign: false,
                defaultValue: 1.0);
            _fDemoMixerFields[6] = _form.Add(pEqQ);

            // krok93: na uživatelovo přání se E.Fr teď ZADÁVÁ i ZOBRAZUJE rovnou
            // v kiloherzích s tečkou (0,02-20,00k) - ne v Hz jako dřív. Parameter
            // tedy ukládá hodnotu v kHz, s MonoChannel.EqFreqHz (ten je pořád v Hz)
            // se vždy jen při čtení/zápisu přepočítává (*1000/÷1000). Je to o
            // trochu širší pole (viz 6, ne 4, v RenderWidgetPreview), ale díky tomu
            // je i při psaní jasné, že "1.50" znamená 1500Hz, ne 1,5Hz.
            var pEqFreq = Parameter.Number(
                "E.Fr", "k", MonoChannel.MinEqFreqHz / 1000.0, MonoChannel.MaxEqFreqHz / 1000.0, 2, new[] { 0.01, 0.1, 1.0 },
                () => (ActiveLeft?.EqFreqHz ?? _demoMixerField[7]) / 1000.0,
                v =>
                {
                    double hz = v * 1000.0;
                    _demoMixerField[7] = hz;
                    if (ActiveLeft != null) ActiveLeft.EqFreqHz = hz;
                },
                showSign: false,
                defaultValue: 1.0);   // 1,0k = 1000Hz, výchozí střed pásma MonoChannel.EqFreqHz
            _fDemoMixerFields[7] = _form.Add(pEqFreq);

            // ---- krok106: DRUHÝ, nezávislý mixpultový pás - PRAVÝ kanál
            // (ActiveRight). Úplně stejná pole/meze jako u levého výš, jen jiný
            // zdroj. Při živém hraní ActiveLeft i ActiveRight míří na STEJNOU
            // instanci (App.OrganEngine.LiveChannel - je to jeden mono kanál),
            // takže obě sady polí v živém režimu ukazují/mění to samé (správně -
            // je to fyzicky jeden kanál, jen zobrazený dvakrát). Při přehrávání
            // souboru jde o dvě SKUTEČNĚ nezávislé instance. ----
            var pGainR = Parameter.Number(
                "Gain", "dB", MonoChannel.MinGainDb, MonoChannel.MaxGainDb, 0, new[] { 1.0, 1.0, 5.0 },
                () => ActiveRight?.GainDb ?? _demoMixerFieldR[0],
                v =>
                {
                    _demoMixerFieldR[0] = v;
                    if (ActiveRight != null) ActiveRight.GainDb = v;
                },
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFieldsR[0] = _form.Add(pGainR);

            var pPanR = Parameter.Number(
                "Pan", "", -99, 99, 0, new[] { 1.0, 1.0, 10.0 },
                () => _demoMixerFieldR[1],
                v => _demoMixerFieldR[1] = v,
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFieldsR[1] = _form.Add(pPanR);

            var pGateR = Parameter.Number(
                "Gate", "dB", -120, 0, 0, new[] { 1.0, 1.0, 10.0 },
                () => ActiveRight?.GateThresholdDb ?? _demoMixerFieldR[2],
                v =>
                {
                    _demoMixerFieldR[2] = v;
                    if (ActiveRight != null) ActiveRight.GateThresholdDb = v;
                },
                showSign: true,
                defaultValue: -120.0);
            _fDemoMixerFieldsR[2] = _form.Add(pGateR);

            var pCompR = Parameter.Number(
                "Comp", "dB", -40, 0, 0, new[] { 1.0, 1.0, 10.0 },
                () => ActiveRight?.CompThresholdDb ?? _demoMixerFieldR[3],
                v =>
                {
                    _demoMixerFieldR[3] = v;
                    if (ActiveRight != null) ActiveRight.CompThresholdDb = v;
                },
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFieldsR[3] = _form.Add(pCompR);

            var pHpfR = Parameter.Number(
                "HPF", "Hz", 0, MonoChannel.MaxHpfCutoffHz, 0, new[] { 1.0, 5.0, 20.0 },
                () => ActiveRight?.HpfCutoffHz ?? _demoMixerFieldR[4],
                v =>
                {
                    _demoMixerFieldR[4] = v;
                    if (ActiveRight != null) ActiveRight.HpfCutoffHz = v;
                },
                showSign: false,
                defaultValue: 0.0);
            _fDemoMixerFieldsR[4] = _form.Add(pHpfR);

            var pEqGainR = Parameter.Number(
                "E.Ga", "dB", MonoChannel.MinEqGainDb, MonoChannel.MaxEqGainDb, 0, new[] { 1.0, 1.0, 5.0 },
                () => ActiveRight?.EqGainDb ?? _demoMixerFieldR[5],
                v =>
                {
                    _demoMixerFieldR[5] = v;
                    if (ActiveRight != null) ActiveRight.EqGainDb = v;
                },
                showSign: true,
                defaultValue: 0.0);
            _fDemoMixerFieldsR[5] = _form.Add(pEqGainR);

            var pEqQR = Parameter.Number(
                "E.Q", "", 0.1, 10.0, 1, new[] { 0.1, 0.1, 1.0 },
                () => ActiveRight?.EqQ ?? _demoMixerFieldR[6],
                v =>
                {
                    _demoMixerFieldR[6] = v;
                    if (ActiveRight != null) ActiveRight.EqQ = v;
                },
                showSign: false,
                defaultValue: 1.0);
            _fDemoMixerFieldsR[6] = _form.Add(pEqQR);

            var pEqFreqR = Parameter.Number(
                "E.Fr", "k", MonoChannel.MinEqFreqHz / 1000.0, MonoChannel.MaxEqFreqHz / 1000.0, 2, new[] { 0.01, 0.1, 1.0 },
                () => (ActiveRight?.EqFreqHz ?? _demoMixerFieldR[7]) / 1000.0,
                v =>
                {
                    double hz = v * 1000.0;
                    _demoMixerFieldR[7] = hz;
                    if (ActiveRight != null) ActiveRight.EqFreqHz = hz;
                },
                showSign: false,
                defaultValue: 1.0);
            _fDemoMixerFieldsR[7] = _form.Add(pEqFreqR);

            // krok106: druhý, nezávislý demo-fader (čistě kosmetický, stejně jako
            // _fDemoFader u levého kanálu - viz komentář o kousek výš) - jen aby
            // obě strany měly vizuálně stejnou krabici.
            var pDemoFaderR = Parameter.Number(
                "Fader", "dB", -60, 10, 1, new[] { 0.1, 0.5, 1.0 },
                () => _demoFaderDbR,
                v => _demoFaderDbR = v,
                showSign: true,
                defaultValue: -6.0);
            _fDemoFaderR = _form.Add(pDemoFaderR);

            // ---- krok79/80: 32 tercie-oktávových (velká tercie, C♯/F/A) pásem
            // ekvalizéru - skutečná zadávací pole ±12dB na pásmo, kmitočet/název tónu
            // u každého pásma zůstává jen zobrazovaný text (viz NoteName/FormatFreqCompact
            // v RenderEqBands).
            // krok89: pole teď NEJSOU jen náhled - při přehrávání normálního
            // (ne .mid) stereo souboru existuje v AudioPlayer skutečný 32pásmový
            // ekvalizér na KAŽDÉM kanálu zvlášť (LeftEq32/RightEq32 - viz
            // PS150.Core.Mixers.StereoMonoChannelSampleProvider). Mono formulář
            // je zamýšlený jako "společné" ovládání obou stran najednou - nastaví
            // tedy stejný zisk na levý i pravý kanál (ve skutečném zvuku i
            // v zobrazených hodnotách stereo formuláře níž). Pokud právě nehraje
            // stereo soubor (nic nehraje, nebo hraje .mid přes GmPianoMidiPlayer -
            // to je úplně jiný přehrávací stroj, NEprochází přes AudioPlayer/
            // MonoChannel vůbec), LeftEq32/RightEq32 jsou null a pole se dál dají
            // nastavovat, jen to zatím nic neslyšitelně nemění. ----
            for (int i = 0; i < EqBandCount; i++)
            {
                int idx = i;   // zachytit pro lambdu (jinak by všechna pole sdílela poslední i)
                var pBand = Parameter.Number(
                    $"Eq{EqBandFreqHz[idx]:0.#}Hz", "dB", -12, 12, 1, new[] { 0.1, 0.5, 1.0 },
                    () => _eqBandGainDb[idx],
                    v =>
                    {
                        _eqBandGainDb[idx] = v;
                        _eqBandGainDbL[idx] = v;
                        _eqBandGainDbR[idx] = v;
                        ActiveLeftEq32?.SetBandGainDb(idx, v);
                        ActiveRightEq32?.SetBandGainDb(idx, v);
                    },
                    showSign: true,
                    defaultValue: 0.0);
                _fEqBandGain[idx] = _form.Add(pBand);
            }

            // ---- krok83: stereo verze - 32 pásem pro levý kanál + 32 pro pravý,
            // nezávislé na mono verzi výš (viz RenderEqBandsStereo).
            // krok89: tahle dvě pole jsou NEZÁVISLÉ jemné doladění - přepíšou
            // jen svůj kanál (ten druhý zůstane beze změny), takže se dá mono
            // formulářem nastavit obě strany stejně a pak tady doladit rozdíl. ----
            for (int i = 0; i < EqBandCount; i++)
            {
                int idx = i;
                var pBandL = Parameter.Number(
                    $"EqL{EqBandFreqHz[idx]:0.#}Hz", "dB", -12, 12, 1, new[] { 0.1, 0.5, 1.0 },
                    () => _eqBandGainDbL[idx],
                    v =>
                    {
                        _eqBandGainDbL[idx] = v;
                        ActiveLeftEq32?.SetBandGainDb(idx, v);
                    },
                    showSign: true,
                    defaultValue: 0.0);
                _fEqBandGainL[idx] = _form.Add(pBandL);

                var pBandR = Parameter.Number(
                    $"EqR{EqBandFreqHz[idx]:0.#}Hz", "dB", -12, 12, 1, new[] { 0.1, 0.5, 1.0 },
                    () => _eqBandGainDbR[idx],
                    v =>
                    {
                        _eqBandGainDbR[idx] = v;
                        ActiveRightEq32?.SetBandGainDb(idx, v);
                    },
                    showSign: true,
                    defaultValue: 0.0);
                _fEqBandGainR[idx] = _form.Add(pBandR);
            }
        }

        /// <summary>
        /// krok16: jen aktualizuje ukazatel (vybraná banka/výchozí číslo rejstříku v ní) -
        /// BEZ VEDLEJŠÍHO EFEKTU na živé hraní. Používá ToggleTypedRegister při skoku do
        /// jiné banky (tam se o zapnutí rejstříku stará hned potom explicitně
        /// ToggleMelodicRegister - měkké odeznění staré banky, viz tamní komentář).
        /// </summary>
        private void SetSelectedBankPointer(int bank)
        {
            _selBank = bank;
            var nums = TE.NumbersInBank(bank);
            if (nums.Count > 0 && !nums.Contains(_selNumber)) _selNumber = nums[0];
        }

        /// <summary>
        /// krok16/66: změna melodické banky přes pole Banka (šipky i přímé zadání čísla).
        /// Na rozdíl od zadání REJSTŘÍKU (Enter v poli Rej, viz ToggleTypedRegister) se
        /// tohle chová jako tvrdé přepnutí kombinace na varhanách: stará banka se
        /// OKAMŽITĚ umlčí BEZ DOZVUKU (u OPL3 by dozvuk napříč bankami navíc zněl
        /// otřesně) a rovnou se zkusí zapnout STEJNÉ číslo rejstříku v nové bance, pokud
        /// tam existuje - typicky tedy zůstane "klavír" klavírem, jen z jiné banky, beze
        /// změny čísla v poli Rej. Když tam neexistuje, nová banka zůstane prostě tichá,
        /// dokud se nezadá platné číslo.
        /// </summary>
        private void SelectBank(int bank)
        {
            SetSelectedBankPointer(bank);

            var id = new RegisterId(_selBank, _selNumber);
            RegisterId? newId = TE.RegisterExists(id) ? id : null;

            App.OrganEngine?.HardSwitchMelodicBank(newId, DrumBankNumber);
        }

        /// <summary>krok55: totéž pro bicí banku (dnes jen jedna, ale jednou jich může být víc).</summary>
        private void SelectDrmBank(int bank)
        {
            _selLiveDrmBank = bank;
            var nums = TE.NumbersInBank(bank);
            if (nums.Count > 0 && !nums.Contains(_selLiveDrmNumber)) _selLiveDrmNumber = nums[0];
        }

        /// <summary>krok16: další (dir=+1) nebo předchozí (dir=-1) hodnota ze seřazeného seznamu; na kraji zůstane.</summary>
        private static double StepInList(IReadOnlyList<int> list, double current, int dir)
        {
            if (list.Count == 0) return current;
            if (dir > 0)
            {
                foreach (int x in list) if (x > current) return x;
            }
            else
            {
                for (int i = list.Count - 1; i >= 0; i--) if (list[i] < current) return list[i];
            }
            return current;
        }

        /// <summary>
        /// krok16: číslo zadané ručně + Enter přepne rejstřík. Když číslo v aktuální bance neexistuje,
        /// ale existuje v jiné, přepne se i banka (zpětná kompatibilita se starým zadáním jen čísla).
        /// </summary>
        private void ToggleTypedRegister(int number)
        {
            var id = new RegisterId(_selBank, number);
            if (!TE.RegisterExists(id))
            {
                bool found = false;
                foreach (int b in TE.Banks)
                {
                    if (b == DrumBankNumber) continue;   // krok55: melodické pole nepřeskakuje do bicí banky
                    // krok66: tady jen ukazatel (SetSelectedBankPointer), NE SelectBank -
                    // o zapnutí se vzápětí postará ToggleMelodicRegister (měkké odeznění).
                    if (TE.RegisterExists(new RegisterId(b, number))) { SetSelectedBankPointer(b); _selNumber = number; found = true; break; }
                }
                if (!found) return;
                id = new RegisterId(_selBank, number);
            }
            // krok60: tutti/kombinování víc rejstříků zůstává, ale jen v rámci JEDNÉ
            // banky - přepnutím na jinou banku se ty předchozí (z jiné banky) samy
            // vypnou, ať nehraje melodie zbytečně napříč Organ/SF2/OPL3 najednou.
            // Bicí (DrumBankNumber) se tímhle vůbec neřeší - Bic: řádek dál funguje
            // nezávisle (ToggleTypedDrmRegister).
            App.OrganEngine?.ToggleMelodicRegister(id, DrumBankNumber);
        }

        /// <summary>krok55: obdoba ToggleTypedRegister, ale jen pro bicí banku/pole - nemá kam "přeskakovat",
        /// bicích bank je zatím jen jedna.</summary>
        private void ToggleTypedDrmRegister(int number)
        {
            var id = new RegisterId(_selLiveDrmBank, number);
            if (!TE.RegisterExists(id)) return;
            App.OrganEngine?.ToggleRegister(id);
        }

        /// <summary>
        /// krok70: +/- (i kolečko) na poli Rej - ať melodickém, ať bicím - přepne rejstřík
        /// OKAMŽITĚ, bez čekání na Enter: stará banka/rejstřík se vypne a nový se rovnou
        /// zapne (viz AudioEngine.StepRegisterInBank), takže jde rychle "proklikat" celou
        /// banku jedním prstem. Na rozdíl od ToggleTypedRegister/ToggleTypedDrmRegister
        /// (Enter po ručně vypsaném čísle) se tu NEkombinuje/netuttuje - vždycky hraje
        /// nejvýš jeden rejstřík z právě prohledávané banky.
        /// </summary>
        private void StepRegister(int bank, int number)
        {
            var id = new RegisterId(bank, number);
            if (!TE.RegisterExists(id)) return;
            App.OrganEngine?.StepRegisterInBank(id);
        }

        /// <summary>ZMĚNA: Shift = hrubý krok, Ctrl = jemný, jinak normální (klávesy +/- i kolečko).</summary>
        private static StepSize CurrentStepSize()
        {
            var m = Keyboard.Modifiers;
            if ((m & ModifierKeys.Shift) != 0) return StepSize.Coarse;
            if ((m & ModifierKeys.Control) != 0) return StepSize.Fine;
            return StepSize.Normal;
        }

        /// <summary>Klávesy, jejichž znak patří do textového pole (doručí ho TextInput, ne HandleInput).</summary>
        private static bool IsFieldCharKey(Key key)
        {
            return (key >= Key.D0 && key <= Key.D9)
                || (key >= Key.NumPad0 && key <= Key.NumPad9)
                || key == Key.OemPlus || key == Key.OemMinus
                || key == Key.Add || key == Key.Subtract
                || key == Key.OemPeriod || key == Key.OemComma || key == Key.Decimal
                || key == Key.Multiply;
        }

        /// <summary>Doručuje napsané znaky do zaostřeného textového pole.</summary>
        private void Window_TextInput(object sender, TextCompositionEventArgs e)
        {
            if (!_form.HasFocus) return;

            foreach (char c in e.Text)
            {
                _form.HandleChar(c, CurrentStepSize());
            }

            e.Handled = true;
            RenderDashboard();
        }

        private bool EnsureRows(int desiredRows)
        {
            // krok79: horní mez zvednuta z 60 na 200 - samotný 31pásmový ekvalizér
            // (viz WidgetPreviewRows) teď potřebuje přes 50 řádků i bez varhanního
            // panelu/notové osnovy, takže 60 už nestačilo (obsah by se tiše
            // oříznul). 200 dává slušnou rezervu i do budoucna.
            desiredRows = Math.Clamp(desiredRows, HeaderRows, 200);
            if (desiredRows == _lastDesiredRows) return false;
            _lastDesiredRows = desiredRows;

            _grid.SetRows(desiredRows);
            RootCanvas.Width = _grid.Cols * _grid.CellWidth;
            RootCanvas.Height = _grid.Rows * _grid.CellHeight;
            return true;
        }

        private void RenderDashboard()
        {
            string currentFile = _navigator.CurrentFile ?? "No file loaded";
            string fileName = Path.GetFileName(currentFile);
            string folderPath = Path.GetDirectoryName(currentFile) ?? "";
            string fullPath = string.IsNullOrEmpty(folderPath) ? currentFile : $"{folderPath}\\{fileName}";

            bool isActuallyPlaying = IsActuallyPlaying;

            // ============ Řádek 0: titulek okna + transportní tlačítka + [_] [X] ============
            // (souřadnice tlačítek viz AddTransportButtons a Window_MouseLeftButtonDown)
            // NOVÉ: barva titulku podle toho, zda je okno aktivní (světle modrá),
            // nebo neaktivní (šedá).
            ConsoleColor titleBg = _windowActive ? ConsoleColor.Cyan : ConsoleColor.DarkGray;
            ConsoleColor titleFg = _windowActive ? ConsoleColor.Black : ConsoleColor.Gray;
            ConsoleColor btnFg = _windowActive ? ConsoleColor.DarkBlue : ConsoleColor.Gray;

            _grid.SetCursorPosition(0, 0);
            _grid.BackgroundColor = titleBg;
            _grid.ForegroundColor = titleFg;
            _grid.Write(" ♪♫ PS150 Player".PadRight(TransportCol));

            _grid.ForegroundColor = btnFg;
            _grid.Write("[<<]");
            _grid.Write(" ");

            if (!_isPaused && isActuallyPlaying)
            {
                _grid.BackgroundColor = ConsoleColor.Green;
                _grid.ForegroundColor = ConsoleColor.Black;
                _grid.Write("[►]");
            }
            else
            {
                _grid.ForegroundColor = btnFg;
                _grid.Write("[►]");
            }
            _grid.BackgroundColor = titleBg;
            _grid.Write(" ");

            if (_isPaused || !isActuallyPlaying)
            {
                _grid.BackgroundColor = ConsoleColor.DarkRed;
                _grid.ForegroundColor = ConsoleColor.White;
                _grid.Write("[▄]");
            }
            else
            {
                _grid.ForegroundColor = btnFg;
                _grid.Write("[▄]");
            }
            _grid.BackgroundColor = titleBg;

            _grid.ForegroundColor = btnFg;
            _grid.Write(" [>>]");

            // zbytek titulku modrý až k tlačítkům [_] [X] na pravém okraji
            _grid.ForegroundColor = titleFg;
            _grid.Write(new string(' ', Math.Max(0, Cols - 9 - _grid.CursorX)));
            _grid.Write(" ");
            _grid.ForegroundColor = btnFg;
            _grid.Write("[_]");
            _grid.Write(" ");
            _grid.BackgroundColor = ConsoleColor.DarkRed;
            _grid.ForegroundColor = ConsoleColor.White;
            _grid.Write("[X]");
            _grid.BackgroundColor = titleBg;
            _grid.Write(" ");
            _grid.ResetColor();
            _grid.WriteLine();

            // ============ Řádek 1: cesta a jméno souboru na jednom řádku ============
            // Když se nevejde, zkrátí se začátek cesty (jméno souboru zůstane celé).
            string shown = fullPath;
            int maxLen = Cols - 2;
            if (shown.Length > maxLen)
            {
                shown = "..." + shown.Substring(shown.Length - (maxLen - 3));
            }

            int slash = shown.LastIndexOf('\\');
            string dirPart = slash >= 0 ? shown.Substring(0, slash + 1) : "";
            string namePart = slash >= 0 ? shown.Substring(slash + 1) : shown;

            _grid.SetCursorPosition(0, 1);
            _grid.ForegroundColor = ConsoleColor.Gray;
            _grid.Write(" " + dirPart);
            _grid.ForegroundColor = ConsoleColor.White;
            _grid.Write(namePart);
            _grid.ResetColor();
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            // ============ Řádky 2-5: VU metry L a P, rámované legendou (krok73/74) ============
            // krok72: mocninná (log/exp) stupnice místo dřívější lineární, segmenty
            // kreslené barvou POZADÍ (mezera), ne znakem - viz AudioMeter.RenderMeterCells.
            // krok73: "formulářový" styl - nahoře a dole stejná legenda
            // (MeterBoxTop/MeterBoxBottom), žádný text vlevo/vpravo od pruhu - značka
            // kanálu (L/P) i hodnota v dB jsou napsané PŘÍMO přes segmenty uvnitř
            // pruhu (viz DrawMeterBar). Dva pruhy vedle sebe bez mezery, přesně jako
            // ve skici - při šířce 40 na metr se dva vejdou vedle sebe s rezervou.
            // krok74: mezi horní legendu a pruh přibyl nápovědný řádek s dB stupnicí
            // (MeterBoxTicks) - čistě dekorativní, bez nároku na přesné zarovnání na
            // hranice segmentů (ty jsou dané mocninnou křivkou, ne touhle stupnicí).
            // krok78: žádná mezera úplně vlevo (ať rámeček začíná na sloupci 0) -
            // mezera se místo toho přesunula MEZI kanály L a P, ať se text
            // "-120dBP" rozdělí na čitelné "-120dB P". Jen u tohohle jednoduchého
            // stereo VU metru - u spektrálního analyzéru/mixpultu se mezera
            // nevejde (přesně na těsno, viz RenderWidgetPreview).
            _grid.SetCursorPosition(0, 2);
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(StereoMeterBoxTop + " " + StereoMeterBoxTop);
            _grid.ResetColor();
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            _grid.SetCursorPosition(0, 3);
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(StereoMeterBoxTicks + " " + StereoMeterBoxTicks);
            _grid.ResetColor();
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            _grid.SetCursorPosition(0, 4);
            {
                // krok122: -80..+10dB (dřív -80..0dB), width 50 (dřív 40) -
                // viz StereoMeterBoxTop/Ticks/Bottom výš a AudioMeter.LinearToDecibels.
                // hotDb=0.0 (dřív výchozích -5.0) - do červena teprve nad 0dB.
                const int meterWidth = 50;

                _grid.ResetColor();
                DrawMeterBar(_leftDb, meterWidth, "L", maxDb: 10.0, hotDb: 0.0);
                _grid.BackgroundColor = ConsoleColor.Black;
                _grid.Write(" ");
                DrawMeterBar(_rightDb, meterWidth, "P", maxDb: 10.0, hotDb: 0.0);
                _grid.ResetColor();
            }
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            _grid.SetCursorPosition(0, 5);
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(StereoMeterBoxBottom + " " + StereoMeterBoxBottom);
            _grid.ResetColor();
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            // ============ Řádek 6: "MIDI (engine), kanálů: N" (jen u .mid souborů) ============
            // krok46: dřív byl tohle "else" větev řádku 2 (VU metry/MIDI info
            // se vzájemně vylučovaly na jednom řádku) - teď má každý svůj
            // vlastní řádek, ať je vidět obojí najednou.
            _grid.SetCursorPosition(0, 6);
            if (_isMidiMode)
            {
                int channelCount;
                lock (_midiNotesLock) { channelCount = _midiUsedChannels.Length; }

                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.Write($" MIDI ({_midiPlayer.OutputDescription}), kanálů: {channelCount}");   // krok20: skutečný zdroj zvuku
                _grid.ResetColor();
            }
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();

            // ============ Řádek 7: čas, textová pole (hlasitost, bicí, ladění, AJI), stav ============
            // Pole [ ] jsou ovladatelná myší (klik, kolečko), Tab, +/- a zadáním
            // čísla - viz FieldForm v Core. Každé pole se při vykreslení ohlásí
            // formuláři (Place), aby věděl, kam kliknout.
            TimeSpan current = _isMidiMode ? _midiPlayer.CurrentTime : _audioPlayer.CurrentTime;
            TimeSpan total = _isMidiMode ? _midiPlayer.TotalTime : _audioPlayer.TotalTime;
            string timeStr = $"{current:mm\\:ss}/{total:mm\\:ss}";

            _form.BeginFrame();
            _grid.SetCursorPosition(0, 7);
            _grid.ResetColor();

            void Segment(string text, ConsoleColor color)
            {
                _grid.ForegroundColor = color;
                _grid.Write(text);
            }

            void WriteField(FormField field, string label, string suffix)
            {
                _grid.ResetColor();
                Segment(label, ConsoleColor.Cyan);

                // krok119: natvrdo zapsaná "3" tady neodpovídala skutečnému
                // řádku mřížky (SetCursorPosition výš nastavuje CursorY na 7) -
                // Place tak hlásil formuláři jiný řádek, než na jakém se pole
                // doopravdy kreslilo. Click/Wheel počítají řádek z reálné
                // pixelové pozice myši (_grid.CursorY v době vykreslení), takže
                // HitTest nikdy nenašel shodu - myš se sem proto vůbec netrefila,
                // fungoval jen Tab (ten jede podle pořadí polí, ne podle Row/Col).
                _form.Place(field, _grid.CursorY, _grid.CursorX, FieldForm.FieldWidth(field.Parameter));

                switch (_form.StyleOf(field))
                {
                    case FieldStyle.Focused:
                        _grid.BackgroundColor = ConsoleColor.Cyan;
                        _grid.ForegroundColor = ConsoleColor.Black;
                        break;
                    case FieldStyle.Editing:
                        _grid.BackgroundColor = ConsoleColor.Yellow;
                        _grid.ForegroundColor = ConsoleColor.Black;
                        break;
                    case FieldStyle.Error:
                        _grid.BackgroundColor = ConsoleColor.DarkRed;
                        _grid.ForegroundColor = ConsoleColor.White;
                        break;
                    default:
                        _grid.BackgroundColor = ConsoleColor.DarkBlue;
                        _grid.ForegroundColor = ConsoleColor.White;
                        break;
                }

                _grid.Write(_form.Display(field));
                _grid.ResetColor();
                Segment(suffix, ConsoleColor.Cyan);
            }

            if (_generatorActive)
            {
                // krok130: generátorový režim nahrazuje celou "souborovou" část
                // řádku 7 (čas/Vol/Bicí/T/A4/AJI/MidB...) - výstup (Vystup:/
                // Metr:) a chybová/nápovědní část dole zůstávají společné,
                // viz konec metody.
                Segment(" GENERÁTOR  ", ConsoleColor.Magenta);
                WriteField(_fGenWaveform, "Tvar", "");
                Segment(GeneratorWaveformAbbrev(_signalGenerator.Waveform) + "  ", ConsoleColor.Yellow);
                WriteField(_fGenFreq, "Kmit ", "Hz  ");
                WriteField(_fGenAmpl, "Ampl ", "%  ");

                bool isNoiseWave = _signalGenerator.Waveform == TestWaveform.PinkNoise
                    || _signalGenerator.Waveform == TestWaveform.WhiteNoise;
                WriteField(_fGenPhase, isNoiseWave ? "Zpožd " : "Fáz ", isNoiseWave ? "ms  " : "°  ");

                if (_signalGenerator.Waveform == TestWaveform.Pulse)
                {
                    WriteField(_fGenPulseWidth, "Šíř ", "ms  ");
                }

                WriteField(_fGenTarget, "Cíl ", "");
                Segment((_loopbackBridge.NetworkMuted ? "Jen zvukovka" : "Zvukovka+ESP32") + "  ", ConsoleColor.Yellow);

                Segment("G=vypnout  ", ConsoleColor.DarkGray);
            }
            else
            {
                Segment($" {timeStr}  ", ConsoleColor.Cyan);
                WriteField(_fVolume, "Vol ", "%  ");

                if (_isMidiMode)
                {
                    WriteField(_fDrums, "Bicí ", "  ");
                }

                // krok29: pole "Lad" zrušeno - T a A4 se zobrazují vždy.
                // krok38: na přání zkráceno "T " -> "T" a "st  " -> "  " (ušetří
                // místo na řádku stavového řádku, kam se teď vejde i DrmR).
                // krok71: přepočet na centy (žlutý "+800,0c") úplně zrušen - na
                // formulář 121 znaků se s ním nevešel bicí rejstřík (DrmR).
                WriteField(_fTranspose, "T", "  ");
                WriteField(_fA4, "A4 ", "Hz  ");

                WriteField(_fAji, "AJI ", "  ");

                if (_isMidiMode)
                {
                    WriteField(_fMidiBank, "MidB ", "  ");   // krok28: banka/engine pro .mid (netbicí kanály) - nezávislá na živém hraní
                    WriteField(_fMelodicRegister, "UniR ", "  ");   // krok31: univerzální tónový rejstřík (0 = skutečné nástroje ze souboru)
                    WriteField(_fDrumBank, "DrmB ", "  ");   // krok30: totéž, jen pro kanál D10 (bicí)
                    WriteField(_fDrumRegister, "DrmR ", "  ");   // krok37: bicí sada/kit (0 = skutečná sada ze souboru)
                }

                if (_isMidiMode && _midiPlayer.AjiEnabled)
                {
                    string ajiText = _midiPlayer.AjiAvailable
                        ? $"{PS150.Core.AjiPlanner.TemperamentLabel}: {_midiPlayer.AjiStatusText}"
                        : "bez analyzy";
                    Segment(ajiText + "  ", ConsoleColor.Cyan);
                }
            }

            // NOVÉ: vždy viditelný stavový text, kam zvuk skutečně jde - dřív
            // se nic nepsalo, pokud zrovna nehrálo na síť (ticho v tomhle
            // místě řádku vypadalo jako prázdné/nedodělané).
            //
            // ZMĚNA: tenhle přehrávač sám na ESP neposílá (viz komentář u
            // OnReceiverChanged) - "ESP32" tu znamená, že _loopbackBridge
            // právě ESP32 vidí na síti a zachytává/posílá tam VŠECHNO
            // (včetně tohohle přehrávače a GM banky), ne jen zvuk z tohohle
            // okna.
            ReceiverInfo? receiver = _receiverWatcher?.Current;
            if (receiver != null)
            {
                Segment($"Vystup: ESP32 {receiver.LatencyMs}ms  ", ConsoleColor.Green);
                // NOVÉ: kolikátou časovou značku už jsme poslali - jen pro
                // ověření, že _timeSyncMaster vůbec běží a vysílá (přesný
                // odhad posunu je vidět v sériovém logu ESP32, řádky "TIMESYNC").
                Segment($"Sync #{_timeSyncMaster.LastSentSequence}  ", ConsoleColor.DarkGreen);

                // krok135: "Repro" (který kanál/reprobednu posíláme na JEDINÉ
                // fyzicky dostupné ESP32) dává smysl zobrazovat/nastavovat
                // jen v NetworkOutputMode.SplitBandsPerCabinet - v ostatních
                // režimech (PlainStereo/SplitBandsOneEsp) jde vždycky celý
                // pár kanálů najednou, není co vybírat. Platí nezávisle na
                // tom, jestli zrovna hraje generátor nebo soubor.
                if (LoopbackBridge.CurrentOutputMode == NetworkOutputMode.SplitBandsPerCabinet)
                {
                    WriteField(_fCabinetChannel, "Repro ", "");
                    Segment(CabinetChannelAbbrev(_loopbackBridge.CabinetChannel) + "  ", ConsoleColor.Yellow);
                }
            }
            else
            {
                Segment(_isMidiMode ? "Vystup: zvukovka (GM)  " : "Vystup: zvukovka  ", ConsoleColor.Cyan);
            }

            // krok124 (dočasně, na ladění "Metr:LB, ale VU metry na nule"):
            // ev = kolikrát přišlo WASAPI DataAvailable (capture skutečně
            // něco dodal), lp = kolikrát proběhla čtecí smyčka MeterPump
            // (vlákno žije), nz = kolikrát z toho vyšel nenulový peak. Pokud
            // ev=0 -> WASAPI nic nedodává (capture/zařízení). Pokud ev roste,
            // ale lp ne -> vlákno nejspíš spadlo hned na startu. Pokud lp
            // roste, ale nz ne -> data/vlákno žije, ale signál v bufferu je
            // pořád nulový (špatný kanál/pořadí/zdroj). err = text poslední
            // zachycené výjimky, pokud nějaká byla.
            if (_loopbackBridge.MeteringActive)
            {
                var (ev, lp, nz, err) = _loopbackBridge.MeterDebug;
                Segment($"Metr:LB ev={ev} lp={lp} nz={nz}  ", ConsoleColor.Green);
                if (err != null) Segment($"MetrErr:{err}  ", ConsoleColor.Red);
            }
            else
            {
                Segment("Metr:int  ", ConsoleColor.Yellow);
            }

            if (_form.Error != null)
            {
                Segment($"! {_form.Error}  ", ConsoleColor.Red);
            }
            else if (_form.HasFocus)
            {
                Segment("Tab=další  *=výchozí  Esc=pryč", ConsoleColor.DarkGray);   // ZMĚNA: krok už se netrvale nevolí
            }

            _grid.ResetColor();
            _grid.Write(new string(' ', Math.Max(0, Cols - _grid.CursorX)));
            _grid.WriteLine();
        }

        /// <summary>
        /// Sloučené vykreslení "stavové oblasti" pod cestou k souboru -
        /// dřív to byly dvě vzájemně se vylučující metody (RenderMetersOnly
        /// vs. RenderMidiStaffOnly), teď se skládá ze tří nezávislých bloků:
        ///
        ///  - L/R (zvukovka)     - jen když hraje soubor přes AudioPlayer (!_isMidiMode)
        ///  - H/S/V + Reg:/Akt:  - vždy, když je připojené MIDI-IN (bez ohledu na soubor)
        ///  - notová osnova      - jen u .mid souborů (_isMidiMode)
        ///
        /// Klaviatura na MIDI-IN totiž může hrát kdykoliv, bez ohledu na to,
        /// co se zrovna prohlíží/přehrává - varhanní panel na tom tedy nesmí
        /// záviset.
        /// </summary>
        /// <summary>
        /// NOVÉ: formulář MIDI vstupů. Jedno rozhraní = jeden řádek: vlevo stručné "MIDI"
        /// (při víc rozhraních MIDI1, MIDI2...), hned za ním poslední události, nejnovější
        /// úplně vpravo, starší se posouvají doleva. Odpojené rozhraní zešedne.
        /// Zápis: 1:C4 100 = kanál 1, nota C4 stisknuta rychlostí 100; 1:C4 - = puštěna;
        /// 10:36 100 = bicí (kanál 10 píše číslo noty); 1:CC64=127 = ovladač (pedál);
        /// 1:PB+512 = pitch bend; 1:PG5 = změna programu.
        /// </summary>
        private void RenderMidiPortRows(MidiPortSnapshot[] ports)
        {
            const int labelWidth = 7;
            int eventsWidth = Cols - labelWidth;

            foreach (var port in ports)
            {
                bool on = port.Connected;

                _grid.ForegroundColor = on ? ConsoleColor.Cyan : ConsoleColor.DarkGray;
                _grid.Write(TextLayout.FitWidth(ports.Length > 1 ? $" MIDI{port.Index + 1}" : " MIDI", labelWidth));

                // Co se vejde zprava: nejnovější událost je poslední, mezi událostmi dvě mezery.
                var shown = new List<string>();
                int used = 0;
                for (int i = port.Recent.Length - 1; i >= 0; i--)
                {
                    int need = port.Recent[i].Length + (shown.Count > 0 ? 2 : 0);
                    if (used + need > eventsWidth - 1) break;
                    shown.Insert(0, port.Recent[i]);
                    used += need;
                }

                string newest = shown.Count > 0 ? shown[shown.Count - 1] : "";
                string older = shown.Count > 1 ? string.Join("  ", shown.Take(shown.Count - 1)) + "  " : "";
                string pad = new string(' ', Math.Max(0, eventsWidth - older.Length - newest.Length));

                _grid.ForegroundColor = on ? ConsoleColor.DarkGreen : ConsoleColor.DarkGray;
                _grid.Write(pad + older);
                _grid.ForegroundColor = on ? ConsoleColor.Yellow : ConsoleColor.DarkGray;
                _grid.Write(newest);
                _grid.ResetColor();
                _grid.WriteLine();
            }
        }

        /// <summary>krok16: vykreslí textové pole formuláře na zadaný řádek (stejné barvy jako pole v řádku 3).</summary>
        private void WriteFormField(int row, FormField field, string label, string suffix)
        {
            _grid.ResetColor();
            _grid.ForegroundColor = ConsoleColor.Cyan;
            _grid.Write(label);

            _form.Place(field, row, _grid.CursorX, FieldForm.FieldWidth(field.Parameter));

            switch (_form.StyleOf(field))
            {
                case FieldStyle.Focused:
                    _grid.BackgroundColor = ConsoleColor.Cyan;
                    _grid.ForegroundColor = ConsoleColor.Black;
                    break;
                case FieldStyle.Editing:
                    _grid.BackgroundColor = ConsoleColor.Yellow;
                    _grid.ForegroundColor = ConsoleColor.Black;
                    break;
                case FieldStyle.Error:
                    _grid.BackgroundColor = ConsoleColor.DarkRed;
                    _grid.ForegroundColor = ConsoleColor.White;
                    break;
                default:
                    _grid.BackgroundColor = ConsoleColor.DarkBlue;
                    _grid.ForegroundColor = ConsoleColor.White;
                    break;
            }

            _grid.Write(_form.Display(field));
            _grid.ResetColor();
            _grid.ForegroundColor = ConsoleColor.Cyan;
            _grid.Write(suffix);
        }

        // krok55: dřív jeden řádek navíc nad notovými osnovami, pořád vidět, jakmile bylo
        // připojené MIDI-IN. Teď je to samostatný blok POD osnovami, oddělený dvěma
        // prázdnými řádky, a vidět je jen když přehrávač STOJÍ (nehraje) - při poslechu by
        // jinak splýval s osnovami a kradl místo. Klaviatuře/pedálům samým je to jedno,
        // InputManager a ToneEngine běží pořád bez ohledu na to, co je vidět na obrazovce -
        // na definitivním HW (bez přehrávače písniček) bude tenhle blok vidět furt.
        private const int OrganBlankRows = 2;

        // krok67: řádek s ladění pro živé hraní (T/A4) - vždycky přesně jeden řádek.
        private const int LiveTuningRows = 1;

        /// <summary>
        /// krok67: ladění/transpozice pro ŽIVÉ hraní - vlastní řádek hned pod MIDI
        /// vstupy a nad Mel:/Bic:, nezávislý na ladění přehrávače .mid (to je v
        /// záhlaví, _fTranspose/_fA4). Platí jen pro ToneEngine (viz komentář u
        /// ToneEngine.LiveTransposeSemitones) - banky OPL3/GM (8/2) se jím zatím
        /// neřídí.
        /// </summary>
        private void RenderLiveTuningRow()
        {
            int row = _grid.CursorY;
            _grid.ForegroundColor = ConsoleColor.Cyan;
            _grid.Write(" Lad: ");
            WriteFormField(row, _fLiveTranspose, "T", "  ");
            WriteFormField(row, _fLiveA4, "A4 ", "Hz  ");
            _grid.ResetColor();
            _grid.WriteLine();
        }

        /// <summary>krok69: kolik řádků AJI pro živé hraní zrovna zabírá - druhý (parametry AutoDetect) jen když je zrovna zvolený ten režim.</summary>
        private int LiveAjiRowCount() =>
            (App.OrganEngine?.LiveAji.Mode ?? PS150.Core.ToneEngine.LiveAjiMode.Off) == PS150.Core.ToneEngine.LiveAjiMode.AutoDetect ? 2 : 1;

        /// <summary>
        /// krok69: AJI pro ŽIVÉ hraní - jeden řádek vždycky (mód, ladění, tónika,
        /// dur/moll, aktuálně platná tónina), druhý (parametry AutoDetect - okno,
        /// krok, práh, minimální počet kroků) jen když je zrovna zvolený režim
        /// Auto (viz LiveAjiMode.AutoDetect) - u Pevné tóniny/Vypnuto by jen
        /// zabíral místo bez užitku.
        /// </summary>
        private void RenderLiveAjiRows()
        {
            var liveAji = App.OrganEngine?.LiveAji;
            var mode = liveAji?.Mode ?? PS150.Core.ToneEngine.LiveAjiMode.Off;

            int row = _grid.CursorY;
            _grid.ForegroundColor = ConsoleColor.Cyan;
            _grid.Write(" AJI: ");
            WriteFormField(row, _fLiveAjiMode, "Mod", "  ");
            WriteNameTag(LiveAjiModeNames, (int)mode);

            WriteFormField(row, _fLiveAjiTemperament, "Lad", "  ");
            WriteNameTag(LiveAjiTemperamentNames, (int)(liveAji?.Temperament ?? PS150.Core.AjiTemperament.JustIntonation5Limit));

            WriteFormField(row, _fLiveAjiTonic, "Ton", " ");
            WriteNameTag(LiveAjiTonicNames, liveAji?.FixedTonicPc ?? 0);
            _grid.Write(" ");
            WriteFormField(row, _fLiveAjiMinor, "Moll", "  ");

            if (mode != PS150.Core.ToneEngine.LiveAjiMode.Off)
            {
                string status = App.OrganEngine?.LiveAjiStatusText() ?? "";
                if (!string.IsNullOrEmpty(status))
                {
                    _grid.ForegroundColor = ConsoleColor.Yellow;
                    _grid.Write($"= {status}  ");
                }
            }

            _grid.ResetColor();
            _grid.WriteLine();

            if (mode == PS150.Core.ToneEngine.LiveAjiMode.AutoDetect)
            {
                int row2 = _grid.CursorY;
                _grid.ForegroundColor = ConsoleColor.Cyan;
                _grid.Write("      ");
                WriteFormField(row2, _fLiveAjiWindow, "Okno ", "s  ");
                WriteFormField(row2, _fLiveAjiHop, "Krok ", "s  ");
                WriteFormField(row2, _fLiveAjiMargin, "Prah ", "  ");
                WriteFormField(row2, _fLiveAjiMinHops, "MinKr ", "  ");
                _grid.ResetColor();
                _grid.WriteLine();
            }
        }

        /// <summary>krok69: krátký, šedě napsaný popisek hned za číselným polem (mód/ladění/tónika) - ať není vidět jen holé číslo.</summary>
        private void WriteNameTag(string[] names, int index)
        {
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(index >= 0 && index < names.Length ? names[index] : "?");
            _grid.ResetColor();
        }

        /// <summary>krok73/74: zkušební "formulářová" legenda nad/pod/uvnitř VU metru - stejná
        /// šířka jako DrawMeterBar (40 znaků), beze změny barvy (DarkGray nastavuje volající).
        /// Má to být jednotný styl i pro budoucí spektrální analyzér/ekvalizér/mixpult.
        /// MeterBoxTicks je čistě dekorativní nápověda dB stupnice, NENÍ přesně zarovnaná
        /// na hranice segmentů (ty řídí mocninná křivka, viz AudioMeter.RenderMeterCells) -
        /// doplněno doprava mezerami na plnou šířku 40 znaků.</summary>
        private const string MeterBoxTop = "┌───────┬───────┬───────┬───────┬──────┐";
        private const string MeterBoxBottom = "└───────┴───────┴───────┴───────┴──────┘";
        private const string MeterBoxTicks = "-80     -40     -20     -10     -5     0";

        // krok122: SAMOSTATNÉ konstanty jen pro hlavní stereo VU metr nahoře
        // (RenderDashboard, řádky 2-5) - NEsahat na MeterBoxTop/Ticks/Bottom
        // výš, ty pořád používá spektrální analyzér a mixpult (width 40,
        // vedle EqBoxTop/FieldsBoxTop atd. - jejich 121znakový rozpočet by se
        // rozšířením rozbil). Width 50, rozsah -80..+10dB (viz
        // AudioMeter.LinearToDecibels), stejná mocninná křivka (gamma=2.0)
        // natažená přes CELÝ rozsah najednou (ne dva slepené segmenty), ať
        // nevznikne na 0dB žádný "šev" v hustotě - -5..0dB vychází skoro
        // identicky jako dřív (35->40 ve width 40, tady 35->40 ve width 50,
        // viz diskuze). hotDb posunuto z -5.0 na 0.0 - do červena teprve při
        // skutečném překročení 0dB (deset posledních znaků = 0..+10dB zóna).
        private const string StereoMeterBoxTop = "┌─────────┬───────────┬───────┬────┬────┬────┬───┐";
        private const string StereoMeterBoxBottom = "└─────────┴───────────┴───────┴────┴────┴────┴───┘";
        private const string StereoMeterBoxTicks = "-80       -40         -20     -10  -5   0  +5  +10";

        /// <summary>
        /// krok72/73/74: vykreslí jeden pruh VU metru šířky <paramref name="width"/> na
        /// aktuální pozici kurzoru. Segmenty = barva POZADÍ (mezera): tmavě zelená pro
        /// normální rozsah (krok74 - původní jasně zelená "přebíjela" bílý text), červená
        /// (jasná, ať pořádně "svítí") pro limitaci/nejsilnější hodnoty (viz
        /// AudioMeter.RenderMeterCells), černá, kde nesvítí. krok74: značka kanálu
        /// (<paramref name="channelLabel"/>, např. "L"/"P") je úplně nalevo v pruhu,
        /// hodnota v dB zůstává zarovnaná doprava (nejblíž limitaci, kde je nejdůležitější) -
        /// obojí bílým písmem, podkladová barva segmentu pod písmeny zůstává beze změny.
        /// Žádný text se nepíše mimo tenhle pruh (ani před, ani za).
        /// </summary>
        /// <summary>
        /// krok122: maxDb/hotDb mají stejné výchozí hodnoty jako dřív
        /// (0,0dB / -5,0dB) - volání beze změny (spektrální analyzér,
        /// mixpult) se tedy chovají úplně stejně jako dřív. Jediné volání,
        /// co teď posílá jiné hodnoty (+10,0dB / 0,0dB), je hlavní stereo
        /// VU metr nahoře (viz RenderDashboard) - viz MeterBoxTicks2.
        /// </summary>
        private void DrawMeterBar(double db, int width, string channelLabel, double maxDb = 0.0, double hotDb = -5.0)
        {
            var cells = AudioMeter.RenderMeterCells(db, width, maxDb: maxDb, hotDb: hotDb);
            string valueText = $"{db,6:F1}dB";
            int valueStart = Math.Max(0, width - valueText.Length);

            for (int i = 0; i < width; i++)
            {
                _grid.BackgroundColor = cells[i] switch
                {
                    MeterCellColor.Hot => ConsoleColor.Red,
                    MeterCellColor.Normal => ConsoleColor.DarkGreen,
                    _ => ConsoleColor.Black
                };

                if (i < channelLabel.Length)
                {
                    _grid.ForegroundColor = ConsoleColor.White;
                    _grid.Write(channelLabel[i].ToString());
                }
                else if (i >= valueStart && i - valueStart < valueText.Length)
                {
                    _grid.ForegroundColor = ConsoleColor.White;
                    _grid.Write(valueText[i - valueStart].ToString());
                }
                else
                {
                    _grid.Write(" ");
                }
            }
        }

        // ------------------------------------------------------------------
        // krok76: zkušební "formulářová" skořápka pro spektrální analyzér/
        // ekvalizér a mixpult - stejný grafický jazyk jako VU metr (legenda
        // nahoře/dole, hodnota přímo v pruhu), zatím BEZ reálných dat (žádná
        // FFT, žádné skutečné EQ pásmo, žádný model kanálů mixpultu - to
        // všechno je samostatný, mnohem větší krok). Jde jen o vizuální
        // náhled jednoho příkladového pásma / jednoho příkladového kanálu.
        // ------------------------------------------------------------------

        private const string EqBoxTop = "┌────────┬───────┐";
        private const string EqBoxBottom = "└────────┴───────┘";
        private const string EqBoxTicks = "-12      0     +12";

        private const string FaderBoxTicks = "-∞      -40     -20     -10     0    +10";

        // krok107 (na uživatelovo přání): všech 8 sloupců má teď STEJNOU šířku
        // (4 znaky), kvůli jednotnému vzhledu - viz RenderMixerStrip. Výjimka je
        // poslední pole E.Fr: jeho hodnota (0,02-20,00) může být 4 nebo 5 znaků
        // dlouhá a ještě k ní patří jednotka "k", takže se u vyšších kmitočtů
        // (10,00 a víc) o 1-2 znaky "přelije" za pravý okraj rámečku - to je
        // záměr (viz komentář u RenderMixerStrip), ne chyba. Součet šířek zůstává
        // 8×4=32 jako dřív, takže celková délka rámečku (41 znaků) je nezměněná
        // a řádek s hodnotami se (až na ten úmyslný přesah u E.Fr) pořád vejde
        // přesně do 121 znaků mřížky.
        private const string FieldsBoxTop = "┌────┬────┬────┬────┬────┬────┬────┬────┐";
        private const string FieldsBoxBottom = "└────┴────┴────┴────┴────┴────┴────┴────┘";

        // krok94: úvodní mezera navíc (před "Gain") - řádek s hodnotami má před
        // prvním polem ještě jeden ručně zapsaný znak "│" (viz RenderWidgetPreview),
        // který tenhle popiskový řádek dřív neměl, takže byly popisky posunuté
        // o jeden sloupec DOLEVA oproti skutečným hodnotám pod nimi. Ta úvodní
        // mezera je přesně ten chybějící sloupec.
        private const string FieldsBoxLabels = " Gain Pan  Gate Comp HPF  E.Ga E.Q  E.Fr ";

        /// <summary>
        /// krok79/80: 32 pásem, zobrazená po osmi (viz RenderEqBands) - 1 prázdný řádek +
        /// 1 popisek + horní rámeček + horní stupnice + 32 řádků pásem + stupnice po
        /// každé ze 4 skupin (8+8+8+8) + dolní rámeček.
        /// = 2 + 2 + EqBandCount + 4 + 1
        /// </summary>
        private const int EqBandsBlockRows = 2 + 2 + EqBandCount + 4 + 1;

        /// <summary>
        /// krok83: stereo verze (viz RenderEqBandsStereo) má úplně stejnou strukturu
        /// jako mono (jen širší řádky - dvě kolony vedle sebe), takže stejný počet řádků.
        /// </summary>
        private const int EqBandsStereoBlockRows = EqBandsBlockRows;

        /// <summary>Počet řádků, které si ukázka mixpultu zabere - viz RenderWidgetPreview.
        /// krok106: TEĎ DVA nezávislé mono pulty (L a P) pod sebou, každý
        /// 1 popisek + 4 (horní legenda/stupnice/pruh/dolní legenda) = 5 řádků,
        /// plus 1 prázdný řádek před prvním a 1 prázdný řádek mezi oběma pulty.</summary>
        private const int MixerBlockRows = 1 + 5 + 1 + 5;

        /// <summary>krok95/105: nahrazuje dřívější konstantu - 32pásmový ekvalizér se
        /// počítá do celkové výšky okna jen když je zrovna zapnutý (_showEqBands,
        /// klávesa E), jinak by dřív natáhl okno pod dolní okraj obrazovky (viz
        /// krok91). krok105: dřív se vždycky počítaly OBĚ formy (mono i stereo,
        /// EqBandsBlockRows + EqBandsStereoBlockRows) - teď se zobrazuje jen JEDNA
        /// podle aktuálního režimu (IsLiveModeActive), viz RenderWidgetPreview,
        /// takže se počítá taky jen jedna. +3 jsou řádky s nápovědou "(E = ...)",
        /// "(I = ...)" a "(P = ...)" - všechny tři se píšou vždy, ať je
        /// ekvalizér vidět nebo ne (krok99: přibyla druhá nápověda pro přepínání
        /// tabulky kmitočtů, krok101: třetí pro místo odběru analyzéru).</summary>
        private int WidgetPreviewRows =>
            MixerBlockRows + 3 + (_showEqBands ? (IsLiveModeActive ? EqBandsBlockRows : EqBandsStereoBlockRows) : 0);

        private static readonly string[] NoteNamesSharp =
            { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };

        /// <summary>
        /// krok79/80/81: název nejbližšího tónu v temperované řadě podle AKTUÁLNÍHO
        /// ladění (_tuning.ReferenceA4Hz) - počítá se s plnou chromatickou řadou (12
        /// půltónů), aby zaokrouhlení na nejbližší půltón bylo přesné. krok80: křížek
        /// se zobrazuje normálně (C♯ zůstává "C♯") - místa ve formuláři je dost.
        /// krok81: u not BEZ křížku (A, F...) je na jeho místě mezera, ne nic - tím
        /// pádem je písmeno+znak(křížek/mezera) vždy přesně 2 znaky a oktáva (a po ní
        /// čárka s kmitočtem v RenderEqBands) drží stejný sloupec napříč všemi pásmy,
        /// místo aby "poskakovala" podle toho, jestli má tón křížek nebo ne. Jedinou
        /// výjimkou je dvojciferná desátá oktáva (C♯10/F10) - tam se sloupec posune,
        /// to už se zarovnat nedá.  Oktáva ve vědecké notaci (A4 = komorní A = 440Hz,
        /// střední C = C4).
        /// </summary>
        private string NoteName(double freqHz)
        {
            if (freqHz <= 0.0) return "--";
            double a4 = _tuning.ReferenceA4Hz;
            int semitoneFromA4 = (int)Math.Round(12.0 * Math.Log2(freqHz / a4));
            int midi = 69 + semitoneFromA4;
            int noteIndex = ((midi % 12) + 12) % 12;
            int octave = (midi / 12) - 1;
            string full = NoteNamesSharp[noteIndex];
            string letter = full.Substring(0, 1);
            string sharpOrSpace = full.Length > 1 ? "♯" : " ";   // krok81: mezera místo chybějícího křížku, ať sloupec drží
            return $"{letter}{sharpOrSpace}{octave}";
        }

        /// <summary>
        /// krok79: hodně zhuštěný zápis kmitočtu - pod 1000Hz celé číslo v Hz ("350"),
        /// od 1000Hz výš v kHz ("2,2k"/"17k"), nad 10kHz bez desetinného místa, ať se
        /// text vejde vedle názvu tónu. Desetinný oddělovač jde přes výchozí formátování
        /// (stejně jako dB hodnota v DrawMeterBar), takže na českém Windows vyjde čárka.
        /// </summary>
        private static string FormatFreqCompact(double freqHz)
        {
            if (freqHz < 1000.0) return $"{freqHz:0}";
            double khz = freqHz / 1000.0;
            return khz < 10.0 ? $"{khz:0.0}k" : $"{khz:0}k";
        }

        /// <summary>
        /// krok77: společná část pro zaostřené/editované/chybné zadávací pole přes
        /// libovolně široký pruh (metr/fader/úzké mixpultové pole) - barva FieldStyle
        /// (azurová/žlutá/tmavě červená) PŘEBIJE barvu celého úseku, text je živý
        /// obsah pole (_form.Display - se závorkami a podtržítkem při psaní), ať je
        /// jasně vidět, že se do něj dá psát. Zarovnáno doprava, oříznuté zleva,
        /// pokud se nevejde.
        /// </summary>
        private void WriteFocusedFieldOverlay(FormField field, int width, FieldStyle style)
        {
            _grid.BackgroundColor = style switch
            {
                FieldStyle.Editing => ConsoleColor.Yellow,
                FieldStyle.Error => ConsoleColor.DarkRed,
                _ => ConsoleColor.Cyan
            };
            _grid.ForegroundColor = ConsoleColor.Black;

            string text = _form.Display(field);
            if (text.Length > width) text = text.Substring(text.Length - width);
            _grid.Write(text.PadLeft(width));
        }

        /// <summary>
        /// krok76/77: lineární pruh tahového potenciometru/faderu (ekvalizér ±12dB,
        /// kanálový fader...), celý je ZAOSTŘITELNÉ pole. Na rozdíl od DrawMeterBar
        /// (mocninná křivka, tři barvy včetně červené pro limitaci) je tu jen "ujetá
        /// dráha" (šedě) od levého okraje po aktuální hodnotu a zbytek dráhy ČERNĚ
        /// (krok77: ne červeně jako dřív - fader/EQ smí jít do přebuzení, není to
        /// chyba, takže žádné výstražné červené zvýraznění). Při zaostření/editaci
        /// barva FieldStyle přebije celý pruh - viz WriteFocusedFieldOverlay.
        /// </summary>
        private void DrawFaderBarField(FormField field, int width, double minValue, double maxValue, string unit)
        {
            FieldStyle style = _form.StyleOf(field);
            _form.Place(field, _grid.CursorY, _grid.CursorX, width);

            if (style != FieldStyle.Normal)
            {
                WriteFocusedFieldOverlay(field, width, style);
                return;
            }

            var filled = AudioMeter.RenderFaderFill(field.Parameter.Value, width, minValue, maxValue);
            string valueText = field.Parameter.FormatValue() + unit;
            int valueStart = Math.Max(0, width - valueText.Length);

            for (int i = 0; i < width; i++)
            {
                _grid.BackgroundColor = filled[i] ? ConsoleColor.DarkGray : ConsoleColor.Black;

                if (i >= valueStart && i - valueStart < valueText.Length)
                {
                    _grid.ForegroundColor = ConsoleColor.White;
                    _grid.Write(valueText[i - valueStart].ToString());
                }
                else
                {
                    _grid.Write(" ");
                }
            }
        }

        /// <summary>
        /// krok77: jedno úzké zadávací pole v "nahuštěném" pruhu mixpultu (Gain/Pan/
        /// Gate/Comp/HPF/E.Ga/E.Fr/E.Q) - v klidu bílé číslo na černém pozadí, při
        /// zaostření/editaci barva FieldStyle přes celou šířku (viz WriteFocusedFieldOverlay).
        /// </summary>
        private void DrawTinyField(FormField field, int width, string valueTextNormal)
        {
            FieldStyle style = _form.StyleOf(field);
            _form.Place(field, _grid.CursorY, _grid.CursorX, width);

            if (style != FieldStyle.Normal)
            {
                WriteFocusedFieldOverlay(field, width, style);
                return;
            }

            _grid.BackgroundColor = ConsoleColor.Black;
            _grid.ForegroundColor = ConsoleColor.White;
            string text = valueTextNormal.Length > width ? valueTextNormal.Substring(valueTextNormal.Length - width) : valueTextNormal;
            _grid.Write(text.PadLeft(width));
        }

        /// <summary>
        /// krok79/80/82: vykreslí celý 32pásmový tercie-oktávový ekvalizér (velká
        /// tercie, C♯/F/A - kmitočty z PS150.Core.Equalizers.GraphicEqBands, viz
        /// tam) na aktuální pozici kurzoru, zobrazený
        /// "po osmi" (8+8+8+8 = 32 - krok80: čtyři stejné skupiny, dřív 8+8+8+7),
        /// aby se dalo při čtení dolů snadno zkontrolovat, kde je 0dB - po každé
        /// skupině osmi pásem se zopakuje samotná stupnice (bez rámečku, ten je jen
        /// nahoře a dole). Pásma jsou stále jen vizuální ukázka (hodnota metru = L
        /// kanál skutečného VU metru, ať to žije), ale zisk každého pásma je SKUTEČNÉ
        /// zadávací pole (_fEqBandGain). Vlevo u každého pásma je místo "100Hz" teď
        /// název nejbližšího tónu (křížek se krok80 zobrazuje normálně) + hodně
        /// zhuštěná frekvence, oddělená od tónu jednou mezerou (krok100, viz
        /// NoteName/FormatFreqCompact), např. "F4, 349" nebo "C♯10, 18k".
        /// </summary>
        private void RenderEqBands()
        {
            _grid.WriteLine();

            // krok99: popisek se mění podle aktivní tabulky (viz _useIsoBands) - ať je
            // hned vidět, jestli jsou pásma teď hudební nebo ISO třetinooktávová.
            string tableDescMono = _useIsoBands
                ? "ISO/IEC třetinooktávová řada, 16Hz-20kHz"
                : "velká tercie C♯/F/A, 17Hz-22kHz";
            // krok105: tenhle formulář se teď kreslí JEN při živém hraní (viz
            // RenderWidgetPreview) - MONO, protože živé hraní je jeden jediný
            // kanál (App.OrganEngine.LiveChannel/LiveEq32, viz ActiveLeftEq32).
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.WriteLine($" Ekvalizér, 32 tercie-oktávových pásem, MONO (živé hraní) ({tableDescMono}), se zadávacími poli:");
            _grid.ResetColor();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxTop + EqBoxTop);
            _grid.ResetColor();
            _grid.WriteLine();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxTicks + EqBoxTicks);
            _grid.ResetColor();
            _grid.WriteLine();

            int[] groupSizes = { 8, 8, 8, 8 };   // 8+8+8+8 = 32 = EqBandCount
            int band = 0;
            for (int g = 0; g < groupSizes.Length; g++)
            {
                for (int k = 0; k < groupSizes[g]; k++)
                {
                    double freq = EqBandFreqHz[band];
                    string label = NoteName(freq) + ", " + FormatFreqCompact(freq);
                    // krok96/137: skutečná hladina tohoto pásma (za ekvalizérem,
                    // z reálného spektrálního analyzéru). Když zrovna nehraje
                    // stereo soubor (nebo hraje přes GM banku - Microsoft GS
                    // Wavetable Synth, viz GmPianoMidiPlayer - ta jde mimo
                    // kanálový pás úplně), LeftAnalyzer32 je null - DŘÍV se tu
                    // místo toho ukazovala _leftDb (hlavní VU metr z
                    // _loopbackBridge), což u GM banky vypadalo jako "chaotické"
                    // hodnoty na všech 32 pásmech najednou (ve skutečnosti to
                    // byla jen opakovaná CELKOVÁ hlasitost loopbacku, ne
                    // pásmová data - zavádějící). Správně, když NENÍ co měřit,
                    // je ticho (-120dB), ne cizí hodnota odjinud.
                    double bandDb = ActiveLeftAnalyzer32?.GetBandLevelDb(band) ?? -120.0;
                    DrawMeterBar(bandDb, 40, label);
                    DrawFaderBarField(_fEqBandGain[band], 18, -12.0, 12.0, "dB");
                    _grid.ResetColor();
                    _grid.WriteLine();
                    band++;
                }

                // krok79: po každé skupině (i po té poslední, jako "závěrečná" legenda
                // těsně před dolním rámečkem) zopakovat samotnou stupnici, bez rámečku.
                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.Write(MeterBoxTicks + EqBoxTicks);
                _grid.ResetColor();
                _grid.WriteLine();
            }

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxBottom + EqBoxBottom);
            _grid.ResetColor();
            _grid.WriteLine();
        }

        /// <summary>
        /// krok83: stereo verze 32pásmového ekvalizéru - dvě kolony (L a P) vedle
        /// sebe, stejně jako u obyčejného stereofonního VU metru (mezera MEZI
        /// kanály, ne uvnitř). Jedna kolona je 58 znaků (40+18), dvě vedle sebe + 1
        /// mezera = 117 znaků, do 121znakového rozpočtu se vejde se 4 znaky rezervy.
        /// Mono verze (RenderEqBands výš) zůstává beze změny, tohle je NOVÁ,
        /// samostatná forma s vlastní sadou 32+32 zadávacích polí
        /// (_fEqBandGainL/_fEqBandGainR).
        /// </summary>
        private void RenderEqBandsStereo()
        {
            _grid.WriteLine();

            // krok99: stejná dynamika popisku jako u mono formuláře výš.
            string tableDescStereo = _useIsoBands
                ? "ISO/IEC třetinooktávová řada, 16Hz-20kHz"
                : "velká tercie C♯/F/A, 17Hz-22kHz";
            // krok105: tenhle formulář se teď kreslí JEN při přehrávání souboru
            // (.mp3 i .mid, viz RenderWidgetPreview/_isMidiMode) - zdroj (který z
            // obou přehrávačů) se pozná podle popisku níž (OutputDescription).
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.WriteLine($" Ekvalizér, 32 tercie-oktávových pásem, STEREO (L a P vedle sebe), {tableDescStereo}, se zadávacími poli:");
            _grid.ResetColor();

            string border = MeterBoxTop + EqBoxTop;
            string ticks = MeterBoxTicks + EqBoxTicks;
            string bottomBorder = MeterBoxBottom + EqBoxBottom;

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(border + " " + border);
            _grid.ResetColor();
            _grid.WriteLine();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(ticks + " " + ticks);
            _grid.ResetColor();
            _grid.WriteLine();

            int[] groupSizes = { 8, 8, 8, 8 };   // 8+8+8+8 = 32 = EqBandCount
            int band = 0;
            for (int g = 0; g < groupSizes.Length; g++)
            {
                for (int k = 0; k < groupSizes[g]; k++)
                {
                    double freq = EqBandFreqHz[band];
                    string label = NoteName(freq) + ", " + FormatFreqCompact(freq);

                    // krok96/137: stejné jako u mono formuláře výš - skutečná
                    // hladina tohoto pásma z reálného analyzéru, zvlášť pro
                    // levý a pravý kanál (za ekvalizérem) - ticho (-120dB),
                    // ne _leftDb/_rightDb (loopback), když zrovna není co
                    // měřit (viz komentář u RenderEqBands).
                    double bandDbL = ActiveLeftAnalyzer32?.GetBandLevelDb(band) ?? -120.0;
                    double bandDbR = ActiveRightAnalyzer32?.GetBandLevelDb(band) ?? -120.0;

                    DrawMeterBar(bandDbL, 40, label);
                    DrawFaderBarField(_fEqBandGainL[band], 18, -12.0, 12.0, "dB");

                    _grid.BackgroundColor = ConsoleColor.Black;
                    _grid.Write(" ");   // krok83: mezera MEZI kanály L a P, ne na kraji

                    DrawMeterBar(bandDbR, 40, label);
                    DrawFaderBarField(_fEqBandGainR[band], 18, -12.0, 12.0, "dB");

                    _grid.ResetColor();
                    _grid.WriteLine();
                    band++;
                }

                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.Write(ticks + " " + ticks);
                _grid.ResetColor();
                _grid.WriteLine();
            }

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(bottomBorder + " " + bottomBorder);
            _grid.ResetColor();
            _grid.WriteLine();
        }

        /// <summary>
        /// krok76/77: vykreslí ukázkový mixpultový kanál na aktuální pozici kurzoru -
        /// čistě pro vizuální kontrolu stylu a ovládání, hodnoty jsou z části
        /// vymyšlené/odvozené z L kanálu VU metru, ať to v náhledu žije. Fader/8 polí
        /// mixpultu jsou SKUTEČNÁ zadávací pole (klik/kolečko/+-/zadání čísla),
        /// označení vstupu/matrixu ("In1") zůstává jen zobrazovaný text.
        ///
        /// krok105: dřív se při zapnutém _showEqBands kreslily OBĚ 32pásmové
        /// formy najednou (mono i stereo) - uživatel si stěžoval, že se mu
        /// zbytečně zobrazují obě, i když jedna z nich zrovna k ničemu není
        /// (viz jeho zadání "Nepotřebný ekvalizér smazat"). Teď se podle
        /// IsLiveModeActive kreslí VŽDY JEN JEDNA: mono formulář (RenderEqBands,
        /// napojený na App.OrganEngine.LiveEq32/LiveAnalyzer32 přes ActiveLeftEq32/
        /// ActiveLeftAnalyzer32) při živém hraní, stereo formulář
        /// (RenderEqBandsStereo, napojený na _audioPlayer/_midiPlayer podle
        /// _isMidiMode) při přehrávání souboru.
        /// </summary>
        private void RenderWidgetPreview()
        {
            // krok95/105: E přepíná viditelnost, IsLiveModeActive rozhoduje,
            // KTERÁ z obou forem (mono/stereo) se zrovna kreslí - viz _showEqBands/
            // HandleInput a komentář u třídy výš.
            if (_showEqBands)
            {
                if (IsLiveModeActive) RenderEqBands();
                else RenderEqBandsStereo();

                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.WriteLine(" (E = schovat ekvalizér)");
                _grid.ResetColor();
            }
            else
            {
                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.WriteLine($" (E = zobrazit 32pásmový ekvalizér - {(IsLiveModeActive ? "mono formulář, živé hraní" : "stereo formulář")})");
                _grid.ResetColor();
            }

            // krok99: I přepíná ŽIVĚ tabulku kmitočtů ekvalizéru/analyzéru - viz
            // _useIsoBands/ApplyActiveBandTable. Řádek se píše vždy (i když je
            // ekvalizér zrovna schovaný), ať je vidět, která tabulka je aktivní.
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.WriteLine($" (I = přepnout kmitočty ekvalizéru/analyzéru - teď: {(_useIsoBands ? "ISO/IEC třetinooktávová řada" : "hudební velká tercie")})");
            _grid.ResetColor();

            // krok101: P přepíná ŽIVĚ místo odběru analyzéru (ne to, co hraje - jen co
            // se měří) - viz _analyzerPreEq/StereoMonoChannelSampleProvider.AnalyzerTapPreEq.
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.WriteLine($" (P = přepnout odběr analyzéru - teď: {(_analyzerPreEq ? "před ekvalizérem (nezpracovaný signál)" : "za ekvalizérem (výsledek EQ)")})");
            _grid.ResetColor();

            _grid.WriteLine();

            // krok106: na uživatelovo přání ("opravdu dva mono, na zkoušení,
            // ukazování a vývoj") teď jsou tu DVA SKUTEČNĚ NEZÁVISLÉ mixpulty -
            // kanál L (ActiveLeft) a kanál P (ActiveRight) - každý se svými
            // vlastními poli (dřív jeden řádek psal do obou najednou). Při živém
            // hraní míří oba na STEJNOU instanci (App.OrganEngine.LiveChannel je
            // jeden mono kanál) - to je správně, oba pulty pak logicky ukazují/
            // mění totéž. Skutečně nezávislé L/P ovládání mají jinak i 32pásmové
            // EQ formuláře výš (EqL/EqR).
            RenderMixerStrip("L", ActiveLeft, _leftDb, _fDemoFader, _fDemoMixerFields);
            _grid.WriteLine();
            RenderMixerStrip("P", ActiveRight, _rightDb, _fDemoFaderR, _fDemoMixerFieldsR);
        }

        /// <summary>krok106: jeden mono mixpultový pás (meter + ukázkový fader + 8 polí Gain..E.Fr) - viz volání výš.</summary>
        private void RenderMixerStrip(string channelLabel, MonoChannel? channel, double meterDb, FormField faderField, FormField[] fields)
        {
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            string stav = IsLiveModeActive ? "živé hraní, mono" : (channel != null ? "soubor, nezávisle" : "soubor nehraje");
            _grid.WriteLine($" Mixážní pult, kanál {channelLabel} ({stav}, přesně 121 znaků, se zadávacími poli):");
            _grid.ResetColor();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxTop + MeterBoxTop + FieldsBoxTop);
            _grid.ResetColor();
            _grid.WriteLine();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxTicks + FaderBoxTicks + FieldsBoxLabels);
            _grid.ResetColor();
            _grid.WriteLine();

            DrawMeterBar(meterDb, 40, $"In{_demoMixerInput:F0}");   // krok78: označení vstupu/matrixu je jen zobrazovaný text, ne pole
            DrawFaderBarField(faderField, 40, -60.0, 10.0, "dB");

            _grid.BackgroundColor = ConsoleColor.Black;
            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write("│");
            for (int i = 0; i < 8; i++)
            {
                // krok107: všech 8 polí se teď kreslí se STEJNOU nominální šířkou
                // (4 znaky) - viz FieldsBoxTop/FieldsBoxBottom/FieldsBoxLabels výš.
                // Jediná výjimka je E.Fr (i==7): jeho číselná hodnota (0,02-20,00)
                // má 4 nebo 5 znaků a ještě potřebuje připsat jednotku "k" - kdyby
                // se to vynutilo do 4 znaků jako ostatní pole, DrawTinyField by
                // (protože je text delší než šířka) ořízl ZLEVA a uřízl by tak
                // začátek čísla (přesně tahle chyba byla v kroku 93). Proto se tu
                // číslo kreslí na svou SKUTEČNOU šířku (nikdy se neořízne) a
                // jednotka "k" se připisuje zvlášť, bez šířky - u hodnot pod 10k
                // (číslo má přesně 4 znaky) tak přesáhne pravý okraj rámečku jen
                // o ten jeden znak "k", u hodnot 10,00 a výš (číslo má 5 znaků) o
                // dva znaky - v obou případech jde o poslední pole v řádku, takže
                // to nijak neposune nic dalšího, jen prodlouží tenhle jeden řádek
                // o těch 1-2 znaky nad 121 - což je podle zadání v pořádku.
                if (i == 7)
                {
                    string numeric = fields[i].Parameter.FormatValue();
                    DrawTinyField(fields[i], numeric.Length, numeric);
                    _grid.BackgroundColor = ConsoleColor.Black;
                    _grid.ForegroundColor = ConsoleColor.White;
                    _grid.Write(fields[i].Parameter.Unit);
                }
                else
                {
                    DrawTinyField(fields[i], 4, fields[i].Parameter.FormatValue());
                }
                _grid.BackgroundColor = ConsoleColor.Black;
                _grid.ForegroundColor = ConsoleColor.DarkGray;
                _grid.Write("│");
            }
            _grid.ResetColor();
            _grid.WriteLine();

            _grid.ForegroundColor = ConsoleColor.DarkGray;
            _grid.Write(MeterBoxBottom + MeterBoxBottom + FieldsBoxBottom);
            _grid.ResetColor();
            _grid.WriteLine();
        }

        private void RenderStatusArea()
        {
            bool midiConnected = App.Input?.IsLiveDeviceConnected ?? false;
            bool isActuallyPlaying = IsActuallyPlaying;
            bool showOrganPanel = midiConnected && !isActuallyPlaying;

            int[] usedChannels = Array.Empty<int>();
            (int Channel, int Note, double BendCents)[] activeNotesSnapshot = Array.Empty<(int, int, double)>();
            string? errorMessage = FileError;
            List<string>? errorLines = null;
            string? seekDiagnostic = null;
            int staffRows = 0;

            // krok121: hláška o chybě platí pro všechny formáty, nejen .mid.
            if (errorMessage != null)
            {
                errorLines = TextLayout.WrapPath(errorMessage, Cols - 1);
                staffRows = 1 + errorLines.Count;
            }
            else if (_isMidiMode)
            {
                lock (_midiNotesLock)
                {
                    usedChannels = _midiUsedChannels;
                    activeNotesSnapshot = _midiActiveNotes
                        .Select(kv => (Channel: kv.Key.Channel, Note: kv.Key.Note, BendCents: kv.Value))
                        .ToArray();
                }

                seekDiagnostic = _midiPlayer.LastSeekDiagnostic;
                staffRows = Math.Max((usedChannels.Length + StaffColumns - 1) / StaffColumns, 1) + (string.IsNullOrEmpty(seekDiagnostic) ? 0 : 1);
            }

            // Čas, hlasitost, ladění, AJI a výstup jsou už v řádku 3 záhlaví
            // (viz RenderDashboard, jsou to textová pole).
            // krok55: formulář MIDI vstupů (jeden řádek na každé rozhraní, i odpojené, šedě)
            // se počítá/kreslí jen když se vůbec ukazuje živý panel.
            MidiPortSnapshot[] midiPorts = showOrganPanel ? (App.Input?.GetPorts() ?? Array.Empty<MidiPortSnapshot>()) : Array.Empty<MidiPortSnapshot>();

            // krok56: 2 prázdné řádky + MIDI vstupy + (Mel a Bic už nejsou nutně
            // jen 1 řádek - za polem Rej je navíc seznam všech rejstříků dané
            // banky, zalomený, takže se může rozlít na víc řádků - viz WrapRegisterNames).
            int melLines = showOrganPanel ? WrapRegisterNames(_selBank, RegRowStartCol(" Mel: ", _fRegBank, _fRegNumber)).Count : 0;
            int drmLines = showOrganPanel ? WrapRegisterNames(_selLiveDrmBank, RegRowStartCol(" Bic: ", _fLiveDrmBank, _fLiveDrmNumber)).Count : 0;
            int organRows = showOrganPanel ? (OrganBlankRows + midiPorts.Length + LiveTuningRows + LiveAjiRowCount() + melLines + drmLines) : 0;
            int totalRows = staffRows + organRows + WidgetPreviewRows;   // krok76: zkušební náhled dole
            if (EnsureRows(HeaderRows + totalRows))
            {
                RenderDashboard();
            }

            _grid.SetCursorPosition(0, HeaderRows);

            // ---- notové osnovy (jen u .mid, hned pod přehrávačem) ----
            if (_isMidiMode || errorMessage != null)
            {
                if (errorMessage != null)
                {
                    _grid.ForegroundColor = ConsoleColor.Red;
                    _grid.WriteLine(TextLayout.FitWidth(" CHYBA přehrávání:", Cols));
                    foreach (string line in errorLines!)
                    {
                        _grid.WriteLine(TextLayout.FitWidth($" {line}", Cols));
                    }
                    _grid.ResetColor();
                }
                else
                {
                    var notesByChannel = activeNotesSnapshot
                        .GroupBy(n => n.Channel)
                        .ToDictionary(
                            g => g.Key,
                            g => g.OrderBy(n => n.Note).ToArray());

                    // NOVÉ: osnovy kanálů jsou po čtveřicích vedle sebe v jednom řádku
                    // (121 sloupců = 4 x 30 + 1), každá čtvrtina má štítek kanálu a noty.
                    int cellWidth = Cols / StaffColumns;   // 30

                    for (int k = 0; k < usedChannels.Length; k++)
                    {
                        int channel = usedChannels[k];
                        // krok116: číslo kanálu (C01, C02...) nic neříká o tom, co
                        // na něm hraje - zobrazíme radši číslo PROGRAMU (nástroje),
                        // "lidsky" 1-128 jako jinde v aplikaci (UniR/DrmR), viz
                        // GmPianoMidiPlayer.GetChannelProgram. Bicí kanál (D10)
                        // zůstává beze změny - tam číslo programu nic neřeší.
                        string channelLabel = channel == 9 ? "D10" : $"N{_midiPlayer.GetChannelProgram(channel) + 1:D3}";
                        bool isDrumChannel = channel == 9;
                        string notes = notesByChannel.TryGetValue(channel, out var noteEntries)
                            ? string.Join(" ", noteEntries.Select(n => isDrumChannel
                                ? NoteDisplay.DrumAbbreviation(n.Note)
                                : NoteDisplay.NoteName(n.Note, n.BendCents, _midiPlayer.KeyPrefersFlats)))
                            : "";

                        string label = $" {channelLabel}:";
                        _grid.ForegroundColor = ConsoleColor.White;
                        _grid.Write(label);
                        _grid.ForegroundColor = ConsoleColor.Green;
                        _grid.Write(TextLayout.FitWidth(notes, cellWidth - label.Length));
                        _grid.ResetColor();

                        if (k % StaffColumns == StaffColumns - 1 || k == usedChannels.Length - 1)
                        {
                            _grid.WriteLine();
                        }
                    }

                    if (usedChannels.Length == 0)
                    {
                        _grid.WriteLine(TextLayout.FitWidth(" (osnovy zatím nerozpoznané)", Cols));
                    }

                    if (!string.IsNullOrEmpty(seekDiagnostic))
                    {
                        _grid.ForegroundColor = ConsoleColor.Yellow;
                        _grid.WriteLine(TextLayout.FitWidth($" [Seek] {seekDiagnostic}", Cols));
                        _grid.ResetColor();
                    }
                }
            }

            // ---- krok55: živé hraní - jen když přehrávač stojí a je připojené MIDI-IN ----
            if (showOrganPanel)
            {
                for (int i = 0; i < OrganBlankRows; i++) _grid.WriteLine();

                RenderMidiPortRows(midiPorts);

                RenderLiveTuningRow();
                RenderLiveAjiRows();

                RenderRegRow(" Mel: ", _fRegBank, _fRegNumber, _selBank);
                RenderRegRow(" Bic: ", _fLiveDrmBank, _fLiveDrmNumber, _selLiveDrmBank);
            }

            RenderWidgetPreview();   // krok76: zkušební náhled spektra/EQ/mixpultu
        }

        /// <summary>
        /// krok56: sloupec, na kterém končí pole Banka a Rej (a tedy kde začíná seznam
        /// rejstříků za nimi) - čistě z šířek polí, BEZ kreslení. Potřeba předem, aby
        /// šlo spočítat kolik řádků seznam zabere (viz RenderStatusArea), dřív než se
        /// vůbec začne kreslit (EnsureRows musí znát výšku předem).
        /// </summary>
        private static int RegRowStartCol(string label, FormField bankField, FormField numberField)
        {
            return label.Length
                + "Banka ".Length + FieldForm.FieldWidth(bankField.Parameter) + 2
                + "Rej ".Length + FieldForm.FieldWidth(numberField.Parameter) + 2;
        }

        /// <summary>
        /// krok56: jeden řádek "Banka/Rej + seznam všech rejstříků dané banky" - zápis
        /// čísla do Rej a Enter rejstřík přepne (ToggleTypedRegister/Drm, beze změny),
        /// a jestli je zapnutý se pozná podle zeleného podbarvení přímo v tomhle
        /// seznamu - samostatné pole Zap i řádek "Akt:" tím padly, je to tak kratší.
        /// </summary>
        private void RenderRegRow(string label, FormField bankField, FormField numberField, int bank)
        {
            int regRow = _grid.CursorY;
            _grid.ForegroundColor = ConsoleColor.Cyan;
            _grid.Write(label);
            WriteFormField(regRow, bankField, "Banka ", "  ");
            WriteFormField(regRow, numberField, "Rej ", "  ");

            foreach (var line in WrapRegisterNames(bank, _grid.CursorX))
            {
                foreach (var (text, active) in line)
                {
                    _grid.BackgroundColor = active ? ConsoleColor.DarkGreen : ConsoleColor.Black;
                    _grid.ForegroundColor = active ? ConsoleColor.White : ConsoleColor.Gray;
                    _grid.Write(text);
                }
                _grid.ResetColor();
                _grid.WriteLine();
            }
        }

        /// <summary>
        /// krok56: jména všech rejstříků dané banky (TE.NumbersInBank/TE.RegisterName,
        /// tedy přesně to, co je zapsané ve var ...Presets = new VoicePreset[] ... v
        /// BuildRegistry()), oddělená mezerou a zalomená na šířku řádku (Cols). Vrací
        /// řádky jako pole dvojic (text, je-aktivní) - text už obsahuje oddělující
        /// mezeru před sebou, pokud na řádku není první. firstLineStartCol = sloupec,
        /// kde na PRVNÍM řádku seznam začíná (hned za polem Rej); další řádky (pokud
        /// se nevejde) začínají od levého kraje.
        /// </summary>
        private List<(string Text, bool Active)[]> WrapRegisterNames(int bank, int firstLineStartCol)
        {
            var lines = new List<(string, bool)[]>();
            var current = new List<(string, bool)>();
            int col = firstLineStartCol;
            bool lineHasItem = false;

            foreach (int number in TE.NumbersInBank(bank))
            {
                // krok57: číslo rejstříku natvrdo před jménem ("001 Grand Piano"), ať se
                // dá vyčíst, co napsat do pole Rej, místo hádání/pokusu-omylu.
                var id = new RegisterId(bank, number);
                string name = $"{number:000} {TE.RegisterName(id) ?? "?"}";
                bool active = App.OrganEngine?.IsRegisterActive(id) ?? false;

                string piece = lineHasItem ? " " + name : name;
                if (lineHasItem && col + piece.Length > Cols)
                {
                    lines.Add(current.ToArray());
                    current = new List<(string, bool)>();
                    col = 0;
                    lineHasItem = false;
                    piece = name;
                }

                current.Add((piece, active));
                col += piece.Length;
                lineHasItem = true;
            }

            lines.Add(current.ToArray());   // i prázdný poslední řádek, když banka nemá žádný rejstřík
            return lines;
        }

    }
}
