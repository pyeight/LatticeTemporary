using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class KeyExchangeAckPacket : IPacket
{
    public byte[] Payload = [];

    public ushort Type => (ushort)SystemPacketType.KeyExchangeAck;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer) => writer.WriteBytes(Payload);

    public void Deserialise(PacketReader reader) => Payload = reader.ReadBytes();
}