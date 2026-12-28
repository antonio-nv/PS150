using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PS150.Core.Network
{
    /// <summary>
    /// PC jako master časové synchronizace: pravidelně posílá ESP32 uzlům
    /// (viz TimeSyncBeacon) svůj vlastní monotónní čas v mikrosekundách.
    /// Každé ESP32 si podle toho samo tlumeně dolaďuje tempo přehrávání -
    /// viz audio_playback_timer_callback ve firmwaru.
    ///
    /// Vědomě jednoduché - žádné hardwarové časování (ani Windows, ani
    /// levné SPI-Ethernet čipy na ESP32-S3-ETH ho nemají), jen Stopwatch.
    /// Přesnost v řádu jednotek milisekund, ESP strana musí počítat se
    /// šumem a korigovat tempo tlumeně, ne naráz podle jedné zprávy - to
    /// už je ale vyřešené na její straně.
    ///
    /// Cíle (ESP32 uzly) lze měnit za běhu přes SetTargets - typicky podle
    /// toho, co právě hlásí AudioReceiverWatcher/AudioDiscovery jako dostupné.
    /// </summary>
    public sealed class TimeSyncMaster : IDisposable
    {
        private readonly object _gate = new();
        private readonly UdpClient _udp = new(0);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private List<IPEndPoint> _targets = new();
        private Thread? _thread;
        private volatile bool _quit;

        /// <summary>Jak často se posílá časová značka (ms).</summary>
        public int IntervalMs { get; set; } = 1000;

        /// <summary>Poslední odeslaný čas a pořadové číslo - pro zobrazení v okně/konzoli.</summary>
        public long LastSentUs { get; private set; }
        public uint LastSentSequence { get; private set; }

        public void SetTargets(IEnumerable<IPEndPoint> targets)
        {
            lock (_gate)
            {
                _targets = new List<IPEndPoint>(targets);
            }
        }

        public void AddTarget(IPEndPoint target)
        {
            lock (_gate)
            {
                if (!_targets.Contains(target)) _targets.Add(target);
            }
        }

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "TimeSyncMaster" };
            _thread.Start();
        }

        private void Loop()
        {
            var buffer = new byte[TimeSyncBeacon.Size];
            uint sequence = 0;

            while (!_quit)
            {
                // Mikrosekundy od spuštění tohoto procesu - není potřeba žádný
                // "skutečný" čas, ESP si stejně počítá jen s rozdíly (offsetem).
                long nowUs = _clock.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
                TimeSyncBeacon.Encode(buffer, sequence, nowUs);

                List<IPEndPoint> targets;
                lock (_gate) targets = _targets;

                foreach (var target in targets)
                {
                    try
                    {
                        _udp.Send(buffer, buffer.Length, target);
                    }
                    catch (SocketException) { /* síť zrovna není - zkusíme příště */ }
                    catch (ObjectDisposedException) { return; }
                }

                LastSentUs = nowUs;
                LastSentSequence = sequence;
                sequence++;

                Thread.Sleep(IntervalMs);
            }
        }

        public void Dispose()
        {
            _quit = true;
            try { _udp.Close(); } catch { }
            _thread?.Join(500);
        }
    }
}
