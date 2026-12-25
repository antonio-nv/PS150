﻿using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using PS150.Core.Protocol;

namespace PS150.UI.Windows.Audio
{
    /// <summary>
    /// Stremuje audio pres UDP do ESP32 uzlu jako MSG_AUDIO (8b/kanal, stereo, prolozene vzorky).
    /// Docasne zdrojem je generovany testovaci ton (sinusovka) - slouzi k overeni cele trasy
    /// (sit -> ESP32 ring buffer -> SDM -> odpory -> sluchatka), nez se napoji skutecne
    /// zachytavani systemoveho zvuku (WASAPI loopback).
    ///
    /// Pouziti (volat odkudkoli pri startu / z tlacitka v UI):
    ///   var streamer = new Esp32AudioStreamer("192.168.150.10", 3333);
    ///   streamer.StartTestTone(440.0);
    ///   ...
    ///   streamer.Stop();
    /// </summary>
    public class Esp32AudioStreamer : IDisposable
    {
        private const int SampleRateHz = 11025;
        private const int SamplesPerPacket = 128;   // stereo paru na paket (256 B payload + 8 B hlavicka)
        private const byte MyNodeId = 1;            // node_id teto PS150 instance na siti

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uMilliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uMilliseconds);

        private readonly Socket _socket;
        private readonly IPEndPoint _espEndpoint;

        private Thread? _streamThread;
        private volatile bool _running;
        private uint _seq = 1;

        private double _toneFrequencyHz = 440.0;
        private double _phaseLeft;
        private double _phaseRight;

        public Esp32AudioStreamer(string espIp, int espPort)
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _espEndpoint = new IPEndPoint(IPAddress.Parse(espIp), espPort);
        }

        /// <summary>Spusti vysilani testovaciho tonu na pozadi (nova vlakna).</summary>
        public void StartTestTone(double frequencyHz = 440.0)
        {
            if (_running)
            {
                return;
            }

            _toneFrequencyHz = frequencyHz;
            _phaseLeft = 0.0;
            _phaseRight = 0.0;
            _running = true;

            _streamThread = new Thread(StreamLoop)
            {
                IsBackground = true,
                Name = "Esp32AudioStreamer",
                Priority = ThreadPriority.AboveNormal
            };
            _streamThread.Start();
        }

        public void Stop()
        {
            _running = false;
            _streamThread?.Join(500);
        }

        private void StreamLoop()
        {
            Debug.WriteLine("Esp32AudioStreamer: StreamLoop spusten");

            // Zjemni Windows casovac na ~1ms po dobu streamovani - bez tohohle ma
            // Thread.Sleep bezne rozliseni ~15,6 ms, coz pri 11,6ms/paket tempu
            // systematicky zpomaluje odesilani za realnym casem a vyprazdnuje
            // ring buffer na ESP32 (slyset/videt jako periodicke "drzeni" urovne).
            TimeBeginPeriod(1);
            try
            {
                byte[] payload = new byte[SamplesPerPacket * 2]; // L,R za sebou
                byte[] packet = new byte[Esp32Protocol.HeaderSize + payload.Length];

                double phaseIncrement = 2.0 * Math.PI * _toneFrequencyHz / SampleRateHz;
                double packetDurationMs = 1000.0 * SamplesPerPacket / SampleRateHz; // presne, bez zaokrouhleni na int

                var stopwatch = Stopwatch.StartNew();
                double nextPacketDueMs = 0.0;

                while (_running)
                {
                    for (int i = 0; i < SamplesPerPacket; i++)
                    {
                        sbyte left = (sbyte)Math.Round(Math.Sin(_phaseLeft) * 127.0);
                        sbyte right = (sbyte)Math.Round(Math.Sin(_phaseRight) * 127.0);

                        payload[i * 2 + 0] = unchecked((byte)left);
                        payload[i * 2 + 1] = unchecked((byte)right);

                        _phaseLeft += phaseIncrement;
                        _phaseRight += phaseIncrement;

                        if (_phaseLeft > 2.0 * Math.PI)
                        {
                            _phaseLeft -= 2.0 * Math.PI;
                        }

                        if (_phaseRight > 2.0 * Math.PI)
                        {
                            _phaseRight -= 2.0 * Math.PI;
                        }
                    }

                    byte[] header = Esp32Protocol.BuildHeader(Esp32Protocol.MsgAudio, MyNodeId, _seq++);
                    Buffer.BlockCopy(header, 0, packet, 0, header.Length);
                    Buffer.BlockCopy(payload, 0, packet, header.Length, payload.Length);

                    try
                    {
                        _socket.SendTo(packet, _espEndpoint);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Esp32AudioStreamer: chyba odesilani: {ex}");
                    }

                    // Absolutni "kdy ma jit dalsi paket" misto pevneho Sleep(konstanta) -
                    // nekumuluje drift a kdyz uz jsme pozadu, proste se nespi a dohani se.
                    nextPacketDueMs += packetDurationMs;
                    double sleepMs = nextPacketDueMs - stopwatch.Elapsed.TotalMilliseconds;
                    if (sleepMs > 0)
                    {
                        Thread.Sleep((int)sleepMs);
                    }
                }
            }
            finally
            {
                TimeEndPeriod(1);
            }
        }

        public void Dispose()
        {
            Stop();
            _socket.Dispose();
        }
    }
}
