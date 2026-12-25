using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ChunkAckPacket : IPacket
{
    public ushort PacketId;
    public ushort OriginalType;
    public bool OriginalIsSystem;
    public ushort ChunkCount;

    public byte[] Received = [];

    public ushort Type => (ushort)SystemPacketType.ChunkAcknowledge;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Acknowledge;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteUShort(PacketId);
        writer.WriteUShort(OriginalType);
        writer.WriteBool(OriginalIsSystem);
        writer.WriteUShort(ChunkCount);
        writer.WriteBytes(Received);
    }

    public void Deserialise(PacketReader reader)
    {
        PacketId         = reader.ReadUShort();
        OriginalType     = reader.ReadUShort();
        OriginalIsSystem = reader.ReadBool();
        ChunkCount       = reader.ReadUShort();
        Received         = reader.ReadBytes();
    }

    internal static int BitmapBytes(int chunkCount) => (chunkCount + 7) / 8;

    internal static bool Has(byte[] bitmap, int index) => (bitmap[index >> 3] & (1 << (index & 7))) != 0;
}