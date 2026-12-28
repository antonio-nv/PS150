using System;
using System.Buffers.Binary;

namespace PS150.Core.Network
{
    /// <summary>
    /// Časová synchronizační zpráva (master -> slave): PC pravidelně vysílá
    /// svůj vlastní monotónní čas, ESP32 si podle něj tlumeně dolaďuje tempo
    /// přehrávání (viz audio_playback_timer_callback ve firmwaru a diskuze
    /// o softwarové master/slave synchronizaci bez hardwarových časových
    /// razítek - přesnost v řádu jednotek milisekund, ne mikrosekund).
    ///
    /// Zpráva (16 bajtů): 'P','T', verze, 0, pořadové číslo (u32),
    ///                     čas mastera v mikrosekundách (i64)
    /// </summary>
    public static class TimeSyncBeacon
    {
        public const int Size = 16;
        private const byte Version = 1;

        public static int Encode(Span<byte> destination, uint sequence, long masterTimeUs)
        {
            if (destination.Length < Size) throw new ArgumentException("Buffer je malý.", nameof(destination));

            destination[0] = (byte)'P';
            destination[1] = (byte)'T';
            destination[2] = Version;
            destination[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4), sequence);
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(8), masterTimeUs);
            return Size;
        }

        public static bool TryDecode(ReadOnlySpan<byte> data, out uint sequence, out long masterTimeUs)
        {
            sequence = 0;
            masterTimeUs = 0;

            if (data.Length != Size) return false;
            if (data[0] != (byte)'P' || data[1] != (byte)'T' || data[2] != Version) return false;

            sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4));
            masterTimeUs = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(8));
            return true;
        }
    }
}
