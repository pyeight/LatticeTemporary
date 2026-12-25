using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class HeartbeatAckPacket : IPacket
{
    public long SentTicks;

    public ushort Type => (ushort)SystemPacketType.HeartbeatAck;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Heartbeat;

    public void Serialise(PacketWriter writer) => writer.WriteLong(SentTicks);

    public void Deserialise(PacketReader reader) => SentTicks = reader.ReadLong();
}