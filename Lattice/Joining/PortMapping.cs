using System.Net;
using Lattice.Logging;

namespace Lattice.Joining;

internal interface IPortRouter
{
    string Name { get; }

    Task<IPAddress?> ExternalAddress();

    Task<bool> Map(int port, TimeSpan lifetime, string description);

    Task<bool> Unmap(int port);
}

public sealed class PortMapping : IDisposable
{
    private readonly IPortRouter router;
    private readonly TimeSpan lifetime;
    private readonly string description;

    private Timer? renewal;
    private bool closed;

    internal PortMapping(IPortRouter router, int port, IPAddress? external, TimeSpan lifetime, string description)
    {
        this.router      = router;
        this.lifetime    = lifetime;
        this.description = description;

        Port            = port;
        ExternalAddress = external;
        Router          = router.Name;

        var every = TimeSpan.FromMilliseconds(lifetime.TotalMilliseconds / 2);

        renewal = new Timer(_ => Renew(), null, every, every);
    }

    public int Port { get; }

    public IPAddress? ExternalAddress { get; }

    public string Router { get; }

    public JoinTarget Target
        => ExternalAddress == null ? default : JoinTarget.Direct(new IPEndPoint(ExternalAddress, Port));

    public void Dispose()
    {
        if (closed) return;

        closed = true;

        renewal?.Dispose();
        renewal = null;

        try
        {
            if (router.Unmap(Port).GetAwaiter().GetResult())
                Log.Info($"Released port {Port} on the router.");
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not release port {Port}: {ex.Message}");
        }
    }

    private void Renew()
    {
        if (closed) return;

        try
        {
            if (router.Map(Port, lifetime, description).GetAwaiter().GetResult()) return;

            Log.Warn($"The router stopped renewing port {Port}, so it may close on its own.");
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not renew port {Port}: {ex.Message}");
        }
    }
}