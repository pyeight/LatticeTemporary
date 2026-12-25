namespace Lattice.Packets;

[Flags]
public enum PacketReliability : byte
{
    Unreliable = 0,

    Reliable = 1 << 0,

    Ordered = 1 << 1,

    ReliableOrdered = Reliable | Ordered
}