using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace FlowVPN;

internal sealed record AgentProvider(string Id, string Name, string BaseUrl)
{
    public override string ToString() => Name;
}

internal sealed record AgentModel(string Id, string Name, string BaseUrl, bool Tools, bool Images, string Protocol)
{
    public override string ToString() => Name;
}

// The directory supplies public metadata. Only destinations shipped with this build can prefill a key's address.
internal sealed class AgentCatalog
{
    const string Root = "https://models.dev/experimental/v2.0/";
    const int MaxIndexBytes = 512 * 1024;
    const int MaxShardBytes = 8 * 1024 * 1024;
    static readonly HttpClient PublicClient = BoundedHttp.Client(TimeSpan.FromSeconds(25));
    static readonly Lazy<Dictionary<string, AgentProvider>> Bundled = new(ReadBundledIndex);
    static readonly SemaphoreSlim Writer = new(1);
    readonly string directory;
    readonly HttpClient http;
    readonly TimeProvider clock;
    volatile IndexState? index;
    DateTimeOffset retryAfter;

    internal AgentCatalog()
    {
        directory = Path.Combine(Store.Data, "agent", "catalog");
        http = PublicClient;
        clock = TimeProvider.System;
        index = ReadIndex();
    }

#if FLOWVPN_AGENT_DEV
    internal AgentCatalog(string directory, HttpClient http, TimeProvider clock)
    {
        this.directory = directory;
        this.http = http;
        this.clock = clock;
        index = ReadIndex();
    }
#endif

    sealed record Remote(AgentProvider Provider, string Hash, int Bytes);
    sealed record Cache(DateTimeOffset CheckedUtc, string? ETag, string Digest, byte[] Raw);
    sealed record IndexState(Cache Cache, Dictionary<string, Remote> Items);

    internal IReadOnlyList<AgentProvider> Providers
    {
        get
        {
            IEnumerable<AgentProvider> providers = index is { } current
                ? current.Items.Values.Select(entry => entry.Provider) : Bundled.Value.Values;
            return providers.OrderBy(provider => provider.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    internal static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 80 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
    internal static string? ProviderName(string id) => id == "chatgpt" ? "ChatGPT" :
        Bundled.Value.TryGetValue(id, out var provider) ? provider.Name : null;
    static bool KeyProvider(string id) => ValidId(id) && id is not ("chatgpt" or "custom" or
        "openai-chatgpt" or "openai-codex" or "github-copilot" or "github-copilot-enterprise");

    internal async Task RefreshAsync(CancellationToken token, bool force = false)
    {
#if FLOWVPN_AGENT_DEV
        if (Entry.AgentLab && ReferenceEquals(http, PublicClient))
            return;
#endif
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            var previous = ReadIndex() ?? index;
            index = previous;
            if (!force && (previous != null && now >= previous.Cache.CheckedUtc && now - previous.Cache.CheckedUtc < TimeSpan.FromDays(1) ||
                now < retryAfter))
                return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + "index.json");
            if (EntityTagHeaderValue.TryParse(previous?.Cache.ETag, out var etag))
                request.Headers.IfNoneMatch.Add(etag);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            IndexState next;
            if (response.StatusCode == HttpStatusCode.NotModified && previous != null)
                next = previous with
                {
                    Cache = previous.Cache with
                    {
                        CheckedUtc = now
                    }
                };
            else
            {
                response.EnsureSuccessStatusCode();
                var bytes = await Body(response, MaxIndexBytes, deadline.Token).ConfigureAwait(false);
                next = new IndexState(new Cache(now, response.Headers.ETag?.ToString(), Digest(bytes), bytes), ParseIndex(bytes));
            }
            SaveCache("index.json", next.Cache);
            index = next;
            retryAfter = default;
        }
        catch (Exception error) when (!force && !token.IsCancellationRequested && Recoverable(error))
        {
            // While offline, retain the last validated snapshot; avoid repeated requests whenever a picker opens.
            retryAfter = clock.GetUtcNow().AddHours(1);
        }
        finally { Writer.Release(); }
    }

    // Retain only the parsed models for this picker. A refreshed index must still match the verified shard.
    internal sealed record ModelSnapshot(string ProviderId, string? Digest, int Bytes,
        IReadOnlyList<AgentModel> Models, IReadOnlyList<AgentModel> Offline);

    internal IReadOnlyList<AgentModel> GetCachedModels(string providerId) => ReadSnapshot(providerId).Models;

    internal ModelSnapshot ReadSnapshot(string providerId)
    {
        if (!KeyProvider(providerId))
            return new(providerId, null, 0, [], []);
        var offline = ReadBundledModels(providerId);
        var cached = TryReadCache(providerId + ".shard", MaxShardBytes);
        if (cached != null)
        {
            try
            {
                return new(providerId, cached.Digest, cached.Raw.Length, ParseModels(cached.Raw, providerId, offline), offline);
            }
            catch (Exception error) when (Recoverable(error)) { }
        }
        return new(providerId, null, 0, offline, offline);
    }

    internal async Task<IReadOnlyList<AgentModel>> GetModelsAsync(string providerId, CancellationToken token, ModelSnapshot? snapshot = null)
    {
        if (snapshot?.ProviderId != providerId)
            snapshot = null;
#if FLOWVPN_AGENT_DEV
        if (Entry.AgentLab && ReferenceEquals(http, PublicClient))
            return snapshot?.Models ?? GetCachedModels(providerId);
#endif
        if (!KeyProvider(providerId))
            return [];
        await RefreshAsync(token).ConfigureAwait(false);
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (index is not { } current || !current.Items.TryGetValue(providerId, out var entry))
                return snapshot?.Models ?? GetCachedModels(providerId);
            if (snapshot is { Digest: { } digestBefore } && snapshot.Bytes == entry.Bytes && digestBefore.StartsWith(entry.Hash, StringComparison.Ordinal))
                return snapshot.Models;
            var offline = snapshot?.Offline ?? ReadBundledModels(providerId);
            // Another picker could have updated the shard while this one awaited the index.
            var cached = TryReadCache(providerId + ".shard", MaxShardBytes);
            if (cached != null && cached.Raw.Length == entry.Bytes && cached.Digest.StartsWith(entry.Hash, StringComparison.Ordinal))
                return ParseModels(cached.Raw, providerId, offline);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            using var response = await http.GetAsync(Root + "providers/" + providerId + ".json",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await Body(response, entry.Bytes, deadline.Token).ConfigureAwait(false);
            string digest = Digest(bytes);
            if (bytes.Length != entry.Bytes || !digest.StartsWith(entry.Hash, StringComparison.Ordinal))
                throw new InvalidDataException("Контрольная сумма карточки провайдера не совпадает.");
            var models = ParseModels(bytes, providerId, offline);
            SaveCache(providerId + ".shard", new Cache(clock.GetUtcNow(), null, digest, bytes));
            return models;
        }
        catch (Exception error) when (!token.IsCancellationRequested && Recoverable(error))
        {
            return snapshot?.Models ?? GetCachedModels(providerId);
        }
        finally { Writer.Release(); }
    }

    static Dictionary<string, Remote> ParseIndex(byte[] raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            throw new InvalidDataException("Неизвестная версия каталога.");
        var result = new Dictionary<string, Remote>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("providers").EnumerateObject())
        {
            if (!KeyProvider(item.Name) || item.Value.ValueKind != JsonValueKind.Object)
                continue;
            var data = item.Value;
            string name = Text(data, "name"), hash = Text(data, "hash");
            if (Text(data, "id") != item.Name || name.Length == 0 || !AgentAccounts.SafeLabel(name, 160) ||
                hash.Length != 16 || !hash.All(Uri.IsHexDigit) || !data.TryGetProperty("bytes", out var size) ||
                !size.TryGetInt32(out int length) || length is <= 0 or > MaxShardBytes || !HasString(data, "types", s => s == "chat"))
                continue;
            var provider = Bundled.Value.GetValueOrDefault(item.Name) ?? new AgentProvider(item.Name, name, "");
            result.Add(item.Name, new Remote(provider, hash.ToLowerInvariant(), length));
        }
        if (result.Count == 0)
            throw new InvalidDataException("Каталог провайдеров пуст.");
        return result;
    }

    static IReadOnlyList<AgentModel> ParseModels(byte[] raw, string id, IReadOnlyList<AgentModel> offline)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (Text(root, "id") != id)
            throw new InvalidDataException("Ответ относится к другому провайдеру.");
        var trusted = offline.Select(m => m.BaseUrl).ToHashSet(StringComparer.Ordinal);
        var result = new List<AgentModel>();
        foreach (var row in root.GetProperty("models").EnumerateObject())
        {
            var m = row.Value;
            if (m.ValueKind != JsonValueKind.Object || Text(m, "type") != "chat" || string.IsNullOrWhiteSpace(row.Name) ||
                !AgentAccounts.SafeLabel(row.Name, 256) || !m.TryGetProperty("api", out var apis) || apis.ValueKind != JsonValueKind.Object)
                continue;
            string name = Text(m, "name");
            if (string.IsNullOrWhiteSpace(name) || !AgentAccounts.SafeLabel(name, 256))
                name = row.Name;
            bool tools = m.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object &&
                caps.TryGetProperty("tools", out var support) && support.ValueKind == JsonValueKind.Object &&
                support.TryGetProperty("supported", out var enabled) && enabled.ValueKind == JsonValueKind.True;
            bool images = m.TryGetProperty("modalities", out var inputs) && inputs.ValueKind == JsonValueKind.Object &&
                HasString(inputs, "input", mime => mime == "image" || mime.StartsWith("image/", StringComparison.Ordinal));
            foreach (string protocol in Protocols)
            {
                if (!apis.TryGetProperty(protocol, out var route) || route.ValueKind != JsonValueKind.Object)
                    continue;
                string url;
                try
                {
                    url = AgentAccounts.NormalizeBaseUrl(Text(route, "base_url"));
                }
                catch (ArgumentException) { continue; }
                // Unknown destinations require explicit manual entry, even when the catalog changes a known provider.
                result.Add(new(row.Name, name, trusted.Contains(url) ? url : "", tools, images, protocol));
                break;
            }
        }
        return result.OrderBy(model => model.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    static readonly string[] Protocols = ["chat-completions", "responses"];
    static string Text(JsonElement e, string key) =>
        e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    static bool HasString(JsonElement e, string key, Func<string, bool> predicate) =>
        e.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array &&
        list.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && predicate(v.GetString()!));
    static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    static bool Recoverable(Exception error) => error is IOException or InvalidDataException or JsonException or InvalidOperationException or
        KeyNotFoundException or FormatException or ArgumentException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException;

    static async Task<byte[]> Body(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("Ответ каталога слишком большой.");
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("Ответ каталога слишком большой.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    IndexState? ReadIndex()
    {
        var cached = TryReadCache("index.json", MaxIndexBytes);
        if (cached != null)
            try
            {
                return new(cached, ParseIndex(cached.Raw));
            }
            catch (Exception error) when (Recoverable(error)) { }
        return null;
    }

    Cache? TryReadCache(string fileName, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(directory, fileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 2L * maxBytes + 4096)
                return null;
            var cached = JsonSerializer.Deserialize<Cache>(stream);
            return cached?.Raw is { Length: > 0 } raw && raw.Length <= maxBytes && Digest(raw) == cached.Digest ? cached : null;
        }
        catch (Exception error) when (Recoverable(error)) { return null; }
    }

    void SaveCache(string name, Cache cache)
    {
        Directory.CreateDirectory(directory);
        Store.Atomic(Path.Combine(directory, name), JsonSerializer.SerializeToUtf8Bytes(cache));
    }

    static StreamReader Resource(string name) => new(typeof(AgentCatalog).Assembly.GetManifestResourceStream("FlowVPN.Agent.AgentCatalog." + name + ".tsv")
        ?? throw new InvalidDataException("Встроенный каталог провайдеров отсутствует."));

    static Dictionary<string, AgentProvider> ReadBundledIndex()
    {
        var providers = new Dictionary<string, AgentProvider>(StringComparer.Ordinal);
        using var reader = Resource("index");
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (KeyProvider(fields[0]))
                providers.Add(fields[0], new(fields[0], fields[1], fields[2]));
        }
        return providers;
    }

    static IReadOnlyList<AgentModel> ReadBundledModels(string id)
    {
        if (!Bundled.Value.ContainsKey(id))
            return [];
        using var reader = Resource("snapshot");
        bool found = false;
        var models = new List<AgentModel>();
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("P\t", StringComparison.Ordinal))
            {
                if (found)
                    break;
                found = line.AsSpan(2).StartsWith(id, StringComparison.Ordinal) && line.Length > id.Length + 2 && line[id.Length + 2] == '\t';
            }
            else if (found)
            {
                var f = line.Split('\t');
                models.Add(new(f[1], f[2], f[4], f[5] == "1", f[6] == "1", f[3]));
            }
        }
        return models;
    }
}
