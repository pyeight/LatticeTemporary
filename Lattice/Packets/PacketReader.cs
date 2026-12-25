using System.Buffers;
using System.Buffers.Binary;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Lattice.Utils;

namespace Lattice.Packets;

public sealed class PacketReader : PacketBuffer
{
    public int BytesRemaining => dataSize - position;

    public override int DataSize => dataSize;

    private bool isRented;
    private int dataSize;

    [Obsolete("Use PacketReader.Borrow instead!", true)]
    public PacketReader() : base(8) { }

    private void EnsureReadable(int bytesToRead)
    {
        if (IsRecycled)
            throw new InvalidOperationException("PacketReader is already recycled!");

        if (position + bytesToRead > dataSize)
            throw new EndOfStreamException($"Attempted to read {bytesToRead} bytes, but only {BytesRemaining} remain.");

        if (buffer == null)
            throw new InvalidOperationException("The buffer is somehow not set!");

        EndPackingBools();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte()
    {
        EnsureReadable(1);
        return buffer![position++];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBool() => ReadByte() != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public sbyte ReadSByte() => (sbyte)ReadByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadShort() => BinaryPrimitives.ReadInt16LittleEndian(ReadRequest(2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUShort() => BinaryPrimitives.ReadUInt16LittleEndian(ReadRequest(2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt() => BinaryPrimitives.ReadInt32LittleEndian(ReadRequest(4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt() => BinaryPrimitives.ReadUInt32LittleEndian(ReadRequest(4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadLong() => BinaryPrimitives.ReadInt64LittleEndian(ReadRequest(8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadULong() => BinaryPrimitives.ReadUInt64LittleEndian(ReadRequest(8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ReadDouble() => FloatBits.ToDouble(BinaryPrimitives.ReadUInt64LittleEndian(ReadRequest(8)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ReadFloat() => FloatBits.ToFloat(BinaryPrimitives.ReadUInt32LittleEndian(ReadRequest(4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public decimal ReadDecimal() => MemoryMarshal.Read<decimal>(ReadRequest(16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadPackedInt()
    {
        var val = ReadPackedUInt();
        return (int)(val >> 1) ^ -(int)(val & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadPackedUInt() => (uint)ReadVarInt(35);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadPackedLong()
    {
        var val = ReadPackedULong();
        return (long)(val >> 1) ^ -(long)(val & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadPackedULong() => ReadVarInt(70);

    public void ReadFloats(Span<float> destination)
    {
        var span = ReadRequest(destination.Length * 4);

        for (var i = 0; i < destination.Length; i++)
            destination[i] = FloatBits.ToFloat(BinaryPrimitives.ReadUInt32LittleEndian(span[(i * 4)..]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public char ReadChar() => (char)BinaryPrimitives.ReadUInt16LittleEndian(ReadRequest(2));

    public DateTime ReadDateTime() => new(ReadLong());

    public TimeSpan ReadTimeSpan() => new(ReadLong());

    public Guid ReadGuid() => new(ReadRequest(16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string? ReadString(CountType countType = CountType.UShort, bool returnNullOnZero = false)
        => ReadStringOfSize(ReadCount(countType), returnNullOnZero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string? ReadPooledString(CountType countType = CountType.UShort, bool returnNullOnZero = false)
        => ReadPooledStringOfSize(ReadCount(countType), returnNullOnZero);

    public string? ReadStringOfSize(int len, bool returnNullOnZero = false)
        => ReadStringInternal(len, returnNullOnZero, false);

    public string? ReadPooledStringOfSize(int len, bool returnNullOnZero = false)
        => ReadStringInternal(len, returnNullOnZero, true);

    private string? ReadStringInternal(int len, bool returnNullOnZero, bool isPooled)
    {
        switch (len)
        {
            case < 0:
                return null;
            case 0:
                return returnNullOnZero ? null : string.Empty;
        }

        var stringBytes = ReadRequest(len);
        return isPooled
            ? NetworkStringPool.GetOrAdd(stringBytes)
            : Encoding.UTF8.GetString(stringBytes);
    }

    private TCollection? ReadCollection<TCollection, TItem>(Func<int, TCollection> factory, Action<TCollection, TItem> add, ReadDel<TItem> reader, CountType countType, bool returnNullOnZero)
        => ReadCollectionOfSize(ReadCount(countType), factory, add, reader, returnNullOnZero);

    private TCollection? ReadCollectionOfSize<TCollection, TItem>(int count, Func<int, TCollection> factory, Action<TCollection, TItem> add, ReadDel<TItem> reader, bool returnNullOnZero)
    {
        switch (count)
        {
            case < 0:
                return default;
            case 0:
                return returnNullOnZero ? default : factory(0);
        }

        EnsureReadable(count);
        var collection = factory(count);

        for (var i = 0; i < count; i++)
            add(collection, reader(this));

        return collection;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public List<T>? ReadList<T>(ReadDel<T> reader, CountType countType = CountType.UShort, bool returnNullOnZero = false)
        => ReadCollection(PacketReaderDels.ListDels<T>.Create, PacketReaderDels.ListDels<T>.Add, reader, countType, returnNullOnZero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T ReadNetObject<T>() where T : INetObject, new()
    {
        var result = PacketReaderDels.NetObjectFactory<T>.Factory();
        result.Deserialise(this);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T ReadPacket<T>() where T : IPacket, new()
    {
        EnsureReadable(PacketFormat.TypeBytes);
        position += PacketFormat.TypeBytes;
        return ReadNetObject<T>();
    }

    public bool ReadPackedBool()
    {
        if (currentBitIndex >= 8)
        {
            currentPackedByte = ReadByte();
            currentBitIndex = 0;
        }

        var value = (currentPackedByte & (1 << currentBitIndex)) != 0;
        currentBitIndex++;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void EndPackingBools() => currentBitIndex = 8;

    public byte[] ReadBytes(CountType countType = CountType.UShort)
    {
        var count = ReadCount(countType);

        if (count == 0) return [];

        var data = new byte[count];
        ReadToSpan(data);

        return data;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadToSpan(Span<byte> destination)
    {
        EnsureReadable(destination.Length);
        buffer.AsSpan(position, destination.Length).CopyTo(destination);
        position += destination.Length;
    }

    public override void MoveForward(int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

        EnsureReadable(count);
        position += count;
    }

    public override void MoveBack(int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

        if (position < count)
            throw new InvalidOperationException("Cannot return to a position before the start of the stream!");

        EndPackingBools();
        position -= count;
    }

    private ReadOnlySpan<byte> ReadRequest(int size)
    {
        EnsureReadable(size);
        var span = buffer.AsSpan(position, size);
        position += size;
        return span;
    }

    private void SetBuffer(byte[] data, int size = -1, bool rented = false)
    {
        buffer   = data;
        dataSize = size >= 0 && size <= data.Length ? size : data.Length;
        isRented = rented;
        Clear();
    }

    protected override void OnRecycle()
    {
        if (isRented && buffer != null)
            ArrayPool<byte>.Shared.Return(buffer);
    }

    private ulong ReadVarInt(int maxShift)
    {
        if (IsRecycled)
            throw new InvalidOperationException("PacketReader is already recycled!");

        if (buffer == null)
            throw new InvalidOperationException("The buffer is somehow not set!");

        EndPackingBools();

        var result = 0ul;
        var shift = 0;

        while (true)
        {
            if (position >= dataSize)
                throw new EndOfStreamException("Unexpected end of stream during VarInt.");

            var b = buffer![position++];
            result |= (ulong)(b & 0x7F) << shift;

            if ((b & 0x80) == 0) break;

            shift += 7;

            if (shift >= maxShift)
                throw new InvalidDataException("VarInt too long");
        }

        return result;
    }

    public override void Dispose() => Return(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadCount(CountType countType) => countType switch
    {
        CountType.Byte => ReadByte(),
        CountType.UShort => ReadUShort(),
        CountType.VarUInt => (int)ReadPackedUInt(),
        _ => throw new ArgumentOutOfRangeException(nameof(countType), countType, "Unsupported count type.")
    };

    public static PacketReader Borrow(byte[] data, int size = -1, bool rented = false)
    {
        var reader = RecyclePool<PacketReader>.Borrow();
        reader.SetBuffer(data, size, rented);
        return reader;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(PacketReader reader) => RecyclePool<PacketReader>.Return(reader);
}

public static class PacketReaderDels
{
    internal static class NetObjectFactory<T> where T : INetObject, new()
    {
        public static readonly Func<T> Factory = CreateFactory();

        private static Func<T> CreateFactory()
        {
            var newExp = Expression.New(typeof(T));
            var lambda = Expression.Lambda<Func<T>>(newExp);
            return lambda.Compile();
        }
    }

    internal static class ListDels<T>
    {
        public static readonly Func<int, List<T>> Create = count => new List<T>(count);
        public static readonly Action<List<T>, T> Add = (list, item) => list.Add(item);
    }
}