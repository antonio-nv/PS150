using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// Samostatny test streamovani MSG_AUDIO - uplne mimo PS150/LibVLC/WPF,
// aby se izolovalo, jestli jsou ty periodicke vypadky (~5s) zpusobene
// konkurenci s dekodovanim videa, nebo jsou to same o sobe v siti/ESP32.

const byte PROTO_MAGIC = 0xA5;
const byte PROTO_VERSION = 1;
const byte MSG_AUDIO = 2;
const byte MY_NODE_ID = 1;

const int SampleRateHz = 11025;
const int SamplesPerPacket = 128;
double toneFrequencyHz = 440.0;

string espIp = "192.168.150.10";
int espPort = 3333;

Console.WriteLine("Samostatny test MSG_AUDIO streamu (bez PS150/videa).");
Console.WriteLine($"Cil: {espIp}:{espPort}, tón {toneFrequencyHz} Hz, {SampleRateHz} Hz / 8 bit / kanal.");
Console.WriteLine("Ctrl+C pro ukonceni.");

using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
var espEndpoint = new IPEndPoint(IPAddress.Parse(espIp), espPort);

uint seq = 1;
double phaseLeft = 0.0;
double phaseRight = 0.0;
double phaseIncrement = 2.0 * Math.PI * toneFrequencyHz / SampleRateHz;

byte[] payload = new byte[SamplesPerPacket * 2];
byte[] packet = new byte[8 + payload.Length];

double packetDurationMs = 1000.0 * SamplesPerPacket / SampleRateHz;

TimeBeginPeriod(1);
try
{
    var stopwatch = Stopwatch.StartNew();
    double nextPacketDueMs = 0.0;

    while (true)
    {
        for (int i = 0; i < SamplesPerPacket; i++)
        {
            sbyte left = (sbyte)Math.Round(Math.Sin(phaseLeft) * 127.0);
            sbyte right = (sbyte)Math.Round(Math.Sin(phaseRight) * 127.0);

            payload[i * 2 + 0] = unchecked((byte)left);
            payload[i * 2 + 1] = unchecked((byte)right);

            phaseLeft += phaseIncrement;
            phaseRight += phaseIncrement;

            if (phaseLeft > 2.0 * Math.PI) phaseLeft -= 2.0 * Math.PI;
            if (phaseRight > 2.0 * Math.PI) phaseRight -= 2.0 * Math.PI;
        }

        packet[0] = PROTO_MAGIC;
        packet[1] = PROTO_VERSION;
        packet[2] = MSG_AUDIO;
        packet[3] = MY_NODE_ID;
        BitConverter.GetBytes(seq++).CopyTo(packet, 4);
        Buffer.BlockCopy(payload, 0, packet, 8, payload.Length);

        try
        {
            socket.SendTo(packet, espEndpoint);
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"Chyba odesilani: {ex.Message}");
        }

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

[DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
static extern uint TimeBeginPeriod(uint uMilliseconds);

[DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
static extern uint TimeEndPeriod(uint uMilliseconds);
