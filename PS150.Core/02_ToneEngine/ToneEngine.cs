using System;
using System.Collections.Generic;
using System.Collections.Concurrent;   // krok17: registr se doplňuje i z vlákna načítání SF2
using System.Linq;
using PS150.Core.Generators;
using PS150.Core.Tones;
using PS150.Core.Input;
using PS150.Core.Banks; // krok15: banky
using PS150.Core.Sampler;   // krok17: SF2

namespace PS150.Core.ToneEngine
{
    public class ActiveNote
    {
        public int NoteNumber { get; set; }     // MIDI číslo noty (např. 60 = C4)
        public RegisterId Register { get; set; } // krok15: který rejstřík (banka + číslo) tenhle hlas hraje
        public double Frequency { get; set; }   // Kmitočet v Hz (např. 261.63 Hz)
        public SynthVoice Voice { get; set; }   // Instance hlasu (Organ/Piano/Cembalo/Bell)
        public InstrumentType Instrument { get; set; }   // NOVÉ: druh nástroje (bicí, klavír...) pro směrování a sustain
        public bool UsesSustain { get; set; }            // krok17: ovládá ho sustain pedál (klavíry)
        public bool PendingRelease { get; set; }         // NOVÉ: klávesa puštěna při sešlápnutém pedálu - uvolní se až s pedálem
    }



    public class ToneEngine
    {

        private readonly double _sampleRate;

        // Seznam právě znějících hlasů - napříč VŠEMI aktivními rejstříky najednou
        private readonly List<ActiveNote> _activeNotes = new List<ActiveNote>();

        // Čísla rejstříků, které jsou právě "zataženy" (ON). Nová NoteOn vytvoří
        // hlas pro každý aktivní rejstřík zvlášť - stejná nota tak může znít
        // současně z víc rejstříků najednou (přesně jako u skutečných varhan).
        private readonly HashSet<RegisterId> _activeRegisters; // krok15: (banka, číslo) místo prostého čísla

        // Zámek chránící sdílený stav před konfliktem MIDI vlákna a Audio vlákna
        private readonly object _lock = new object();

        // krok67: ladění/transpozice pro ŽIVÉ hraní - nezávislé na ladění přehrávače
        // .mid (to je PlayerTuning/GmPianoMidiPlayer, řeší se tam pitch bendem na
        // úrovni MIDI eventů). Tohle ovlivňuje přímo frekvenci počítanou v NoteOn
        // níž, týká se tedy jen rejstříků hrajících přes ToneEngine (Organ/SF2/
        // Synth/KORG/Amiga...) - banky s vlastním živým enginem MIMO ToneEngine
        // (OPL3 banka 8, GM banka 2 - viz AudioEngine/App.xaml.cs) se tímhle zatím
        // neřídí, ty mají svoje vlastní MIDI směrování beze změny.
        //
        // krok68: klavír nemá kolečko pitch bend, ale "glissando" efekt z
        // přehrávače .mid (plynulá změna výšky už znějícího tónu při jemném
        // posunu T/A4) jde odsimulovat i tady - GenerateNextSample čte
        // ActiveNote.Frequency v KAŽDÉM vzorku, takže stačí při změně T/A4
        // přepočítat kmitočet VŠECH právě podržených not za chodu (viz
        // RetuneActiveNotes níž) - stejný výsledek, jiná cesta (přímý přepočet
        // kmitočtu místo MIDI pitch bendu).
        private double _liveTransposeSemitones = 0.0;
        public double LiveTransposeSemitones
        {
            get => _liveTransposeSemitones;
            set { _liveTransposeSemitones = value; RetuneActiveNotes(); }
        }

        private double _liveReferenceA4Hz = 440.0;
        public double LiveReferenceA4Hz
        {
            get => _liveReferenceA4Hz;
            set { _liveReferenceA4Hz = value; RetuneActiveNotes(); }
        }

        // krok69: AJI pro ŽIVÉ hraní (viz PS150.Core/02_ToneEngine/LiveAji.cs) -
        // natvrdo zadaná tónina NEBO průběžná detekce z klouzavého okna. Na
        // rozdíl od LiveTransposeSemitones/LiveReferenceA4Hz je tohle mutovatelná
        // POCO (moc nastavení na to, aby mělo každé pole svůj vlastní "set
        // spouští přepočet" - po úpravě čehokoliv v ní zavolej RetuneActiveNotes()
        // ručně, viz AudioEngine.ApplyLiveAji).
        public readonly LiveAjiSettings LiveAji = new LiveAjiSettings();

        private readonly LiveKeyDetector _liveKeyDetector = new LiveKeyDetector();
        private readonly System.Diagnostics.Stopwatch _liveClock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>krok69: zahodí vše, co AutoDetect ví o dosavadním hraní - volá se při zapnutí/vypnutí AutoDetect nebo změně jeho parametrů.</summary>
        public void ResetLiveAjiDetector() => _liveKeyDetector.Reset();

        /// <summary>
        /// krok69: text pro obrazovku - u FixedKey rovnou zadaná tónina, u
        /// AutoDetect aktuální odhad (nebo "zatím ?", dokud nehrálo dost not).
        /// Prázdný řetězec, když je AJI vypnuté.
        /// </summary>
        public string LiveAjiStatusText()
        {
            switch (LiveAji.Mode)
            {
                case LiveAjiMode.FixedKey:
                    return new PS150.Core.AjiKeySection(0.0, LiveAji.FixedTonicPc, LiveAji.FixedIsMinor).Name;
                case LiveAjiMode.AutoDetect:
                    return _liveKeyDetector.HasKey
                        ? new PS150.Core.AjiKeySection(0.0, _liveKeyDetector.TonicPc, _liveKeyDetector.IsMinor).Name
                        : "zatím ?";
                default:
                    return "";
            }
        }

        /// <summary>
        /// krok69: odchylka v centech od rovnoměrné temperatury pro danou notu -
        /// buď z AJI (FixedKey/AutoDetect, pokud už máme tóninu), nebo (AJI vypnuté
        /// nebo AutoDetect ještě nic neví) z vlastní temperatury rejstříku jako
        /// dřív (preset.Temperament.CentOffset).
        /// </summary>
        private double GetLiveCentOffset(VoicePreset preset, int noteNumber)
        {
            int rootPc;
            switch (LiveAji.Mode)
            {
                case LiveAjiMode.FixedKey:
                    rootPc = LiveAjiSettings.RelativeMajorRoot(LiveAji.FixedTonicPc, LiveAji.FixedIsMinor);
                    break;
                case LiveAjiMode.AutoDetect when _liveKeyDetector.HasKey:
                    rootPc = LiveAjiSettings.RelativeMajorRoot(_liveKeyDetector.TonicPc, _liveKeyDetector.IsMinor);
                    break;
                default:
                    return preset.Temperament.CentOffset(noteNumber);
            }

            int interval = ((noteNumber % 12) - rootPc + 12) % 12;
            return PS150.Core.AjiPlanner.OffsetCents(LiveAji.Temperament, interval);
        }

        /// <summary>
        /// krok67/69: kmitočet jedné melodické noty s aktuálním živým laděním
        /// (transpozice, A4, a buď AJI, nebo vlastní temperatura rejstříku) -
        /// společné pro NoteOn (nový úhoz) i RetuneActiveNotes (přepočet za
        /// chodu, "glissando" - viz krok68).
        /// </summary>
        private double ComputeLiveFrequency(VoicePreset preset, int noteNumber)
        {
            double tunedNote = noteNumber + LiveTransposeSemitones;
            double centOffset = GetLiveCentOffset(preset, noteNumber);
            return LiveReferenceA4Hz * Math.Pow(2.0, (tunedNote - 69) / 12.0)
                 * Math.Pow(2.0, centOffset / 1200.0);
        }

        /// <summary>krok69: ToneEngine má svoje vlastní plynoucí hodiny pro LiveKeyDetector (nezávislé na CurrentTime přehrávače .mid).</summary>
        private double LiveClockSeconds() => _liveClock.Elapsed.TotalSeconds;

        /// <summary>
        /// krok68/69: přepočítá kmitočet všech právě znějících (nebicích) not podle
        /// AKTUÁLNÍHO živého ladění (transpozice/A4/AJI) - stejný vzorec jako
        /// v NoteOn (viz ComputeLiveFrequency). Bicí rejstřík (DrumRegister) se
        /// vynechává - transpozice/AJI by tam jen posunuly, který buben zní.
        /// </summary>
        public void RetuneActiveNotes()
        {
            lock (_lock)
            {
                foreach (var note in _activeNotes)
                {
                    if (note.Register == DrumRegister) continue;
                    if (!_presetRegistry.TryGetValue(note.Register, out var preset)) continue;

                    note.Frequency = ComputeLiveFrequency(preset, note.NoteNumber);
                }
            }
        }

        // Základní zesílení výstupu. Žádné tvarování signálu (tanh apod.) záměrně
        // nepoužíváme - pro spektrální analýzu potřebujeme signál beze zkreslení.
        private const double MasterGain = 0.3;

        // Exponent kompenzace podle počtu znějících hlasů (viz GenerateNextSample).
        private const double PolyphonyCompensationExponent = 0.5;

        // krok139: DOČASNĚ vypnutá dynamika živého hraní (na přání uživatele) -
        // teď znějí živé klávesy stejně "rovně" jako .mid soubor (obojí dostane
        // velocity=1.0, bez ohledu na skutečný úhoz/MIDI vstup). Zásah je jen na
        // jednom místě (začátek NoteOn níž) - VelocityGain, CreateVoice i dynamika
        // podle velocity v PianoVoice/CembaloVoice/ElectricPianoVoice a výběr
        // vrstvy u Sf2 vzorků zůstávají beze změny, jen teď vždycky dostanou 1.0
        // místo skutečné hodnoty. Chceš-li dynamiku zase zapnout (třeba až se
        // bude hodit MIDI dynamika z klávesnice), stačí přepnout na true.
        private const bool DynamikaZapnuta = false;

        public bool ClipDetected { get; private set; }

        /// <summary>NOVÉ: MIDI kanál bicích (kanál 10 = index 9).</summary>
        public const int DrumChannel = 9;

        /// <summary>
        /// krok15: rejstřík bicí soupravy. Na kanálu 10 hraje VŽDY, ať je
        /// zapnutý nebo ne. krok40: bicí mají VLASTNÍ banku (9 - Syntetické
        /// bicí, viz Banky.cs _009_SynteticBici), nezávislou na bance 1
        /// (tóny) - stejně jako u jednoúčelového bicího modulu žádná
        /// melodická banka vedle sebe neexistuje, takže se mohlo číslo
        /// rejstříku přečíslovat z 700 na 1 (sedí teď i s názvem souboru
        /// PS150.Core/03_Percussion/_001_Drums.cs), beze strachu z kolize s
        /// Bombard16 (banka 1, taky číslo 1).
        /// </summary>
        public static readonly RegisterId DrumRegister = new RegisterId(_009_SynteticBici.Number, 1);

        // NOVÉ: sustain pedál (CC64). Týká se jen klavírních hlasů (InstrumentType.Piano).
        private bool _sustainDown;

        // --- REGISTR PRESETŮ (jediné místo, kam se musí ručně přidat nový rejstřík) ---
        // Až vytvoříš nový preset, přidej ho SEM do seznamu, jinak ho ToggleRegister
        // podle čísla nenajde.
        private static readonly ConcurrentDictionary<RegisterId, VoicePreset> _presetRegistry = new ConcurrentDictionary<RegisterId, VoicePreset>(BuildRegistry());

        // krok40: tóny (banka 1) a bicí (banka 9) jsou teď dvě NEZÁVISLÉ
        // číselné osy (viz Banky.cs _001_SyntetickeZvuky/_009_SynteticBici) -
        // RegisterPresets níž je spojuje dohromady do jednoho _presetRegistry,
        // ale kolize se hlídá jen uvnitř stejné banky, takže třeba Bombard16
        // (banka 1, číslo 1) a bicí (banka 9, číslo 1) si navzájem nepřekáží.
        private static Dictionary<RegisterId, VoicePreset> BuildRegistry()
        {
            var tonalPresets = new VoicePreset[]
            {
                _001_Bombard16.Preset,
                _002_ViolnBas16.Preset,
                _007_HVTrumpet8.Preset,
                _085_Aeolus.Preset,
                _108_VoxCelesta.Preset,
                _200_Piano_Petrof.Preset,
                _201_Piano_Eletricke.Preset,
                _202_Piano_LimonadovyJoe.Preset,
                // krok108: přečíslováno z 300 na 203 a přestěhováno z
                // (zrušeného) _300_Cembalo.cs do _200_Keyboards.cs - viz
                // komentář tam a v RegisterNumbers.cs.
                _203_Cembalo_RandallHopkirk.Preset,
                _500_Piano_Additivni.Preset,
                _501_Cembalo_Additivni.Preset,
                _400_Zvon_Zikmund.Preset,
                _600_Strings.Preset,
            };

            var drumPresets = new VoicePreset[]
            {
                _001_Drums.Preset,   // krok40: banka 9 (Syntetické bicí), viz PS150.Core/03_Percussion/_001_Drums.cs
            };

            var dict = new Dictionary<RegisterId, VoicePreset>();
            RegisterPresets(dict, _001_SyntetickeZvuky.Number, tonalPresets);
            RegisterPresets(dict, _009_SynteticBici.Number, drumPresets);
            return dict;
        }

        /// <summary>
        /// krok40: zaregistruje seznam presetů do JEDNÉ konkrétní banky -
        /// volá se zvlášť pro tóny (banka 1) a zvlášť pro bicí (banka 9),
        /// takže se kolize čísel hlídá jen uvnitř stejné banky, nikdy napříč
        /// (viz BuildRegistry výš).
        /// </summary>
        private static void RegisterPresets(Dictionary<RegisterId, VoicePreset> dict, int bank, VoicePreset[] presets)
        {
            foreach (var preset in presets)
            {
                if (preset.Number <= 0)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ToneEngine] Preset '{preset.Name}' nemá platné Number ({preset.Number}) - přeskočen.");
                    continue;
                }

                var id = new RegisterId(bank, preset.Number);

                if (dict.ContainsKey(id))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ToneEngine] Kolize rejstříku {id} mezi '{dict[id].Name}' " +
                        $"a '{preset.Name}' - použit první, druhý ignorován.");
                    continue;
                }

                dict[id] = preset;
            }
        }

        // Parametr temperament tu zůstává kvůli zpětné kompatibilitě (kdyby ho
        // někde volalo starší UI), ale už se nepoužívá - ladění se teď určuje
        // ZVLÁŠŤ pro každý rejstřík podle VoicePreset.Temperament (viz NoteOn
        // níž), ne jednou společně pro celý engine.
        public ToneEngine(double sampleRate = 44100.0, Temperament? temperament = null)
        {
            _sampleRate = sampleRate;

            // Výchozí stav při startu aplikace - ať to hned po spuštění hraje
            // (jako doteď), ne že by bylo úplně potichu, dokud něco nezmáčkneš.
            _activeRegisters = new HashSet<RegisterId>();
            var startId = new RegisterId(_001_SyntetickeZvuky.Number, 1);
            if (_presetRegistry.ContainsKey(startId))
            {
                _activeRegisters.Add(startId);
            }
        }

        // =========================================================================
        // OVLÁDÁNÍ REJSTŘÍKŮ (volá VGA panel / budoucí UI)
        // =========================================================================

        /// <summary>
        /// Přepne rejstřík podle čísla ON/OFF. Vrací true = teď je ON, false = teď
        /// je OFF nebo číslo vůbec neexistuje v registru presetů (neplatné číslo
        /// se prostě tiše ignoruje, nic nespadne).
        /// </summary>
        /// <summary>
        /// krok17: číslo rejstříku pro preset z SF2 = MSB*1000 + program (B000 P040 = 40, B008 P040 = 8040);
        /// bicí kity (B128) mají 9000 + program. Čísla odpovídají výpisu v .info.txt banky.
        /// </summary>
        public static int Sf2RegisterNumber(int msb, int program) => msb == 128 ? 9000 + program : msb * 1000 + program;

        /// <summary>krok17: zapíše presety načtené banky SF2 do registru. Vrací počet přidaných rejstříků.</summary>
        public static int RegisterSf2Bank(int bankNumber, Sf2Bank bank)
        {
            int count = 0;
            foreach (var p in bank.Presets)
            {
                int number = Sf2RegisterNumber(p.Bank, p.Program);
                var preset = new VoicePreset
                {
                    Name = p.Name,
                    Number = number,
                    Instrument = InstrumentType.Sample,
                    // krok116: Sf2Preset se přestěhoval do VoicePreset.Sample (SamplePreset).
                    Sample = new SamplePreset { Sf2Preset = p },
                    SustainPedal = p.Bank == 0 && p.Program < 8   // klavíry (GM 0-7) ovládá pedál
                };
                if (_presetRegistry.TryAdd(new RegisterId(bankNumber, number), preset)) count++;
            }
            return count;
        }

        /// <summary>
        /// krok58: obdoba RegisterSf2Bank, ale pro OPL3/GENMIDI.op2 (banka 8) - zapíše
        /// jen MELODICKÉ nástroje (128, číslováno 1-128 podle GM programu), bicí mapu
        /// (Op2Bank.Percussion) neregistruje (bicí na OPL3 se dnes nevybírají jako
        /// rejstřík, viz komentář u DrmR v GmPianoMidiPlayer). Presety dostanou
        /// InstrumentType.External - ŽÁDNÝ skutečný zvuk odsud nejde (viz SilentVoice),
        /// ten hraje samostatný živý OplMidiSynth (viz AudioEngine.AttachLiveOpl);
        /// tohle slouží jen k tomu, aby rejstřík šel zobrazit/zapnout/vypnout stejně
        /// jako kterýkoliv jiný (formulář Mel:/Bic: o tom nemusí vědět nic navíc).
        /// </summary>
        public static int RegisterOp2Bank(int bankNumber, Op2Bank bank)
        {
            int count = 0;
            for (int i = 0; i < bank.Melodic.Length; i++)
            {
                int number = i + 1;   // GM program 1-128, stejná konvence jako v Rej
                var preset = new VoicePreset
                {
                    Name = bank.Melodic[i].Name,
                    Number = number,
                    Instrument = InstrumentType.External
                };
                if (_presetRegistry.TryAdd(new RegisterId(bankNumber, number), preset)) count++;
            }
            return count;
        }

        /// <summary>
        /// krok114: obnoveno po smazání v kroku102 - obdoba RegisterOp2Bank, ale
        /// pro banku 2 (Windows "Microsoft GS Wavetable Synth"). Zapíše 128
        /// melodických rejstříků (GM program 1-128, "lidské" číslování stejné
        /// jako Rej/UniR jinde) se jmény z GeneralMidiNames.Melodic. Stejně jako
        /// u OPL3 (InstrumentType.External) odsud NEJDE žádný skutečný zvuk -
        /// ten hraje buď GsWavetableFileSynth (přehrávání souboru,
        /// GmPianoMidiPlayer.cs), nebo GsWavetableLiveSynth (živé hraní,
        /// App.xaml.cs) - tohle slouží jen k tomu, aby šel rejstřík
        /// zobrazit/zapnout/vypnout ve formuláři (Mel:/Bic:/Banka) stejně jako
        /// kterýkoliv jiný. Bicí (kanál D10) se tu neregistrují vůbec - GM má
        /// na kanálu D10 jen jednu univerzální bicí sadu, žádné přepínání kitů
        /// jako rejstřík (stejné omezení jako u banky 8/OPL3).
        /// </summary>
        public static int RegisterGeneralMidiBank(int bankNumber)
        {
            int count = 0;
            var names = PS150.Core.Sampler.GeneralMidiNames.Melodic;
            for (int i = 0; i < names.Length; i++)
            {
                int number = i + 1;   // GM program 1-128, stejná konvence jako v Rej
                var preset = new VoicePreset
                {
                    Name = names[i],
                    Number = number,
                    Instrument = InstrumentType.External
                };
                if (_presetRegistry.TryAdd(new RegisterId(bankNumber, number), preset)) count++;
            }
            return count;
        }

        // krok16: dotazy na registr pro formulář (banky, čísla rejstříků v bance, jméno rejstříku).

        /// <summary>Čísla bank, které mají aspoň jeden rejstřík (vzestupně). Později se omezí nastavením povolených bank.</summary>
        public static IReadOnlyList<int> Banks =>
            _presetRegistry.Keys.Select(k => k.Bank).Distinct().OrderBy(b => b).ToList();

        /// <summary>Čísla rejstříků v dané bance (vzestupně).</summary>
        public static IReadOnlyList<int> NumbersInBank(int bank) =>
            _presetRegistry.Keys.Where(k => k.Bank == bank).Select(k => k.Number).OrderBy(n => n).ToList();

        /// <summary>
        /// krok45: najde skutečně definovaný rejstřík v dané bance pro zadané
        /// číslo - když zadané číslo přesně neexistuje (prázdné místo v
        /// číslování, např. 150 mezi 108 a 200 - viz BuildRegistry), vrátí
        /// nejbližší NIŽŠÍ definované číslo (ten "poslední možný" před
        /// zadaným), ne zadané číslo samo. Když banka nemá žádný rejstřík
        /// nižší nebo rovný zadanému, vrátí aspoň nejnižší, co v bance je.
        /// Null jen když banka nemá vůbec žádný rejstřík.
        /// </summary>
        public static int? NearestDefinedRegisterNumber(int bank, int requested)
        {
            if (_presetRegistry.ContainsKey(new RegisterId(bank, requested)))
                return requested;

            var numbers = NumbersInBank(bank);   // vzestupně
            if (numbers.Count == 0) return null;

            int? best = null;
            foreach (var n in numbers)
            {
                if (n <= requested) best = n;
                else break;
            }
            return best ?? numbers[0];
        }

        /// <summary>Jméno rejstříku nebo null, když v registru není.</summary>
        public static string? RegisterName(RegisterId id) =>
            _presetRegistry.TryGetValue(id, out var preset) ? preset.Name : null;

        public static bool RegisterExists(RegisterId id) => _presetRegistry.ContainsKey(id);

        /// <summary>
        /// krok15: zpětně kompatibilní zadání jen čísla (bez banky). Najde banku, ve které
        /// číslo existuje (při shodě vyhraje nižší číslo banky). Do formuláře s bankami
        /// (krok16) se tohle nahradí explicitní volbou banky.
        /// </summary>
        public bool TryResolveRegister(int number, out RegisterId id)
        {
            bool found = false;
            id = default;
            foreach (var key in _presetRegistry.Keys)
            {
                if (key.Number != number) continue;
                if (!found || key.Bank < id.Bank) { id = key; found = true; }
            }
            return found;
        }

        public bool ToggleRegister(int number)
        {
            return TryResolveRegister(number, out var id) && ToggleRegister(id);
        }

        public bool ToggleRegister(RegisterId number)
        {
            if (!_presetRegistry.ContainsKey(number))
                return false;

            lock (_lock)
            {
                if (_activeRegisters.Contains(number))
                {
                    _activeRegisters.Remove(number);

                    // Vypnutí rejstříku = "nehraj už na něm nové tóny", ne "umlč
                    // násilně, co už zní". Necháme doznít přirozeným Release.
                    foreach (var note in _activeNotes)
                    {
                        if (note.Register == number)
                        {
                            note.PendingRelease = false;
                            note.Voice.NoteOff();
                        }
                    }

                    return false;
                }
                else
                {
                    _activeRegisters.Add(number);
                    return true;
                }
            }
        }

        /// <summary>
        /// krok66: na rozdíl od ToggleRegister (rejstřík zhasne, ale rozeznělé tóny
        /// nechá doznít přirozeným Release - viz komentář výš) tohle OKAMŽITĚ
        /// odstraní všechny znějící tóny daného rejstříku, BEZ dozvuku - příští
        /// vzorek už z nich nic negeneruje. Pro tvrdé přepnutí melodické banky
        /// (viz AudioEngine.HardSwitchMelodicBank).
        /// </summary>
        public void KillRegister(RegisterId number)
        {
            lock (_lock)
            {
                _activeRegisters.Remove(number);
                for (int i = _activeNotes.Count - 1; i >= 0; i--)
                {
                    if (_activeNotes[i].Register == number) _activeNotes.RemoveAt(i);
                }
            }
        }

        public bool IsRegisterActive(RegisterId number)
        {
            lock (_lock)
            {
                return _activeRegisters.Contains(number);
            }
        }

        /// <summary>
        /// krok44: vypne VŠECHNY právě zatažené rejstříky a zapne JEN ten
        /// zadaný - na rozdíl od ToggleRegister (pro živé hraní, kde se
        /// rejstříky kombinují/tutti/pléno) tohle je pro přehrávání .mid
        /// souborů přes syntetiku, kde stačí jeden rejstřík najednou (viz
        /// SyntheticMidiSynth.SetSyntheticRegister). Neplatné číslo (není v
        /// registru) celou operaci tiše přeskočí - nic se nezmění.
        /// </summary>
        public void SetSoleActiveRegister(RegisterId id)
        {
            if (!_presetRegistry.ContainsKey(id))
                return;

            lock (_lock)
            {
                foreach (var active in _activeRegisters.ToArray())
                {
                    if (active == id) continue;
                    _activeRegisters.Remove(active);

                    foreach (var note in _activeNotes)
                    {
                        if (note.Register == active)
                        {
                            note.PendingRelease = false;
                            note.Voice.NoteOff();
                        }
                    }
                }

                _activeRegisters.Add(id);
            }
        }

        public IReadOnlyCollection<RegisterId> ActiveRegisters
        {
            get
            {
                lock (_lock)
                {
                    return _activeRegisters.ToArray();
                }
            }
        }

        // =========================================================================
        // 1. REAKCE NA MIDI / KLÁVESNICI (Volá se při stisku a pustití klávesy)
        // =========================================================================

        /// <summary>
        /// ZMĚNA: směrování podle MIDI kanálu a dynamika.
        ///  - kanál 10 (index 9) hraje vždy bicí soupravu (DrumRegister, banka 9 - viz Banky.cs), číslo noty vybírá buben,
        ///  - ostatní kanály hrají zapnuté rejstříky kromě bicích,
        ///  - velocity (0..1) určuje hlasitost bicích, klavíru a dalších úhozových nástrojů
        ///    (varhany dynamiku nemají).
        /// </summary>
        public void NoteOn(int noteNumber, int channel = 0, double velocity = 1.0)
        {
            lock (_lock)
            {
                // krok139: viz komentář u DynamikaZapnuta výš - dočasně nahradí
                // skutečnou dynamiku (živou i ze souboru) pevnou hodnotou 1.0.
                if (!DynamikaZapnuta) velocity = 1.0;

                bool drumChannel = channel == DrumChannel;

                IEnumerable<RegisterId> registers;
                if (drumChannel)
                    registers = new[] { DrumRegister };
                else
                    registers = _activeRegisters.ToArray();

                // krok69: detektor se krmí JEDNOU za fyzický úhoz, ne jednou za
                // aktivní rejstřík - jinak by při tutti (víc rejstříků najednou)
                // ta samá nota navyšovala histogram tolikrát, kolik rejstříků zrovna
                // hraje. Bicí kanál se sem vůbec neposílá (viz AjiPlanner.PercussionChannel).
                if (!drumChannel && LiveAji.Mode == LiveAjiMode.AutoDetect)
                {
                    _liveKeyDetector.NoteOn(noteNumber, LiveClockSeconds(), LiveAji);
                }

                foreach (var registerNumber in registers)
                {
                    if (!_presetRegistry.TryGetValue(registerNumber, out var preset))
                        continue; // pro jistotu - nemělo by nastat

                    // Bicí na melodických kanálech nehrají (zapnutý bicí rejstřík by jinak
                    // z každé klávesy dělal buben).
                    if (!drumChannel && preset.Instrument == InstrumentType.Drums)
                        continue;

                    // Kmitočet se počítá zvlášť pro každý rejstřík podle jeho vlastní
                    // temperatury (preset.Temperament), nebo podle AJI (krok69) -
                    // viz ComputeLiveFrequency. krok67: ŽIVÉ ladění/transpozice se
                    // týká jen melodických kanálů - bicí rejstřík vybírá KONKRÉTNÍ
                    // buben podle čísla noty, transpozice by tam jen posunula, který
                    // buben zazní, ne jeho výšku.
                    double freq = drumChannel
                        ? 440.0 * Math.Pow(2.0, (noteNumber - 69) / 12.0)
                        : ComputeLiveFrequency(preset, noteNumber);

                    double gain = VelocityGain(preset.Instrument, velocity);

                    // Pokud tahle kombinace (nota + rejstřík) už hraje, jen ji
                    // znovu "nadechneme" (retrigger), nevytváříme duplicitní instanci.
                    var existing = _activeNotes.Find(n =>
                        n.NoteNumber == noteNumber && n.Register == registerNumber);

                    // krok17: vzorkový hlas se při opakovaném úderu neretriggeruje, starý se rychle umlčí a začne nový
                    // (jiná rychlost úhozu = jiná vrstva vzorku).
                    if (existing != null && preset.Instrument == InstrumentType.Sample)
                    {
                        (existing.Voice as SampleVoice)?.Choke();
                        existing = null;
                    }

                    if (existing != null)
                    {
                        existing.Voice.Velocity = gain;
                        existing.PendingRelease = false;
                        existing.Voice.NoteOn();
                        existing.Frequency = freq;
                        continue;
                    }

                    var voice = CreateVoice(preset, noteNumber, velocity, _sampleRate);
                    voice.Velocity = gain;
                    voice.NoteOn();

                    // krok17: exkluzivní třída SF2 (hi-hat): nový úder umlčí ostatní hlasy stejné třídy v tomto rejstříku
                    if (voice is SampleVoice sampleVoice && sampleVoice.ExclusiveClass > 0)
                    {
                        foreach (var other in _activeNotes)
                        {
                            if (other.Register == registerNumber && other.NoteNumber != noteNumber
                                && other.Voice is SampleVoice ov && ov.ExclusiveClass == sampleVoice.ExclusiveClass)
                                ov.Choke();
                        }
                    }

                    _activeNotes.Add(new ActiveNote
                    {
                        NoteNumber = noteNumber,
                        Register = registerNumber,
                        Frequency = freq,
                        Voice = voice,
                        UsesSustain = preset.Instrument == InstrumentType.Piano || preset.SustainPedal,
                        Instrument = preset.Instrument
                    });
                }
            }
        }

        public void NoteOff(int noteNumber, int channel = 0)
        {
            // Bicí se NoteOff nezastavují - každý úder doznívá sám podle své obálky
            // (elektronické bicí posílají NoteOff hned po úderu a ten by zvuk useknul).
            if (channel == DrumChannel) return;

            lock (_lock)
            {
                for (int i = 0; i < _activeNotes.Count; i++)
                {
                    var active = _activeNotes[i];
                    if (active.NoteNumber != noteNumber || active.Instrument == InstrumentType.Drums) continue;

                    // Sešlápnutý pedál drží klavírní noty, uvolní se až s ním.
                    if (_sustainDown && active.UsesSustain)
                        active.PendingRelease = true;
                    else
                        active.Voice?.NoteOff();
                }
            }
        }

        /// <summary>NOVÉ: pedál sustain (MIDI CC64). Platí jen pro klavírní rejstříky, varhany a ostatní ho ignorují.</summary>
        public void SetSustain(bool down)
        {
            lock (_lock)
            {
                _sustainDown = down;
                if (down) return;

                foreach (var active in _activeNotes)
                {
                    if (!active.PendingRelease) continue;
                    active.PendingRelease = false;
                    active.Voice?.NoteOff();
                }
            }
        }

        /// <summary>
        /// NOVÉ: hlasitost podle dynamiky úhozu. Bicí jdou přímo podle velocity (slabý úder = tichý),
        /// klavír a ostatní úhozové nástroje mají mírný základ, ať jemný úhoz úplně nezmizí.
        /// Varhany dynamiku nemají.
        /// </summary>
        private static double VelocityGain(InstrumentType instrument, double velocity)
        {
            velocity = Math.Clamp(velocity, 0.0, 1.0);

            switch (instrument)
            {
                case InstrumentType.Drums:
                    return velocity;
                case InstrumentType.Organ:
                    return 1.0;
                case InstrumentType.Sample:
                    // krok115: krok17 předpokládal, že dynamiku zařídí jen VÝBĚR
                    // vrstvy/zóny podle velocity (Sf2Bank.Match) - stejný předpoklad
                    // se ukázal mylný už u přehrávání SOUBORU .mid a byl opraven v
                    // kroku27 (viz Sf2MidiSynth.Read - gain tam dnes škáluje i
                    // kvadrátem velocity, ne jen výběrem zóny). Tahle metoda (živé
                    // hraní přes ToneEngine) tu opravu nikdy nedostala - proto banky
                    // 003-007 (InstrumentType.Sample) z klávesnice dynamiku vůbec
                    // neukazovaly, na rozdíl od bank 002/008 (InstrumentType.External,
                    // tahle metoda se jich netýká - mají dynamiku přímo z Windows/OPL3)
                    // a banky 001 (InstrumentType.Organ, kde žádná dynamika správně
                    // není). Stejná kvadratická GM křivka jako v Sf2MidiSynth.Read.
                    return velocity * velocity;
                default:
                    return 0.25 + 0.75 * velocity;
            }
        }

        // Vybere správnou třídu hlasu podle preset.Instrument. Všechny čtyři třídy
        // dědí ze SynthVoice, takže se dají držet v jednom společném seznamu.
        private static SynthVoice CreateVoice(VoicePreset preset, int noteNumber, double velocity, double sampleRate)
        {
            switch (preset.Instrument)
            {
                case InstrumentType.Sample:
                    {
                        int vel127 = Math.Clamp((int)Math.Round(velocity * 127.0), 1, 127);
                        var zones = preset.Sample.Sf2Preset?.Match(noteNumber, vel127) ?? new List<Sf2Zone>();
                        return new SampleVoice(zones, sampleRate);
                    }
                case InstrumentType.Piano:
                    // krok107: PianoVoice teď navíc chce velocity (tvaruje
                    // buzení struny - viz KarplusStrongString.Excite).
                    return new PianoVoice(preset, velocity, sampleRate);
                case InstrumentType.Cembalo:
                    // krok107: stejně tak CembaloVoice (vliv je tam ale
                    // záměrně mnohem slabší, viz CembaloVoice.cs).
                    return new CembaloVoice(preset, velocity, sampleRate);
                case InstrumentType.ElectricPiano:
                    // krok107: nový modální hlas (tine/reed, ne struna) - viz
                    // 13_ElectricPianoVoice.cs. Velocity ovlivňuje sílu
                    // "bark" nelinearity snímače, ne hlasitost.
                    return new ElectricPianoVoice(preset, velocity, sampleRate);
                case InstrumentType.Bell:
                    return new BellVoice(preset, sampleRate);
                case InstrumentType.AdditiveString:
                    return new AdditiveStringVoice(preset, sampleRate);
                case InstrumentType.Drums:
                    // Na rozdíl od ostatních hlasů potřebuje vědět KTEROU
                    // notu hrát (číslo noty = výběr zvuku, ne výška) - viz
                    // DrumVoice.cs a komentář u DrumParameter.
                    return new DrumVoice(preset, noteNumber, sampleRate);
                case InstrumentType.External:
                    // krok58/61: skutečný zvuk hraje mimo ToneEngine (živý
                    // OplMidiSynth / Windows GS Wavetable) - tenhle hlas jen
                    // bezhlučně drží místo, viz SilentVoice.cs.
                    return new SilentVoice(sampleRate);
                case InstrumentType.Organ:
                default:
                    // krok23: noteNumber se předává kvůli AmplitudeEnvelope (interpolace síly alikvot podle hrané noty).
                    return new OrganVoice(preset, noteNumber, sampleRate);
            }
        }

        // =========================================================================
        // 2. GENEROVÁNÍ ZVUKU PRO ZVUKOVKU (Volá audio karta v reálném čase)
        // =========================================================================

        /// <summary>
        /// ZMĚNA: jeden mono vzorek (dřív tři pásma). Rozdělení na hloubky/středy/výšky
        /// pro reproduktory patří až do výhybky na výstupu, ne do syntezátoru.
        /// </summary>
        public double GenerateNextSample()
        {
            double mixedSample = 0.0;
            int voiceCount;

            lock (_lock)
            {
                voiceCount = _activeNotes.Count;

                for (int i = _activeNotes.Count - 1; i >= 0; i--)
                {
                    var activeNote = _activeNotes[i];

                    if (activeNote?.Voice != null)
                    {
                        mixedSample += activeNote.Voice.GenerateSample(activeNote.Frequency);

                        if (activeNote.Voice.IsFinished)
                        {
                            _activeNotes.RemoveAt(i);
                        }
                    }
                }
            }

            // Preventivní kompenzace podle počtu znějících hlasů (N nezávislých
            // zdrojů se sčítá jako √N, ne lineárně).
            double compensation = voiceCount > 1
                ? 1.0 / Math.Pow(voiceCount, PolyphonyCompensationExponent)
                : 1.0;

            double gained = mixedSample * (MasterGain * compensation);

            ClipDetected = Math.Abs(gained) > 1.0;

            return Math.Clamp(gained, -1.0, 1.0);
        }
    }
}
