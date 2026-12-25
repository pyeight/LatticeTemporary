using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class KickPacket : IPacket
{
    public string Reason = string.Empty;

    public ushort Type => (ushort)SystemPacketType.Kick;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer) => writer.WriteString(Reason);

    public void Deserialise(PacketReader reader) => Reason = reader.ReadString() ?? string.Empty;
}