using System.Net;
using Lattice.Packets;

namespace Lattice.Utils;

internal readonly struct ChannelKey : IEquatable<ChannelKey>
{
    private readonly IPEndPoint EndPoint;
    private readonly NetworkChannel Channel;
    private readonly ushort PacketType;
    private readonly bool IsSystem;

    public ChannelKey(IPEndPoint endPoint, NetworkChannel channel, ushort packetType, bool isSystem)
    {
        EndPoint   = endPoint;
        Channel    = channel;
        PacketType = packetType;
        IsSystem   = isSystem;
    }

    internal bool IsFor(IPEndPoint peer) => EndPoint.Equals(peer);

    public bool Equals(ChannelKey other)
        => PacketType == other.PacketType && Channel == other.Channel && IsSystem == other.IsSystem && EndPoint.Equals(other.EndPoint);

    public override bool Equals(object? obj)
        => obj is ChannelKey other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(EndPoint, Channel, PacketType, IsSystem);

    public override string ToString()
        => $"{EndPoint}:{Channel}:{PacketType}{(IsSystem ? " (system)" : string.Empty)}";
}