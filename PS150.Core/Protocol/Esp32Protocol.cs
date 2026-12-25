using System;

namespace PS150.Core.Protocol
{
    /// <summary>
    /// Sdilene konstanty a pomocne funkce pro protokol ESP32 (peripheralni uzly) <-> PS150 (CPU strana).
    /// Zrcadli strukturu packet_header_t z ethernet_example_main.c na ESP32 strane.
    /// </summary>
    public static class Esp32Protocol
    {
        public const byte ProtoMagic = 0xA5;
        public const byte ProtoVersion = 1;

        public const byte MsgHandshake = 0;
        public const byte MsgHeartbeat = 1;
        public const byte MsgAudio = 2;
        public const byte MsgTimesync = 3;

        public const byte NodeTypeEsp32Peripheral = 0;
        public const byte NodeTypePs150Windows = 1;
        public const byte NodeTypePs150Raspi = 2;
        public const byte NodeTypePs150Cm5 = 3;

        /// <summary>Velikost packet_header_t v bajtech: magic,version,msg_type,node_id (1B kazdy) + seq (4B).</summary>
        public const int HeaderSize = 8;

        /// <summary>Sestavi packet_header_t jako byte pole, presne podle packed layoutu na ESP32 strane.</summary>
        public static byte[] BuildHeader(byte msgType, byte nodeId, uint seq)
        {
            byte[] buf = new byte[HeaderSize];
            buf[0] = ProtoMagic;
            buf[1] = ProtoVersion;
            buf[2] = msgType;
            buf[3] = nodeId;
            BitConverter.GetBytes(seq).CopyTo(buf, 4);
            return buf;
        }

        /// <summary>Overi, ze prijaty paket ma platnou hlavicku (magic + minimalni delka).</summary>
        public static bool TryParseHeader(byte[] buffer, int length, out byte msgType, out byte nodeId, out uint seq)
        {
            msgType = 0;
            nodeId = 0;
            seq = 0;

            if (length < HeaderSize || buffer[0] != ProtoMagic)
            {
                return false;
            }

            msgType = buffer[2];
            nodeId = buffer[3];
            seq = BitConverter.ToUInt32(buffer, 4);
            return true;
        }
    }
}
