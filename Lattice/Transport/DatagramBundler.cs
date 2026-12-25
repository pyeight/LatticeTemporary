using System.Buffers;
using System.Net;

namespace Lattice.Transport;

internal sealed class DatagramBundler
{
    private sealed class Bundle
    {
        internal byte[]? Buffer;
        internal int Length;
        internal int Count;
        internal int FirstOffset;
        internal int FirstLength;
    }

    private readonly Dictionary<IPEndPoint, Bundle> bundles = new();
    private readonly object gate = new();
    private readonly int headerBytes;

    internal DatagramBundler(int typeBytes) => headerBytes = typeBytes + 1;

    internal const int PerChunkOverhead = 2;

    internal void Add(IPEndPoint to, ArraySegment<byte> chunk, int capacity, Action<ArraySegment<byte>, IPEndPoint> emit)
    {
        lock (gate)
        {
            if (!bundles.TryGetValue(to, out var bundle))
            {
                bundle = new Bundle();
                bundles[to] = bundle;
            }

            var need = PerChunkOverhead + chunk.Count;

            if (headerBytes + need > capacity)
            {
                FlushLocked(to, bundle, emit);
                emit(chunk, to);

                return;
            }

            if (bundle.Count > 0 && bundle.Length + need > capacity)
                FlushLocked(to, bundle, emit);

            if (bundle.Buffer == null)
            {
                bundle.Buffer = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, 512));
                bundle.Length = headerBytes;
                bundle.Count  = 0;
            }

            var at = bundle.Length;

            bundle.Buffer[at]     = (byte)chunk.Count;
            bundle.Buffer[at + 1] = (byte)(chunk.Count >> 8);

            Buffer.BlockCopy(chunk.Array!, chunk.Offset, bundle.Buffer, at + PerChunkOverhead, chunk.Count);

            if (bundle.Count == 0)
            {
                bundle.FirstOffset = at + PerChunkOverhead;
                bundle.FirstLength = chunk.Count;
            }

            bundle.Length = at + need;
            bundle.Count++;
        }
    }

    internal void Flush(IPEndPoint to, Action<ArraySegment<byte>, IPEndPoint> emit)
    {
        lock (gate)
        {
            if (bundles.TryGetValue(to, out var bundle) && bundle.Count > 0)
                FlushLocked(to, bundle, emit);
        }
    }

    internal void FlushAll(Action<ArraySegment<byte>, IPEndPoint> emit)
    {
        lock (gate)
        {
            if (bundles.Count == 0) return;

            List<IPEndPoint>? finished = null;

            foreach (var pair in bundles)
            {
                if (pair.Value.Count > 0)
                    FlushLocked(pair.Key, pair.Value, emit);

                (finished ??= new List<IPEndPoint>()).Add(pair.Key);
            }

            if (finished == null) return;

            foreach (var endPoint in finished)
                bundles.Remove(endPoint);
        }
    }

    private void FlushLocked(IPEndPoint to, Bundle bundle, Action<ArraySegment<byte>, IPEndPoint> emit)
    {
        if (bundle.Buffer == null || bundle.Count == 0) return;

        var buffer = bundle.Buffer;

        try
        {
            if (bundle.Count == 1)
            {
                emit(new ArraySegment<byte>(buffer, bundle.FirstOffset, bundle.FirstLength), to);
            }
            else
            {
                for (var i = 0; i < headerBytes - 1; i++)
                    buffer[i] = 0;

                buffer[headerBytes - 1] = ChunkHeader.BundleFlag;

                emit(new ArraySegment<byte>(buffer, 0, bundle.Length), to);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);

            bundle.Buffer = null;
            bundle.Length = 0;
            bundle.Count  = 0;
        }
    }
}