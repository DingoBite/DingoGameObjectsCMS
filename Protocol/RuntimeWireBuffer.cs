using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Unity.Collections;

namespace DingoGameObjectsCMS.Protocol
{
    /// <summary>A bounded, little-endian CMS datagram reader over its owned transport array.</summary>
    public class RuntimeWireReader
    {
        private static readonly UTF8Encoding UTF8 = new(false, true);
        private readonly ArraySegment<byte> _buffer;
        public int Position { get; private set; }
        public int Remaining => _buffer.Count - Position;

        public RuntimeWireReader(byte[] bytes) : this(new ArraySegment<byte>(bytes)) { }
        public RuntimeWireReader(ArraySegment<byte> bytes) => _buffer = bytes;
        public byte ReadByte() => ReadBytesSegment(1).AsSpan()[0];
        public bool ReadBoolean()
        {
            var value = ReadByte();
            if (value > 1)
                throw new FormatException("CMS boolean must be zero or one.");
            return value == 1;
        }
        public ushort ReadUShort() => BinaryPrimitives.ReadUInt16LittleEndian(ReadBytesSegment(2).AsSpan());
        public uint ReadUInt() => BinaryPrimitives.ReadUInt32LittleEndian(ReadBytesSegment(4).AsSpan());
        public int ReadInt() => unchecked((int)ReadUInt());
        public ulong ReadULong() => BinaryPrimitives.ReadUInt64LittleEndian(ReadBytesSegment(8).AsSpan());
        public long ReadLong() => unchecked((long)ReadULong());
        public Guid ReadGuid() => new(ReadBytesSegment(16).AsSpan());
        public string ReadString(int maxBytes = ushort.MaxValue - 1)
        {
            var length = ReadUShort();
            if (length == 0)
                return null;
            if (length - 1 > maxBytes)
                throw new FormatException($"CMS string exceeds {maxBytes} bytes.");
            return UTF8.GetString(ReadBytesSegment(length - 1).AsSpan());
        }
        public FixedString32Bytes ReadFixedString32Bytes()
        {
            var length = ReadByte();
            if (length > 29)
                throw new FormatException("CMS Store name exceeds 29 bytes.");
            var value = default(FixedString32Bytes);
            value.Length = length;
            var bytes = ReadBytesSegment(length).AsSpan();
            for (var index = 0; index < length; index++)
            {
                value[index] = bytes[index];
            }
            return value;
        }
        public ArraySegment<byte> ReadArraySegmentAndSize(int maxBytes = RuntimeProtocol.MAX_BASELINE_BYTES)
        {
            var length = ReadInt();
            if (length == -1)
                return default;
            if (length < 0 || length > maxBytes)
                throw new FormatException($"CMS payload length {length} exceeds its allowed range.");
            return ReadBytesSegment(length);
        }
        public byte[] ReadBytesAndSize(int maxBytes = RuntimeProtocol.MAX_BASELINE_BYTES)
        {
            var bytes = ReadArraySegmentAndSize(maxBytes);
            return bytes.Array == null ? null : bytes.AsSpan().ToArray();
        }
        public ArraySegment<byte> ReadBytesSegment(int length)
        {
            if (length < 0 || length > Remaining)
                throw new EndOfStreamException("CMS datagram ended inside a field.");
            var result = new ArraySegment<byte>(_buffer.Array, _buffer.Offset + Position, length);
            Position += length;
            return result;
        }
        public T[] ReadArray<T>(Func<RuntimeWireReader, T> read, int maxCount, int minimumElementBytes)
        {
            var count = ReadInt();
            if (count == -1)
                return null;
            if (count < 0 || count > maxCount || count > Remaining / minimumElementBytes)
                throw new FormatException("CMS array count exceeds its data or protocol limit.");
            var result = new T[count];
            for (var index = 0; index < count; index++)
            {
                result[index] = read(this);
            }
            return result;
        }
        public T Read<T>() where T : struct => RuntimeWireCodec.Read<T>(this);
        public void RequireEnd()
        {
            if (Remaining != 0)
                throw new FormatException("CMS datagram contains trailing bytes.");
        }
    }

    /// <summary>The exposed send segment is valid until the writer grows or is disposed.</summary>
    public class RuntimeWireWriter : IDisposable
    {
        private static readonly UTF8Encoding UTF8 = new(false, true);
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(256);
        public int Position { get; private set; }

        public void WriteByte(byte value) => Reserve(1)[0] = value;
        public void WriteBoolean(bool value) => WriteByte(value ? (byte)1 : (byte)0);
        public void WriteUShort(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        public void WriteUInt(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        public void WriteInt(int value) => WriteUInt(unchecked((uint)value));
        public void WriteULong(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        public void WriteLong(long value) => WriteULong(unchecked((ulong)value));
        public void WriteGuid(Guid value) => value.TryWriteBytes(Reserve(16));
        public void WriteString(string value, int maxBytes = ushort.MaxValue - 1)
        {
            if (value == null)
            {
                WriteUShort(0);
                return;
            }
            var length = UTF8.GetByteCount(value);
            if (length > maxBytes)
                throw new ArgumentException($"CMS string exceeds {maxBytes} bytes.", nameof(value));
            WriteUShort(checked((ushort)(length + 1)));
            UTF8.GetBytes(value.AsSpan(), Reserve(length));
        }
        public void WriteFixedString32Bytes(FixedString32Bytes value)
        {
            WriteByte((byte)value.Length);
            var bytes = Reserve(value.Length);
            for (var index = 0; index < bytes.Length; index++)
            {
                bytes[index] = value[index];
            }
        }
        public void WriteBytesAndSize(byte[] value)
        {
            WriteInt(value?.Length ?? -1);
            if (value != null)
                WriteBytes(value);
        }
        public void WriteBytes(ReadOnlySpan<byte> value) => value.CopyTo(Reserve(value.Length));
        public void WriteBytes(byte[] value, int offset, int count) => WriteBytes(value.AsSpan(offset, count));
        public void WriteArray<T>(T[] values, Action<RuntimeWireWriter, T> write)
        {
            WriteInt(values?.Length ?? -1);
            if (values == null)
                return;
            foreach (var value in values)
            {
                write(this, value);
            }
        }
        public byte[] ToArray() => _buffer.AsSpan(0, Position).ToArray();
        public ArraySegment<byte> ToArraySegment() => new(_buffer, 0, Position);

        public void Dispose()
        {
            var buffer = _buffer;
            if (buffer == null)
                return;
            _buffer = null;
            buffer.AsSpan(0, Position).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
        }

        private Span<byte> Reserve(int length)
        {
            var required = checked(Position + length);
            if (required > RuntimeProtocol.MAX_BASELINE_BYTES)
                throw new ArgumentException("CMS datagram exceeds the maximum encoded size.");
            if (required > _buffer.Length)
            {
                var next = ArrayPool<byte>.Shared.Rent(Math.Max(required, _buffer.Length * 2));
                _buffer.AsSpan(0, Position).CopyTo(next);
                _buffer.AsSpan(0, Position).Clear();
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = next;
            }
            var span = _buffer.AsSpan(Position, length);
            Position = required;
            return span;
        }
    }
}
