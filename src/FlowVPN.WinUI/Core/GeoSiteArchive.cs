using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FlowVPN;

public static class GeoSiteArchive
{
    static readonly SemaphoreSlim updateGate = new(1, 1);
    public static string DataPath => Path.Combine(Store.Rules, "geosite.dat");
    public static Task Update(HttpClient client, bool force, CancellationToken cancellationToken = default, IProgress<TransferProgress>? progress = null) =>
        Update(client, force, Store.Rules, Path.Combine(Store.Data, "downloads"), cancellationToken, progress);

    internal static async Task Update(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        CancellationToken cancellationToken, IProgress<TransferProgress>? progress = null)
    {
        // Category refresh and rule preparation share the archive, the catalog and its metadata.
        await updateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await UpdateArchive(client, force, rulesDirectory, downloadsDirectory, cancellationToken, progress).ConfigureAwait(false); }
        finally { updateGate.Release(); }
    }

    static async Task UpdateArchive(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        CancellationToken cancellationToken, IProgress<TransferProgress>? progress)
    {
        string archivePath = Path.Combine(rulesDirectory, "geosite.dat");
        string metaPath = Path.Combine(rulesDirectory, "geosite-metadata.json");
        string catalogPath = Path.Combine(rulesDirectory, "domain-categories.json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        progress?.Report(new("Доменная база", TransferStage.Verifying));
        JsonObject? old = null;
        try
        {
            using var input = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length <= 16384) old = await JsonNode.ParseAsync(input, cancellationToken: token) as JsonObject;
        }
        catch (IOException) { }
        catch (JsonException) { }
        bool validCache = old != null && await ValidateCache(archivePath, catalogPath, metaPath, old, token);
        if (!force && validCache && DateTimeOffset.TryParse(old!["fetched"]?.ToString(), out var at) && BaseRefreshSchedule.Fresh(at, DateTimeOffset.UtcNow))
            return;
        if (!client.DefaultRequestHeaders.UserAgent.Any())
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FlowVPN/1.4");
        var revisionJson = JsonNode.Parse(Encoding.UTF8.GetString(await BoundedHttp.DownloadRule(client, "https://api.github.com/repos/runetfreedom/russia-blocked-geosite/commits/release", 1024 * 1024, token, progress, "Версия доменной базы")));
        string revision = revisionJson?["sha"]?.ToString() ?? "";
        if (!Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z"))
            throw new InvalidDataException("GitHub не вернул ревизию GeoSite.");
        if (old?["revision"]?.ToString() == revision && validCache)
        {
            old["fetched"] = DateTimeOffset.UtcNow.ToString("O");
            Store.WriteJson(metaPath, old);
            return;
        }
        string url = $"https://raw.githubusercontent.com/runetfreedom/russia-blocked-geosite/{revision}/geosite.dat";
        string checksum = Encoding.UTF8.GetString(await BoundedHttp.DownloadRule(client, url + ".sha256sum", 4096, token, progress, "Контрольная сумма доменной базы")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!Regex.IsMatch(checksum, @"\A[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("Источник не вернул контрольную сумму GeoSite.");
        GeoSiteData catalog;
        try
        {
            catalog = await ResumableDownload.WithVerifiedFile(client, url, checksum, 128 * 1024 * 1024,
                downloadsDirectory, async (source, cancellation) =>
                {
                    progress?.Report(new("Доменная база", TransferStage.Verifying));
                    var index = await ReadCatalog(source, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    using var destination = ModuleFiles.Open(rulesDirectory, true);
                    destination.RemoveAbandonedPlacements();
                    using var candidate = destination.CreateTemporary();
                    source.Position = 0;
                    await source.CopyToAsync(candidate.Stream, 65536, cancellation).ConfigureAwait(false);
                    candidate.Stream.Flush(true);
                    progress?.Report(new("Доменная база", TransferStage.Applying));
                    cancellation.ThrowIfCancellationRequested();
                    destination.PreparePlacement();
                    candidate.Commit(archivePath);
                    return index;
                }, token, progress, "Доменная база", validateUri: BoundedHttp.PinResource(url)).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("Истекло время загрузки доменной базы. Полученные данные сохранены; повторите попытку.", error); }
        var metadata = new JsonObject { ["revision"] = revision, ["url"] = url, ["sha256"] = checksum.ToUpperInvariant(), ["fetched"] = DateTimeOffset.UtcNow.ToString("O") };
        SaveCatalog(catalog, catalogPath, metaPath, metadata, null);
    }

    static Task<GeoSiteData> ReadCatalog(Stream archive, CancellationToken token) => Task.Run(() =>
    {
        var index = GeoSiteReader.ReadMany(archive, [], token);
        return index.Categories.Contains("ru-blocked") ? index : throw new InvalidDataException("В каталоге GeoSite отсутствует базовая категория.");
    }, token);

    static void SaveCatalog(GeoSiteData catalog, string catalogPath, string metaPath, JsonObject metadata, string? previousHash)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(catalog.Categories, Store.JsonOptions);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (hash != previousHash) Store.Atomic(catalogPath, bytes);
        metadata["categories"] = catalog.Categories.Count;
        metadata["catalogSha256"] = hash;
        Store.WriteJson(metaPath, metadata);
    }

    static async Task<bool> ValidateCache(string archivePath, string catalogPath, string metaPath, JsonObject metadata, CancellationToken token)
    {
        FileStream archive;
        try { archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        await using var source = archive;
        if (source.Length is 0 or > 128 * 1024 * 1024 ||
            !Convert.ToHexString(await SHA256.HashDataAsync(source, token)).Equals(metadata["sha256"]?.ToString(), StringComparison.OrdinalIgnoreCase))
            return false;
        string? savedHash = null;
        try
        {
            await using var file = new FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
            if (file.Length is > 0 and <= DomainCategories.MaximumCatalogBytes)
                savedHash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        catch (FileNotFoundException) { }
        if (savedHash != null && savedHash == metadata["catalogSha256"]?.ToString()) return true;
        // A missing catalog or a pre-hash installation only needs the verified local archive.
        var index = await ReadCatalog(source, token);
        token.ThrowIfCancellationRequested();
        SaveCatalog(index, catalogPath, metaPath, metadata, savedHash);
        return true;
    }
}
