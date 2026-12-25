namespace Lattice.Packets.Session;

public sealed class ClientInfo : INetObject
{
    public uint Id;

    public string Name = string.Empty;

    public ClientInfo() { }

    public ClientInfo(uint id, string name)
    {
        Id   = id;
        Name = name;
    }

    public void Serialise(PacketWriter writer)
    {
        writer.WritePackedUInt(Id);
        writer.WriteString(Name);
    }

    public void Deserialise(PacketReader reader)
    {
        Id   = reader.ReadPackedUInt();
        Name = reader.ReadString() ?? string.Empty;
    }
}