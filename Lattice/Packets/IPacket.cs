namespace Lattice.Packets;

public interface IReliabilityNetObject : INetObject
{
    PacketReliability Reliability { get; }

    NetworkChannel Channel { get; }
}

public interface IPacket : IReliabilityNetObject
{
    ushort Type { get; }
}