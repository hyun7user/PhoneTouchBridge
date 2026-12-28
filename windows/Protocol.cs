using System;
using System.IO;

namespace PhoneTouchBridge
{
    internal static class FrameType
    {
        public const byte Down = 1;
        public const byte Move = 2;
        public const byte Up = 3;
        public const byte Cancel = 4;
        public const byte Heartbeat = 5;
    }

    internal struct Contact
    {
        public byte Id;
        public float X;
        public float Y;
        public float Pressure;
        public Contact(byte id, float x, float y, float pressure)
        {
            Id = id; X = x; Y = y; Pressure = pressure;
        }
    }

    internal sealed class TouchFrame
    {
        public byte Type;
        public byte ChangedId;
        public uint Sequence;
        public long EventTimeNanos;
        public Contact[] Contacts;

        public bool TryFind(byte id, out Contact contact)
        {
            for (int i = 0; i < Contacts.Length; i++)
            {
                if (Contacts[i].Id == id)
                {
                    contact = Contacts[i];
                    return true;
                }
            }
            contact = new Contact();
            return false;
        }

        public static TouchFrame Create(byte type, byte changedId, params Contact[] contacts)
        {
            return new TouchFrame { Type = type, ChangedId = changedId, Contacts = contacts };
        }
    }

    // STP1 wire protocol, see docs/protocol.md.
    internal sealed class Protocol
    {
        public const uint Magic = 0x31505453;
        public const int MaxContacts = 10;

        private readonly byte[] header = new byte[20];
        private readonly byte[] body = new byte[MaxContacts * 16];

        private static bool Normalized(float value)
        {
            return value >= 0 && value <= 1;
        }

        public TouchFrame ReadFrame(Stream stream)
        {
            ReadExactly(stream, header, 20);
            if (ReadUInt32(header, 0) != Magic) throw new InvalidDataException("Invalid STP1 magic.");
            if (header[4] != 1) throw new InvalidDataException("Unsupported protocol version: " + header[4]);
            if (header[5] < FrameType.Down || header[5] > FrameType.Heartbeat)
                throw new InvalidDataException("Unknown event type: " + header[5]);
            int count = header[7];
            if (count > MaxContacts) throw new InvalidDataException("Contact count exceeds maximum: " + count);
            ReadExactly(stream, body, count * 16);
            Contact[] contacts = new Contact[count];
            for (int i = 0; i < count; i++)
            {
                int offset = i * 16;
                contacts[i] = new Contact(body[offset], ReadSingle(body, offset + 4),
                    ReadSingle(body, offset + 8), ReadSingle(body, offset + 12));
                Contact c = contacts[i];
                if (!Normalized(c.X) || !Normalized(c.Y) || !Normalized(c.Pressure))
                    throw new InvalidDataException("Invalid contact value.");
                for (int j = 0; j < i; j++)
                    if (contacts[j].Id == c.Id) throw new InvalidDataException("Duplicate pointer id.");
            }
            return new TouchFrame
            {
                Type = header[5],
                ChangedId = header[6],
                Sequence = ReadUInt32(header, 8),
                EventTimeNanos = ReadInt64(header, 12),
                Contacts = contacts
            };
        }

        public const uint ConfigMagic = 0x31474643; // "CFG1", PC -> phone

        // Tells the phone app where the ignored band is so it can briefly show it.
        public static void WriteConfig(Stream stream, double bandStart, double bandEnd, bool flash)
        {
            byte[] message = new byte[13];
            WriteUInt32(message, 0, ConfigMagic);
            Array.Copy(BitConverter.GetBytes((float)bandStart), 0, message, 4, 4);
            Array.Copy(BitConverter.GetBytes((float)bandEnd), 0, message, 8, 4);
            message[12] = (byte)(flash ? 1 : 0);
            stream.Write(message, 0, message.Length);
            stream.Flush();
        }

        public const uint HapticMagic = 0x31504148; // "HAP1", PC -> phone

        // Starts or stops the phone's vibration. The phone stops by itself when "on" is not
        // repeated within a second, so a stalled PC cannot leave it vibrating.
        public static void WriteHaptic(Stream stream, bool on)
        {
            byte[] message = new byte[5];
            WriteUInt32(message, 0, HapticMagic);
            message[4] = (byte)(on ? 1 : 0);
            stream.Write(message, 0, message.Length);
            stream.Flush();
        }

        private static void WriteUInt32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read == 0) throw new EndOfStreamException("Remote endpoint closed the connection.");
                offset += read;
            }
        }

        private static uint ReadUInt32(byte[] data, int offset)
        {
            return (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
        }

        private static long ReadInt64(byte[] data, int offset)
        {
            uint low = ReadUInt32(data, offset);
            uint high = ReadUInt32(data, offset + 4);
            return unchecked((long)(((ulong)high << 32) | low));
        }

        private static float ReadSingle(byte[] data, int offset)
        {
            if (!BitConverter.IsLittleEndian)
            {
                byte[] copy = new byte[4];
                Array.Copy(data, offset, copy, 0, 4);
                Array.Reverse(copy);
                return BitConverter.ToSingle(copy, 0);
            }
            return BitConverter.ToSingle(data, offset);
        }
    }
}
