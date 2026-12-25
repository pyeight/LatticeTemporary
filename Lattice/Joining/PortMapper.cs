using Lattice.Logging;

namespace Lattice.Joining;

public static class PortMapper
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);

    public static async Task<PortMapping?> Open(int port, string description = "Lattice",
        TimeSpan? lifetime = null, TimeSpan? timeout = null)
    {
        var hold = lifetime ?? DefaultLifetime;
        var wait = timeout ?? TimeSpan.FromSeconds(3);

        var router = await Find(wait);

        if (router == null)
        {
            Log.Info("No router answered, so this session is only reachable from this network.");
            return null;
        }

        if (!await router.Map(port, hold, description))
        {
            Log.Info($"The router would not forward port {port}.");
            return null;
        }

        var external = await router.ExternalAddress();

        Log.Info(external == null
            ? $"The router forwarded port {port} but would not say what its public address is."
            : $"The router forwarded port {port}, reachable at {external}:{port}.");

        return new PortMapping(router, port, external, hold, description);
    }

    private static async Task<IPortRouter?> Find(TimeSpan timeout)
    {
        var upnp = await InternetGateway.Discover(timeout);

        if (upnp != null) return upnp;

        return await NatPmp.Discover(timeout);
    }
}