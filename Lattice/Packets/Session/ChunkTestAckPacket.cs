using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ChunkTestAckPacket : IPacket
{
    public ushort Size;

    public ushort Type => (ushort)SystemPacketType.ChunkTestAck;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.ChunkSize;

    public void Serialise(PacketWriter writer) => writer.WriteUShort(Size);

    public void Deserialise(PacketReader reader) => Size = reader.ReadUShort();
}