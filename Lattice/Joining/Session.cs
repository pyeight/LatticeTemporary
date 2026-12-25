using System.Net;
using System.Net.Sockets;
using Lattice.Client;
using Lattice.Configuration;
using Lattice.Logging;
using Lattice.Server;
using Lattice.Transport;

namespace Lattice.Joining;

public sealed class SessionOptions
{
    public NetworkConfiguration Configuration { get; set; } = new();

    public bool MapPort { get; set; } = true;

    public bool AskWhatTheWorldSees { get; set; } = true;

    public IList<Func<ITransport>> Transports { get; } = new List<Func<ITransport>>();

    public string Relay { get; set; } = string.Empty;

    public IDirectory? Directory { get; set; }

    public SessionListing? Listing { get; set; }

    public Func<int>? PlayerCount { get; set; }

    public Action<NetClient>? ConfigureClient { get; set; }

    public IList<JoinTarget> ExtraCandidates { get; } = new List<JoinTarget>();

    public bool StreamTls { get; set; }
}

public sealed class HostedSession : IDisposable
{
    private readonly IDirectory? api;
    private readonly bool ownsDirectory;
    private readonly RelayTransport? relay;
    private readonly Timer? renewal;
    private readonly SessionOptions options;
    private readonly ulong fingerprint;
    private readonly object gate = new();

    private ITransport? carrier;
    private RelayRegistration? registration;
    private bool checkingIn;
    private volatile bool withdrawn;

    internal HostedSession(NetServer server, PortMapping? mapping, IReadOnlyList<JoinTarget> candidates,
        StunReport world, SessionOptions options, IDirectory? api = null, bool ownsDirectory = false,
        RelayRegistration? registration = null, RelayTransport? relay = null, ITransport? carrier = null)
    {
        this.carrier       = carrier;
        Server             = server;
        Mapping            = mapping;
        Candidates         = candidates;
        World              = world;
        this.options       = options;
        this.api           = api;
        this.ownsDirectory = ownsDirectory;
        this.registration  = registration;
        this.relay         = relay;

        fingerprint = options.Configuration.Identity.Fingerprint;

        if (api == null || registration == null) return;

        Reachability = registration.Reach;
        Verified = registration.Verified;

        var every = api.HeartbeatInterval > TimeSpan.Zero
            ? api.HeartbeatInterval
            : TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMinute, registration.Lifetime.Ticks / 2));

        renewal = new Timer(_ => CheckIn(), null, every, every);
    }

    public event Action<string>? CodeChanged;

    public event Action? CheckedIn;

    public event Action? Revoked;

    public void Withdraw()
    {
        withdrawn = true;
        renewal?.Dispose();

        var current = registration;
        registration = null;

        if (api != null && current != null)
        {
            try
            {
                api.Remove(current.Code, current.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Debug($"Could not take the session off the directory: {ex.Message}");
            }
        }

        if (carrier != null) Server.RemoveTransport(carrier);

        carrier = null;
    }

    public string Reachability { get; private set; } = string.Empty;

    public bool Verified { get; private set; }

    public bool Listed
    {
        get => options.Listing?.Listed ?? false;
        set
        {
            if (options.Listing != null) options.Listing.Listed = value;
        }
    }

    public string Name
    {
        get => options.Listing?.Name ?? string.Empty;
        set
        {
            if (options.Listing != null) options.Listing.Name = value;
        }
    }

    public bool Passworded
    {
        get => options.Listing?.Passworded ?? false;
        set
        {
            if (options.Listing != null) options.Listing.Passworded = value;
        }
    }

    public IDirectory? Directory => api;

    public string Token => registration?.Token ?? string.Empty;

    public string Id => registration?.Id ?? string.Empty;

    public void CheckInNow() => ThreadPool.QueueUserWorkItem(_ => CheckIn());

    public NetServer Server { get; }

    public PortMapping? Mapping { get; }

    public IReadOnlyList<JoinTarget> Candidates { get; }

    public StunReport World { get; }

    public string Code
    {
        get
        {
            if (registration != null) return registration.Code;

            var best = Candidates.OrderBy(Reach).FirstOrDefault();

            return best.Kind == JoinKind.None ? string.Empty : JoinCode.From(best);
        }
    }

    public void Dispose()
    {
        renewal?.Dispose();

        if (api != null && registration != null)
        {
            try
            {
                api.Remove(registration.Code, registration.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Debug($"Could not take the session off the relay: {ex.Message}");
            }
        }

        if (ownsDirectory) api?.Dispose();

        Server.Close();
        Server.Dispose();
    }

    private SessionState Snapshot()
    {
        var state = new SessionState
        {
            Players    = options.PlayerCount?.Invoke() ?? Server.Connections.Count() + 1,
            MaxPlayers = options.Listing?.MaxPlayers ?? 0,
            Listed     = options.Listing?.Listed,
            Passworded = options.Listing?.Passworded
        };

        if (options.Listing != null && options.Listing.Name.Length > 0)
            state.Name = options.Listing.Name;

        return state;
    }

    private void CheckIn()
    {
        var current = registration;

        if (api == null || current == null || withdrawn) return;

        lock (gate)
        {
            if (checkingIn) return;

            checkingIn = true;
        }

        try
        {
            var result = api.Renew(current.Code, current.Token, Snapshot()).GetAwaiter().GetResult();

            if (withdrawn) return;

            if (result.Revoked)
            {
                Log.Info("The directory erased this install, so the session is no longer registered.");
                renewal?.Dispose();
                registration = null;
                Revoked?.Invoke();
                return;
            }

            if (result.Gone)
            {
                Log.Info("The directory no longer knows about this session, so it is being registered again.");
                RegisterAgain();
                return;
            }

            if (result.Failed) return;

            Reachability = result.Reach;
            Verified = result.Verified;

            if (result.Place != null) relay?.Renew(result.Place);
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not check in with the directory: {ex.Message}");
        }
        finally
        {
            lock (gate) checkingIn = false;

            try
            {
                CheckedIn?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"A check-in listener threw: {ex}");
            }
        }
    }

    private void RegisterAgain()
    {
        if (api == null || registration == null) return;

        var old = registration.Code;
        var listing = options.Listing;

        if (listing != null) listing.Players = Snapshot().Players;

        var fresh = api.Register(fingerprint, Candidates, listing, old).GetAwaiter().GetResult();

        if (withdrawn) return;

        if (fresh == null)
        {
            Log.Info("The directory would not take the session back, so it will be tried again at the next check-in.");
            return;
        }

        registration = fresh;
        Reachability = fresh.Reach;
        Verified     = fresh.Verified;

        if (fresh.Place != null) relay?.Rebind(fresh.Place);

        if (!string.Equals(fresh.Code, old, StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"The session has a new code: {fresh.Code}.");
            CodeChanged?.Invoke(fresh.Code);
        }
    }

    private static int Reach(JoinTarget target) => target.Kind switch
    {
        JoinKind.Steam => 0,
        JoinKind.Relay => 1,
        JoinKind.Direct when target.Address != null && !IsPrivate(target.Address.Address) => 2,
        JoinKind.Direct => 3,
        _ => 4
    };

    internal static bool IsPrivate(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;

        var bytes = address.GetAddressBytes();

        if (bytes.Length != 4) return false;

        return bytes[0] switch
        {
            10 => true,
            172 => bytes[1] >= 16 && bytes[1] <= 31,
            192 => bytes[1] == 168,
            169 => bytes[1] == 254,
            _ => false
        };
    }
}

public static class Session
{
    public static async Task<HostedSession> Publish(NetServer server, SessionOptions options)
    {
        var candidates = new List<JoinTarget>(options.ExtraCandidates);

        var local = LocalAddress();

        if (local != null)
            candidates.Add(JoinTarget.Direct(new IPEndPoint(local, server.Port)));

        PortMapping? mapping = null;

        if (options.MapPort)
        {
            mapping = await PortMapper.Open(server.Port, options.Configuration.Identity.ToString());

            if (mapping?.ExternalAddress != null)
                candidates.Add(mapping.Target);
        }

        foreach (var transport in server.Transports)
        {
            if (transport.LocalTarget is { } target)
                candidates.Add(target);
        }

        var world = default(StunReport);

        if (options.AskWhatTheWorldSees)
        {
            world = await Stun.Examine();

            if (mapping == null && world.PublicEndPoint != null)
            {
                Log.Info(world.CanBePunched
                    ? $"No forwarded port, but this network can be punched into ({world.Behaviour}), so a relay is only a fallback."
                    : $"No forwarded port and this network gives every destination a different port ({world.Behaviour}), so a relay is the only way in from outside.");
            }
        }

        IDirectory? api = options.Directory ?? (options.Relay.Length > 0 ? new RelayApi(options.Relay) : null);
        var ownsDirectory = options.Directory == null && api != null;
        RelayRegistration? registration = null;
        RelayTransport? relay = null;
        ITransport? carried = null;

        if (api != null)
        {
            var listing = options.Listing;

            if (listing != null)
            {
                listing.Players = options.PlayerCount?.Invoke() ?? 1;

                if (listing.GameVersion.Length == 0)
                    listing.GameVersion = options.Configuration.Identity.GameVersion;
            }

            registration = await api.Register(options.Configuration.Identity.Fingerprint, candidates, listing, null);

            if (registration == null)
            {
                Log.Info($"The directory at {api.Address} would not register this session, so it has no code: {api.LastError}");

                if (ownsDirectory) api.Dispose();

                api = null;
            }
            else if (registration.Place != null)
            {
                relay = new RelayTransport(registration.Place);

                var carrier = await WayOntoTheRelay(relay, registration.Place, options);

                if (carrier != null)
                {
                    server.AddTransport(carrier);
                    carried = carrier;

                    candidates.Add(carrier.LocalTarget ?? registration.Place.Target);
                }

                if (carrier is not RelayTransport) relay = null;
            }
        }

        Log.Info($"Session open on port {server.Port}, {candidates.Count} way(s) in.");

        return new HostedSession(server, mapping, JoinRace.InOrder(candidates).ToList(), world, options,
            api, ownsDirectory, registration, relay, carried);
    }

    public static async Task<NetClient?> JoinResolved(RelayLookup found, string name, SessionOptions options, byte[]? payload = null)
    {
        var candidates = new List<JoinTarget>(found.Candidates);

        if (found.Place != null)
        {
            candidates.Add(found.Place.Target);

            if (found.Place.StreamPort > 0)
                candidates.Add(JoinTarget.Stream(RelayPlace.Hex(found.Place.Session)));
        }

        Log.Info($"The session has {candidates.Count} way(s) in.");

        payload ??= found.Ticket.Length > 0 ? System.Text.Encoding.UTF8.GetBytes(found.Ticket) : null;

        return await Join(candidates, name, options, payload, found.Place);
    }

    public static Task<NetClient?> Join(IEnumerable<JoinTarget> candidates, string name, SessionOptions options,
        byte[]? payload = null, RelayPlace? place = null)
    {
        return JoinRace.Run(candidates, Create, name, payload);

        NetClient Create(JoinTarget candidate)
        {
            var client = new NetClient(options.Configuration);

            options.ConfigureClient?.Invoke(client);

            foreach (var make in options.Transports)
                client.AddTransport(make());

            if (candidate.Kind == JoinKind.Relay && place != null)
                client.AddTransport(new RelayTransport(place));

            if (candidate.Kind == JoinKind.Stream && place is { StreamPort: > 0 })
                client.AddTransport(new StreamTransport(place, options.StreamTls));

            return client;
        }
    }

    internal static async Task<ITransport?> WayOntoTheRelay(RelayTransport relay, RelayPlace place, SessionOptions options)
    {
        relay.Start();

        var buffer = new byte[2048];
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(2);

        while (DateTime.UtcNow < until && !relay.IsCarried)
        {
            relay.Receive(buffer, out _);

            await Task.Yield();
        }

        if (relay.IsCarried) return relay;

        relay.Dispose();

        if (place.StreamPort <= 0)
        {
            Log.Info("The relay did not answer over the socket, and it carries no streams to fall back to.");
            return null;
        }

        Log.Info("The relay did not answer over the socket, so this session is going on over a stream.");

        var stream = new StreamTransport(place, options.StreamTls);

        stream.Start();

        until = DateTime.UtcNow + TimeSpan.FromSeconds(3);

        while (DateTime.UtcNow < until && !stream.IsCarried)
            await Task.Delay(20);

        if (stream.IsCarried) return stream;

        Log.Info("The relay would not carry this session over a stream either.");

        stream.Dispose();

        return null;
    }

    private static IPAddress? LocalAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            socket.Connect("8.8.8.8", 53);

            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not work out this machine's address on its own network: {ex.Message}");
            return null;
        }
    }
}