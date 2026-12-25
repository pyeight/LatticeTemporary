using System.Text;
using Lattice.Logging;

namespace Lattice.Joining;

public sealed class RelayRegistration
{
    internal RelayRegistration(string code, string token, TimeSpan lifetime, RelayPlace? place)
    {
        Code     = code;
        Token    = token;
        Lifetime = lifetime;
        Place    = place;
    }

    public string Code { get; }

    public string Token { get; }

    public TimeSpan Lifetime { get; }

    public RelayPlace? Place { get; }

    public string Id { get; internal set; } = string.Empty;

    public string Reach { get; internal set; } = string.Empty;

    public bool Verified { get; internal set; }
}

public sealed class RelayLookup
{
    internal RelayLookup(ulong fingerprint, IReadOnlyList<JoinTarget> candidates, RelayPlace? place)
    {
        Fingerprint = fingerprint;
        Candidates  = candidates;
        Place       = place;
    }

    public ulong Fingerprint { get; }

    public IReadOnlyList<JoinTarget> Candidates { get; }

    public RelayPlace? Place { get; }

    public string Name { get; internal set; } = string.Empty;

    public int Players { get; internal set; }

    public int MaxPlayers { get; internal set; }

    public string Reach { get; internal set; } = string.Empty;

    public string Ticket { get; internal set; } = string.Empty;

    public bool Passworded { get; internal set; }
}

public sealed class RelayApi : IDirectory
{
    private readonly HttpClient http;

    public RelayApi(string address, TimeSpan? timeout = null)
    {
        Address = address.Contains("://") ? address.TrimEnd('/') : "https://" + address.TrimEnd('/');

        http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(5) };
    }

    public string Address { get; }

    public async Task<RelayRegistration?> Register(ulong fingerprint, IEnumerable<JoinTarget> candidates)
    {
        var body = new StringBuilder();

        body.Append("{\"fingerprint\":").Append(fingerprint).Append(",\"candidates\":[");

        var first = true;

        foreach (var candidate in candidates)
        {
            if (candidate.Kind is JoinKind.None or JoinKind.Registered) continue;

            if (!first) body.Append(',');

            body.Append(Json.Quote(candidate.ToString()));

            first = false;
        }

        body.Append("]}");

        var answer = await Post("/v1/sessions", body.ToString());

        if (!Json.Ok(answer)) return null;

        var place = RelayPlace.Read(Json.Member(answer, "relay"));
        var code = Json.Text(answer, "code");

        if (place == null || code.Length == 0)
        {
            Log.Debug("The relay registered the session but did not say where it is.");
            return null;
        }

        return new RelayRegistration(code, Json.Text(answer, "token"),
            TimeSpan.FromSeconds(Json.Number(answer, "expires_in", 600)), place);
    }

    public async Task<RelayPlace?> Renew(string code, string token)
    {
        var answer = await Post($"/v1/sessions/{Uri.EscapeDataString(code)}/renew", $"{{\"token\":{Json.Quote(token)}}}");

        return Json.Ok(answer) ? RelayPlace.Read(Json.Member(answer, "relay")) : null;
    }

    public async Task<bool> Remove(string code, string token)
    {
        var answer = await Send(HttpMethod.Delete, "/v1/sessions/" + Uri.EscapeDataString(code), null, token);

        return Json.Ok(answer);
    }

    TimeSpan IDirectory.HeartbeatInterval => TimeSpan.Zero;

    public string LastError { get; private set; } = string.Empty;

    Task<RelayRegistration?> IDirectory.Register(ulong fingerprint, IEnumerable<JoinTarget> candidates,
        SessionListing? listing, string? resumeCode) => Register(fingerprint, candidates);

    async Task<RenewResult> IDirectory.Renew(string code, string token, SessionState state)
    {
        var place = await Renew(code, token);

        return new RenewResult(place, place == null);
    }

    public void Dispose() => http.Dispose();

    private Task<object?> Post(string path, string body) => Send(HttpMethod.Post, path, body, null);

    private async Task<object?> Send(HttpMethod method, string path, string? body, string? token)
    {
        try
        {
            using var request = new HttpRequestMessage(method, Address + path);

            if (body != null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            if (token != null)
                request.Headers.Add("Authorization", "Bearer " + token);

            using var response = await http.SendAsync(request);

            var text = await response.Content.ReadAsStringAsync();
            var answer = Json.Read(text);

            if (!Json.Ok(answer))
                Log.Debug($"The relay refused {method} {path}: {Json.Text(answer, "error")}");

            return answer;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not reach the relay at {Address}: {ex.Message}");

            return null;
        }
    }
}