namespace Lattice.Joining;

public sealed class SessionListing
{
    public string Name { get; set; } = string.Empty;

    public string GameVersion { get; set; } = string.Empty;

    public int MaxPlayers { get; set; }

    public bool Listed { get; set; }

    public bool Passworded { get; set; }

    public bool HideAddress { get; set; }

    public int Players { get; set; } = 1;
}

public sealed class SessionState
{
    public int Players { get; set; }

    public int MaxPlayers { get; set; }

    public string? Name { get; set; }

    public bool? Listed { get; set; }

    public bool? Passworded { get; set; }
}

public sealed class RenewResult
{
    internal RenewResult(RelayPlace? place, bool gone, string reach = "", bool verified = false, bool failed = false,
        bool revoked = false)
    {
        Revoked  = revoked;
        Place    = place;
        Gone     = gone;
        Reach    = reach;
        Verified = verified;
        Failed   = failed;
    }

    public bool Failed { get; }

    public bool Revoked { get; }

    public RelayPlace? Place { get; }

    public bool Gone { get; }

    public string Reach { get; }

    public bool Verified { get; }
}

public interface IDirectory : IDisposable
{
    string Address { get; }

    TimeSpan HeartbeatInterval { get; }

    string LastError { get; }

    Task<RelayRegistration?> Register(ulong fingerprint, IEnumerable<JoinTarget> candidates,
        SessionListing? listing, string? resumeCode);

    Task<RenewResult> Renew(string code, string token, SessionState state);

    Task<bool> Remove(string code, string token);
}