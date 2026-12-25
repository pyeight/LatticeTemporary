namespace Lattice.Online;

public sealed class LegalDocument
{
    internal LegalDocument(string id, string title, string version, string hash, string text)
    {
        Id      = id;
        Title   = title;
        Version = version;
        Hash    = hash;
        Text    = text;
    }

    public string Id { get; }

    public string Title { get; }

    public string Version { get; }

    public string Hash { get; }

    public string Text { get; }
}

public sealed class LegalOffer
{
    internal LegalOffer(IReadOnlyList<LegalDocument> documents, string nonce, int minSeconds, string site)
    {
        Documents  = documents;
        Nonce      = nonce;
        MinSeconds = minSeconds;
        Site       = site;
    }

    public IReadOnlyList<LegalDocument> Documents { get; }

    public int MinSeconds { get; }

    public string Site { get; }

    internal string Nonce { get; }
}

public sealed class LegalStatus
{
    internal LegalStatus(bool accepted, IReadOnlyList<string> required)
    {
        Accepted = accepted;
        Required = required;
    }

    public bool Accepted { get; }

    public IReadOnlyList<string> Required { get; }
}

public sealed class OnlineOptions
{
    public string Api { get; set; } = string.Empty;

    public IList<string> FallbackApis { get; } = new List<string>();

    public string ManifestUrl { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    public string ClientVersion { get; set; } = string.Empty;

    public string IdentityPath { get; set; } = string.Empty;

    public ISecretProtector? SecretProtector { get; set; }

    public Func<LegalOffer, Task<bool>>? AcceptLegal { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(8);

    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed class OnlineSession
{
    internal OnlineSession(string id, string name, int players, int maxPlayers, string gameVersion, string reach, bool verified)
    {
        Id          = id;
        Name        = name;
        Players     = players;
        MaxPlayers  = maxPlayers;
        GameVersion = gameVersion;
        Reach       = reach;
        Verified    = verified;
    }

    public string Id { get; }

    public string Name { get; }

    public int Players { get; }

    public int MaxPlayers { get; }

    public bool Passworded { get; internal set; }

    public string GameVersion { get; }

    public string Reach { get; }

    public bool Verified { get; }
}