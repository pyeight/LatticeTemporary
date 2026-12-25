using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using Lattice.Configuration;
using Lattice.Logging;
using Lattice.Packets;
using Lattice.Packets.Session;
using Lattice.Transport.Security;
using Lattice.Utils;

namespace Lattice.Transport;

internal sealed class ChunkAssembler
{
    private sealed class Incomplete : IRecyclable
    {
        public byte[]?[]? Chunks;
        public int[]? ChunkLengths;
        public bool[]? Received;

        public ushort TotalChunks;
        public int ReceivedCount;
        public DateTime LastChunkTime;
        public DateTime LastReportTime;

        public bool IsRecycled { get; set; }

        private void Initialize(ushort totalChunks)
        {
            TotalChunks   = totalChunks;
            ReceivedCount  = 0;
            LastChunkTime  = DateTime.UtcNow;
            LastReportTime = DateTime.MinValue;

            Chunks       = ArrayPool<byte[]>.Shared.Rent(totalChunks);
            ChunkLengths = ArrayPool<int>.Shared.Rent(totalChunks);
            Received     = ArrayPool<bool>.Shared.Rent(totalChunks);

            Array.Clear(Received, 0, totalChunks);
        }

        public void Recycle()
        {
            if (Chunks != null)
                ArrayPool<byte[]?>.Shared.Return(Chunks, true);

            if (ChunkLengths != null)
                ArrayPool<int>.Shared.Return(ChunkLengths);

            if (Received != null)
                ArrayPool<bool>.Shared.Return(Received);

            Chunks       = null;
            ChunkLengths = null;
            Received     = null;
        }

        public void Dispose() => RecyclePool<Incomplete>.Return(this);

        public static Incomplete Borrow(ushort totalChunks)
        {
            var packet = RecyclePool<Incomplete>.Borrow();
            packet.Initialize(totalChunks);

            return packet;
        }
    }

    private static readonly TimeSpan PacketTimeout = TimeSpan.FromSeconds(30);
    private const int CleanupInterval = 100;

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DuplicateReportInterval = TimeSpan.FromMilliseconds(20);

    private static readonly TimeSpan CompletedMemory = TimeSpan.FromSeconds(15);
    private const int MaxCompleted = 4096;

    private readonly ConcurrentDictionary<PacketKey, Incomplete> incomplete = new();
    private readonly ConcurrentDictionary<PacketKey, DateTime> completed = new();
    private readonly NetworkConfiguration config;

    private int packetCounter;

    internal ChunkAssembler(NetworkConfiguration config) => this.config = config;

    internal static bool TryOpenBody(byte[] data, int headerSize, int wireLength, bool encrypted, IPEndPoint from,
        SessionSecurity? security, out byte[] body, out int bodyOffset, out int bodyLength, out byte[]? rented)
    {
        if (!encrypted)
        {
            body       = data;
            bodyOffset = headerSize;
            bodyLength = wireLength;
            rented     = null;

            return true;
        }

        body       = null!;
        bodyOffset = 0;
        bodyLength = wireLength - SessionSecurity.Overhead;
        rented     = null;

        if (bodyLength < 0 || security == null)
        {
            Log.Warn($"Dropped a sealed chunk of only {wireLength} bytes.");
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(bodyLength, 1));

        Span<byte> binding = stackalloc byte[headerSize];
        ChunkHeader.CopyForBinding(data.AsSpan(0, headerSize), binding);

        if (!security.TryOpen(from, data.AsSpan(headerSize, wireLength), buffer.AsSpan(0, bodyLength), binding))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return false;
        }

        body   = buffer;
        rented = buffer;

        return true;
    }

    internal bool TryMerge(in ChunkHeader.Fields header, byte[] chunk, int chunkLength, IPEndPoint from,
        bool reports, out PacketReader reader, out byte[]? report)
    {
        reader = null!;
        report = null;

        if (header.ChunkCount == 0 || header.ChunkIndex >= header.ChunkCount)
        {
            Log.Warn($"Invalid chunk parameters: index={header.ChunkIndex}, total={header.ChunkCount}");
            ArrayPool<byte>.Shared.Return(chunk);

            return false;
        }

        if ((long)header.ChunkCount * config.MaxChunkSize > config.MaxPacketSize)
        {
            Log.Warn($"Dropped a claim of {header.ChunkCount} chunks from {from}, which is past MaxPacketSize.");
            ArrayPool<byte>.Shared.Return(chunk);

            return false;
        }

        var key = new PacketKey(header.TypeId, header.IsSystem, header.PacketId, from);

        if (incomplete.Count >= config.MaxIncompletePackets && !incomplete.ContainsKey(key))
        {
            Log.Warn($"Dropped a chunk from {from}, already holding {incomplete.Count} half-received packets.");
            ArrayPool<byte>.Shared.Return(chunk);

            return false;
        }

        if (++packetCounter >= CleanupInterval)
        {
            packetCounter = 0;
            CleanupStale();
        }

        var chunkCount = header.ChunkCount;
        var packet = incomplete.GetOrAdd(key, _ => Incomplete.Borrow(chunkCount));

        if (packet.TotalChunks != header.ChunkCount)
        {
            Log.Warn($"Chunk count mismatch for type {header.TypeId} from {from}: expected {packet.TotalChunks}, got {header.ChunkCount}");
            incomplete.TryRemove(key, out _);
            ArrayPool<byte>.Shared.Return(chunk);

            return false;
        }

        var fresh = !packet.Received![header.ChunkIndex];

        if (fresh)
        {
            packet.Chunks![header.ChunkIndex]       = chunk;
            packet.ChunkLengths![header.ChunkIndex] = chunkLength;
            packet.Received[header.ChunkIndex]      = true;
            packet.ReceivedCount++;
            packet.LastChunkTime                    = DateTime.UtcNow;
        }
        else
            ArrayPool<byte>.Shared.Return(chunk);

        if (packet.ReceivedCount != header.ChunkCount)
        {
            if (reports) report = ReportIfDue(packet, header.ChunkIndex, fresh);

            return false;
        }

        var totalSize = 0;

        for (var i = 0; i < header.ChunkCount; i++)
            totalSize += packet.ChunkLengths![i];

        var assembled = ArrayPool<byte>.Shared.Rent(totalSize);
        var offset = 0;

        for (var i = 0; i < header.ChunkCount; i++)
        {
            packet.Chunks![i].AsSpan(0, packet.ChunkLengths![i]).CopyTo(assembled.AsSpan(offset));
            offset += packet.ChunkLengths[i];

            ArrayPool<byte>.Shared.Return(packet.Chunks[i]!);
            packet.Chunks[i] = null;
        }

        incomplete.TryRemove(key, out _);
        RecyclePool<Incomplete>.Return(packet);

        return TryFinish(assembled, totalSize, header.IsCompressed, out reader);
    }

    internal bool TrySingle(in ChunkHeader.Fields header, byte[] body, int bodyOffset, int bodyLength, out PacketReader reader)
    {
        var copy = ArrayPool<byte>.Shared.Rent(Math.Max(bodyLength, 1));
        body.AsSpan(bodyOffset, bodyLength).CopyTo(copy);

        return TryFinish(copy, bodyLength, header.IsCompressed, out reader);
    }

    internal void MarkCompleted(PacketKey key)
    {
        var now = DateTime.UtcNow;

        if (completed.Count >= MaxCompleted) ForgetCompleted(now, false);
        if (completed.Count >= MaxCompleted) ForgetCompleted(now, true);

        completed[key] = now;
    }

    internal bool WasCompleted(PacketKey key)
        => completed.TryGetValue(key, out var when) && DateTime.UtcNow - when <= CompletedMemory;

    private static byte[]? ReportIfDue(Incomplete packet, ushort index, bool fresh)
    {
        var now = DateTime.UtcNow;
        var due = index == packet.TotalChunks - 1
                  || now - packet.LastReportTime >= (fresh ? ReportInterval : DuplicateReportInterval);

        if (!due) return null;

        packet.LastReportTime = now;

        var bitmap = new byte[ChunkAckPacket.BitmapBytes(packet.TotalChunks)];

        for (var i = 0; i < packet.TotalChunks; i++)
        {
            if (packet.Received![i]) bitmap[i >> 3] |= (byte)(1 << (i & 7));
        }

        return bitmap;
    }

    private void ForgetCompleted(DateTime now, bool all)
    {
        foreach (var pair in completed)
        {
            if (all || now - pair.Value > CompletedMemory)
                completed.TryRemove(pair.Key, out _);
        }
    }

    internal void Clear()
    {
        completed.Clear();

        foreach (var key in incomplete.Keys)
        {
            if (!incomplete.TryRemove(key, out var packet)) continue;

            ReturnChunks(packet);
            RecyclePool<Incomplete>.Return(packet);
        }
    }

    private bool TryFinish(byte[] payload, int length, bool compressed, out PacketReader reader)
    {
        if (!compressed)
        {
            reader = PacketReader.Borrow(payload, length, true);
            return true;
        }

        reader = null!;

        try
        {
            if (length < ChunkHeader.CompressionPrefix)
            {
                Log.Warn("A compressed payload was too short to hold its own length.");
                return false;
            }

            var originalLength = payload[0] | (payload[1] << 8) | (payload[2] << 16) | (payload[3] << 24);

            if (originalLength <= 0 || config.Compressor is not { } compressor)
            {
                Log.Warn("A compressed payload arrived but this peer has no compressor configured.");
                return false;
            }

            var restored = ArrayPool<byte>.Shared.Rent(originalLength);

            if (!compressor.TryDecompress(payload.AsSpan(ChunkHeader.CompressionPrefix, length - ChunkHeader.CompressionPrefix),
                    restored.AsSpan(0, originalLength)))
            {
                ArrayPool<byte>.Shared.Return(restored);
                return false;
            }

            reader = PacketReader.Borrow(restored, originalLength, true);

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private void CleanupStale()
    {
        var now = DateTime.UtcNow;

        ForgetCompleted(now, false);

        if (incomplete.IsEmpty) return;

        foreach (var pair in incomplete)
        {
            if (now - pair.Value.LastChunkTime <= PacketTimeout) continue;

            if (!incomplete.TryRemove(pair.Key, out var packet)) continue;

            Log.Warn($"Timed out reassembling type {pair.Key.PacketType} from {pair.Key.EndPoint} " +
                     $"({packet.ReceivedCount}/{packet.TotalChunks} chunks).");

            ReturnChunks(packet);
            RecyclePool<Incomplete>.Return(packet);
        }
    }

    private static void ReturnChunks(Incomplete packet)
    {
        for (var i = 0; i < packet.TotalChunks; i++)
        {
            if (packet.Received?[i] != true || packet.Chunks?[i] == null)
                continue;

            ArrayPool<byte>.Shared.Return(packet.Chunks[i]!);
            packet.Chunks[i] = null;
        }
    }
}