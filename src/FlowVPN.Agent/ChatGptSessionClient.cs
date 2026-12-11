using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowVPN;

internal sealed record ChatGptSession(string ClientId, string Subject, string? Email, string AccessToken, string RefreshToken,
    string IdToken, string Scope, DateTimeOffset ExpiresAt)
{
    [JsonIgnore]
    public bool CanUsePlan => Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);
    public string Serialize() => JsonSerializer.Serialize(this);
    public static ChatGptSession Parse(string value)
    {
        if (value.Length > 512 * 1024)
            throw ChatGptSessionClient.InvalidSession();
        try
        {
            var s = JsonSerializer.Deserialize<ChatGptSession>(value);
            if (s is null || string.IsNullOrWhiteSpace(s.Subject) || string.IsNullOrWhiteSpace(s.ClientId) ||
                string.IsNullOrWhiteSpace(s.AccessToken) || s.Scope is null || s.RefreshToken is null || string.IsNullOrWhiteSpace(s.IdToken))
                throw ChatGptSessionClient.InvalidSession();
            return s;
        }
        catch (JsonException) { throw ChatGptSessionClient.InvalidSession(); }
    }
    public override string ToString() => "ChatGPT";
}

internal static class ChatGptSessionClient
{
    private const string Issuer = "https://auth.openai.com";
    private const string Resource = "https://api.openai.com/v1";
    private const string DynamicClient = "dynamic_agent_client";
    private const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private sealed record Discovery(Uri Authorize, Uri Token, Uri Revoke, Uri Keys);

    public static async Task<ChatGptSession> SignInAsync(HttpClient http, string hostId, Func<Uri, Task> openBrowserAsync,
        CancellationToken ct, ChatGptSession? previous = null)
    {
        if (string.IsNullOrWhiteSpace(hostId) || hostId.Length > 200)
            throw new ArgumentException("Не задан идентификатор установки.", nameof(hostId));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var config = await DiscoverAsync(http, timeout.Token).ConfigureAwait(false);
            using var callback = new ChatGptLoopback();
            string state = Random(), nonce = Random(), verifier = Random();
            var query = new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["redirect_uri"] = callback.Uri.AbsoluteUri,
                ["client_id"] = previous?.ClientId ?? DynamicClient,
                ["ext_agent_host_id"] = hostId,
                ["scope"] = Scopes,
                ["resource"] = Resource,
                ["state"] = state,
                ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            if (previous is null)
                query["agent_name_hint"] = "FlowVPN";
            // The optional ID token hint is deliberately omitted from the system browser's launch arguments.
            using var form = new FormUrlEncodedContent(query);
            string encoded = await form.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            await openBrowserAsync(new Uri(config.Authorize.AbsoluteUri + "?" + encoded)).WaitAsync(timeout.Token).ConfigureAwait(false);
            var parameters = await callback.WaitAsync(state, timeout.Token).ConfigureAwait(false);
            if (parameters.ContainsKey("error"))
                throw new AgentProviderException(AgentProviderError.Authentication, "Вы не разрешили вход через ChatGPT.");
            parameters.TryGetValue("code", out var code);
            parameters.TryGetValue("client_id", out var issued);
            if (string.IsNullOrWhiteSpace(code) || previous is not null && issued is not null && previous.ClientId != issued)
                throw InvalidSession();
            string? clientId = issued ?? previous?.ClientId;
            if (string.IsNullOrWhiteSpace(clientId) || clientId == DynamicClient || clientId.Length > 512)
                throw InvalidSession();
            using var token = await TokenAsync(http, config.Token, new()
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = clientId,
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = callback.Uri.AbsoluteUri,
                ["resource"] = Resource
            }, timeout.Token).ConfigureAwait(false);
            string id = Required(token.RootElement, "id_token");
            using var keys = await GetJsonAsync(http, config.Keys, timeout.Token).ConfigureAwait(false);
            var identity = VerifyIdToken(id, keys.RootElement, clientId, nonce);
            if (previous is not null && previous.Subject != identity.Subject)
                throw InvalidSession();
            return Session(token.RootElement, clientId, identity.Subject, identity.Email, id, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentProviderException(AgentProviderError.Unavailable, "Время для входа истекло. Попробуйте ещё раз.");
        }
    }

    public static async Task<ChatGptSession> RefreshAsync(HttpClient http, ChatGptSession session, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(session.RefreshToken))
            throw InvalidSession();
        var config = await DiscoverAsync(http, ct).ConfigureAwait(false);
        using var token = await TokenAsync(http, config.Token, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = session.ClientId,
            ["refresh_token"] = session.RefreshToken,
            ["resource"] = Resource
        }, ct).ConfigureAwait(false);
        string id = session.IdToken;
        string? email = session.Email;
        if (AgentProviderClient.StringField(token.RootElement, "id_token") is string newToken)
        {
            using var keys = await GetJsonAsync(http, config.Keys, ct).ConfigureAwait(false);
            var identity = VerifyIdToken(newToken, keys.RootElement, session.ClientId, null);
            if (identity.Subject != session.Subject)
                throw InvalidSession();
            id = newToken;
            email = identity.Email;
        }
        return Session(token.RootElement, session.ClientId, session.Subject, email, id, session);
    }

    public static async Task RevokeAsync(HttpClient http, ChatGptSession session, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(session.RefreshToken))
            return;
        var config = await DiscoverAsync(http, ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, config.Revoke)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = session.ClientId,
                ["token"] = session.RefreshToken,
                ["token_type_hint"] = "refresh_token"
            })
        };
        using var response = await AgentProviderClient.SendAsync(http, request, ct).ConfigureAwait(false);
    }

    private static ChatGptSession Session(JsonElement json, string clientId, string sub, string? email, string id, ChatGptSession? previous)
    {
        string access = Required(json, "access_token");
        if (!string.Equals(Required(json, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
            !json.TryGetProperty("expires_in", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
            !expiry.TryGetInt32(out int seconds) || seconds is <= 0 or > 31_536_000)
            throw InvalidSession();
        string? scope = AgentProviderClient.StringField(json, "scope") ?? previous?.Scope;
        string? refresh = AgentProviderClient.StringField(json, "refresh_token") ?? previous?.RefreshToken;
        return new(clientId, sub, email, access, refresh ?? "", id, scope ?? "", DateTimeOffset.UtcNow.AddSeconds(seconds));
    }

    private static async Task<Discovery> DiscoverAsync(HttpClient http, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(http, new(Issuer + "/.well-known/openid-configuration"), ct).ConfigureAwait(false);
        if (Required(doc.RootElement, "issuer") != Issuer)
            throw InvalidSession();
        Uri Endpoint(string field)
        {
            string value = Required(doc.RootElement, field);
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) != Issuer ||
                uri.Fragment.Length != 0 || uri.Query.Length != 0 || uri.UserInfo.Length != 0)
                throw InvalidSession();
            return uri;
        }
        return new(Endpoint("authorization_endpoint"), Endpoint("token_endpoint"), Endpoint("revocation_endpoint"), Endpoint("jwks_uri"));
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await AgentProviderClient.SendAsync(http, request, ct).ConfigureAwait(false);
        return AgentProviderClient.Parse(await AgentProviderClient.ReadBytesAsync(response.Content, 256 * 1024, ct).ConfigureAwait(false));
    }
    private static async Task<JsonDocument> TokenAsync(HttpClient http, Uri url, Dictionary<string, string> fields, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };
        using var response = await AgentProviderClient.SendAsync(http, request, ct).ConfigureAwait(false);
        return AgentProviderClient.Parse(await AgentProviderClient.ReadBytesAsync(response.Content, 128 * 1024, ct).ConfigureAwait(false));
    }

    internal static (string Subject, string? Email) VerifyIdToken(string token, JsonElement jwks, string clientId, string? nonce)
    {
        try
        {
            string[] segments = token.Split('.');
            if (segments.Length != 3 || token.Length > 96 * 1024)
                throw InvalidSession();
            using var header = JsonDocument.Parse(Decode(segments[0]), AgentProviderClient.StrictJson);
            var h = header.RootElement;
            if (Required(h, "alg") != "RS256" || h.TryGetProperty("crit", out _))
                throw InvalidSession();
            string kid = Required(h, "kid");
            var matching = jwks.GetProperty("keys").EnumerateArray().Where(k => AgentProviderClient.StringField(k, "kid") == kid &&
                AgentProviderClient.StringField(k, "kty") == "RSA" && (AgentProviderClient.StringField(k, "use") is null or "sig") &&
                (AgentProviderClient.StringField(k, "alg") is null or "RS256")).Take(2).ToArray();
            if (matching.Length != 1)
                throw InvalidSession();
            var key = matching[0];
            using var rsa = RSA.Create();
            rsa.ImportParameters(new()
            {
                Modulus = Decode(Required(key, "n")),
                Exponent = Decode(Required(key, "e"))
            });
            if (rsa.KeySize < 2048 || !rsa.VerifyData(Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]), Decode(segments[2]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw InvalidSession();
            using var payload = JsonDocument.Parse(Decode(segments[1]), AgentProviderClient.StrictJson);
            var claims = payload.RootElement;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Required(claims, "iss") != Issuer || claims.GetProperty("exp").GetInt64() <= now ||
                claims.TryGetProperty("nbf", out var nbf) && nbf.GetInt64() > now + 60 ||
                nonce is not null && !string.Equals(Required(claims, "nonce"), nonce, StringComparison.Ordinal))
                throw InvalidSession();
            var aud = claims.GetProperty("aud");
            bool audience = aud.ValueKind == JsonValueKind.String ? aud.GetString() == clientId :
                aud.ValueKind == JsonValueKind.Array && aud.EnumerateArray().Any(a => a.GetString() == clientId) &&
                (aud.GetArrayLength() == 1 || AgentProviderClient.StringField(claims, "azp") == clientId);
            if (!audience || AgentProviderClient.StringField(claims, "azp") is string azp && azp != clientId)
                throw InvalidSession();
            return (Required(claims, "sub"), AgentProviderClient.StringField(claims, "email"));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw InvalidSession();
        }
    }

    private static string Required(JsonElement obj, string key) =>
        AgentProviderClient.StringField(obj, key) is { Length: > 0 } s ? s : throw InvalidSession();
    private static string Random() => Base64(RandomNumberGenerator.GetBytes(32));
    internal static string Base64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string value)
    {
        if (value.Length == 0 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw InvalidSession();
        return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
    }
    internal static AgentProviderException InvalidSession() => new(AgentProviderError.Authentication, "Не удалось проверить сеанс ChatGPT. Выполните вход ещё раз.");
}
