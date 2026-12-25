using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Lattice.Utils;
using System.Runtime.InteropServices;

namespace Lattice.Packets;

public sealed class PacketWriter : PacketBuffer
{
    private int size;

    public override int DataSize => size;

    [Obsolete("Use PacketWriter.Borrow instead!", true)]
    public PacketWriter() : base(0) { }

    private void EnsureCapacity(int bytesToAdd)
    {
        if (IsRecycled)
            throw new InvalidOperationException("PacketWriter is already recycled!");

        if (buffer == null)
            throw new InvalidOperationException("The buffer has been detached and is no longer available.");

        if (currentBitIndex > 0)
            FlushPackedByte();

        if (position + bytesToAdd > buffer.Length)
            ResizeBuffer(bytesToAdd);
    }

    private void ResizeBuffer(int bytesToAdd)
    {
        var newSize = Math.Max(position + bytesToAdd, buffer!.Length * 2);
        var newBuffer = ArrayPool<byte>.Shared.Rent(newSize);
        buffer.AsSpan(0, position).CopyTo(newBuffer);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = newBuffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteByte(byte value) => WriteAlloc(1)[0] = value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBool(bool value) => WriteByte((byte)(value ? 1 : 0));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSByte(sbyte value) => WriteByte((byte)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteShort(short value) => BinaryPrimitives.WriteInt16LittleEndian(WriteAlloc(2), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUShort(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(WriteAlloc(2), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt(int value) => BinaryPrimitives.WriteInt32LittleEndian(WriteAlloc(4), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(WriteAlloc(4), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFloat(float value) => BinaryPrimitives.WriteUInt32LittleEndian(WriteAlloc(4), FloatBits.ToBits(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteLong(long value) => BinaryPrimitives.WriteInt64LittleEndian(WriteAlloc(8), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteULong(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(WriteAlloc(8), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDouble(double value) => BinaryPrimitives.WriteUInt64LittleEndian(WriteAlloc(8), FloatBits.ToBits(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDecimal(decimal value) => MemoryMarshal.Write(WriteAlloc(16), ref value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteChar(char value) => BinaryPrimitives.WriteUInt16LittleEndian(WriteAlloc(2), value);

    public void WriteFloats(ReadOnlySpan<float> values)
    {
        var span = WriteAlloc(values.Length * 4);

        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(i * 4)..], FloatBits.ToBits(values[i]));
    }

    public void WriteDateTime(DateTime value) => WriteLong(value.Ticks);

    public void WriteTimeSpan(TimeSpan value) => WriteLong(value.Ticks);

    public void WriteGuid(Guid value) => _ = value.TryWriteBytes(WriteAlloc(16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePacketId(ushort id)
    {
        if (PacketFormat.TypeBytes == 2)
            WriteUShort(id);
        else
            WriteByte((byte)id);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePacket<T>(T value) where T : IPacket
    {
        WritePacketId(value.Type);
        value.Serialise(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePackedInt(int value) => WritePackedUInt((uint)((value << 1) ^ (value >> 31)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePackedUInt(uint value) => WriteVarInt(value, 5);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePackedLong(long value) => WritePackedULong((ulong)((value << 1) ^ (value >> 63)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePackedULong(ulong value) => WriteVarInt(value, 10);

    public void WriteString(string? value, CountType countType = CountType.UShort)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteCount(0, countType);
            return;
        }

        var charSpan = value.AsSpan();
        var actualByteCount = Encoding.UTF8.GetByteCount(charSpan);

        var headerSize = countType == CountType.VarUInt
            ? GetVarUIntSize((uint)actualByteCount)
            : GetFixedCountHeaderSize(countType);

        EnsureCapacity(headerSize + actualByteCount);

        WriteCountWithoutEnsuring(actualByteCount, countType);

        Encoding.UTF8.GetBytes(charSpan, buffer.AsSpan(position));
        Advance(actualByteCount);
    }

    public void WriteStringWithoutSize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException("Value cannot be null or empty");

        var maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
        EnsureCapacity(maxByteCount);
        Advance(Encoding.UTF8.GetBytes(value.AsSpan(), buffer.AsSpan(position)));
    }

    private void WriteCollection<T>(int count, IEnumerable<T> items, WriteDel<T> writer, CountType countType)
    {
        WriteCount(count, countType);

        foreach (var item in items)
            writer(this, item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteList<T>(List<T>? list, WriteDel<T> writer, CountType countType = CountType.UShort)
        => WriteCollection(list?.Count ?? 0, list ?? Enumerable.Empty<T>(), writer, countType);

    public void WritePackedBool(bool value)
    {
        if (value)
            currentPackedByte |= (byte)(1 << currentBitIndex);

        currentBitIndex++;

        if (currentBitIndex == 8)
            EnsureCapacity(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void EndPackingBools() => EnsureCapacity(0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FlushPackedByte()
    {
        var packed = currentPackedByte;
        currentPackedByte = 0;
        currentBitIndex = 0;

        if (position + 1 > buffer!.Length)
            ResizeBuffer(1);

        buffer[position] = packed;
        Advance(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSpan(Span<byte> data)
    {
        if (data.IsEmpty) return;

        EnsureCapacity(data.Length);
        data.CopyTo(buffer.AsSpan(position));
        Advance(data.Length);
    }

    public void WriteBytes(byte[]? data, CountType countType = CountType.UShort)
    {
        if (data == null || data.Length == 0)
        {
            WriteCount(0, countType);
            return;
        }

        WriteCount(data.Length, countType);
        WriteSpan(data.AsSpan());
    }

    public override void MoveForward(int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

        EnsureCapacity(count);
        buffer.AsSpan(position, count).Clear();
        Advance(count);
    }

    public override void MoveBack(int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

        EnsureCapacity(0);

        if (position < count)
            throw new InvalidOperationException("New position cannot be negative.");

        position -= count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> WriteAlloc(int count)
    {
        EnsureCapacity(count);
        var span = buffer.AsSpan(position, count);
        Advance(count);
        return span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> ToSpan()
    {
        EnsureCapacity(0);
        return buffer.AsSpan(0, size);
    }

    protected override void OnRecycle()
    {
        if (buffer != null)
            ArrayPool<byte>.Shared.Return(buffer);
    }

    private void Reset(int initialCapacity = 256)
    {
        buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        Clear();
    }

    public byte[] DetachBuffer(out int length)
    {
        EnsureCapacity(0);
        length = position;

        var detachedBuffer = buffer;

        buffer = null;
        Clear();

        return detachedBuffer!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Advance(int count)
    {
        position += count;

        if (position > size)
            size = position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Truncate()
    {
        if (position < size)
            size = position;
    }

    public override void Clear()
    {
        base.Clear();
        size = 0;
    }

    private void WriteVarInt(ulong value, int maxSize)
    {
        EnsureCapacity(maxSize);
        WriteVarIntWithoutEnsuring(value);
    }

    private void WriteVarIntWithoutEnsuring(ulong value)
    {
        while (value >= 0x80)
        {
            buffer![position++] = (byte)(value | 0x80);
            value >>= 7;
        }

        buffer![position++] = (byte)value;

        if (position > size)
            size = position;
    }

    private void WriteCount(int count, CountType countType)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

        switch (countType)
        {
            case CountType.Byte:
            {
                if (count > byte.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(count), $"Count {count} exceeds Byte max {byte.MaxValue}.");

                WriteByte((byte)count);
                return;
            }
            case CountType.UShort:
            {
                if (count > ushort.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(count), $"Count {count} exceeds UShort max {ushort.MaxValue}.");

                WriteUShort((ushort)count);
                return;
            }
            case CountType.VarUInt:
            {
                WritePackedUInt((uint)count);
                return;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(countType), countType, "Unsupported count type.");
        }
    }

    private void WriteCountWithoutEnsuring(int count, CountType countType)
    {
        switch (countType)
        {
            case CountType.Byte:
            {
                if (count > byte.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(count), $"Count {count} exceeds Byte max {byte.MaxValue}.");

                buffer![position++] = (byte)count;
                return;
            }
            case CountType.UShort:
            {
                if (count > ushort.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(count), $"Count {count} exceeds UShort max {ushort.MaxValue}.");

                buffer![position++] = (byte)count;
                buffer![position++] = (byte)(count >> 8);
                return;
            }
            case CountType.VarUInt:
            {
                WriteVarIntWithoutEnsuring((uint)count);
                return;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(countType), countType, "Unsupported count type.");
        }
    }

    public override void Dispose() => Return(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetFixedCountHeaderSize(CountType countType) => countType switch
    {
        CountType.Byte => 1,
        CountType.UShort => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(countType), countType, "CountType is not a fixed size.")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetVarUIntSize(uint value) => value switch
    {
        < 0x80 => 1,
        < 0x4000 => 2,
        < 0x200000 => 3,
        < 0x10000000 => 4,
        _ => 5
    };

    public static PacketWriter Borrow(int initialCapacity = 256)
    {
        var writer = RecyclePool<PacketWriter>.Borrow();
        writer.Reset(initialCapacity);
        return writer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(PacketWriter writer) => RecyclePool<PacketWriter>.Return(writer);
}