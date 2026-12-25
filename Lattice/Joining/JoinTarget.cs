using System.Net;

namespace Lattice.Joining;

public enum JoinKind : byte
{
    None = 0,

    Direct = 1,

    Steam = 2,

    Relay = 3,

    Registered = 4,

    Stream = 5
}

public readonly struct JoinTarget : IEquatable<JoinTarget>
{
    public JoinKind Kind { get; }

    public IPEndPoint? Address { get; }

    public ulong SteamId { get; }

    public string Id { get; }

    private JoinTarget(JoinKind kind, IPEndPoint? address, ulong steamId, string id)
    {
        Kind     = kind;
        Address  = address;
        SteamId  = steamId;
        Id       = id;
    }

    public static JoinTarget Direct(IPEndPoint endPoint) => new(JoinKind.Direct, endPoint, 0, string.Empty);

    public static JoinTarget Steam(ulong steamId) => new(JoinKind.Steam, null, steamId, string.Empty);

    public static JoinTarget Relay(string session) => new(JoinKind.Relay, null, 0, session);

    public static JoinTarget Registered(string code) => new(JoinKind.Registered, null, 0, code);

    public static JoinTarget Stream(string session) => new(JoinKind.Stream, null, 0, session);

    public static bool TryParse(string? text, out JoinTarget target)
    {
        target = default;

        if (string.IsNullOrWhiteSpace(text)) return false;

        var split = text!.Trim().IndexOf(' ');

        if (split <= 0) return false;

        var kind = text.Trim().Substring(0, split);
        var rest = text.Trim().Substring(split + 1).Trim();

        if (rest.Length == 0) return false;

        switch (kind)
        {
            case "direct" when TryEndPoint(rest, out var address):
                target = Direct(address);
                return true;

            case "steam" when ulong.TryParse(rest, out var steamId) && steamId != 0:
                target = Steam(steamId);
                return true;

            case "relay":
                target = Relay(rest);
                return true;

            case "stream":
                target = Stream(rest);
                return true;

            case "code":
                target = Registered(rest);
                return true;

            default: return false;
        }
    }

    private static bool TryEndPoint(string text, out IPEndPoint endPoint)
    {
        endPoint = new IPEndPoint(IPAddress.Any, 0);

        var colon = text.LastIndexOf(':');

        if (colon <= 0 || colon == text.Length - 1) return false;

        var host = text.Substring(0, colon);

        if (!int.TryParse(text.Substring(colon + 1), out var port) || port is <= 0 or > 65535) return false;

        if (host.Length > 1 && host[0] == '[' && host[host.Length - 1] == ']')
            host = host.Substring(1, host.Length - 2);

        if (!IPAddress.TryParse(host, out var address)) return false;

        endPoint = new IPEndPoint(address, port);

        return true;
    }

    public bool Equals(JoinTarget other)
        => Kind == other.Kind
        && SteamId == other.SteamId
        && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase)
        && Equals(Address, other.Address);

    public override bool Equals(object? obj) => obj is JoinTarget other && Equals(other);

    public override int GetHashCode()
        => ((int)Kind * 397) ^ SteamId.GetHashCode() ^ (Address?.GetHashCode() ?? 0) ^ Id.GetHashCode();

    public override string ToString() => Kind switch
    {
        JoinKind.Direct     => $"direct {Address}",
        JoinKind.Steam      => $"steam {SteamId}",
        JoinKind.Relay      => $"relay {Id}",
        JoinKind.Stream     => $"stream {Id}",
        JoinKind.Registered => $"code {Id}",
        _                   => "nothing"
    };
}