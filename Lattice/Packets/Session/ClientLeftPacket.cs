using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ClientLeftPacket : IPacket
{
    public uint Id;
    public DisconnectReason Reason;

    public ushort Type => (ushort)SystemPacketType.ClientLeft;

    public PacketReliability Reliability => PacketReliability.ReliableOrdered;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WritePackedUInt(Id);
        writer.WriteByte((byte)Reason);
    }

    public void Deserialise(PacketReader reader)
    {
        Id     = reader.ReadPackedUInt();
        Reason = (DisconnectReason)reader.ReadByte();
    }
}