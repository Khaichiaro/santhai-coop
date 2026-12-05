using System;
using System.IO;
using System.Text;

namespace SanthaiCoop
{
    internal enum MsgType : byte
    {
        /// <summary>Sent by each side once a session starts: protocol version + mod version.</summary>
        Hello = 1,
        /// <summary>Host -> client, carries the host's timestamp; client echoes it back as Pong.</summary>
        Ping = 2,
        Pong = 3,
    }

    internal static class Protocol
    {
        public static byte[] Hello()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)MsgType.Hello);
            w.Write(Plugin.ProtocolVersion);
            w.Write(Plugin.Version);
            return ms.ToArray();
        }

        public static byte[] Ping(long timestamp) => WithLong(MsgType.Ping, timestamp);
        public static byte[] Pong(long timestamp) => WithLong(MsgType.Pong, timestamp);

        private static byte[] WithLong(MsgType type, long value)
        {
            var buf = new byte[9];
            buf[0] = (byte)type;
            BitConverter.GetBytes(value).CopyTo(buf, 1);
            return buf;
        }

        public static long ReadLong(byte[] data) => BitConverter.ToInt64(data, 1);

        public static void ReadHello(byte[] data, out int protocol, out string modVersion)
        {
            using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
            protocol = r.ReadInt32();
            modVersion = r.ReadString();
        }
    }
}
