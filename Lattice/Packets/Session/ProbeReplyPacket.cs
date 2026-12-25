using Lattice.Packets.System;

namespace Lattice.Packets.Session;

public sealed class ProbeReplyPacket : IPacket
{
    public const int MaxInfoBytes = 128;

    public int Players;

    public int MaxPlayers;

    public string Info = string.Empty;

    public ushort Type => (ushort)SystemPacketType.ProbeReply;

    public PacketReliability Reliability => PacketReliability.Unreliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WritePackedInt(Players);
        writer.WritePackedInt(MaxPlayers);
        writer.WriteString(Info);
    }

    public void Deserialise(PacketReader reader)
    {
        Players    = reader.ReadPackedInt();
        MaxPlayers = reader.ReadPackedInt();
        Info       = reader.ReadString() ?? string.Empty;
    }
}