using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class AckPacket : IPacket
{
    public ushort PacketId;

    public ushort OriginalType;
    public bool OriginalIsSystem;

    public ushort Type => (ushort)SystemPacketType.Acknowledge;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Acknowledge;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteUShort(PacketId);
        writer.WriteUShort(OriginalType);
        writer.WriteBool(OriginalIsSystem);
    }

    public void Deserialise(PacketReader reader)
    {
        PacketId         = reader.ReadUShort();
        OriginalType     = reader.ReadUShort();
        OriginalIsSystem = reader.ReadBool();
    }
}