using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ConnectChallengePacket : IPacket
{
    public byte[] Cookie = [];

    public ushort Type => (ushort)SystemPacketType.ConnectChallenge;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer) => writer.WriteBytes(Cookie);

    public void Deserialise(PacketReader reader) => Cookie = reader.ReadBytes();
}