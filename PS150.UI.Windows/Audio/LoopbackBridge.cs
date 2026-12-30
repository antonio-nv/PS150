using System;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PS150.Core.Network;
using PS150.Core.Output;

namespace PS150.UI.Windows.Audio
{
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
        private readonly object _gate = new();

        // ---------------- síťová trasa (PC -> ESP32), gated podle ESP32 ----------------

        private WasapiLoopbackCapture? _capture;
        private BufferedWaveProvider? _buffered;
        private NetworkAudioOutput? _output;
        private Thread? _pumpThread;
        private volatile bool _pumpQuit;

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

            _output = new NetworkAudioOutput(NetworkDefaults.ReceiverAddress, NetworkDefaults.Port, info.SampleRate, 2);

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
            var buffer = new float[NetworkDefaults.PacketFrames * 2];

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

                    _output?.Write(buffer.AsSpan(0, read - read % 2));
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
    }
}
