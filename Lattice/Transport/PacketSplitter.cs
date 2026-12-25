using Lattice.Configuration;
using Lattice.Logging;
using Lattice.Packets.System;
using Lattice.Packets;
using Lattice.Transport.Security;
using Lattice.Utils;
using System.Buffers;

namespace Lattice.Transport;

internal static class PacketSplitter
{
    private static int nextPacketId = 1;

    internal static SplitResult Split(ReadOnlySpan<byte> payload, PacketReliability reliability, NetworkChannel channel,
        ushort sequenceNumber, bool isSystem, NetworkConfiguration config, SessionSecurity? security, int maxChunkSize,
        out ushort packetId, ushort? reuseId = null)
    {
        var typeId = ReadTypeId(payload);

        packetId = reuseId ?? NextPacketId();

        var flags = isSystem ? ChunkHeader.SystemFlag : (byte)0;

        var known = isSystem ? SystemPackets.Knows(typeId) : PacketRegistry.Knows(typeId);

        if (!known)
            flags |= ChunkHeader.CarriesMetaFlag;

        byte[]? compressed = null;
        var source = payload;

        try
        {
            if (TryCompress(payload, config, out compressed, out var compressedLength))
            {
                source = compressed.AsSpan(0, compressedLength);
                flags |= ChunkHeader.CompressedFlag;
            }

            var headerSize = PacketFormat.HeaderSizeFor((flags & ChunkHeader.CarriesMetaFlag) != 0);

            var seal = security is { Ready: true } && !(isSystem && SystemPackets.IsAlwaysPlaintext(typeId));

            if (seal)
                flags |= ChunkHeader.EncryptedFlag;

            var bodyOverhead  = seal ? SessionSecurity.Overhead : 0;
            var maxChunkBytes = maxChunkSize - headerSize - bodyOverhead;

            if (maxChunkBytes <= 0)
                throw new InvalidOperationException($"A chunk of {maxChunkSize} bytes has no room left for a payload.");

            var chunkCount = Math.Max(1, (source.Length + maxChunkBytes - 1) / maxChunkBytes);

            if (chunkCount > ushort.MaxValue)
                throw new InvalidOperationException($"A packet of {source.Length} bytes needs more chunks than one packet id can address.");

            if (source.Length > config.MaxPacketSize)
                throw new InvalidOperationException($"A packet of {source.Length} bytes is past the configured MaxPacketSize of {config.MaxPacketSize}.");

            var chunks = ArrayPool<ArraySegment<byte>>.Shared.Rent(chunkCount);

            Span<byte> binding = stackalloc byte[headerSize];

            for (var index = 0; index < chunkCount; index++)
            {
                var chunkOffset = index * maxChunkBytes;
                var chunkSize   = Math.Min(maxChunkBytes, source.Length - chunkOffset);
                var bodyLength  = chunkSize + bodyOverhead;
                var totalLength = headerSize + bodyLength;

                var buffer = ArrayPool<byte>.Shared.Rent(totalLength);

                ChunkHeader.Write(buffer, typeId, flags, (ushort)index, (ushort)chunkCount, packetId,
                    sequenceNumber, channel, reliability);

                var slice = source.Slice(chunkOffset, chunkSize);
                var body  = buffer.AsSpan(headerSize, bodyLength);

                ChunkHeader.CopyForBinding(buffer.AsSpan(0, headerSize), binding);

                if (seal && !security!.TrySeal(slice, body, binding))
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw new InvalidOperationException($"Could not encrypt packet type {typeId}.");
                }

                if (!seal)
                    slice.CopyTo(body);

                ChunkHeader.WriteCrc(buffer, Crc16.Compute(buffer, headerSize, bodyLength));

                chunks[index] = new ArraySegment<byte>(buffer, 0, totalLength);
            }

            return new SplitResult(chunks, chunkCount);
        }
        finally
        {
            if (compressed != null)
                ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    internal static ushort ReadTypeId(ReadOnlySpan<byte> payload)
        => PacketFormat.TypeBytes == 2 ? (ushort)(payload[0] | (payload[1] << 8)) : payload[0];

    private static bool TryCompress(ReadOnlySpan<byte> payload, NetworkConfiguration config,
        out byte[]? buffer, out int length)
    {
        buffer = null;
        length = 0;

        if (config.Compressor is not { } compressor || payload.Length <= config.CompressionThreshold)
            return false;

        var limit  = (int)(payload.Length * 0.9f);
        var rented = ArrayPool<byte>.Shared.Rent(payload.Length);

        if (!compressor.TryCompress(payload, rented.AsSpan(ChunkHeader.CompressionPrefix), out var written)
            || written + ChunkHeader.CompressionPrefix >= limit)
        {
            ArrayPool<byte>.Shared.Return(rented);
            return false;
        }

        rented[0] = (byte)payload.Length;
        rented[1] = (byte)(payload.Length >> 8);
        rented[2] = (byte)(payload.Length >> 16);
        rented[3] = (byte)(payload.Length >> 24);

        buffer = rented;
        length = written + ChunkHeader.CompressionPrefix;

        Log.Trace($"Compressed a payload of {payload.Length} bytes down to {length}.");

        return true;
    }

    private static ushort NextPacketId()
    {
        var id = Interlocked.Increment(ref nextPacketId);

        if (id > ushort.MaxValue)
        {
            Interlocked.CompareExchange(ref nextPacketId, 1, id);
            id = Interlocked.Increment(ref nextPacketId);
        }

        return (ushort)id;
    }
}