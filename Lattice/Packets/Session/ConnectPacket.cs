using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ConnectPacket : IPacket
{
    public string Application = string.Empty;
    public string Game = string.Empty;
    public string GameVersion = string.Empty;
    public string Mod = string.Empty;
    public string ModVersion = string.Empty;
    public int ProtocolVersion;
    public string Name = string.Empty;

    public byte[] Payload = [];

    public byte[] PublicKey = [];

    public byte[] Cookie = [];

    public ushort Type => (ushort)SystemPacketType.Connect;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    private byte Present()
    {
        byte present = 0;

        if (Application.Length > 0) present |= 1;
        if (Game.Length > 0) present |= 2;
        if (GameVersion.Length > 0) present |= 4;
        if (Mod.Length > 0) present |= 8;
        if (ModVersion.Length > 0) present |= 16;
        if (Name.Length > 0) present |= 32;

        return present;
    }

    public void Serialise(PacketWriter writer)
    {
        var present = Present();

        writer.WriteByte(present);

        if ((present & 1) != 0) writer.WriteString(Application);
        if ((present & 2) != 0) writer.WriteString(Game);
        if ((present & 4) != 0) writer.WriteString(GameVersion);
        if ((present & 8) != 0) writer.WriteString(Mod);
        if ((present & 16) != 0) writer.WriteString(ModVersion);

        writer.WritePackedInt(ProtocolVersion);

        if ((present & 32) != 0) writer.WriteString(Name);
        writer.WriteBytes(Payload);
        writer.WriteBytes(PublicKey);
        writer.WriteBytes(Cookie);
    }

    public void Deserialise(PacketReader reader)
    {
        var present = reader.ReadByte();

        Application     = (present & 1) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        Game            = (present & 2) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        GameVersion     = (present & 4) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        Mod             = (present & 8) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        ModVersion      = (present & 16) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        ProtocolVersion = reader.ReadPackedInt();
        Name            = (present & 32) != 0 ? reader.ReadString() ?? string.Empty : string.Empty;
        Payload         = reader.ReadBytes();
        PublicKey       = reader.ReadBytes();
        Cookie          = reader.ReadBytes();
    }
}