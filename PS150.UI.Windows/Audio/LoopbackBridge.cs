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
    /// capture podle toho, jestli ESP32 zrovna odpovídá na síti (viz
    /// AudioReceiverWatcher.Changed ve FileBrowserWindow), a zachycené
    /// vzorky přetéká do NetworkAudioOutput (stejná třída, co používá i
    /// AudioPlayer/ASROCK).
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
    /// </summary>
    public sealed class LoopbackBridge : IDisposable
    {
        private readonly object _gate = new();

        private WasapiLoopbackCapture? _capture;
        private BufferedWaveProvider? _buffered;
        private NetworkAudioOutput? _output;
        private Thread? _pumpThread;
        private volatile bool _pumpQuit;

        /// <summary>True, pokud právě zachytáváme a posíláme (ESP32 je dostupné).</summary>
        public bool IsActive { get; private set; }

        public long PacketsSent => _output?.PacketsSent ?? 0;

        /// <summary>Zavolat z AudioReceiverWatcher.Changed - info = ESP32 se objevilo, null = zmizelo.</summary>
        public void OnReceiverChanged(ReceiverInfo? info)
        {
            lock (_gate)
            {
                StopLocked();

                if (info == null) return;   // ESP32 zmizelo - nezachytáváme (zbytečná zátěž navíc)

                StartLocked(info);
            }
        }

        private void StartLocked(ReceiverInfo info)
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

        private void StopLocked()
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

        public void Dispose()
        {
            lock (_gate) { StopLocked(); }
        }
    }
}
