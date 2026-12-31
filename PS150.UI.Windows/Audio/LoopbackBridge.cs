using System;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PS150.Core.Filters;   // krok132: StereoCrossover2Way - viz StereoToFourChannelCrossover
using PS150.Core.Network;
using PS150.Core.Output;

namespace PS150.UI.Windows.Audio
{
    /// <summary>
    /// krok135: kam (a jak) jde síťová trasa LoopbackBridge - TŘI plánované
    /// hardwarové topologie (viz chat, uživatel má teď k dispozici jedno
    /// ESP32, druhé i oba PCM5102a přijdou v pondělí - signálová cesta se ale
    /// připravuje na všechny tři dopředu):
    ///
    ///   PlainStereo        - 1x ESP32, 1x PCM5102a (2 výstupy) - obyčejné
    ///                        stereo beze změny, žádná PC-side výhybka
    ///                        (dosavadní/výchozí chování).
    ///   SplitBandsOneEsp   - 1x ESP32, 2x PCM5102a (4 výstupy) - PC-side
    ///                        2pásmová výhybka rozdělí stereo na 4 kanály
    ///                        (výškyL, výškyP, hloubkyL, hloubkyP), oba DACy
    ///                        na TOM SAMÉM ESP32 (vyžaduje úpravu firmwaru na
    ///                        příjem 4 kanálů - zatím neověřeno).
    ///   SplitBandsPerCabinet - 2x ESP32, KAŽDÁ reprobedna svoje 1x PCM5102a
    ///                        (2 výstupy = výšky+hloubky TÉ JEDNÉ reprobedny,
    ///                        z JEDNOHO vybraného stereo kanálu - L nebo P,
    ///                        viz CabinetChannel). Fyzicky zatím k dispozici
    ///                        jen JEDNO ESP32 - testuje se tedy vždycky jen
    ///                        jedna reprobedna najednou, podle toho, který
    ///                        kanál je zrovna vybraný v CabinetChannel.
    ///                        Rozeslání na DVĚ SOUČASNĚ běžící ESP32 (a jejich
    ///                        časová synchronizace) je samostatný, zatím
    ///                        neřešený krok (AudioReceiverWatcher je pořád
    ///                        postavené na jednom přijímači).
    ///
    /// ZATÍM NATVRDO V KÓDU (uživatelovo přání - "zatím bohatě bude stačit
    /// natvrdo") - přepnutí topologie znamená změnit konstantu OutputMode
    /// níž a přebuildovat. Výjimka je CabinetChannel (viz níž) - ten JE
    /// zadávací pole (FileBrowserWindow "Repro"), protože se bude přepínat
    /// za provozu podle toho, kterou reprobednu zrovna laboruje.
    /// </summary>
    internal enum NetworkOutputMode
    {
        PlainStereo,
        SplitBandsOneEsp,
        SplitBandsPerCabinet
    }

    /// <summary>
    /// Univerzální zvukový most PC -> ESP32: zapne/vypne WASAPI loopback
    /// capture (síťová trasa) podle toho, jestli ESP32 zrovna odpovídá na
    /// síti (viz AudioReceiverWatcher.Changed ve FileBrowserWindow), a
    /// zachycené vzorky přetéká do NetworkAudioOutput (stejná třída, co
    /// používá i AudioPlayer/ASROCK).
    ///
    /// Zachytává VŠECHNO, co Windows posílá na výchozí výstupní zařízení -
    /// je jedno, jestli to hraje PS150 samotné (AudioPlayer), GM MIDI banka,
    /// Opera, VLC, nebo cokoliv jiného. Jede to jen, dokud je tohle okno
    /// (FileBrowserWindow) otevřené - stačí mít PS150 puštěné (klidně v
    /// režimu "stop", nic nemusí hrát) a sledovat třeba video na YouTube
    /// v Opeře - zvuk z toho půjde na ESP32 stejně.
    ///
    /// AudioPlayer sám o sobě na ESP32 NEPOSÍLÁ (viz komentář u
    /// FileBrowserWindow.OnReceiverChanged) - vždycky hraje jen na zvukovku
    /// počítače, a tenhle most ho zachytí stejně jako cokoliv jiného. Kdyby
    /// AudioPlayer posílal na ESP přímo A ZÁROVEŇ tenhle most zachytával tu
    /// samou zvukovku, mluvili by na ESP dva nezávislí odesílatelé najednou
    /// a popletly by se jim proudy (stream_id).
    ///
    /// Žádné automatické ztlumování/zesilování zvukovky počítače - defaultní
    /// výstup (sluchátka v jacku na cestách, nebo prázdný nezapojený jack
    /// doma) hraje pořád normálně dál, bez ohledu na to, jestli zrovna jede
    /// i tenhle most.
    ///
    /// krok123: DVĚ NEZÁVISLÉ WASAPI loopback capture trasy, ne jedna sdílená:
    /// 1) síťová (_capture/_output/Pump) - pořád gated podle ESP32 na síti,
    ///    beze změny oproti dřívějšku (nemá smysl pálit UDP pakety do
    ///    prázdna, když nikdo neposlouchá).
    /// 2) metrová (_meterCapture/MeterPump) - VŽDY zapnutá (StartMetering
    ///    volá FileBrowserWindow jednou při startu okna), nezávisle na tom,
    ///    jestli je ESP32 na síti. Jen pro VU metr, žádný WdlResampling (ten
    ///    je potřeba jen kvůli cílovému vzorkovacímu kmitočtu ESP32 - pro
    ///    čisté měření peaku je jedno).
    /// WASAPI loopback capture není exkluzivní - víc nezávislých odběratelů
    /// stejného výchozího výstupního zařízení najednou je běžně podporované
    /// (stejně jako když dvě různé appky dělají loopback capture současně).
    /// </summary>
    public sealed class LoopbackBridge : IDisposable
    {
        // krok132: PŘEPÍNAČ NATVRDO V KÓDU (viz NetworkOutputMode) - uživatel
        // zatím nechce UI, jen tenhle jeden řádek + rebuild.
        private const NetworkOutputMode OutputMode = NetworkOutputMode.PlainStereo;

        // krok132: !!! BEZPEČNOSTNĚ DŮLEŽITÁ HODNOTA, NASTAVIT PŘED POUŽITÍM
        // SplitBandsOneEsp/SplitBandsPerCabinet !!! - dělicí kmitočet skutečné
        // (ne testovací) výhybky mezi výškovým a hloubkovým reproduktorem.
        // Číslo níž (2500 Hz) je jen OPATRNÝ ODHAD podle dolní hranice z
        // datasheetu tweeteru (TVM ARV-104-03/8, 2500-18000 Hz) - NENÍ to
        // změřený/navržený dělicí kmitočet dvoupásmové soustavy. Dokud se
        // neověří skutečným měřením (impedanční sweep/mikrofon), nech
        // OutputMode na PlainStereo. Sdílené pro OBĚ rozdělené topologie.
        private const double SplitCrossoverHz = 2500.0;

        // krok132: vyrovnání citlivosti mezi reproduktory (dB, stejná
        // konvence jako MonoChannel.GainDb a ostatní zesílení v PS150) -
        // výchozí 0 dB (neutrální/bezpečné), dokud se neudělá reálné měření
        // citlivosti obou reproduktorů. Sdílené pro OBĚ rozdělené topologie.
        private const double TweeterTrimDb = 0.0;
        private const double WooferTrimDb = 0.0;

        // krok135: JEDINÁ za-provozu přepínatelná volba v téhle třídě (na
        // rozdíl od OutputMode a konstant výš) - která reprobedna (stereo
        // kanál) se zrovna posílá na JEDINÉ fyzicky dostupné ESP32 v
        // SplitBandsPerCabinet. 0 = levý, 1 = pravý. Volatilní int stačí
        // (jediný writer - UI vlákno přes FormField "Repro", jediný čtenář -
        // Pump vlákno přes _channelSelector v StereoToCabinetCrossover),
        // stejný princip jako _peakL/_peakR níž.
        private volatile int _cabinetChannel;

        /// <summary>0 = levý kanál/reprobedna, 1 = pravý - platí jen pro NetworkOutputMode.SplitBandsPerCabinet.</summary>
        public int CabinetChannel
        {
            get => _cabinetChannel;
            set => _cabinetChannel = Math.Clamp(value, 0, 1);
        }

        /// <summary>krok135: natvrdo zvolená topologie (viz NetworkOutputMode) - FileBrowserWindow si tím řídí, co má/nemá v UI zobrazit (např. pole "Repro").</summary>
        internal static NetworkOutputMode CurrentOutputMode => OutputMode;

        private readonly object _gate = new();

        // ---------------- síťová trasa (PC -> ESP32), gated podle ESP32 ----------------

        private WasapiLoopbackCapture? _capture;
        private BufferedWaveProvider? _buffered;
        private NetworkAudioOutput? _output;
        private Thread? _pumpThread;
        private volatile bool _pumpQuit;

        // krok136: ruční umlčení SÍŤOVÉHO odesílání (UDP na ESP32), nezávislé
        // na tom, jestli je ESP32 na síti vidět (IsActive) - loopback dál
        // normálně zachytává a zvukovka/sluchátka hrají beze změny, jen se
        // přestanou posílat pakety ven. Uživatel chtěl možnost vybrat si u
        // generátoru "jen zvukovka" (ESP32 bez zbytečných paketů, dokud k
        // němu třeba není připojený DA převodník) - viz pole "Cíl" ve
        // FileBrowserWindow (jen v generátorovém režimu, mimo něj se vždycky
        // vrací na false/oba cíle).
        //
        // POZOR na architektonické omezení (viz chat): "jen ESP32, zvukovka
        // potichu" NEJDE - loopback čte přesně to, co by jinak znělo ze
        // sluchátek (sdílí tu samou renderovanou trasu), takže ztlumení
        // sluchátek by ztlumilo i to, co by jinak šlo na ESP32. Proto je tu
        // jen jeden přepínač (oba cíle / jen zvukovka), ne tři varianty.
        public volatile bool NetworkMuted;

        /// <summary>True, pokud právě zachytáváme a posíláme na ESP32 (ESP32 je dostupné).</summary>
        public bool IsActive { get; private set; }

        public long PacketsSent => _output?.PacketsSent ?? 0;

        /// <summary>Zavolat z AudioReceiverWatcher.Changed - info = ESP32 se objevilo, null = zmizelo.</summary>
        public void OnReceiverChanged(ReceiverInfo? info)
        {
            lock (_gate)
            {
                StopNetworkLocked();

                if (info == null) return;   // ESP32 zmizelo - nezachytáváme (zbytečná zátěž navíc)

                StartNetworkLocked(info);
            }
        }

        private void StartNetworkLocked(ReceiverInfo info)
        {
            _capture = new WasapiLoopbackCapture();

            // Fronta mezi (push) DataAvailable a (pull) ISampleProvider.Read -
            // ReadFully=true (výchozí): když zrovna nic nepřišlo, doplní se
            // ticho místo zůstání viset (stejný princip jako
            // AudioPlayer.NetworkRoute.Pump).
            _buffered = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(500),
            };
            _capture.DataAvailable += (_, e) => _buffered.AddSamples(e.Buffer, 0, e.BytesRecorded);

            // Převod na přesně to, co čeká ESP32: stereo, vzorkovací kmitočet
            // z discovery odpovědi (viz AudioPlayer.CreateNetworkRoute -
            // stejný postup, MonoToStereo/Multiplexing podle počtu kanálů
            // zvukovky + WdlResampling na cílový kmitočet).
            ISampleProvider chain = _buffered.ToSampleProvider();

            if (chain.WaveFormat.Channels == 1)
            {
                chain = new MonoToStereoSampleProvider(chain);
            }
            else if (chain.WaveFormat.Channels > 2)
            {
                var mux = new MultiplexingSampleProvider(new[] { chain }, 2);
                mux.ConnectInputToOutput(0, 0);
                mux.ConnectInputToOutput(1, 1);
                chain = mux;
            }

            if (chain.WaveFormat.SampleRate != info.SampleRate)
            {
                chain = new WdlResamplingSampleProvider(chain, info.SampleRate);
            }

            // krok135: obě rozdělené topologie vloží PC-side výhybku AŽ ZA
            // převzorkování na cílový kmitočet ESP32 (ať StereoCrossover2Way
            // pracuje rovnou se skutečným odesílaným vzorkovacím kmitočtem,
            // ne s kmitočtem zvukovky).
            int channels = 2;
            if (OutputMode == NetworkOutputMode.SplitBandsOneEsp)
            {
                // 2 kanály (L/P) -> 4 (výškyL/P, hloubkyL/P), JEDNO ESP32 se 2x PCM5102a.
                chain = new StereoToFourChannelCrossover(chain, SplitCrossoverHz, TweeterTrimDb, WooferTrimDb);
                channels = 4;
            }
            else if (OutputMode == NetworkOutputMode.SplitBandsPerCabinet)
            {
                // 2 kanály (L/P) -> 2 (výšky, hloubky) JEDNOHO vybraného
                // kanálu (viz CabinetChannel) - jedna reprobedna, jedno
                // ESP32 s 1x PCM5102a.
                chain = new StereoToCabinetCrossover(chain, SplitCrossoverHz, TweeterTrimDb, WooferTrimDb, () => _cabinetChannel);
                channels = 2;
            }

            _output = new NetworkAudioOutput(NetworkDefaults.ReceiverAddress, NetworkDefaults.Port, info.SampleRate, channels);

            _capture.StartRecording();
            IsActive = true;

            _pumpQuit = false;
            _pumpThread = new Thread(() => Pump(chain))
            {
                IsBackground = true,
                Name = "LoopbackBridge-Pump",
                Priority = ThreadPriority.AboveNormal,
            };
            _pumpThread.Start();
        }

        private void Pump(ISampleProvider source)
        {
            // krok132: počet kanálů se čte ze SKUTEČNÉHO zdroje (2 u
            // PlainStereo, 4 u SplitBands - viz StartNetworkLocked) místo
            // natvrdo "2", ať Pump funguje pro oba režimy beze změny.
            int channels = source.WaveFormat.Channels;
            var buffer = new float[NetworkDefaults.PacketFrames * channels];

            try
            {
                while (!_pumpQuit)
                {
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    // krok136: Read() se volá VŽDYCKY (ať se buffer/zdroj
                    // nehromadí/nezasekává), jen se případně přeskočí samotné
                    // odeslání paketu po síti - viz NetworkMuted výš.
                    if (!NetworkMuted)
                    {
                        _output?.Write(buffer.AsSpan(0, read - read % channels));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LoopbackBridge] Chyba zachytávání/odesílání: {ex.Message}");
            }
        }

        private void StopNetworkLocked()
        {
            IsActive = false;

            _pumpQuit = true;
            _pumpThread?.Join(500);
            _pumpThread = null;

            if (_capture != null)
            {
                try { _capture.StopRecording(); } catch { /* už nejspíš stejně skončilo */ }
                _capture.Dispose();
                _capture = null;
            }

            _buffered = null;

            _output?.Dispose();
            _output = null;
        }

        // ---------------- metrová trasa (jen VU metr), VŽDY zapnutá ----------------

        private WasapiLoopbackCapture? _meterCapture;
        private BufferedWaveProvider? _meterBuffered;
        private Thread? _meterPumpThread;
        private volatile bool _meterPumpQuit;

        // krok123: peak L/P bez zámku - jediný writer (MeterPump), čtenář
        // (UI vlákno v FileBrowserWindow.Tick) může dostat nepatrně starší
        // hodnotu, což VU metru nevadí (stejný princip jako
        // AudioPlayer.MaxLeftPeak/MaxRightPeak).
        private volatile float _peakL;
        private volatile float _peakR;

        /// <summary>True, pokud se metrová trasa podařilo nastartovat (WASAPI loopback capture běží).</summary>
        public bool MeteringActive { get; private set; }

        // krok124 (dočasně, na ladění "Metr:LB, ale pořád 0"): tři nezávislá
        // počítadla, ať je vidět, KDE přesně se to zasekává -
        // _meterDataEvents = kolikrát zavolal Windows DataAvailable (WASAPI
        // skutečně něco dodalo), _meterPumpLoops = kolikrát proběhla
        // MeterPump smyčka (vlákno žije a čte), _meterNonZeroReads = kolikrát
        // z toho vyšel nenulový peak. Pokud roste jen první/druhé, ale ne
        // třetí, je problém až v datech samotných (ticho/špatný kanál), ne
        // ve vlákně/eventu.
        private volatile int _meterDataEvents;
        private volatile int _meterPumpLoops;
        private volatile int _meterNonZeroReads;
        private string? _meterLastError;

        public (int dataEvents, int pumpLoops, int nonZeroReads, string? lastError) MeterDebug =>
            (_meterDataEvents, _meterPumpLoops, _meterNonZeroReads, _meterLastError);

        /// <summary>Peak L/P z loopbacku (= to, co by šlo na ESP32, kdyby byl na síti) - (0,0), pokud metrování neběží.</summary>
        public (float left, float right) ReadPeakLevels()
        {
            if (!MeteringActive) return (0f, 0f);
            return (_peakL, _peakR);
        }

        /// <summary>
        /// Zavolat jednou při startu okna (FileBrowserWindow) - na rozdíl od
        /// OnReceiverChanged NENÍ podmíněné přítomností ESP32 na síti. Volat
        /// znova je bezpečné (no-op, pokud už běží). Případné selhání (např.
        /// žádné výchozí výstupní zařízení) se jen zaloguje - MeteringActive
        /// zůstane false a FileBrowserWindow.Tick se vrátí k dřívějšímu
        /// zdroji (_audioPlayer/_midiPlayer).
        /// </summary>
        public void StartMetering()
        {
            lock (_gate)
            {
                if (MeteringActive) return;

                try
                {
                    _meterCapture = new WasapiLoopbackCapture();
                    _meterBuffered = new BufferedWaveProvider(_meterCapture.WaveFormat)
                    {
                        DiscardOnBufferOverflow = true,
                        BufferDuration = TimeSpan.FromMilliseconds(500),
                    };
                    _meterCapture.DataAvailable += (_, e) =>
                    {
                        _meterDataEvents++;
                        _meterBuffered.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    };

                    // Jen na stereo (kvůli L/P peaku) - ŽÁDNÝ WdlResampling,
                    // ten řeší jen cílový kmitočet ESP32, pro peak je kmitočet
                    // jedno.
                    ISampleProvider chain = _meterBuffered.ToSampleProvider();
                    if (chain.WaveFormat.Channels == 1)
                    {
                        chain = new MonoToStereoSampleProvider(chain);
                    }
                    else if (chain.WaveFormat.Channels > 2)
                    {
                        var mux = new MultiplexingSampleProvider(new[] { chain }, 2);
                        mux.ConnectInputToOutput(0, 0);
                        mux.ConnectInputToOutput(1, 1);
                        chain = mux;
                    }

                    _meterCapture.StartRecording();
                    MeteringActive = true;

                    _meterPumpQuit = false;
                    _meterPumpThread = new Thread(() => MeterPump(chain))
                    {
                        IsBackground = true,
                        Name = "LoopbackBridge-MeterPump",
                        Priority = ThreadPriority.AboveNormal,
                    };
                    _meterPumpThread.Start();
                }
                catch (Exception ex)
                {
                    _meterLastError = $"start: {ex.GetType().Name}: {ex.Message}";
                    System.Diagnostics.Debug.WriteLine($"[LoopbackBridge] Metrování se nepodařilo nastartovat: {ex.Message}");
                    StopMeteringLocked();
                }
            }
        }

        private void MeterPump(ISampleProvider source)
        {
            // krok128: PŘEPSÁNO OD ZÁKLADU (krok124-127 ponechaných jako
            // historie v komentářích nemělo smysl - fixy na sebe nabalovaly
            // záplaty, ale pořád to blikalo). Skutečná příčina celé rodiny
            // potíží (zběsilé točení smyčky / narůstající zpoždění / blikání
            // mezi reálnou hodnotou a -120dB): BufferedWaveProvider.Read s
            // ReadFully=true (výchozí) VŽDY vrátí celý požadovaný počet
            // vzorků, i když zatím nepřišla žádná nová reálná data - chybějící
            // část prostě doplní tichem. Nejde tedy uhodnout "správné" tempo
            // čtení (Thread.Sleep na Windows navíc není na ms přesný) - když
            // čteme byť jen nepatrně rychleji, než WASAPI reálně dodává,
            // pravidelně narazíme na blok, který je čistě tahle umělá
            // výplň (peak=0), i když hudba hraje dál.
            //
            // Správné řešení: nehádat tempo, ale ptát se PŘÍMO bufferu, jestli
            // vůbec něco nového přišlo (BufferedBytes) - PŘED čtením:
            //  - nic nového nepřišlo -> _peakL/_peakR se NECHAJÍ beze změny
            //    (metr "zamrzne" na poslední hodnotě - stejné chování, jaké
            //    má spektrální analyzér při pauze).
            //  - něco přišlo -> přečte se a peak se nastaví napřímo (žádné
            //    vyhlazování/decay - při hraní přichází nová data v podstatě
            //    pořád, takže se metr aktualizuje prakticky okamžitě; ticho
            //    v NAHRÁVCE samotné correctly spadne na -120dB, protože to je
            //    tentokrát SKUTEČNÁ, ne uměle doplněná nula).
            var buffer = new float[2048];

            // krok125 (platí dál): pojistka proti narůstajícímu zpoždění,
            // kdyby se MeterPump z nějakého důvodu na chvíli zpozdil (GC,
            // vytížení CPU...) - bez téhle pojistky by se jinak četl čím dál
            // starší "ocas" bufferu. Pro VU metr nevadí přeskočit pár
            // vzorků (jde jen o AKTUÁLNÍ úroveň, ne o kontinuitu zvuku).
            var staleThreshold = TimeSpan.FromMilliseconds(100);
            const int PollSleepMs = 10;

            try
            {
                while (!_meterPumpQuit)
                {
                    _meterPumpLoops++;

                    if (_meterBuffered == null)
                    {
                        Thread.Sleep(PollSleepMs);
                        continue;
                    }

                    if (_meterBuffered.BufferedDuration > staleThreshold)
                    {
                        _meterBuffered.ClearBuffer();
                        Thread.Sleep(PollSleepMs);
                        continue;
                    }

                    if (_meterBuffered.BufferedBytes <= 0)
                    {
                        // Nic nového nepřitekl - drž poslední hodnotu (viz
                        // komentář výš), nepřepisovat na 0.
                        Thread.Sleep(PollSleepMs);
                        continue;
                    }

                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        Thread.Sleep(PollSleepMs);
                        continue;
                    }

                    int usable = read - read % 2;

                    float peakL = 0f, peakR = 0f;
                    for (int i = 0; i < usable; i += 2)
                    {
                        float l = Math.Abs(buffer[i]);
                        float r = Math.Abs(buffer[i + 1]);
                        if (l > peakL) peakL = l;
                        if (r > peakR) peakR = r;
                    }
                    _peakL = peakL;
                    _peakR = peakR;
                    if (peakL > 0f || peakR > 0f) _meterNonZeroReads++;

                    Thread.Sleep(PollSleepMs);
                }
            }
            catch (Exception ex)
            {
                _meterLastError = $"pump: {ex.GetType().Name}: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"[LoopbackBridge] Chyba metrování: {ex.Message}");
            }
        }

        private void StopMeteringLocked()
        {
            MeteringActive = false;
            _peakL = 0f;
            _peakR = 0f;

            _meterPumpQuit = true;
            _meterPumpThread?.Join(500);
            _meterPumpThread = null;

            if (_meterCapture != null)
            {
                try { _meterCapture.StopRecording(); } catch { /* už nejspíš stejně skončilo */ }
                _meterCapture.Dispose();
                _meterCapture = null;
            }

            _meterBuffered = null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                StopNetworkLocked();
                StopMeteringLocked();
            }
        }

        // ---------------- krok132: PC-side reálná 2pásmová výhybka (NetworkOutputMode.SplitBandsOneEsp) ----------------

        /// <summary>
        /// Zabalí STEREO (2kanálový) zdroj do 4kanálového (prokládaně:
        /// výškyL, výškyP, hloubkyL, hloubkyP) - skutečná (ne testovací, na
        /// rozdíl od generátoru/TestSignalSampleProvider) dvoupásmová
        /// výhybka pro VŠECHNO, co jde po síti na ESP32 (cokoliv zachycené
        /// loopbackem - .mp3/.mid/generátor/Operu...), viz
        /// LoopbackBridge.OutputMode/SplitCrossoverHz/*TrimDb.
        ///
        /// Používá stejnou LR4 třídu (StereoCrossover2Way) jako ESP32
        /// firmware - jen teď běží na PC, PŘED odesláním, místo AŽ na ESP32
        /// po příjmu (uživatelovo přání kvůli pokusům s bassreflexovou
        /// ozvučnicí - testovací signál pak může jít na jednotlivé
        /// reproduktory ještě PŘED firmwarovou výhybkou/ochrannými filtry).
        /// </summary>
        private sealed class StereoToFourChannelCrossover : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly StereoCrossover2Way _crossover;
            private readonly float _tweeterGain;
            private readonly float _wooferGain;
            private float[] _inputBuffer = Array.Empty<float>();

            public StereoToFourChannelCrossover(ISampleProvider source, double crossoverHz, double tweeterGainDb, double wooferGainDb)
            {
                if (source.WaveFormat.Channels != 2)
                    throw new ArgumentException("StereoToFourChannelCrossover čeká stereo (2kanálový) zdroj.", nameof(source));

                _source = source;
                _crossover = new StereoCrossover2Way(source.WaveFormat.SampleRate, crossoverHz);
                _tweeterGain = (float)Math.Pow(10.0, tweeterGainDb / 20.0);
                _wooferGain = (float)Math.Pow(10.0, wooferGainDb / 20.0);

                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 4);
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                int frames = count / 4;
                int neededInputSamples = frames * 2;
                if (_inputBuffer.Length < neededInputSamples) _inputBuffer = new float[neededInputSamples];

                int readSamples = _source.Read(_inputBuffer, 0, neededInputSamples);
                int readFrames = readSamples / 2;

                for (int i = 0; i < readFrames; i++)
                {
                    float l = _inputBuffer[i * 2];
                    float r = _inputBuffer[i * 2 + 1];

                    _crossover.ProcessFrame(l, r, out float lowL, out float lowR, out float highL, out float highR);

                    buffer[offset + i * 4] = highL * _tweeterGain;
                    buffer[offset + i * 4 + 1] = highR * _tweeterGain;
                    buffer[offset + i * 4 + 2] = lowL * _wooferGain;
                    buffer[offset + i * 4 + 3] = lowR * _wooferGain;
                }

                return readFrames * 4;
            }
        }

        // ---------------- krok135: PC-side 2pásmová výhybka PRO JEDNU reprobednu (NetworkOutputMode.SplitBandsPerCabinet) ----------------

        /// <summary>
        /// Zabalí STEREO (2kanálový) zdroj do 2kanálového (výšky, hloubky)
        /// JEDNOHO vybraného stereo kanálu - pro topologii "2x ESP32, každá
        /// reprobedna svoje 1x PCM5102a". <paramref name="channelSelector"/>
        /// se volá jednou na každý přečtený blok (stačí - mění se jen ručně z
        /// UI, ne v reálném čase) a vrací 0 (levý) nebo 1 (pravý).
        ///
        /// StereoCrossover2Way čeká dvoukanálový (L/P) vstup - naplníme ho
        /// STEJNOU (vybranou) hodnotou pro oba kanály a použijeme jen "L"
        /// výstupy (LR4 je čistě per-vzorkový lineární filtr, takže by "L" i
        /// "P" výstup pro stejný vstup stejně vyšel identicky) - jednodušší,
        /// než psát samostatnou mono verzi filtru.
        /// </summary>
        private sealed class StereoToCabinetCrossover : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly StereoCrossover2Way _crossover;
            private readonly float _tweeterGain;
            private readonly float _wooferGain;
            private readonly Func<int> _channelSelector;
            private float[] _inputBuffer = Array.Empty<float>();

            public StereoToCabinetCrossover(ISampleProvider source, double crossoverHz, double tweeterGainDb, double wooferGainDb, Func<int> channelSelector)
            {
                if (source.WaveFormat.Channels != 2)
                    throw new ArgumentException("StereoToCabinetCrossover čeká stereo (2kanálový) zdroj.", nameof(source));

                _source = source;
                _crossover = new StereoCrossover2Way(source.WaveFormat.SampleRate, crossoverHz);
                _tweeterGain = (float)Math.Pow(10.0, tweeterGainDb / 20.0);
                _wooferGain = (float)Math.Pow(10.0, wooferGainDb / 20.0);
                _channelSelector = channelSelector;

                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                int frames = count / 2;
                int neededInputSamples = frames * 2;
                if (_inputBuffer.Length < neededInputSamples) _inputBuffer = new float[neededInputSamples];

                int readSamples = _source.Read(_inputBuffer, 0, neededInputSamples);
                int readFrames = readSamples / 2;

                int channel = _channelSelector();   // 0 = levý, 1 = pravý

                for (int i = 0; i < readFrames; i++)
                {
                    float l = _inputBuffer[i * 2];
                    float r = _inputBuffer[i * 2 + 1];
                    float selected = channel == 0 ? l : r;

                    _crossover.ProcessFrame(selected, selected, out float low, out _, out float high, out _);

                    buffer[offset + i * 2] = high * _tweeterGain;
                    buffer[offset + i * 2 + 1] = low * _wooferGain;
                }

                return readFrames * 2;
            }
        }
    }
}
