namespace Lattice.Packets;

public delegate void WriteDel<in T>(PacketWriter writer, T value);

public delegate T ReadDel<out T>(PacketReader reader);