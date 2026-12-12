using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FlowVPN;

public static class GeoSiteArchive
{
    static readonly SemaphoreSlim updateGate = new(1, 1);
    internal sealed record VerifiedArchive(FileStream Stream, string Sha256) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }
    internal static int Slot(JsonObject? metadata) => metadata?["slot"]?.GetValue<int>() switch
    {
        null or 0 => 0,
        1 => 1,
        _ => throw new InvalidDataException("Некорректное поколение архива GeoSite.")
    };
    internal static string ArchivePath(string directory, int slot) => Path.Combine(directory, slot == 0 ? "geosite.dat" : "geosite-next.dat");
    internal static string CatalogPath(string directory, int slot) => Path.Combine(directory, slot == 0 ? "domain-categories.json" : "domain-categories-next.json");
    internal static JsonObject? Metadata(string directory)
    {
        try
        {
            using var file = new FileStream(Path.Combine(directory, "geosite-metadata.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return file.Length is > 0 and <= 16384 ? JsonNode.Parse(file, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) as JsonObject : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }
    public static string DataPath => ArchivePath(Store.Rules, Slot(Metadata(Store.Rules)));
    public static Task Update(HttpClient client, bool force, CancellationToken cancellationToken = default, IProgress<TransferProgress>? progress = null) =>
        Update(client, force, Store.Rules, Path.Combine(Store.Data, "downloads"), cancellationToken, progress);

    internal static async Task Update(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        CancellationToken cancellationToken, IProgress<TransferProgress>? progress = null)
    {
        using var archive = await UpdateCore(client, force, rulesDirectory, downloadsDirectory, false, cancellationToken, progress).ConfigureAwait(false);
    }

    internal static async Task<VerifiedArchive> OpenUpdated(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        CancellationToken cancellationToken, IProgress<TransferProgress>? progress) =>
        (await UpdateCore(client, force, rulesDirectory, downloadsDirectory, true, cancellationToken, progress).ConfigureAwait(false))!;

    static async Task<VerifiedArchive?> UpdateCore(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        bool needArchive, CancellationToken cancellationToken, IProgress<TransferProgress>? progress)
    {
        // Category refresh and rule preparation share the archive, the catalog and its metadata.
        await updateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await UpdateArchive(client, force, rulesDirectory, downloadsDirectory, needArchive, cancellationToken, progress).ConfigureAwait(false);
        }
        finally { updateGate.Release(); }
    }

    static async Task<VerifiedArchive?> UpdateArchive(HttpClient client, bool force, string rulesDirectory, string downloadsDirectory,
        bool needArchive, CancellationToken cancellationToken, IProgress<TransferProgress>? progress)
    {
        string metaPath = Path.Combine(rulesDirectory, "geosite-metadata.json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        progress?.Report(new("Доменная база", TransferStage.Verifying));
        var old = Metadata(rulesDirectory);
        int activeSlot;
        try { activeSlot = Slot(old); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException)
        {
            // A damaged descriptor must not permanently prevent a clean online refresh.
            old = null;
            activeSlot = 0;
        }
        string archivePath = ArchivePath(rulesDirectory, activeSlot);
        string catalogPath = CatalogPath(rulesDirectory, activeSlot);
        var cached = old == null ? null : await OpenVerified(archivePath, old["sha256"]?.ToString(), token).ConfigureAwait(false);
        string revision;
        try
        {
            if (cached != null)
            {
                await ValidateCatalog(cached.Stream, catalogPath, metaPath, old!, token).ConfigureAwait(false);
                if (!force && DateTimeOffset.TryParse(old!["fetched"]?.ToString(), out var at) && BaseRefreshSchedule.Fresh(at, DateTimeOffset.UtcNow))
                    return cached;
            }
            if (!client.DefaultRequestHeaders.UserAgent.Any())
                client.DefaultRequestHeaders.UserAgent.ParseAdd(BoundedHttp.UserAgent);
            var revisionJson = JsonNode.Parse(Encoding.UTF8.GetString(await BoundedHttp.DownloadRule(client, "https://api.github.com/repos/runetfreedom/russia-blocked-geosite/commits/release", 1024 * 1024, token, progress, "Версия доменной базы")));
            revision = revisionJson?["sha"]?.ToString() ?? "";
            if (!Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z"))
                throw new InvalidDataException("GitHub не вернул ревизию GeoSite.");
            if (cached != null && old!["revision"]?.ToString() == revision)
            {
                old["fetched"] = DateTimeOffset.UtcNow.ToString("O");
                Store.WriteJson(metaPath, old);
                return cached;
            }
            var updated = await DownloadRevision(client, revision, old == null ? 0 : 1 - activeSlot,
                rulesDirectory, downloadsDirectory, needArchive, cancellationToken, token, progress).ConfigureAwait(false);
            cached?.Dispose();
            return updated;
        }
        catch (Exception e) when (cached != null && needArchive && !force && !cancellationToken.IsCancellationRequested &&
            e is HttpRequestException or DownloadInterruptedException or OperationCanceledException)
        {
            // An offline preparation may use the verified generation without marking it fresh.
            return cached;
        }
        catch { cached?.Dispose(); throw; }
    }

    static async Task<VerifiedArchive?> DownloadRevision(HttpClient client, string revision, int nextSlot, string rulesDirectory,
        string downloadsDirectory, bool needArchive, CancellationToken cancellationToken, CancellationToken token, IProgress<TransferProgress>? progress)
    {
        string url = $"https://raw.githubusercontent.com/runetfreedom/russia-blocked-geosite/{revision}/geosite.dat";
        string checksum = Encoding.UTF8.GetString(await BoundedHttp.DownloadRule(client, url + ".sha256sum", 4096, token, progress, "Контрольная сумма доменной базы")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!Regex.IsMatch(checksum, @"\A[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("Источник не вернул контрольную сумму GeoSite.");
        string archivePath = ArchivePath(rulesDirectory, nextSlot), catalogPath = CatalogPath(rulesDirectory, nextSlot);
        string metaPath = Path.Combine(rulesDirectory, "geosite-metadata.json");
        try
        {
            await ResumableDownload.WithVerifiedFile(client, url, checksum, 128 * 1024 * 1024,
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
                    var metadata = new JsonObject { ["slot"] = nextSlot, ["revision"] = revision, ["url"] = url,
                        ["sha256"] = checksum.ToUpperInvariant(), ["fetched"] = DateTimeOffset.UtcNow.ToString("O") };
                    // Only this descriptor makes the staged archive and catalog visible. A
                    // stopped or failed publication may leave at most one inactive slot.
                    SaveCatalog(index, catalogPath, metaPath, metadata, null, cancellation);
                    return true;
                }, token, progress, "Доменная база", validateUri: BoundedHttp.PinResource(url)).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DownloadInterruptedException("Истекло время загрузки доменной базы. Полученные данные сохранены. Повторите попытку.", error);
        }
        if (!needArchive)
            return null;
        return await OpenVerified(archivePath, checksum, token).ConfigureAwait(false) ??
            throw new InvalidDataException("Опубликованный архив GeoSite не прошёл проверку.");
    }

    static Task<GeoSiteData> ReadCatalog(Stream archive, CancellationToken token) => Task.Run(() =>
    {
        var index = GeoSiteReader.ReadMany(archive, [], token);
        return index.Categories.Contains("ru-blocked") ? index : throw new InvalidDataException("В каталоге GeoSite отсутствует базовая категория.");
    }, token);

    static void SaveCatalog(GeoSiteData catalog, string catalogPath, string metaPath, JsonObject metadata, string? previousHash, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(catalog.Categories, Store.JsonOptions);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (hash != previousHash)
            Store.Atomic(catalogPath, bytes);
        metadata["categories"] = catalog.Categories.Count;
        metadata["catalogSha256"] = hash;
        token.ThrowIfCancellationRequested();
        Store.WriteJson(metaPath, metadata);
    }

    static async Task<VerifiedArchive?> OpenVerified(string archivePath, string? expectedHash, CancellationToken token)
    {
        if (expectedHash?.Length != 64)
            return null;
        FileStream source;
        try
        {
            source = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            if (source.Length is > 0 and <= 128 * 1024 * 1024)
            {
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false));
                if (hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    return new(source, hash);
            }
        }
        catch { source.Dispose(); throw; }
        source.Dispose();
        return null;
    }

    static async Task ValidateCatalog(FileStream source, string catalogPath, string metaPath, JsonObject metadata, CancellationToken token)
    {
        string? savedHash = null;
        try
        {
            await using var file = new FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
            if (file.Length is > 0 and <= DomainCategories.MaximumCatalogBytes)
                savedHash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        catch (FileNotFoundException) { }
        if (savedHash != null && savedHash == metadata["catalogSha256"]?.ToString())
            return;
        // A missing catalog or a pre-hash installation only needs the verified local archive.
        var index = await ReadCatalog(source, token);
        token.ThrowIfCancellationRequested();
        SaveCatalog(index, catalogPath, metaPath, metadata, savedHash, token);
    }
}
