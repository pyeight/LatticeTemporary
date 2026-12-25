using System.Net;

namespace Lattice.Utils;

internal readonly struct PacketKey : IEquatable<PacketKey>
{
    private const uint SystemBit = 1u << 16;

    public readonly IPEndPoint EndPoint;
    public readonly ushort PacketId;
    public readonly uint PacketType;

    public PacketKey(ushort packetType, bool isSystem, ushort packetId, IPEndPoint endPoint)
    {
        PacketType = isSystem ? SystemBit | packetType : packetType;
        PacketId   = packetId;
        EndPoint   = endPoint;
    }

    public bool Equals(PacketKey other) =>
        PacketType == other.PacketType &&
        PacketId == other.PacketId &&
        Equals(EndPoint, other.EndPoint);

    public override bool Equals(object? obj) => obj is PacketKey other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(PacketType, PacketId, EndPoint);

    public override string ToString() => $"type {PacketType & ~SystemBit}{((PacketType & SystemBit) != 0 ? " (system)" : string.Empty)} id {PacketId} at {EndPoint}";
}