using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ConnectDenyPacket : IPacket
{
    public DenyReason Reason;
    public string Message = string.Empty;

    public ushort Type => (ushort)SystemPacketType.ConnectDeny;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteByte((byte)Reason);
        writer.WriteString(Message);
    }

    public void Deserialise(PacketReader reader)
    {
        Reason  = (DenyReason)reader.ReadByte();
        Message = reader.ReadString() ?? string.Empty;
    }
}