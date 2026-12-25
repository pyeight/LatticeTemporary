using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ChunkTestPacket : IPacket
{
    public ushort Size;
    public int Padding;

    public ushort Type => (ushort)SystemPacketType.ChunkTest;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.ChunkSize;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteUShort(Size);

        for (var i = 0; i < Padding; i++)
            writer.WriteByte(0);
    }

    public void Deserialise(PacketReader reader) => Size = reader.ReadUShort();
}