namespace Lattice.Packets;

public interface INetObject
{
    void Serialise(PacketWriter writer);

    void Deserialise(PacketReader reader);
}