using System.Net;

namespace Lattice.Server;

public sealed class NetConnection
{
    private long lastHeardTicks;

    public uint Id { get; }

    public IPEndPoint EndPoint { get; }

    public string Name { get; }

    public DateTime ConnectedAt { get; }

    public DateTime LastHeard => new(Interlocked.Read(ref lastHeardTicks), DateTimeKind.Utc);

    internal NetConnection(uint id, IPEndPoint endPoint, string name)
    {
        Id             = id;
        EndPoint       = endPoint;
        Name           = name;
        ConnectedAt    = DateTime.UtcNow;
        lastHeardTicks = ConnectedAt.Ticks;
    }

    internal void Heard() => Interlocked.Exchange(ref lastHeardTicks, DateTime.UtcNow.Ticks);

    internal bool HasTimedOut(TimeSpan timeout) => DateTime.UtcNow - LastHeard > timeout;

    public override string ToString() => $"{Name} ({Id}) at {EndPoint}";
}