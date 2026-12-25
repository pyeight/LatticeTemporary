using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class KeyExchangePacket : IPacket
{
    public byte[] PublicKey = [];
    public byte[] WrappedSession = [];

    public ushort Type => (ushort)SystemPacketType.KeyExchange;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteBytes(PublicKey);
        writer.WriteBytes(WrappedSession);
    }

    public void Deserialise(PacketReader reader)
    {
        PublicKey      = reader.ReadBytes();
        WrappedSession = reader.ReadBytes();
    }
}