using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class DisconnectPacket : IPacket
{
    public ushort Type => (ushort)SystemPacketType.Disconnect;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer) { }

    public void Deserialise(PacketReader reader) { }
}