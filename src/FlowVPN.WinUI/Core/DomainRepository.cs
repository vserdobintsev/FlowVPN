using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FlowVPN;

public static class DomainRepository
{
    public const string Repository = "https://github.com/runetfreedom/russia-blocked-geosite";
    // The extended selection already reaches 33.3 MB in compact JSON. Allow growth
    // while keeping room in the 64 MiB broker frame for the IP list and the plan.
    internal const int MaximumPreparedBytes = 48 * 1024 * 1024;
    internal const int MaximumPreparedSelections = 8;
    const long MaximumCacheBytes = 256L * 1024 * 1024;
    const int SchemaVersion = 3;
    static readonly SemaphoreSlim updateGate = new(1, 1);
    static readonly object cacheGate = new();
    static readonly LinkedList<CoverageEntry> coverageCache = new();
    internal static volatile bool CacheCoverage = true;
    static readonly Dictionary<string, DateTimeOffset> accesses = new(StringComparer.OrdinalIgnoreCase);
    sealed record CoverageEntry(string Path, DateTime Modified, long Size, DomainCoverage Coverage);
    sealed record PreparedEntry(string Path, string Alternate, string MetadataPath, long Size, DateTimeOffset Accessed);

    public static string CategoryId(string id) => Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9_!@.-]{0,100}\z") ? id : throw new InvalidDataException("Некорректная категория базы.");
    public static string RulePath(string category) => RulePath([category]);
    public static string RulePath(IReadOnlyCollection<string> categories) => RulePath(Store.Rules, BaseDomainSelection.CanonicalCategories(categories));
    internal static string RulePath(string directory, string[] categories) =>
        PayloadPath(directory, categories, Slot(SelectionMetadata(directory, categories)));

    static string PayloadPath(string directory, string[] categories, int slot) => Path.Combine(directory, slot == 1
        ? "domain-generation-" + BaseDomainSelection.CategoryIdentity(categories) + ".json" : categories.Length switch
        {
            0 => throw new InvalidOperationException("Не выбраны доменные категории."),
            1 => "domains-" + categories[0] + ".json",
            _ => "domain-selection-" + BaseDomainSelection.CategoryIdentity(categories) + ".json"
        });
    internal static string MetaPath(string directory, string[] categories) => Path.Combine(directory, "domain-cache-" + BaseDomainSelection.CategoryIdentity(categories) + ".json");

    internal static void ClearCoverageCache()
    {
        lock (cacheGate)
            coverageCache.Clear();
    }

    public static DomainCoverage? Current(string category) => Current([category]);
    public static DomainCoverage? Current(IReadOnlyCollection<string> categories, CancellationToken token = default)
    {
        var canonical = BaseDomainSelection.CanonicalCategories(categories);
        return canonical.Length == 0 ? null : CurrentPath(RulePath(Store.Rules, canonical), token);
    }
    internal static DomainCoverage? CurrentPath(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(path);
        if (!file.Exists)
            return null;
        if (file.Length > MaximumPreparedBytes)
            throw new InvalidDataException("Доменные правила превышают допустимый размер.");
        lock (cacheGate)
        {
            for (var node = coverageCache.First; node != null; node = node.Next)
                if (node.Value.Path == path && node.Value.Modified == file.LastWriteTimeUtc && node.Value.Size == file.Length)
                {
                    var hit = node.Value.Coverage;
                    coverageCache.Remove(node);
                    coverageCache.AddFirst(node);
                    RememberAccess(path);
                    return hit;
                }
        }
        // An update may publish the next snapshot during parsing. Associate the
        // index only with the file we actually opened. Keep parsing outside the cache lock.
        byte[] bytes;
        DateTime modified;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            bytes = ReadBounded(stream, MaximumPreparedBytes);
        }
        var coverage = DomainCoverage.FromUtf8(bytes, token);
        lock (cacheGate)
        {
            file.Refresh();
            if (file.Exists && file.Length == bytes.Length && file.LastWriteTimeUtc == modified)
                RememberCoverage(path, coverage, modified, bytes.Length);
        }
        return coverage;
    }
    public static string Description(string category) => Description([category]);
    public static string Description(IReadOnlyCollection<string> categories) => Description(Store.Rules, categories);
    internal static string Description(string directory, IReadOnlyCollection<string> categories)
    {
        if (categories.Count == 0)
            return "Доменные категории отключены";
        try
        {
            var canonical = BaseDomainSelection.CanonicalCategories(categories);
            var metadata = SelectionMetadata(directory, canonical);
            var file = new FileInfo(PayloadPath(directory, canonical, Slot(metadata)));
            if (!file.Exists)
                return "Доменная база ещё не загружена";
            var meta = new FileInfo(MetaPath(directory, canonical));
            int? count = null;
            if (meta.Exists && meta.LastWriteTimeUtc >= file.LastWriteTimeUtc)
            {
                // Display only. Routing and fallback validation always read the actual rules.
                try
                {
                    if (MatchesSelection(metadata, canonical) && metadata!["repository"]?.GetValue<string>() == Repository &&
                        metadata["size"]?.GetValue<long>() == file.Length && file.Length is > 0 and <= MaximumPreparedBytes &&
                        metadata["rules"] is JsonValue value && value.TryGetValue<int>(out int saved) && saved is > 0 and <= 2_000_000)
                        count = saved;
                }
                catch (Exception error) when (CacheError(error)) { }
            }
            count ??= CurrentPath(file.FullName)?.Count;
            return count is int available ? $"Доменные правила: {available:N0} · категорий: {canonical.Length}" : "Доменная база ещё не загружена";
        }
        catch (Exception e) when (CacheError(e)) { return "Доменная база недоступна. Обновите её."; }
    }
    public static bool Due(string category) => Due([category]);
    public static bool Due(IReadOnlyCollection<string> categories)
    {
        var canonical = BaseDomainSelection.CanonicalCategories(categories);
        if (canonical.Length == 0)
            return false;
        return Due(Store.Rules, canonical);
    }
    internal static bool Due(string directory, string[] categories)
    {
        if (categories.Length == 0)
            return false;
        try
        {
            var prepared = ReadMetadata(MetaPath(directory, categories));
            var archive = ReadMetadata(Path.Combine(directory, "geosite-metadata.json"));
            string sourceHash = archive?["sha256"]?.GetValue<string>() ?? "";
            // Freshness belongs to the checked source archive. A reusable prepared selection
            // can be much older and must not be rewritten just to advance its timestamp.
            if (!MatchesSelection(prepared, categories) || !File.Exists(PayloadPath(directory, categories, Slot(prepared))) ||
                !File.Exists(GeoSiteArchive.ArchivePath(directory, GeoSiteArchive.Slot(archive))) || !Regex.IsMatch(sourceHash, @"\A[a-fA-F0-9]{64}\z")
                || !sourceHash.Equals(prepared?["sourceSha256"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase)
                || !DateTimeOffset.TryParse(archive?["fetched"]?.ToString(), out var at))
                return true;
            return !BaseRefreshSchedule.Fresh(at, DateTimeOffset.UtcNow);
        }
        catch (Exception e) when (CacheError(e)) { return true; }
    }
    public static Task<bool> Update(HttpClient client, string category, CancellationToken token = default, IProgress<TransferProgress>? progress = null,
        IReadOnlyCollection<string>? protectedCategories = null) => Update(client, [category], token, progress, protectedCategories);
    public static async Task<bool> Update(HttpClient client, IReadOnlyCollection<string> categories, CancellationToken token = default, IProgress<TransferProgress>? progress = null,
        IReadOnlyCollection<string>? protectedCategories = null, bool checkRevision = false)
    {
        var canonical = BaseDomainSelection.CanonicalCategories(categories);
        if (canonical.Length == 0)
            return false;
        var preserve = BaseDomainSelection.CanonicalCategories(protectedCategories ?? []);
        await updateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var archive = await GeoSiteArchive.OpenUpdated(client, checkRevision, Store.Rules, Path.Combine(Store.Data, "downloads"), token, progress).ConfigureAwait(false);
            return await Prepare(canonical, archive.Stream, archive.Sha256, Store.Rules, Store.Run,
                async (input, output, cancellation) => { await CoreCli.Run(cancellation, "rule-set", "compile", input, "-o", output).ConfigureAwait(false); }, token, progress,
                preserve.Length == 0 ? null : RulePath(Store.Rules, preserve)).ConfigureAwait(false);
        }
        finally { updateGate.Release(); }
    }

    // Explicit paths and compiler allow integrity/failure tests without a VPN or user data.
    internal static async Task<bool> Prepare(IReadOnlyCollection<string> categories, string archivePath, string rulesDirectory, string scratchDirectory,
        Func<string, string, CancellationToken, Task> compile, CancellationToken token = default, IProgress<TransferProgress>? progress = null, string? protectedPath = null)
    {
        string[] canonical = BaseDomainSelection.CanonicalCategories(categories);
        if (canonical.Length == 0)
            return false;
        // Hash and parse the same immutable file handle. The parser buffers one small window.
        await using var source = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length is 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException("Некорректный размер каталога GeoSite.");
        string sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false));
        return await Prepare(canonical, source, sourceHash, rulesDirectory, scratchDirectory, compile, token, progress, protectedPath).ConfigureAwait(false);
    }

    static async Task<bool> Prepare(string[] canonical, FileStream source, string sourceHash, string rulesDirectory, string scratchDirectory,
        Func<string, string, CancellationToken, Task> compile, CancellationToken token, IProgress<TransferProgress>? progress, string? protectedPath)
    {
        var metadata = SelectionMetadata(rulesDirectory, canonical, publishing: true);
        int slot = Slot(metadata);
        string path = PayloadPath(rulesDirectory, canonical, slot), metadataPath = MetaPath(rulesDirectory, canonical);
        string alternate = PayloadPath(rulesDirectory, canonical, 1 - slot);
        progress?.Report(new("Доменные правила", TransferStage.Verifying));
        if (await ValidPrepared(path, metadata, sourceHash, token).ConfigureAwait(false))
        {
            lock (cacheGate)
                RememberAccess(path);
            return false;
        }
        lock (cacheGate)
            ForgetCoverage(path);
        string name = "preparing-" + Guid.NewGuid().ToString("N");
        string candidate = Path.Combine(rulesDirectory, name + ".json"), binary = Path.Combine(scratchDirectory, name + ".srs");
        if (!LocalPathPolicy.TryDirectory(rulesDirectory, out _, allowLocalLinks: false))
            throw new IOException("Каталог кэша доменных правил недоступен или является ссылкой.");
        // A process terminated between compilation and publication can leave a candidate behind.
        var stale = DateTime.UtcNow.AddDays(-1);
        foreach (string staged in Directory.EnumerateFiles(rulesDirectory, "preparing-*.json"))
        {
            string stem = Path.GetFileNameWithoutExtension(staged);
            if (!Guid.TryParseExact(stem.AsSpan("preparing-".Length), "N", out _))
                continue;
            try
            {
                if (File.GetLastWriteTimeUtc(staged) >= stale)
                    continue;
                using var old = ModuleFiles.OpenChecked(staged, directory: false, deleteAccess: true);
                if (File.GetLastWriteTimeUtc(old) < stale)
                    ModuleFiles.MarkDeleted(old);
            }
            catch (Exception error) when (CacheError(error)) { }
        }
        bool removeCandidate = false;
        string hash;
        long length;
        try
        {
            int ruleCount;
            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                removeCandidate = true;
                ruleCount = await Task.Run(() => GeoSiteReader.WriteRuleSet(source, canonical, output, MaximumPreparedBytes, token), token).ConfigureAwait(false);
                output.Flush(true);
                length = output.Length;
                output.Position = 0;
                hash = Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
            }
            bool changed = !await MatchesFile(path, length, hash, token).ConfigureAwait(false);
            using (var compilerInput = File.OpenRead(candidate))
            {
                await CheckCandidate(compilerInput).ConfigureAwait(false);
                await compile(candidate, binary, token).ConfigureAwait(false);
            }
            // Pin and recheck the bytes before renaming this exact file in its own directory.
            using var handle = ModuleFiles.OpenChecked(candidate, directory: false, deleteAccess: true);
            using var verified = new FileStream(handle, FileAccess.Read);
            await CheckCandidate(verified).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            progress?.Report(new("Доменные правила", TransferStage.Applying));
            token.ThrowIfCancellationRequested();
            // The old descriptor keeps pointing at its complete payload until the single
            // atomic metadata write commits the other slot. A crash leaves at most one
            // unused slot per selection. The validated candidate always replaces that slot.
            long retainedSize = new FileInfo(changed ? path : alternate) is { Exists: true } retained ? retained.Length : 0;
            Prune(rulesDirectory, metadataPath, length + retainedSize, protectedPath);
            if (changed)
            {
                try
                {
                    ModuleFiles.Rename(verified.SafeFileHandle, alternate);
                    removeCandidate = false;
                }
                catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 or 32 } && File.Exists(alternate))
                {
                    // A reader of an older slot can still hold its file with delete sharing.
                    verified.Position = 0;
                    Store.Atomic(alternate, ReadBounded(verified, MaximumPreparedBytes));
                }
            }
            Store.WriteJson(metadataPath, new JsonObject
            {
                ["schemaVersion"] = SchemaVersion,
                ["repository"] = Repository,
                ["slot"] = changed ? 1 - slot : slot,
                ["categories"] = new JsonArray(canonical.Select(value => JsonValue.Create(value)).ToArray()),
                ["sourceSha256"] = sourceHash,
                ["sha256"] = hash,
                ["size"] = length,
                ["fetched"] = DateTimeOffset.UtcNow.ToString("O"),
                ["rules"] = ruleCount
            });
            lock (cacheGate)
            {
                if (changed)
                    ForgetCoverage(alternate);
                RememberAccess(changed ? alternate : path);
            }
            return changed;
        }
        finally { if (removeCandidate) File.Delete(candidate); File.Delete(binary); }

        async Task CheckCandidate(FileStream stream)
        {
            if (stream.Length != length || Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != hash)
                throw new InvalidDataException("Подготовленный файл доменных правил изменился во время проверки.");
        }
    }

    internal static Task<bool> ValidSavedSelection(string directory, IReadOnlyCollection<string> categories, CancellationToken token)
    {
        var canonical = BaseDomainSelection.CanonicalCategories(categories);
        if (canonical.Length == 0)
            return Task.FromResult(true);
        var metadata = SelectionMetadata(directory, canonical);
        return ValidPrepared(PayloadPath(directory, canonical, Slot(metadata)), metadata, null, token);
    }

    static async Task<bool> ValidPrepared(string path, JsonObject? metadata, string? sourceHash, CancellationToken token)
    {
        try
        {
            return metadata?["sourceSha256"]?.GetValue<string>() is { } savedHash
                && (sourceHash == null ? Regex.IsMatch(savedHash, @"\A[0-9a-fA-F]{64}\z") : savedHash == sourceHash)
                && metadata["size"] is JsonValue size && size.TryGetValue<long>(out long length)
                && await MatchesFile(path, length, metadata["sha256"]?.GetValue<string>() ?? "", token).ConfigureAwait(false);
        }
        catch (Exception error) when (CacheError(error)) { return false; }
    }
    static JsonObject? SelectionMetadata(string directory, string[] categories, bool publishing = false)
    {
        try
        {
            var meta = ReadMetadata(MetaPath(directory, categories));
            return MatchesSelection(meta, categories) ? meta : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        // A writer must never guess the inactive slot when a temporary lock hides the pointer.
        catch (Exception error) when (CacheError(error) && (!publishing || error is not (IOException or UnauthorizedAccessException))) { return null; }
    }
    static int Slot(JsonObject? metadata) => metadata?["schemaVersion"]?.GetValue<int>() == SchemaVersion
        ? metadata["slot"]!.GetValue<int>() : 0;
    static bool MatchesSelection(JsonObject? metadata, string[] categories) => metadata != null &&
        (metadata["schemaVersion"]?.GetValue<int>() == 2 || metadata["schemaVersion"]?.GetValue<int>() == SchemaVersion &&
         metadata["slot"] is JsonValue slot && slot.TryGetValue<int>(out int number) && number is 0 or 1)
        && metadata["categories"] is JsonArray entries && entries.Count == categories.Length
        && entries.Select(entry => entry?.GetValue<string>()).SequenceEqual(categories, StringComparer.Ordinal);
    static async Task<bool> MatchesFile(string path, long expectedSize, string expectedHash, CancellationToken token)
    {
        if (expectedSize is <= 0 or > MaximumPreparedBytes || expectedHash.Length != 64)
            return false;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return file.Length == expectedSize && Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) == expectedHash;
        }
        catch (IOException) { return false; }
    }
    static JsonObject? ReadMetadata(string path) => JsonNode.Parse(ReadBounded(path, 16384), documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) as JsonObject;
    static byte[] ReadBounded(string path, int maximum)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return ReadBounded(file, maximum);
    }
    static byte[] ReadBounded(FileStream file, int maximum)
    {
        if (file.Length > maximum)
            throw new InvalidDataException("Файл доменных правил превышает допустимый размер.");
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
    internal static bool CacheError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or FormatException;
    static void RememberAccess(string path)
    {
        accesses[path] = DateTimeOffset.UtcNow;
        if (accesses.Count > MaximumPreparedSelections * 2)
            accesses.Remove(accesses.MinBy(item => item.Value).Key);
    }
    static void ForgetCoverage(string path)
    {
        for (var node = coverageCache.First; node != null;)
        {
            var next = node.Next;
            if (node.Value.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                coverageCache.Remove(node);
            node = next;
        }
    }
    static void RememberCoverage(string path, DomainCoverage coverage, DateTime modified, long size)
    {
        ForgetCoverage(path);
        if (!CacheCoverage)
            return;
        coverageCache.AddFirst(new CoverageEntry(path, modified, size, coverage));
        while (coverageCache.Count > 2)
            coverageCache.RemoveLast();
        RememberAccess(path);
    }
    static void Prune(string directory, string keep, long incomingBytes, string? protectedPath)
    {
        // Only known selections are eligible. Never recurse or follow reparse points.
        if (!LocalPathPolicy.TryDirectory(directory, out _, allowLocalLinks: false))
            throw new IOException("Каталог кэша доменных правил недоступен или является ссылкой.");
        // If the very first publication was interrupted, no descriptor owns its staged slot.
        foreach (var orphan in Directory.EnumerateFiles(directory, "domain-generation-*.json"))
        {
            string identity = Path.GetFileNameWithoutExtension(orphan)["domain-generation-".Length..];
            if (identity.Length != 64 || !identity.All(Uri.IsHexDigit))
                continue;
            try
            {
                File.GetAttributes(Path.Combine(directory, "domain-cache-" + identity + ".json"));
                continue;
            }
            catch (FileNotFoundException) { }
            catch (Exception error) when (CacheError(error)) { continue; }
            try
            {
                using var abandoned = ModuleFiles.OpenChecked(orphan, directory: false, deleteAccess: true);
                ModuleFiles.MarkDeleted(abandoned);
            }
            catch (Exception error) when (CacheError(error)) { }
        }
        var entries = new List<PreparedEntry>();
        foreach (string metadataPath in Directory.EnumerateFiles(directory, "domain-cache-*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if ((File.GetAttributes(metadataPath) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var metadata = ReadMetadata(metadataPath);
                if (metadata?["categories"] is not JsonArray values)
                    continue;
                string[] categories = BaseDomainSelection.CanonicalCategories(values.Select(value => value?.GetValue<string>() ?? throw new InvalidDataException("Некорректная категория кэша.")));
                if (categories.Length == 0 || !MatchesSelection(metadata, categories) || metadataPath != MetaPath(directory, categories))
                    continue;
                if (metadataPath.Equals(keep, StringComparison.OrdinalIgnoreCase))
                    continue;
                int slot = Slot(metadata);
                string path = PayloadPath(directory, categories, slot);
                string alternate = PayloadPath(directory, categories, 1 - slot);
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    File.Exists(alternate) && (File.GetAttributes(alternate) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var file = new FileInfo(path);
                DateTimeOffset.TryParse(metadata["fetched"]?.ToString(), out var accessed);
                lock (cacheGate)
                    if (accesses.TryGetValue(path, out var recent))
                        accessed = recent;
                entries.Add(new(path, alternate, metadataPath,
                    file.Length + (new FileInfo(alternate) is { Exists: true } other ? other.Length : 0), accessed));
            }
            catch (Exception error) when (CacheError(error)) { }
        }
        long bytes = entries.Sum(entry => entry.Size) + incomingBytes;
        int count = entries.Count + 1;
        foreach (var entry in entries.OrderBy(entry => entry.Accessed))
        {
            if (count <= MaximumPreparedSelections && bytes <= MaximumCacheBytes)
                break;
            if (entry.Path.Equals(protectedPath, StringComparison.OrdinalIgnoreCase) || entry.Alternate.Equals(protectedPath, StringComparison.OrdinalIgnoreCase))
                continue;
            File.Delete(entry.Alternate);
            File.Delete(entry.MetadataPath);
            File.Delete(entry.Path);
            bytes -= entry.Size;
            count--;
            lock (cacheGate)
            {
                ForgetCoverage(entry.Path);
                accesses.Remove(entry.Path);
            }
        }
        if (count > MaximumPreparedSelections || bytes > MaximumCacheBytes)
            throw new IOException("Не удалось освободить место в кэше доменных правил.");
    }
}
