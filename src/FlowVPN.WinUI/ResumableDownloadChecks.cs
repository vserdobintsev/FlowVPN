using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FlowVPN;

internal static class ResumableDownloadChecks
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateHardLink(string name, string existing, IntPtr reserved);
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }
    sealed class Observer(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
    sealed class PendingRevision(string revision) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Continue.Task.WaitAsync(token);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"sha\":\"" + revision + "\"}")
            };
        }
    }
    static HttpResponseMessage Response(byte[] bytes, long declared, long? offset = null)
    {
        var response = new HttpResponseMessage(offset == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes)
        };
        response.Content.Headers.ContentLength = declared;
        if (offset != null)
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset.Value, offset.Value + declared - 1, 100);
        return response;
    }
    static async Task CheckRuleRequests(Action<bool, string> check)
    {
        const string url = "https://example.test/revision";
        int calls = 0;
        using var client = new HttpClient(new Handler(_ => ++calls switch
        {
            1 => new(HttpStatusCode.ServiceUnavailable),
            2 => Response([1], 2),
            _ => Response([1, 2], 2)
        }));
        var data = await BoundedHttp.DownloadRule(client, url, 2, default, null, "Revision");
        check(calls == 3 && data.SequenceEqual(new byte[] { 1, 2 }), "Metadata retries transient HTTP failures and truncated responses within its own budget");
        calls = 0;
        using var gone = new HttpClient(new Handler(_ => { calls++; return new(HttpStatusCode.NotFound); }));
        try
        {
            await BoundedHttp.DownloadRule(gone, url, 2, default, null, "Digest");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { }
        check(calls == 1, "A missing checksum does not cause repeated requests");
        calls = 0;
        using var cancel = new CancellationTokenSource();
        using var busy = new HttpClient(new Handler(_ =>
        {
            calls++;
            cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
            return new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new(TimeSpan.FromMinutes(1)) }
            };
        }));
        bool canceled = false;
        try
        {
            await BoundedHttp.DownloadRule(busy, url, 2, cancel.Token, null, "Revision");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { canceled = true; }
        check(canceled && calls == 1, "User cancellation interrupts metadata Retry-After without issuing another request");
    }

    public static async Task Run(Action<bool, string> check)
    {
        await CheckRuleRequests(check);
        var directory = Directory.CreateTempSubdirectory("FlowVPN-resume-checks-");
        byte[] bytes = [.. Enumerable.Range(0, 100).Select(i => (byte)i)];
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        Task<byte[]> Download(HttpClient client, string name, CancellationToken token = default, IProgress<TransferProgress>? progress = null) =>
            ResumableDownload.Download(client, "https://example.test/data", hash, 100, Path.Combine(directory.FullName, name), token, progress, exactBytes: 100);
        try
        {
            await CheckGeoSitePublication(directory.FullName, check);
            await CheckIndependentTransfers(directory.FullName, bytes, hash, check);
            await CheckReservedQuota(directory.FullName, bytes, hash, check);
            int requests = 0;
            using (var client = new HttpClient(new Handler(request =>
            {
                requests++;
                if (requests == 1)
                    return Response(bytes[..40], 100);
                check(request.Headers.Range?.Ranges.Single().From == 40, "A truncated artifact is resumed at its actual persisted byte offset");
                return Response(bytes[40..], 60, 40);
            })))
                check((await Download(client, "resume")).SequenceEqual(bytes) && requests == 2, "A valid partial response completes the pinned artifact without restarting");
            requests = 0;
            using (var client = new HttpClient(new Handler(_ => ++requests == 1 ? Response(bytes[..40], 100) : Response(bytes, 100))))
                check((await Download(client, "no-range")).SequenceEqual(bytes) && requests == 2, "A server ignoring Range safely restarts rather than appending duplicate bytes");
            requests = 0;
            using (var client = new HttpClient(new Handler(request =>
            {
                int offset = checked((int)(request.Headers.Range?.Ranges.Single().From ?? 0));
                requests++;
                return Response(bytes[offset..(offset + 20)], 20, offset);
            })))
                check((await Download(client, "capped-ranges")).SequenceEqual(bytes) && requests == 5,
                    "Five valid capped responses complete a download without spending retry attempts");
            requests = 0;
            using (var client = new HttpClient(new Handler(_ =>
            {
                requests++;
                var response = Response(bytes, 100, 0);
                response.Content.Headers.ContentLength = null;
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 19, 100);
                return response;
            })))
            {
                bool rejected = false;
                try
                {
                    await Download(client, "oversized-part");
                }
                catch (InvalidDataException) { rejected = true; }
                check(rejected && requests == 1, "A body exceeding its declared 206 range is rejected even without Content-Length");
            }
            requests = 0;
            using (var cancellation = new CancellationTokenSource())
            using (var client = new HttpClient(new Handler(_ =>
            {
                requests++;
                throw new HttpRequestException("synthetic transient failure");
            })))
            {
                var pending = Download(client, "cancel-retry", cancellation.Token);
                cancellation.Cancel();
                bool canceled = false;
                try
                {
                    await pending;
                }
                catch (OperationCanceledException) { canceled = true; }
                check(canceled && requests == 1, "Cancel during retry backoff prevents a second HTTP request");
            }
            requests = 0;
            using (var client = new HttpClient(new Handler(_ => { requests++; return Response(bytes[..40], 100); })))
            {
                bool rejected = false;
                try
                {
                    await Download(client, "three");
                }
                catch (IOException) { rejected = true; }
                check(rejected && requests == 3, "A failing server without resume support receives exactly three attempts");
            }
            using (var cancellation = new CancellationTokenSource())
            using (var client = new HttpClient(new Handler(_ => Response(bytes[..40], 100))))
            {
                bool canceled = false;
                try
                {
                    await Download(client, "across-calls", cancellation.Token, new Observer(p => { if (p.BytesReceived > 0) cancellation.Cancel(); }));
                }
                catch (OperationCanceledException) { canceled = true; }
                check(canceled && Directory.EnumerateFiles(Path.Combine(directory.FullName, "across-calls"), "*.part").Any(), "User cancellation preserves non-executable partial bytes for another invocation");
            }
            using (var client = new HttpClient(new Handler(request =>
            {
                check(request.Headers.Range?.Ranges.Single().From == 40, "A new download invocation resumes the persisted cache");
                return Response(bytes[40..], 60, 40);
            })))
                check((await Download(client, "across-calls")).SequenceEqual(bytes), "Persisted resume verifies the entire artifact before returning it");
            requests = 0;
            using (var client = new HttpClient(new Handler(_ => ++requests == 1 ? Response(bytes[..40], 100) : Response(bytes[40..], 60, 39))))
            {
                bool rejected = false;
                try
                {
                    await Download(client, "bad-range");
                }
                catch (InvalidDataException) { rejected = true; }
                check(rejected, "A mismatching Content-Range is rejected without joining unrelated bytes");
            }
            using (var client = new HttpClient(new Handler(_ => Response(new byte[100], 100))))
            {
                bool rejected = false;
                try
                {
                    await Download(client, "bad-hash");
                }
                catch (InvalidDataException) { rejected = true; }
                check(rejected && new FileInfo(Directory.GetFiles(Path.Combine(directory.FullName, "bad-hash"), "*.part").Single()).Length == 0,
                    "Hash mismatch clears untrusted partial content and never returns artifact bytes");
            }
            string partial = Directory.GetFiles(Path.Combine(directory.FullName, "three"), "*.part").Single();
            string alias = Path.Combine(directory.FullName, "outside-cache.bin");
            check(CreateHardLink(alias, partial, IntPtr.Zero), "The cache hard-link rejection fixture is created on the local disk");
            using (var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("A linked cache must never trigger a request"))))
            {
                bool rejected = false;
                try
                {
                    await Download(client, "three");
                }
                catch (InvalidDataException) { rejected = true; }
                check(rejected && File.ReadAllBytes(alias).SequenceEqual(bytes[..40]), "A hard-linked partial is rejected before network access or modification");
            }
            string expired = Path.Combine(directory.FullName, "expired");
            Directory.CreateDirectory(expired);
            string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://example.test/data\n" + hash))) + ".part";
            File.WriteAllBytes(Path.Combine(expired, key), bytes[..40]);
            File.SetLastWriteTimeUtc(Path.Combine(expired, key), DateTime.UtcNow.AddDays(-8));
            using (var client = new HttpClient(new Handler(request =>
            {
                check(request.Headers.Range == null, "An expired partial for the current artifact is discarded before downloading");
                return Response(bytes, 100);
            })))
                await Download(client, "expired");
            string complete = Path.Combine(directory.FullName, "complete");
            Directory.CreateDirectory(complete);
            File.WriteAllBytes(Path.Combine(complete, key), bytes);
            using (var cancellation = new CancellationTokenSource())
            using (var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("Verified complete partial must not use HTTP"))))
            {
                bool canceled = false;
                try
                {
                    await Download(client, "complete", cancellation.Token, new Observer(_ => cancellation.Cancel()));
                }
                catch (OperationCanceledException) { canceled = true; }
                check(canceled && File.Exists(Path.Combine(complete, key)) && (await Download(client, "complete")).SequenceEqual(bytes),
                    "Last-moment cancellation keeps verified bytes available for a subsequent offline finish");
            }
            string bounded = Path.Combine(directory.FullName, "bounded");
            Directory.CreateDirectory(bounded);
            for (int index = 0; index < 14; index++)
                File.WriteAllBytes(Path.Combine(bounded, index.ToString("x64") + ".part"), [1]);
            using (var client = new HttpClient(new Handler(_ => Response(bytes, 100))))
                await Download(client, "bounded");
            check(Directory.GetFiles(bounded, "*.part").Length == 7, "Cache pruning leaves seven previous partials and reserves one slot for the active download");
        }
        finally { directory.Delete(true); }
    }

    static async Task CheckIndependentTransfers(string root, byte[] bytes, string hash, Action<bool, string> check)
    {
        string directory = Path.Combine(root, "parallel");
        using var client = new HttpClient(new Handler(_ => Response(bytes, bytes.Length)));
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ResumableDownload.WithVerifiedFile(client, "https://example.test/base", hash, bytes.Length, directory,
            async (_, token) =>
            {
                reading.SetResult();
                await release.Task.WaitAsync(token);
                return true;
            }, default);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var module = await ResumableDownload.Download(client, "https://example.test/module", hash, bytes.Length, directory, timeout.Token);
            check(module.SequenceEqual(bytes) && !first.IsCompleted, "Module download completes while a different verified artifact is in use");
            using var stop = new CancellationTokenSource();
            var same = ResumableDownload.Download(client, "https://example.test/base", hash, bytes.Length, directory, stop.Token);
            stop.Cancel();
            bool cancelled = false;
            try
            {
                await same;
            }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled && Directory.GetFiles(directory, "*.part").Length == 1,
                "An identical transfer waits without disturbing its active partial when cancelled");
        }
        finally { release.TrySetResult(); await first; }
    }

    static async Task CheckReservedQuota(string root, byte[] bytes, string hash, Action<bool, string> check)
    {
        const int reserveBytes = 128 * 1024 * 1024;
        string directory = Path.Combine(root, "quota");
        int requests = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            Interlocked.Increment(ref requests);
            return Response(bytes, bytes.Length);
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Hold(string name, TaskCompletionSource ready) => ResumableDownload.WithVerifiedFile(client,
            "https://example.test/" + name, hash, reserveBytes, directory, async (_, token) =>
            {
                ready.SetResult();
                await finish.Task.WaitAsync(token);
                return true;
            }, timeout.Token);
        var first = Hold("first", firstReady);
        var second = Hold("second", secondReady);
        try
        {
            await Task.WhenAll(firstReady.Task, secondReady.Task).WaitAsync(timeout.Token);
            var third = ResumableDownload.Download(client, "https://example.test/third", hash, reserveBytes, directory, timeout.Token);
            check(Volatile.Read(ref requests) == 2, "Two full-size reservations prevent another HTTP request from overcommitting the partial cache");
            finish.SetResult();
            check((await third).SequenceEqual(bytes) && requests == 3, "Releasing a reservation admits a waiting download");
        }
        finally
        {
            finish.TrySetResult();
            await Task.WhenAll(first, second);
        }
    }

    static async Task CheckGeoSitePublication(string directory, Action<bool, string> check)
    {
        string rules = Path.Combine(directory, "rules"), parts = Path.Combine(directory, "downloads");
        string archive = Path.Combine(rules, "geosite.dat"), metadata = Path.Combine(rules, "geosite-metadata.json");
        string catalog = Path.Combine(rules, "domain-categories.json");
        byte[] original = DomainRepositoryChecks.Fixture(("ru-blocked", "a.example"));
        byte[] replacement = DomainRepositoryChecks.Fixture(("ru-blocked", "b.example"), ("sample", "c.example"));
        int bodyRequests = 0;
        int revision = 1;
        HttpClient Source(byte[] expected, byte[]? payload)
        {
            string sha = Convert.ToHexString(SHA256.HashData(expected));
            string commit = revision.ToString("x40");
            return new HttpClient(new Handler(request =>
            {
                string url = request.RequestUri!.AbsoluteUri;
                if (url == "https://api.github.com/repos/runetfreedom/russia-blocked-geosite/commits/release")
                    return new(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"sha\":\"" + commit + "\"}")
                    };
                string raw = $"https://raw.githubusercontent.com/runetfreedom/russia-blocked-geosite/{commit}/geosite.dat";
                if (url == raw + ".sha256sum")
                    return new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sha)
                    };
                if (url != raw || payload == null)
                    throw new InvalidOperationException("Unexpected GeoSite test request");
                bodyRequests++;
                return Response(payload, payload.Length);
            }));
        }
        async Task Update(byte[] expected, byte[]? payload, CancellationToken token = default, IProgress<TransferProgress>? progress = null)
        {
            using var client = Source(expected, payload);
            await GeoSiteArchive.Update(client, true, rules, parts, token, progress);
        }
        Directory.CreateDirectory(rules);
        File.WriteAllText(catalog, """["orphan"]""");
        check(!DomainCategories.ReadPublished(rules).Any(c => c.Id == "orphan"),
            "An incomplete first publication cannot expose a catalog without its committed descriptor");
        await Update(original, original);
        byte[] originalMetadata = File.ReadAllBytes(metadata), originalCatalog = File.ReadAllBytes(catalog);
        bool PreviousIntact() => File.ReadAllBytes(archive).SequenceEqual(original) && File.ReadAllBytes(metadata).SequenceEqual(originalMetadata)
            && File.ReadAllBytes(catalog).SequenceEqual(originalCatalog) && !Directory.EnumerateFiles(rules, "*.partial").Any();
        check(bodyRequests == 1 && PreviousIntact() && !Directory.EnumerateFiles(parts, "*.part").Any(),
            "A verified streamed archive is published atomically and releases its partial");
        revision++;
        bool rejected = false;
        try
        {
            await Update(replacement, original);
        }
        catch (InvalidDataException) { rejected = true; }
        check(rejected && PreviousIntact(), "A bad network checksum cannot replace the previous GeoSite files");
        byte[] incompleteCatalog = DomainRepositoryChecks.Fixture(("other", "example.test"));
        rejected = false;
        try
        {
            await Update(incompleteCatalog, incompleteCatalog);
        }
        catch (InvalidDataException) { rejected = true; }
        check(rejected && PreviousIntact(), "A valid checksum for an archive missing ru-blocked cannot replace the catalog");
        using (var cancel = new CancellationTokenSource())
        {
            bool cancelled = false;
            try
            {
                await Update(replacement, replacement, cancel.Token, new Observer(p => { if (p.Stage == TransferStage.Applying) cancel.Cancel(); }));
            }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled && PreviousIntact() && Directory.EnumerateFiles(parts, "*.part").Any(p => new FileInfo(p).Length == replacement.Length),
                "Cancellation before publication preserves the old cache and the complete verified partial");
        }
        int requests = bodyRequests;
        using (var reader = File.OpenRead(metadata))
        {
            bool locked = false;
            try
            {
                await Update(replacement, null);
            }
            catch (IOException) { locked = true; }
            check(locked && bodyRequests == requests && PreviousIntact(), "A locked descriptor preserves the previous archive and catalog and the complete verified partial");
            using var offlineSource = new HttpClient(new Handler(_ => throw new HttpRequestException("Offline publication fixture")));
            using var previous = await GeoSiteArchive.OpenUpdated(offlineSource, false, rules, parts, default, null);
            check(previous.Sha256 == Convert.ToHexString(SHA256.HashData(original)), "Offline preparation after a failed publication opens the previous verified generation");
        }
        using (File.OpenRead(archive))
            await Update(replacement, null);
        var committedSlot = GeoSiteArchive.Slot(GeoSiteArchive.Metadata(rules));
        archive = GeoSiteArchive.ArchivePath(rules, committedSlot);
        catalog = GeoSiteArchive.CatalogPath(rules, committedSlot);
        check(bodyRequests == requests && File.ReadAllBytes(archive).SequenceEqual(replacement) && File.ReadAllText(catalog).Contains("sample")
            && File.ReadAllText(metadata).Contains(Convert.ToHexString(SHA256.HashData(replacement))),
            "Retry publishes the complete verified partial, its catalog and matching checksum without fetching the archive again");
        using var pending = new PendingRevision(revision.ToString("x40"));
        using var first = new HttpClient(pending);
        var active = GeoSiteArchive.Update(first, true, rules, parts, default);
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queued = new HttpClient(new Handler(_ => throw new InvalidOperationException("Concurrent archive revision lookup")));
        using var stop = new CancellationTokenSource();
        var waiting = GeoSiteArchive.Update(queued, true, rules, parts, stop.Token);
        stop.Cancel();
        bool stayedQueued = false;
        try
        {
            await waiting;
        }
        catch (OperationCanceledException) { stayedQueued = true; }
        finally { pending.Continue.TrySetResult(); await active; }
        check(stayedQueued && File.ReadAllBytes(archive).SequenceEqual(replacement),
            "Cancelling a second refresh while another caller checks revisions cannot race the published archive or issue HTTP requests");
        byte[] verifiedCatalog = File.ReadAllBytes(catalog);
        File.Delete(catalog);
        await Update(replacement, null);
        check(bodyRequests == requests && File.ReadAllBytes(catalog).SequenceEqual(verifiedCatalog),
            "Force refresh repairs a missing catalog from the verified archive when the remote revision is unchanged");
        File.WriteAllText(catalog, File.ReadAllText(catalog).Replace("sample", "tamper", StringComparison.Ordinal));
        using var offline = new HttpClient(new Handler(_ => throw new InvalidOperationException("Fresh archive repair must be local")));
        await GeoSiteArchive.Update(offline, false, rules, parts, default);
        check(File.ReadAllBytes(catalog).SequenceEqual(verifiedCatalog) && DomainCategories.Read(catalog).Any(c => c.Id == "sample"),
            "Fresh cache repair detects a same-length, same-count catalog substitution without HTTP and restores the picker");
        using (var pinned = await GeoSiteArchive.OpenUpdated(offline, false, rules, parts, default, null))
        {
            Store.Atomic(archive, original);
            pinned.Stream.Position = 0;
            check(pinned.Sha256 == Convert.ToHexString(await SHA256.HashDataAsync(pinned.Stream)) &&
                pinned.Sha256 == Convert.ToHexString(SHA256.HashData(replacement)),
                "Preparation receives the verified archive handle even when its filesystem name is atomically replaced");
        }
        Store.Atomic(archive, replacement);
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(metadata))!.AsObject();
        legacy.Remove("catalogSha256");
        Store.WriteJson(metadata, legacy);
        DateTime preservedStamp = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(catalog, preservedStamp);
        await GeoSiteArchive.Update(offline, false, rules, parts, default);
        check(File.GetLastWriteTimeUtc(catalog) == preservedStamp && File.ReadAllText(metadata).Contains(Convert.ToHexString(SHA256.HashData(verifiedCatalog))),
            "Legacy metadata gains a catalog digest locally without rewriting an already correct index");
        File.WriteAllText(catalog, "[123]");
        check(DomainCategories.Read(catalog).Select(c => c.Id).SequenceEqual(["ru-blocked", "ru-blocked-all"]),
            "A malformed picker catalog displays the two fallback entries until refresh");
        var stale = GeoSiteArchive.Metadata(rules)!;
        stale["fetched"] = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");
        Store.WriteJson(metadata, stale);
        using var offlineRevision = new HttpClient(new Handler(_ => throw new HttpRequestException("Offline revision check")));
        using (var saved = await GeoSiteArchive.OpenUpdated(offlineRevision, false, rules, parts, default, null))
            check(saved.Sha256 == Convert.ToHexString(SHA256.HashData(replacement)) &&
                GeoSiteArchive.Metadata(rules)!["fetched"]!.ToString() == stale["fetched"]!.ToString(),
                "An offline preparation uses the verified stale generation without marking it fresh");
        bool forcedFailed = false;
        try
        {
            await GeoSiteArchive.Update(offlineRevision, true, rules, parts, default);
        }
        catch (HttpRequestException) { forcedFailed = true; }
        check(forcedFailed, "An explicit freshness check still reports the offline failure");
        revision++;
        await Update(original, original);
        int revertedSlot = GeoSiteArchive.Slot(GeoSiteArchive.Metadata(rules));
        check(revertedSlot == 1 - committedSlot && File.ReadAllBytes(GeoSiteArchive.ArchivePath(rules, revertedSlot)).SequenceEqual(original)
            && !File.ReadAllText(GeoSiteArchive.CatalogPath(rules, revertedSlot)).Contains("sample"),
            "A subsequent refresh reuses the inactive slot and publishes the matching catalog");
    }
}
