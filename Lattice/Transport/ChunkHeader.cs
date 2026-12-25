using Lattice.Packets.System;
using Lattice.Packets;

namespace Lattice.Transport;

internal static class ChunkHeader
{
    internal const byte EncryptedFlag = 1 << 0;

    internal const byte CompressedFlag = 1 << 1;

    internal const byte SystemFlag = 1 << 2;

    internal const byte CarriesMetaFlag = 1 << 3;

    internal const byte BundleFlag = 1 << 4;

    internal const int CompressionPrefix = 4;

    internal readonly struct Fields
    {
        public readonly ushort TypeId;
        public readonly byte Flags;
        public readonly ushort ChunkIndex;
        public readonly ushort ChunkCount;
        public readonly ushort PacketId;
        public readonly ushort SequenceNumber;
        public readonly ushort Crc;
        public readonly NetworkChannel Channel;
        public readonly PacketReliability Reliability;
        public readonly int HeaderSize;

        public bool IsSystem => (Flags & SystemFlag) != 0;

        public bool IsEncrypted => (Flags & EncryptedFlag) != 0;

        public bool IsCompressed => (Flags & CompressedFlag) != 0;

        public Fields(ushort typeId, byte flags, ushort chunkIndex, ushort chunkCount, ushort packetId,
            ushort sequenceNumber, ushort crc, NetworkChannel channel, PacketReliability reliability, int headerSize)
        {
            TypeId         = typeId;
            Flags          = flags;
            ChunkIndex     = chunkIndex;
            ChunkCount     = chunkCount;
            PacketId       = packetId;
            SequenceNumber = sequenceNumber;
            Crc            = crc;
            Channel        = channel;
            Reliability    = reliability;
            HeaderSize     = headerSize;
        }
    }

    internal static int Write(Span<byte> buffer, ushort typeId, byte flags, ushort chunkIndex, ushort chunkCount,
        ushort packetId, ushort sequenceNumber, NetworkChannel channel, PacketReliability reliability)
    {
        var offset = 0;

        if (PacketFormat.TypeBytes == 2)
        {
            buffer[offset++] = (byte)typeId;
            buffer[offset++] = (byte)(typeId >> 8);
        }
        else
            buffer[offset++] = (byte)typeId;

        buffer[offset++] = flags;

        buffer[offset++] = (byte)chunkIndex;
        buffer[offset++] = (byte)(chunkIndex >> 8);

        buffer[offset++] = (byte)chunkCount;
        buffer[offset++] = (byte)(chunkCount >> 8);

        buffer[offset++] = (byte)packetId;
        buffer[offset++] = (byte)(packetId >> 8);

        buffer[offset++] = (byte)sequenceNumber;
        buffer[offset++] = (byte)(sequenceNumber >> 8);

        buffer[offset++] = 0;
        buffer[offset++] = 0;

        if ((flags & CarriesMetaFlag) == 0) return offset;

        buffer[offset++] = channel.Value;
        buffer[offset++] = (byte)reliability;

        return offset;
    }

    internal static void CopyForBinding(ReadOnlySpan<byte> header, Span<byte> destination)
    {
        header.CopyTo(destination);

        var offset = PacketFormat.TypeBytes + 9;

        destination[offset]     = 0;
        destination[offset + 1] = 0;
    }

    internal static void WriteCrc(Span<byte> buffer, ushort crc)
    {
        var offset = PacketFormat.TypeBytes + 9;

        buffer[offset]     = (byte)crc;
        buffer[offset + 1] = (byte)(crc >> 8);
    }

    internal static bool TryRead(byte[] data, int length, out Fields fields)
    {
        fields = default;

        if (length < PacketFormat.BaseHeaderSize) return false;

        var offset = 0;

        var typeId = PacketFormat.TypeBytes == 2
            ? (ushort)(data[offset++] | (data[offset++] << 8))
            : data[offset++];

        var flags          = data[offset++];
        var chunkIndex     = (ushort)(data[offset++] | (data[offset++] << 8));
        var chunkCount     = (ushort)(data[offset++] | (data[offset++] << 8));
        var packetId       = (ushort)(data[offset++] | (data[offset++] << 8));
        var sequenceNumber = (ushort)(data[offset++] | (data[offset++] << 8));
        var crc            = (ushort)(data[offset++] | (data[offset++] << 8));

        var carriesMeta = (flags & CarriesMetaFlag) != 0;
        var headerSize  = PacketFormat.HeaderSizeFor(carriesMeta);

        if (length < headerSize) return false;

        NetworkChannel channel;
        PacketReliability reliability;

        if (carriesMeta)
        {
            channel     = new NetworkChannel(data[offset++]);
            reliability = (PacketReliability)data[offset];
        }
        else if ((flags & SystemFlag) != 0)
        {
            channel     = SystemPackets.ChannelOf(typeId);
            reliability = SystemPackets.ReliabilityOf(typeId);
        }
        else if (!PacketRegistry.TryGet(typeId, out reliability, out channel))
            return false;

        fields = new Fields(typeId, flags, chunkIndex, chunkCount, packetId, sequenceNumber, crc,
            channel, reliability, headerSize);

        return true;
    }
}