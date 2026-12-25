using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ProbePacket : IPacket
{
    internal const int PaddingBytes = 256;

    public ulong Fingerprint;
    public byte[] Padding = new byte[PaddingBytes];

    public ushort Type => (ushort)SystemPacketType.Probe;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WriteULong(Fingerprint);
        writer.WriteBytes(Padding);
    }

    public void Deserialise(PacketReader reader)
    {
        Fingerprint = reader.ReadULong();
        Padding       = reader.ReadBytes();
    }
}