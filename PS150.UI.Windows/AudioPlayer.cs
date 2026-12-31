using System;
using System.Net;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PS150.Core.Network;
using PS150.Core.Output;
using PS150.Core.Mixers;   // krok88: StereoMonoChannelSampleProvider, MonoChannel
using PS150.Core.Equalizers;   // krok89: GraphicEqualizer32Band

namespace PS150.UI.Windows
{
    // krok105: implementuje IStereoDspSource (společně s GmPianoMidiPlayer) -
    // FileBrowserWindow díky tomu může ovládat .mp3 i .mid stejným kódem,
    // viz FileBrowserWindow.ActiveStereoSource.
    public class AudioPlayer : IDisposable, IStereoDspSource
    {
        // ZMĚNA: místo přímo WasapiOut je výstup "trasa" (IAudioRoute) - buď
        // zvuková karta počítače (WASAPI), nebo síť (externí zvukovka, viz
        // SetNetworkTarget). Zbytek přehrávače o rozdílu nic neví.
        private IAudioRoute? _route;
        private bool _routeIsNetwork;

        private AudioFileReader? _audioFile;
        private MeteringSampleProvider? _meteringProvider;

        // krok88: zkušební zapojení - levý a pravý kanál každý přes svůj vlastní,
        // nezávislý MonoChannel (viz BuildOutput). Null, pokud zdroj není stereo
        // (StereoMonoChannelSampleProvider by jinak stejně odmítl).
        private StereoMonoChannelSampleProvider? _stereoChannelStrip;

        // krok137: hlasitost (viz Volume/BuildOutput níž) se aplikuje AŽ ZA
        // kanálovým pásem/ekvalizérem/analyzérem, ne na úrovni souboru
        // (_audioFile.Volume, jak to bylo dřív). _volumeGain se pamatuje
        // TADY (ne jen v NAudio VolumeSampleProvideru), protože BuildOutput
        // se volá i BEZ následného ručního znovunastavení Volume zvenčí
        // (např. RebuildKeepingState při změně síťového cíle/ladění) - bez
        // vlastní paměti by se hlasitost při každém takovém přestavění
        // potichu vrátila na 100 %.
        private float _volumeGain = 1.0f;
        private VolumeSampleProvider? _volumeStage;

        /// <summary>krok88: kanálový pás levého kanálu (Gain/HPF/Gate/Comp/EQ) - null, pokud právě přehrávaný soubor není stereo.</summary>
        public MonoChannel? LeftChannelStrip => _stereoChannelStrip?.Left;

        /// <summary>krok88: kanálový pás pravého kanálu (Gain/HPF/Gate/Comp/EQ) - null, pokud právě přehrávaný soubor není stereo.</summary>
        public MonoChannel? RightChannelStrip => _stereoChannelStrip?.Right;

        /// <summary>krok89: skutečný 32pásmový ekvalizér levého kanálu - null, pokud právě přehrávaný soubor není stereo.</summary>
        public GraphicEqualizer32Band? LeftEq32 => _stereoChannelStrip?.LeftEq32;

        /// <summary>krok89: skutečný 32pásmový ekvalizér pravého kanálu - null, pokud právě přehrávaný soubor není stereo.</summary>
        public GraphicEqualizer32Band? RightEq32 => _stereoChannelStrip?.RightEq32;

        /// <summary>krok96: skutečný spektrální analyzér levého kanálu (za ekvalizérem) - null, pokud právě přehrávaný soubor není stereo.</summary>
        public SpectrumAnalyzer32Band? LeftAnalyzer32 => _stereoChannelStrip?.LeftAnalyzer32;

        /// <summary>krok96: skutečný spektrální analyzér pravého kanálu (za ekvalizérem) - null, pokud právě přehrávaný soubor není stereo.</summary>
        public SpectrumAnalyzer32Band? RightAnalyzer32 => _stereoChannelStrip?.RightAnalyzer32;

        /// <summary>
        /// krok101: živé místo odběru obou analyzérů - false (výchozí) = za
        /// ekvalizérem, true = před ekvalizérem (viz StereoMonoChannelSampleProvider.
        /// AnalyzerTapPreEq). Pokud právě nehraje stereo soubor, nastavení se jen
        /// tiše neuplatní (get vrátí false) - FileBrowserWindow si ale svoje
        /// přání pamatuje ve vlastním poli a po každém Load() ho sem znovu pošle.
        /// </summary>
        public bool AnalyzerTapPreEq
        {
            get => _stereoChannelStrip?.AnalyzerTapPreEq ?? false;
            set { if (_stereoChannelStrip != null) _stereoChannelStrip.AnalyzerTapPreEq = value; }
        }

        // NOVÉ: ladění změnou rychlosti (varispeed). 1.0 = beze změny.
        // Hodnota se pamatuje i mezi soubory - nastaví se jednou (SetSpeedFactor)
        // a platí pro každý další Load(), dokud ji někdo nezmění.
        private double _speedFactor = 1.0;

        // krok120: "za chodu vyměnitelný" začátek řetězce - viz SwappableSampleProvider
        // níž a komentář u SetSpeedFactor/BuildTuningChain. Díky němu se při
        // změně transpozice/ladění nemusí zavírat a znovu otevírat zvukovka.
        private SwappableSampleProvider? _tuningSwap;

        // NOVÉ: síťový výstup. Cíl se nastavuje zvenčí (SetNetworkTarget);
        // _networkOutput je jeden proud pro všechny skladby po sobě, dokud je
        // příjemce dostupný (příjemce tak mezi skladbami nic nerestartuje).
        private IPEndPoint? _networkEndpoint;
        private ReceiverInfo? _networkInfo;
        private NetworkAudioOutput? _networkOutput;

        // krok121: co se stalo s přehráváním - viz IsActive/ReachedEnd níž.
        private bool _playRequested;   // uživatel chce, aby soubor hrál (Play bez následné Pause/Stop)
        private bool _reachedEnd;      // zvuk opravdu došel do konce souboru
        private bool _outputFailed;    // výstup skončil chybou (např. odpojená zvukovka)

        /// <summary>
        /// krok121: True, když zvuk SKUTEČNĚ došel do konce (výstupu došla data) -
        /// nezávisle na TotalTime. Ta je u MP3 s proměnným tokem bez hlavičky Xing
        /// jen odhad, klidně o minuty delší než skutečnost, takže se podle ní
        /// konec poznat nedá. Platí až do dalšího Load()/Stop().
        /// </summary>
        public bool ReachedEnd => _reachedEnd;

        /// <summary>krok121: důvod, proč výstup skončil chybou (null = bez chyby). Po chybě se na další soubor nepřechází.</summary>
        public string? ErrorMessage { get; private set; }

        /// <summary>
        /// krok121: True od Play() do Pause()/Stop(), VČETNĚ okamžiku mezi
        /// dohráním a načtením dalšího souboru. IsPlaying je v té mezeře už
        /// false, a s připojeným MIDI proto probliklo živé hraní. Po chybě
        /// výstupu je false (nic nehraje a samo už nezačne).
        /// </summary>
        public bool IsActive => _playRequested && !_outputFailed && _route != null;

        public float MaxLeftPeak { get; private set; }
        public float MaxRightPeak { get; private set; }

        /// <summary>Aktuální poměr rychlosti přehrávání (1.0 = původní).</summary>
        public double SpeedFactor => _speedFactor;

        public bool IsPlaying => _route?.State == PlaybackState.Playing;

        /// <summary>True, pokud zvuk právě jde po síti do externí zvukovky (ne do zvukovky počítače).</summary>
        public bool UsesNetwork => _routeIsNetwork;

        /// <summary>
        /// Zpoždění zvuku na straně externí zvukovky v ms (0, když se hraje lokálně).
        /// Slouží k synchronizaci obrazu u filmů.
        /// </summary>
        public int NetworkLatencyMs => _routeIsNetwork && _networkInfo != null ? _networkInfo.LatencyMs : 0;

        // ZMĚNA: časy se přepočítávají na SKUTEČNÝ čas přehrávání. Soubor
        // o délce 3:00 hraný 3 % rychleji trvá 2:55 - přesně to chceme na
        // displeji vidět, ne původní délku souboru.
        public TimeSpan CurrentTime => _audioFile == null
            ? TimeSpan.Zero
            : TimeSpan.FromTicks((long)(_audioFile.CurrentTime.Ticks / _speedFactor));

        public TimeSpan TotalTime => _audioFile == null
            ? TimeSpan.Zero
            : TimeSpan.FromTicks((long)(_audioFile.TotalTime.Ticks / _speedFactor));

        /// <summary>
        /// krok137: PŘESUNUTO za kanálový pás/ekvalizér/analyzér (viz
        /// _volumeStage v BuildOutput) - dřív to bylo _audioFile.Volume,
        /// úplně na začátku řetězce, takže ekvalizér i spektrální analyzér
        /// viděly už ztišený signál (při nízké hlasitosti tak vycházely
        /// neúměrně malé/zploštělé výchylky). Teď hlasitost mění jen to, co
        /// z nich vyjde, těsně před výstupem - EQ/analyzér vidí vždycky
        /// plnou, neztišenou úroveň souboru.
        /// </summary>
        public float Volume
        {
            get => _volumeGain;
            set
            {
                _volumeGain = Math.Clamp(value, 0f, 1f);
                if (_volumeStage != null) _volumeStage.Volume = _volumeGain;
            }
        }

        public void Load(string filePath)
        {
            Stop();

            _audioFile = new AudioFileReader(filePath);

            // Sestaví řetězec zpracování a výstup (viz BuildOutput níž).
            BuildOutput();
        }

        /// <summary>
        /// Sestaví (nebo znovu sestaví) výstupní řetězec pro právě načtený soubor:
        ///
        ///   soubor -> [varispeed -> převzorkování zpět] -> měření úrovně -> výstup
        ///
        /// kde výstup je buď WASAPI (zvukovka počítače), nebo síť (stereo,
        /// kmitočet podle příjemce).
        ///
        /// Varispeed se do řetězce vkládá JEN když je ladění zapnuté
        /// (_speedFactor se liší od 1). Bez ladění jde signál ze souboru
        /// beze změny přímo do měření a výstupu, přesně jako dřív.
        ///
        /// Jak varispeed funguje: soubor má vzorkovací kmitočet např. 44100 Hz.
        /// DeclaredRateSampleProvider tytéž vzorky pouze "prohlásí" za
        /// záznam s kmitočtem 44100 x faktor, tedy s jiným časovým krokem.
        /// WdlResamplingSampleProvider pak tenhle záznam převede zpátky na
        /// původních 44100 Hz, a právě tím se zkrátí (nebo prodlouží) doba
        /// přehrávání - stejný jev jako zrychlení gramofonové desky nebo
        /// pásku. Výška tónu i tempo se mění společně o stejný poměr.
        /// </summary>
        private void BuildOutput()
        {
            if (_audioFile == null) return;

            // Starou trasu (je-li) zrušíme, ale SOUBOR ponecháme, aby se
            // nezměnila pozice v něm. Událost o ukončení se odpojí dřív než
            // Stop(), jinak by zrušení vyvolalo falešné "doehráno".
            DisposeRoute();

            // krok120: varispeed řetězec se dřív stavěl přímo tady a při
            // KAŽDÉ změně ladění (SetSpeedFactor) se celý BuildOutput volal
            // znovu od nuly - včetně zahození a nového otevření zvukovky
            // (WasapiRoute). Na některém HW/ovladači (typicky novější, s
            // hybridní architekturou jader) umí otevření WASAPI výstupu trvat
            // i přes půl sekundy, což bylo slyšet jako zaseknutí přehrávání.
            // Teď je začátek řetězce schovaný za _tuningSwap - vyměnitelný
            // zdroj, jehož VNITŘNÍ zdroj umí SetSpeedFactor měnit za chodu,
            // beze změny downstream (metering, kanálový pás, zvukovka).
            _tuningSwap = new SwappableSampleProvider(BuildTuningChain());
            ISampleProvider chain = _tuningSwap;

            // 1. Passively inspect raw audio peaks (Pre-Fader / WinAmp style)
            _meteringProvider = new MeteringSampleProvider(chain);
            _meteringProvider.StreamVolume += OnStreamVolume;

            // krok88: zkušební zapojení dvou nezávislých MonoChannel (L a P) -
            // viz PS150.Core.Mixers.StereoMonoChannelSampleProvider. Jen když je
            // zdroj stereo (mono soubory tudy beze změny). Metering zůstává
            // PŘED tímhle zpracováním (pre-fader, viz komentář výš) - VU metr
            // tak pořád ukazuje SUROVOU úroveň souboru, ne po Gain/HPF/Gate/
            // Comp/EQ zpracování.
            ISampleProvider postChannelStrip = _meteringProvider;
            _stereoChannelStrip = null;
            if (_meteringProvider.WaveFormat.Channels == 2)
            {
                _stereoChannelStrip = new StereoMonoChannelSampleProvider(_meteringProvider);
                postChannelStrip = _stereoChannelStrip;
            }

            // krok137: hlasitost AŽ TEĎ, za kanálovým pásem/EQ/analyzérem -
            // viz komentář u Volume výš. _volumeGain přežívá i přestavění
            // řetězce beze změny (RebuildKeepingState), takže se hlasitost
            // nikdy potichu nevrátí na 100 %.
            _volumeStage = new VolumeSampleProvider(postChannelStrip) { Volume = _volumeGain };
            postChannelStrip = _volumeStage;

            // 2. Výstup: síť, je-li externí zvukovka k dispozici; jinak (nebo při
            //    jakékoliv chybě) zvukovka počítače.
            bool network = false;

            if (_networkEndpoint != null && _networkInfo != null)
            {
                try
                {
                    _route = CreateNetworkRoute(postChannelStrip);
                    network = true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioPlayer] Síťový výstup se nepodařilo vytvořit: {ex.Message}");
                    DisposeNetworkOutput();
                    _route = null;
                }
            }

            _route ??= new WasapiRoute(postChannelStrip);
            _routeIsNetwork = network;
            _route.Ended += OnRouteEnded;
        }

        private IAudioRoute CreateNetworkRoute(ISampleProvider source)
        {
            ReceiverInfo info = _networkInfo!;
            IPEndPoint endpoint = _networkEndpoint!;

            ISampleProvider net = source;

            // Na síť jde vždy stereo v kmitočtu, který příjemce očekává.
            if (net.WaveFormat.Channels == 1)
            {
                net = new MonoToStereoSampleProvider(net);
            }
            else if (net.WaveFormat.Channels > 2)
            {
                var mux = new MultiplexingSampleProvider(new[] { net }, 2);
                mux.ConnectInputToOutput(0, 0);
                mux.ConnectInputToOutput(1, 1);
                net = mux;
            }

            if (net.WaveFormat.SampleRate != info.SampleRate)
            {
                net = new WdlResamplingSampleProvider(net, info.SampleRate);
            }

            if (_networkOutput != null && _networkOutput.SampleRate != info.SampleRate)
            {
                DisposeNetworkOutput();
            }

            _networkOutput ??= new NetworkAudioOutput(endpoint.Address.ToString(), endpoint.Port, info.SampleRate, 2);

            return new NetworkRoute(net, _networkOutput, SynchronizationContext.Current);
        }

        private void DisposeRoute()
        {
            if (_route == null) return;

            _route.Ended -= OnRouteEnded;
            _route.Stop();
            _route.Dispose();
            _route = null;
            _routeIsNetwork = false;
            _tuningSwap = null;
        }

        private void DisposeNetworkOutput()
        {
            _networkOutput?.Dispose();
            _networkOutput = null;
        }

        /// <summary>
        /// NOVÉ: Nastaví (nebo zruší) cíl pro přehrávání po síti. Volá se, když
        /// se na síti objeví nebo zmizí externí zvukovka (viz AudioReceiverWatcher).
        /// Funguje i za chodu: výstup se přepne a přehrávání pokračuje na
        /// stejném místě souboru a ve stejném stavu (hraje / pauza).
        /// </summary>
        public void SetNetworkTarget(IPEndPoint? endpoint, ReceiverInfo? info)
        {
            bool wasNetwork = _networkEndpoint != null && _networkInfo != null;

            _networkEndpoint = endpoint;
            _networkInfo = info;

            bool wantNetwork = endpoint != null && info != null;

            if (!wantNetwork) DisposeNetworkOutput();

            // Nic není načtené -> hodnota se použije při příštím Load().
            if (_audioFile == null || _route == null) return;

            // Jen se obnovily parametry příjemce a trasa už je ta správná.
            if (wasNetwork == wantNetwork && _routeIsNetwork == wantNetwork) return;

            RebuildKeepingState();
        }

        /// <summary>
        /// NOVÉ: Nastaví poměr rychlosti přehrávání (ladění varispeedem).
        /// 1.0 = beze změny, 1.0595 = o půltón výš a o 5,95 % rychleji.
        /// krok120: funguje za chodu BEZ přerušení - zvukovka se nezavírá
        /// ani znovu neotevírá, vymění se jen vnitřní zdroj vzorků
        /// (_tuningSwap), viz BuildTuningChain.
        /// </summary>
        public void SetSpeedFactor(double factor)
        {
            if (double.IsNaN(factor) || double.IsInfinity(factor)) return;

            factor = Math.Clamp(factor, 0.5, 2.0);
            if (Math.Abs(factor - _speedFactor) < 1e-9) return;

            _speedFactor = factor;

            // Nic nehraje a nic není načtené -> jen si hodnotu zapamatujeme
            // pro příští Load().
            if (_audioFile == null || _route == null) return;

            // krok120: dřív tu bylo RebuildKeepingState() - to zahodilo
            // a znovu otevřelo celou zvukovku (BuildOutput). Teď se jen
            // vymění vnitřní zdroj _tuningSwap podle nového _speedFactor;
            // zvukovka (WasapiRoute) běží dál beze změny a beze zaseknutí.
            // _tuningSwap by tu neměl být nikdy null, když _route existuje
            // (BuildOutput ho vytváří vždy společně s trasou) - kdyby přesto
            // byl, chová se to jako dřív (hodnota se použije až při dalším
            // Load()/BuildOutput).
            _tuningSwap?.SetSource(BuildTuningChain());
        }

        /// <summary>
        /// krok120: sestaví (jen) varispeed část řetězce podle aktuálního
        /// _speedFactor - buď beze změny (přímo _audioFile, faktor 1.0),
        /// nebo DeclaredRate+WdlResampling (viz komentář u BuildOutput).
        /// Výstupní WaveFormat je pro KAŽDÝ faktor stejný (stejné kanály,
        /// zpátky na originalRate) - proto je bezpečné tohle vyměnit za
        /// chodu přes SwappableSampleProvider.SetSource, aniž by si toho
        /// cokoliv po proudu (metering, kanálový pás, zvukovka) vůbec všimlo.
        /// </summary>
        private ISampleProvider BuildTuningChain()
        {
            if (_audioFile == null) throw new InvalidOperationException("BuildTuningChain: soubor není načtený.");

            if (Math.Abs(_speedFactor - 1.0) <= 1e-9) return _audioFile;

            int originalRate = _audioFile.WaveFormat.SampleRate;
            int declaredRate = Math.Max(1000, (int)Math.Round(originalRate * _speedFactor));

            ISampleProvider chain = new DeclaredRateSampleProvider(_audioFile, declaredRate);
            chain = new WdlResamplingSampleProvider(chain, originalRate);
            return chain;
        }

        /// <summary>Znovu sestaví výstup a vrátí ho do stavu, v jakém byl (hraje / pauza).</summary>
        private void RebuildKeepingState()
        {
            PlaybackState stateBefore = _route?.State ?? PlaybackState.Stopped;

            BuildOutput();

            if (stateBefore == PlaybackState.Playing)
            {
                _route?.Play();
            }
            else if (stateBefore == PlaybackState.Paused)
            {
                _route?.Play();
                _route?.Pause();
            }
        }

        private void OnStreamVolume(object? sender, StreamVolumeEventArgs e)
        {
            // Pre-fader peak capture (unaffected by master output volume)
            if (e.MaxSampleValues.Length > 0) MaxLeftPeak = e.MaxSampleValues[0];
            if (e.MaxSampleValues.Length > 1) MaxRightPeak = e.MaxSampleValues[1];
            else MaxRightPeak = MaxLeftPeak;
        }

        // krok121: dřív se tu konec ověřoval proti TotalTime (u MP3 jen odhad).
        // Trasa teď sama hlásí, jestli došla data, nebo nastala chyba - po chybě
        // se na další soubor nepřechází, jinak by se proskákala celá složka.
        private void OnRouteEnded(Exception? error)
        {
            // Soubor, ze kterého nepřišel ani jeden vzorek, není dohraný, ale vadný.
            if (error == null && _audioFile != null && _audioFile.Position == 0)
            {
                error = new System.IO.InvalidDataException("V souboru není žádný zvuk.");
            }

            if (error == null)
            {
                _reachedEnd = true;
            }
            else
            {
                _outputFailed = true;
                ErrorMessage = error.Message;
            }
        }

        public void Play()
        {
            _playRequested = true;
            _outputFailed = false;
            ErrorMessage = null;
            _route?.Play();
        }

        public void Pause()
        {
            _playRequested = false;
            _route?.Pause();
        }

        public void Stop()
        {
            DisposeRoute();

            _audioFile?.Dispose();
            _audioFile = null;

            _playRequested = false;
            _reachedEnd = false;
            _outputFailed = false;
            ErrorMessage = null;

            MaxLeftPeak = 0f;
            MaxRightPeak = 0f;
        }

        /// <summary>
        /// Převine o daný počet SKUTEČNÝCH sekund (stejně jako ukazuje displej).
        /// ZMĚNA: při zapnutém ladění odpovídá jedna skutečná sekunda
        /// (_speedFactor) sekundám původního souboru, proto se posun v souboru
        /// násobí faktorem.
        /// </summary>
        public void Seek(double offsetSeconds)
        {
            if (_audioFile == null) return;

            // Vypočítáme nový čas (v čase původního souboru)
            var newTime = _audioFile.CurrentTime.Add(TimeSpan.FromSeconds(offsetSeconds * _speedFactor));

            // Ošetření hranic (nesmíme jít pod 0 ani nad celkovou délku)
            if (newTime < TimeSpan.Zero)
            {
                newTime = TimeSpan.Zero;
            }
            else if (newTime > _audioFile.TotalTime)
            {
                newTime = _audioFile.TotalTime;
            }

            _audioFile.CurrentTime = newTime;
        }

        public (float left, float right) ReadPeakLevels()
        {
            if (!IsPlaying) return (0f, 0f);
            return (MaxLeftPeak, MaxRightPeak);
        }

        public void Dispose()
        {
            Stop();
            DisposeNetworkOutput();
        }

        // ==================================================================
        // Trasy výstupu
        // ==================================================================

        private interface IAudioRoute : IDisposable
        {
            PlaybackState State { get; }
            void Play();
            void Pause();
            void Stop();

            /// <summary>Přehrávání skončilo samo: null = soubor došel, jinak chyba čtení/výstupu (krok121).</summary>
            event Action<Exception?>? Ended;
        }

        /// <summary>Zvuková karta počítače přes WASAPI (stejně jako dřív).</summary>
        private sealed class WasapiRoute : IAudioRoute
        {
            private readonly WasapiOut _out;

            public event Action<Exception?>? Ended;

            public WasapiRoute(ISampleProvider source)
            {
                _out = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
                _out.Init(source);
                _out.PlaybackStopped += OnStopped;
            }

            private void OnStopped(object? sender, StoppedEventArgs e) => Ended?.Invoke(e.Exception);

            public PlaybackState State => _out.PlaybackState;
            public void Play() => _out.Play();
            public void Pause() => _out.Pause();

            public void Stop() => _out.Stop();

            public void Dispose()
            {
                _out.PlaybackStopped -= OnStopped;
                _out.Dispose();
            }
        }

        /// <summary>
        /// Síť: vlastní vlákno čte hotové vzorky z řetězce po paketech a posílá
        /// je přes NetworkAudioOutput, který sám hlídá tempo (reálný čas).
        /// Pauza vlákno jen uspí - pakety se přestanou posílat a příjemce
        /// po vyprázdnění bufferu ztichne.
        /// </summary>
        private sealed class NetworkRoute : IAudioRoute
        {
            private readonly ISampleProvider _source;
            private readonly NetworkAudioOutput _output;
            private readonly SynchronizationContext? _context;

            private Thread? _thread;
            private volatile PlaybackState _state = PlaybackState.Stopped;
            private volatile bool _quit;

            public event Action<Exception?>? Ended;

            public NetworkRoute(ISampleProvider source, NetworkAudioOutput output, SynchronizationContext? context)
            {
                _source = source;
                _output = output;
                _context = context;
            }

            public PlaybackState State => _state;

            public void Play()
            {
                if (_thread == null)
                {
                    _quit = false;
                    _state = PlaybackState.Playing;
                    _thread = new Thread(Pump)
                    {
                        IsBackground = true,
                        Name = "AudioPlayer-Network",
                        Priority = ThreadPriority.AboveNormal
                    };
                    _thread.Start();
                }
                else
                {
                    _state = PlaybackState.Playing;
                }
            }

            public void Pause()
            {
                if (_state == PlaybackState.Playing) _state = PlaybackState.Paused;
            }

            public void Stop()
            {
                _quit = true;
                _state = PlaybackState.Stopped;

                Thread? thread = _thread;
                _thread = null;

                if (thread != null && thread != Thread.CurrentThread) thread.Join(1000);
            }

            public void Dispose() => Stop();

            private void Pump()
            {
                var buffer = new float[NetworkDefaults.PacketFrames * 2];
                bool endOfFile = false;
                Exception? failure = null;

                try
                {
                    while (!_quit)
                    {
                        if (_state != PlaybackState.Playing)
                        {
                            Thread.Sleep(5);
                            continue;
                        }

                        int read = _source.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                        {
                            endOfFile = true;
                            break;
                        }

                        _output.Write(buffer.AsSpan(0, read - read % 2));
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioPlayer] Chyba síťového výstupu: {ex.Message}");
                    failure = ex;
                }

                if ((endOfFile || failure != null) && !_quit)
                {
                    _state = PlaybackState.Stopped;

                    if (_context != null) _context.Post(_ => Ended?.Invoke(failure), null);
                    else Ended?.Invoke(failure);
                }
            }
        }

        /// <summary>
        /// Pomocník pro varispeed: předává vzorky beze změny, jen mění
        /// WaveFormat - tvrdí o nich, že mají jiný vzorkovací kmitočet, než
        /// ve skutečnosti mají. Samotné převzorkování pak udělá až
        /// WdlResamplingSampleProvider za ním.
        /// </summary>
        private sealed class DeclaredRateSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;

            public WaveFormat WaveFormat { get; }

            public DeclaredRateSampleProvider(ISampleProvider source, int declaredSampleRate)
            {
                _source = source;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(declaredSampleRate, source.WaveFormat.Channels);
            }

            public int Read(float[] buffer, int offset, int count) => _source.Read(buffer, offset, count);
        }

        /// <summary>
        /// krok120: "za chodu vyměnitelný" zdroj vzorků - Read() vždy čte z
        /// toho zdroje, který je PRÁVĚ nastavený (SetSource); zámek jen
        /// kraťoučce chrání samotnou výměnu ukazatele, ne čtení samo.
        ///
        /// WaveFormat musí zůstat u VŠECH zdrojů, které se kdy nastaví,
        /// STEJNÝ (stejný počet kanálů i vzorkovací kmitočet) - jinak by to
        /// rozhodilo všechno po proudu (metering, kanálový pás, WASAPI
        /// výstup), co si WaveFormat přečetlo jen jednou na začátku a dál ho
        /// nehlídá. BuildTuningChain tuhle podmínku splňuje sám od sebe
        /// (viz jeho komentář).
        ///
        /// Díky tomuhle se při změně transpozice/ladění (SetSpeedFactor)
        /// nemusí zavírat a znovu otevírat zvukovka - vymění se jen VNITŘNÍ
        /// zdroj (surový soubor, nebo varispeed řetězec), výstup běží dál
        /// plynule.
        /// </summary>
        private sealed class SwappableSampleProvider : ISampleProvider
        {
            private readonly object _gate = new object();
            private ISampleProvider _source;

            public SwappableSampleProvider(ISampleProvider initialSource)
            {
                _source = initialSource;
                WaveFormat = initialSource.WaveFormat;
            }

            public WaveFormat WaveFormat { get; }

            public void SetSource(ISampleProvider newSource)
            {
                if (newSource.WaveFormat.SampleRate != WaveFormat.SampleRate
                    || newSource.WaveFormat.Channels != WaveFormat.Channels)
                {
                    throw new InvalidOperationException(
                        "SwappableSampleProvider: nový zdroj má jiný vzorkovací kmitočet nebo počet kanálů.");
                }

                lock (_gate) { _source = newSource; }
            }

            public int Read(float[] buffer, int offset, int count)
            {
                ISampleProvider current;
                lock (_gate) { current = _source; }
                return current.Read(buffer, offset, count);
            }
        }
    }
}
