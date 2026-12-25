using Lattice.Utils;

namespace Lattice.Packets;

public abstract class PacketBuffer : IRecyclable
{
    protected byte[]? buffer;

    protected byte currentPackedByte;

    protected int currentBitIndex;

    protected int position;

    private readonly int startingIndex;

    public int Position => position;

    public bool IsRecycled { get; set; }

    public abstract int DataSize { get; }

    protected PacketBuffer(int startingBitIndex) => startingIndex = currentBitIndex = startingBitIndex;

    public byte this[int index] => IsRecycled
        ? throw new InvalidOperationException("PacketBuffer is already recycled!")
        : (uint)index >= (uint)DataSize
            ? throw new ArgumentOutOfRangeException(nameof(index), "Index must be within the bounds of the data size.")
            : buffer![index];

    protected virtual void OnRecycle() { }

    public abstract void MoveForward(int count);

    public abstract void MoveBack(int count);

    public abstract void EndPackingBools();

    public void Recycle()
    {
        OnRecycle();
        buffer = null!;
    }

    public abstract void Dispose();

    public virtual void Clear()
    {
        position          = 0;
        currentBitIndex   = startingIndex;
        currentPackedByte = 0;
    }

    public void SetCursor(int pos)
    {
        if (pos is > int.MaxValue or < 0)
            throw new ArgumentOutOfRangeException(nameof(pos), "Position must be non negative and within int32 bounds.");

        var delta = pos - Position;

        if (delta > 0)
            MoveForward(delta);
        else if (delta < 0)
            MoveBack(-delta);
    }

    public void Seek(int offset, SeekOrigin origin) => SetCursor(offset + (origin switch
    {
        SeekOrigin.Begin => 0,
        SeekOrigin.End => DataSize,
        _ => Position
    }));
}