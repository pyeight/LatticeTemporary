using System.Net;
using Lattice.Client;
using Lattice.Logging;
using Lattice.Transport;

namespace Lattice.Joining;

public static class JoinRace
{
    public static readonly TimeSpan DefaultAttempt = TimeSpan.FromSeconds(3);

    public static IEnumerable<JoinTarget> InOrder(IEnumerable<JoinTarget> candidates)
        => candidates.Where(c => c.Kind != JoinKind.None).OrderBy(Cost);

    public static async Task<NetClient?> Run(IEnumerable<JoinTarget> candidates, Func<JoinTarget, NetClient> create,
        string name, byte[]? payload = null, TimeSpan? perAttempt = null)
    {
        var wait = perAttempt ?? DefaultAttempt;

        foreach (var candidate in InOrder(candidates))
        {
            var client = create(candidate);

            if (!TryStart(client, candidate, name, payload))
            {
                client.Dispose();
                continue;
            }

            var joined = await Wait(client, candidate.Kind is JoinKind.Relay or JoinKind.Stream ? wait + wait : wait);

            if (joined)
            {
                Log.Info($"Joined by {candidate}.");
                return client;
            }

            Log.Debug($"{candidate} did not answer, trying the next way in.");

            client.Dispose();
        }

        Log.Info("None of the ways into that session worked.");

        return null;
    }

    private static int Cost(JoinTarget target) => target.Kind switch
    {
        JoinKind.Direct when target.Address != null && IsNearby(target.Address.Address) => 0,
        JoinKind.Direct     => 1,
        JoinKind.Steam      => 2,
        JoinKind.Relay      => 3,
        JoinKind.Registered => 4,
        JoinKind.Stream     => 5,
        _                   => 6
    };

    private static bool IsNearby(IPAddress address)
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

    private static bool TryStart(NetClient client, JoinTarget target, string name, byte[]? payload)
    {
        try
        {
            switch (target.Kind)
            {
                case JoinKind.Direct when target.Address != null:
                    client.Connect(target.Address.Address.ToString(), target.Address.Port, name, payload);
                    return true;

                case JoinKind.Steam:
                    var steam = SyntheticAddress.For(TransportIds.Steam, target.SteamId);
                    client.Connect(steam.Address.ToString(), steam.Port, name, payload);
                    return true;

                case JoinKind.Relay when client.Transports.Any(t => t.Id == TransportIds.Relay):
                    var relay = SyntheticAddress.For(TransportIds.Relay, 0);
                    client.Connect(relay.Address.ToString(), relay.Port, name, payload);
                    return true;

                case JoinKind.Relay:
                    Log.Debug("That session is on a relay, and this client was not given a place on one.");
                    return false;

                case JoinKind.Stream when client.Transports.Any(t => t.Id == TransportIds.Stream):
                    var stream = SyntheticAddress.For(TransportIds.Stream, 0);
                    client.Connect(stream.Address.ToString(), stream.Port, name, payload);
                    return true;

                case JoinKind.Stream:
                    Log.Debug("That session can be reached over a stream, and this client has none.");
                    return false;

                case JoinKind.Registered:
                    Log.Debug("A registered code needs a discovery service to resolve it first.");
                    return false;

                default:
                    Log.Debug($"Nothing here knows how to reach {target}.");
                    return false;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not start an attempt at {target}: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> Wait(NetClient client, TimeSpan attempt)
    {
        var joined = false;

        void Connected(uint id, byte[] response) => joined = true;

        client.OnConnect += Connected;

        try
        {
            var until = DateTime.UtcNow + attempt;

            while (DateTime.UtcNow < until && !joined)
            {
                client.Update();

                if (!client.IsConnecting && !client.IsConnected) break;

                await Task.Delay(10);
            }

            client.Update();
        }
        finally
        {
            client.OnConnect -= Connected;
        }

        return joined;
    }
}