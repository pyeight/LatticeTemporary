using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ClientJoinedPacket : IPacket
{
    public ClientInfo Client = new();

    public ushort Type => (ushort)SystemPacketType.ClientJoined;

    public PacketReliability Reliability => PacketReliability.ReliableOrdered;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer) => Client.Serialise(writer);

    public void Deserialise(PacketReader reader) => Client = reader.ReadNetObject<ClientInfo>();
}