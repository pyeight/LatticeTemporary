using System.Text;
using Lattice.Joining;
using Lattice.Logging;

namespace Lattice.Online;

public sealed class OnlineDirectory : IDirectory
{
    private static readonly TimeSpan KeyLife = TimeSpan.FromMinutes(30);

    private readonly OnlineOptions options;
    private readonly HttpClient http;
    private readonly SemaphoreSlim identityLock = new(1, 1);
    private readonly Dictionary<string, string> sessionIds = new(StringComparer.OrdinalIgnoreCase);

    private string? key;
    private DateTime keyRead;
    private bool legalDeclined;
    private string lastText = string.Empty;
    private string installId = string.Empty;
    private string installKey = string.Empty;
    private bool identityLoaded;

    public OnlineDirectory(OnlineOptions options)
    {
        this.options = options;

        http = new HttpClient { Timeout = options.Timeout };
    }

    public string Address => options.Api;

    public TimeSpan HeartbeatInterval => options.HeartbeatInterval;

    public string LastError { get; private set; } = string.Empty;

    public void Dispose() => http.Dispose();

    public async Task<RelayRegistration?> Register(ulong fingerprint, IEnumerable<JoinTarget> candidates,
        SessionListing? listing, string? resumeCode)
    {
        var port = 0;
        string? address = null;

        foreach (var candidate in candidates)
        {
            if (candidate.Kind != JoinKind.Direct || candidate.Address == null) continue;

            if (!HostedSession.IsPrivate(candidate.Address.Address))
            {
                port    = candidate.Address.Port;
                address = candidate.Address.Address.ToString();
                break;
            }

            if (port == 0) port = candidate.Address.Port;
        }

        var body = new StringBuilder("{");

        body.Append("\"name\":").Append(Json.Quote(listing?.Name.Length > 0 ? listing.Name : "A session"));
        body.Append(",\"port\":").Append(port);
        body.Append(",\"gameVersion\":").Append(Json.Quote(VersionOnly(listing?.GameVersion)));
        body.Append(",\"fingerprint\":\"").Append(fingerprint).Append('"');
        body.Append(",\"players\":").Append(Math.Max(0, listing?.Players ?? 1));
        body.Append(",\"maxPlayers\":").Append(Math.Max(0, listing?.MaxPlayers ?? 0));
        body.Append(",\"listed\":").Append(listing?.Listed == true ? "true" : "false");
        body.Append(",\"passworded\":").Append(listing?.Passworded == true ? "true" : "false");
        body.Append(",\"hideAddress\":").Append(listing?.HideAddress == true ? "true" : "false");

        if (address != null)
            body.Append(",\"address\":").Append(Json.Quote(address));

        if (!string.IsNullOrEmpty(resumeCode))
            body.Append(",\"resumeCode\":").Append(Json.Quote(resumeCode));

        body.Append('}');

        var reply = await Call(HttpMethod.Post, "/servers", body.ToString(), true, null);

        if (reply == null) return null;

        var place = RelayPlace.Read(Json.Member(reply, "relay"));
        var id = Json.Text(reply, "id");
        var code = Json.Text(reply, "code");

        sessionIds[code] = id;

        return new RelayRegistration(code, Json.Text(reply, "token"),
            TimeSpan.FromSeconds(Json.Number(reply, "ttl", 90)), place)
        {
            Id       = id,
            Reach    = Json.Text(reply, "reach"),
            Verified = Json.Member(reply, "verified") is true
        };
    }

    public async Task<RelayLookup?> Resolve(string code)
        => await ResolveWith("{\"code\":" + Json.Quote(code) + "}");

    public async Task<RelayLookup?> ResolveSession(string sessionId)
        => await ResolveWith("{\"id\":" + Json.Quote(sessionId) + "}");

    private async Task<RelayLookup?> ResolveWith(string body)
    {
        var reply = await Call(HttpMethod.Post, "/join", body, true, null);

        if (reply == null) return null;

        var candidates = new List<JoinTarget>();

        foreach (var written in Json.List(reply, "candidates"))
        {
            if (JoinTarget.TryParse(written as string, out var candidate))
                candidates.Add(candidate);
        }

        _ = ulong.TryParse(Json.Text(reply, "fingerprint"), out var fingerprint);

        return new RelayLookup(fingerprint, candidates, RelayPlace.Read(Json.Member(reply, "relay")))
        {
            Name       = Json.Text(reply, "name"),
            Players    = (int)Json.Number(reply, "players"),
            MaxPlayers = (int)Json.Number(reply, "maxPlayers"),
            Reach      = Json.Text(reply, "reach"),
            Ticket     = Json.Text(reply, "ticket"),
            Passworded = Json.Member(reply, "passworded") is true
        };
    }

    public async Task<RenewResult> Renew(string code, string token, SessionState state)
    {
        if (!HasIdentity()) return Revoked();

        if (!sessionIds.TryGetValue(code, out var id))
            return new RenewResult(null, true);

        var body = new StringBuilder("{");

        body.Append("\"players\":").Append(Math.Max(0, state.Players));
        body.Append(",\"maxPlayers\":").Append(Math.Max(0, state.MaxPlayers));

        if (state.Name is { Length: >= 2 })
            body.Append(",\"name\":").Append(Json.Quote(state.Name));

        if (state.Listed.HasValue)
            body.Append(",\"listed\":").Append(state.Listed.Value ? "true" : "false");

        if (state.Passworded.HasValue)
            body.Append(",\"passworded\":").Append(state.Passworded.Value ? "true" : "false");

        body.Append('}');

        var reply = await Call(HttpMethod.Put, "/servers/" + id, body.ToString(), true, token, allowSetup: false);

        if (reply == null)
        {
            if (LastErrorCode == "install_required")
            {
                ForgetIdentity();

                return Revoked();
            }

            var gone = LastErrorCode == "session_gone";

            return new RenewResult(null, gone, failed: !gone);
        }

        return new RenewResult(RelayPlace.Read(Json.Member(reply, "relay")), false,
            Json.Text(reply, "reach"), Json.Member(reply, "verified") is true);
    }

    private static RenewResult Revoked() => new(null, false, failed: true, revoked: true);

    public async Task<bool> Remove(string code, string token)
    {
        if (!sessionIds.TryGetValue(code, out var id)) return false;

        sessionIds.Remove(code);

        return await Call(HttpMethod.Delete, "/servers/" + id, null, true, token, allowSetup: false) != null;
    }

    public async Task<IReadOnlyList<OnlineSession>?> List()
    {
        var reply = await Call(HttpMethod.Get, "/servers", null, true, null);

        if (reply == null) return null;

        var sessions = new List<OnlineSession>();

        foreach (var item in Json.List(reply, "servers"))
        {
            sessions.Add(new OnlineSession(Json.Text(item, "id"), Json.Text(item, "name"),
                (int)Json.Number(item, "players"), (int)Json.Number(item, "maxPlayers"),
                Json.Text(item, "gameVersion"), Json.Text(item, "reach"), Json.Member(item, "verified") is true)
            {
                Passworded = Json.Member(item, "passworded") is true
            });
        }

        return sessions;
    }

    public async Task<string?> RedeemTicket(string code, string token, string ticket)
    {
        if (!sessionIds.TryGetValue(code, out var id)) return null;

        var reply = await Call(HttpMethod.Post, $"/servers/{id}/players", "{\"ticket\":" + Json.Quote(ticket) + "}", true, token,
            allowSetup: false);

        return reply == null ? null : Json.Text(reply, "playerId");
    }

    private string LastErrorCode { get; set; } = string.Empty;

    public bool LastErrorWasNotFound => LastErrorCode is "not_found" or "invalid_ticket";

    private static string VersionOnly(string? version)
    {
        if (string.IsNullOrEmpty(version)) return "0.0.0";

        var cut = version.IndexOf('-');

        var core = cut < 0 ? version : version.Substring(0, cut);

        return core.Split('.').Length == 3 ? core : core + ".0";
    }

    private async Task<object?> Call(HttpMethod method, string path, string? body, bool needsIdentity, string? bearer,
        bool allowSetup = true)
    {
        LastError     = string.Empty;
        LastErrorCode = string.Empty;

        var refreshedKey = false;
        var acceptedLegal = false;
        var reRegistered = false;

        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (needsIdentity && !await EnsureIdentity(allowSetup)) return null;

                var (status, reply) = await Send(method, path, body, needsIdentity, bearer, await GetKey(false));

                if (status is >= 200 and < 300) return reply ?? new object();

                var error = Json.Text(reply, "error");

                switch (error)
                {
                    case "key_invalid" when !refreshedKey:
                        refreshedKey = true;
                        await GetKey(true);
                        continue;

                    case "legal_required" when !acceptedLegal && allowSetup:
                        acceptedLegal = true;

                        if (!await AcceptLegal(true))
                            return Fail("legal_declined", reply);

                        continue;

                    case "install_required" when !reRegistered && allowSetup:
                        reRegistered = true;
                        ForgetIdentity();
                        continue;
                }

                return Fail(error.Length > 0 ? error : "unknown", reply);
            }

            return Fail("unknown", null);
        }
        catch (Exception ex)
        {
            Log.Debug($"The online service could not be reached: {ex.Message}");
            LastErrorCode = "unreachable";
            LastError     = Describe("unreachable", null);

            return null;
        }
    }

    public async Task<string[]?> PostAsInstall(string path, string body, params string[] fields)
    {
        var reply = await Call(HttpMethod.Post, path, body, true, null, allowSetup: false);

        if (reply == null) return null;

        var values = new string[fields.Length];

        for (var i = 0; i < fields.Length; i++)
            values[i] = Json.Text(reply, fields[i]);

        return values;
    }

    public async Task<bool> PostAnonymousAsync(string path, string body)
    {
        try
        {
            var (status, _) = await Send(HttpMethod.Post, path, body, false, null, await GetKey(false));

            return status is >= 200 and < 300;
        }
        catch
        {
            return false;
        }
    }

    private object? Fail(string error, object? reply)
    {
        Log.Debug($"The online service refused a request: {error}");

        LastErrorCode = error;
        LastError     = Describe(error, reply);

        return null;
    }

    private async Task<(int Status, object? Reply)> Send(HttpMethod method, string path, string? body,
        bool needsIdentity, string? bearer, string apiKey)
    {
        var addresses = new List<string> { options.Api };
        addresses.AddRange(options.FallbackApis);

        for (var i = 0; i < addresses.Count; i++)
        {
            try
            {
                return await SendTo(addresses[i], method, path, body, needsIdentity, bearer, apiKey);
            }
            catch (HttpRequestException) when (i < addresses.Count - 1)
            {
                Log.Debug($"{addresses[i]} could not be reached; trying {addresses[i + 1]}");
            }
            catch (TaskCanceledException) when (i < addresses.Count - 1)
            {
                Log.Debug($"{addresses[i]} did not answer; trying {addresses[i + 1]}");
            }
        }

        throw new HttpRequestException("No address of the online service could be reached.");
    }

    private async Task<(int Status, object? Reply)> SendTo(string api, HttpMethod method, string path, string? body,
        bool needsIdentity, string? bearer, string apiKey)
    {
        using var request = new HttpRequestMessage(method, api.TrimEnd('/') + path);

        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.TryAddWithoutValidation("X-Client-Version", options.ClientVersion);

        if (needsIdentity && installId.Length > 0)
        {
            request.Headers.TryAddWithoutValidation("X-Install-Id", installId);
            request.Headers.TryAddWithoutValidation("X-Install-Key", installKey);
        }

        if (bearer != null)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);

        if (body != null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        lastText = text;

        return ((int)response.StatusCode, Json.Read(text));
    }

    private static string Describe(string error, object? reply) => error switch
    {
        "not_found" or "invalid_ticket" => "That join code does not exist, or the game it belonged to has ended.",
        "session_gone" => "The online service lost this session.",
        "client_outdated" => "The online service does not accept this version of the mod. Check if there is an update.",
        "rate_limited" or "too_many_failures" => "Too many requests. Wait a minute and try again.",
        "banned" => "This install has been blocked from the online service.",
        "gate_unavailable" or "busy" => "The online service is busy. Try again in a moment.",
        "legal_declined" => "The terms and the privacy policy have to be accepted to use the online features.",
        "legal_required" => "The terms and the privacy policy have to be accepted to use the online features.",
        "legal_unavailable" => "The online service is not open yet.",
        "too_fast" => "Please take the time to read the documents before accepting.",
        "nonce_expired" or "nonce_invalid" or "hashes_invalid" => "The documents changed while you were reading them. Try again.",
        "code_invalid" => "That data code is not valid or has expired.",
        "too_many_servers" => "You already have the most sessions the service allows.",
        "name_not_allowed" => "That world name is not allowed in the server browser. Pick another one.",
        "address_in_use" => "That address is already registered by too many sessions.",
        "address_not_public" or "address_required" => "The service could not tell which public address to give out.",
        "unreachable" => "The online service could not be reached.",
        _ => $"The online service refused the request ({error})."
    };

    private async Task<string> GetKey(bool force)
    {
        if (options.ApiKey.Length > 0) return options.ApiKey;

        if (!force && key != null && DateTime.UtcNow - keyRead < KeyLife) return key;

        try
        {
            var manifest = Json.Read(await http.GetStringAsync(options.ManifestUrl));
            var read = Json.Text(manifest, "key");

            if (read.Length == 0) throw new InvalidOperationException("The key file has no key in it.");

            key     = read;
            keyRead = DateTime.UtcNow;

            return read;
        }
        catch (Exception ex)
        {
            if (key != null) return key;

            Log.Debug($"Could not read the key file: {ex.Message}");

            throw;
        }
    }

    private void LoadIdentity()
    {
        if (identityLoaded) return;

        identityLoaded = true;

        try
        {
            if (options.IdentityPath.Length == 0 || !File.Exists(options.IdentityPath)) return;

            var text = File.ReadAllText(options.IdentityPath).Trim();
            var wasWrapped = text.StartsWith(WrappedMarker, StringComparison.Ordinal);

            if (wasWrapped)
            {
                var plain = options.SecretProtector?.Unprotect(Convert.FromBase64String(text[WrappedMarker.Length..]));

                if (plain == null) return;

                text = Encoding.UTF8.GetString(plain);
            }

            var saved = Json.Read(text);

            installId  = Json.Text(saved, "installId");
            installKey = Json.Text(saved, "installKey");

            if (!wasWrapped && options.SecretProtector != null && installId.Length > 0) SaveIdentity();
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not read the saved install: {ex.Message}");
        }
    }

    private const string WrappedMarker = "protected:";

    private void SaveIdentity()
    {
        var folder = Path.GetDirectoryName(options.IdentityPath);

        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        var json = "{\"installId\":" + Json.Quote(installId) + ",\"installKey\":" + Json.Quote(installKey) + "}";

        File.WriteAllText(options.IdentityPath, options.SecretProtector == null
            ? json
            : WrappedMarker + Convert.ToBase64String(options.SecretProtector.Protect(Encoding.UTF8.GetBytes(json))));
    }

    private void ForgetIdentity()
    {
        installId  = string.Empty;
        installKey = string.Empty;

        try
        {
            if (options.IdentityPath.Length > 0) File.Delete(options.IdentityPath);
        }
        catch
        {
        }
    }

    private async Task<bool> EnsureIdentity(bool allowSetup = true)
    {
        await identityLock.WaitAsync();

        try
        {
            LoadIdentity();

            if (installId.Length > 0) return true;

            if (!allowSetup) return false;

            var offer = await FetchOffer();

            if (offer == null) return false;

            if (!await Ask(offer))
            {
                Fail("legal_declined", null);
                return false;
            }

            var (created, reply) = await Send(HttpMethod.Post, "/install", AcceptBody(offer), false, null,
                await GetKey(false));

            if (created != 201)
            {
                Fail(Json.Text(reply, "error"), reply);
                return false;
            }

            installId  = Json.Text(reply, "installId");
            installKey = Json.Text(reply, "installKey");

            if (options.IdentityPath.Length > 0)
            {
                SaveIdentity();
            }

            return true;
        }
        finally
        {
            identityLock.Release();
        }
    }

    private async Task<LegalOffer?> FetchOffer()
    {
        var (status, reply) = await Send(HttpMethod.Get, "/legal", null, false, null, await GetKey(false));

        if (status != 200)
        {
            Fail(status == 503 ? "legal_unavailable" : "unreachable", reply);
            return null;
        }

        var documents = new List<LegalDocument>();

        foreach (var item in Json.List(reply, "documents"))
        {
            documents.Add(new LegalDocument(Json.Text(item, "id"), Json.Text(item, "title"), Json.Text(item, "version"),
                Json.Text(item, "hash"), Json.Text(item, "text")));
        }

        return new LegalOffer(documents, Json.Text(reply, "nonce"), (int)Json.Number(reply, "minSeconds", 20),
            Json.Text(reply, "site"));
    }

    private static string AcceptBody(LegalOffer offer)
    {
        var body = new StringBuilder("{\"nonce\":").Append(Json.Quote(offer.Nonce));

        foreach (var document in offer.Documents)
            body.Append(',').Append(Json.Quote(document.Id)).Append(':').Append(Json.Quote(document.Hash));

        return body.Append('}').ToString();
    }

    private async Task<bool> Ask(LegalOffer offer)
    {
        if (legalDeclined || options.AcceptLegal == null) return false;

        bool accepted;

        try
        {
            accepted = await options.AcceptLegal(offer);
        }
        catch (Exception ex)
        {
            Log.Error($"The legal prompt threw: {ex}");
            accepted = false;
        }

        if (!accepted) legalDeclined = true;

        return accepted;
    }

    private async Task<bool> AcceptLegal(bool existingInstall)
    {
        _ = existingInstall;

        var offer = await FetchOffer();

        if (offer == null || !await Ask(offer)) return false;

        var (status, reply) = await Send(HttpMethod.Post, "/legal/accept", AcceptBody(offer), true, null, await GetKey(false));

        if (status == 200) return true;

        Fail(Json.Text(reply, "error"), reply);

        return false;
    }

    public async Task<LegalStatus?> Status()
    {
        var none = new LegalStatus(false, new[] { "terms", "privacy" });

        if (!HasIdentity()) return none;

        var reply = await Call(HttpMethod.Get, "/me", null, true, null, allowSetup: false);

        if (reply == null)
            return LastErrorCode == "install_required" ? none : null;

        var required = new List<string>();

        foreach (var item in Json.List(Json.Member(reply, "legal"), "required"))
        {
            if (item is string id) required.Add(id);
        }

        return new LegalStatus(Json.Member(Json.Member(reply, "legal"), "accepted") is true, required);
    }

    private bool HasIdentity()
    {
        LoadIdentity();

        return installId.Length > 0;
    }

    public async Task<bool> EnsureAccepted()
    {
        legalDeclined = false;

        var status = await Status();

        if (status is { Accepted: true }) return true;

        if (!HasIdentity() || (status == null && LastErrorCode == "install_required"))
        {
            ForgetIdentity();

            return await Call(HttpMethod.Get, "/me", null, true, null) != null;
        }

        if (status == null) return false;

        return await AcceptLegal(true);
    }

    public async Task<string?> ExportMyData()
    {
        var reply = await Call(HttpMethod.Get, "/me", null, true, null, allowSetup: false);

        return reply == null ? null : lastText;
    }

    public async Task<bool> DeleteMyData()
    {
        await identityLock.WaitAsync();

        try
        {
            LoadIdentity();

            if (installId.Length == 0) return true;
        }
        finally
        {
            identityLock.Release();
        }

        var reply = await Call(HttpMethod.Delete, "/me", null, true, null, allowSetup: false);

        if (reply == null && LastErrorCode != "install_required") return false;

        ForgetIdentity();
        sessionIds.Clear();

        legalDeclined = true;

        return true;
    }

    public async Task<(string Code, TimeSpan Valid)?> RequestDataCode()
    {
        var reply = await Call(HttpMethod.Post, "/data/code", "{}", true, null, allowSetup: false);

        if (reply == null) return null;

        return (Json.Text(reply, "display"), TimeSpan.FromSeconds(Json.Number(reply, "expiresIn", 600)));
    }

    public async Task<LegalOffer?> Legal() => await FetchOffer();
}