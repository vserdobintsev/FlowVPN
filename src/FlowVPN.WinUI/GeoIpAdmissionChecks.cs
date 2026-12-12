using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace FlowVPN;

internal static class GeoIpAdmissionChecks
{
    sealed class Feed(byte[] binary) : HttpMessageHandler
    {
        public string Revision { get; set; } = new('a', 40);
        public byte[] Binary { get; set; } = binary;
        public bool InterruptNext { get; set; }
        public long? LastOffset { get; private set; }
        public int Downloads
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri?.AbsolutePath.Contains("/git/trees/", StringComparison.Ordinal) == true)
            {
                using var blob = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                blob.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {Binary.Length}\0")));
                blob.AppendData(Binary);
                string id = Convert.ToHexString(blob.GetHashAndReset()).ToLowerInvariant();
                response.Content = new StringContent(new JsonObject { ["truncated"] = false, ["tree"] = new JsonArray(
                    new JsonObject { ["path"] = "ru-blocked.srs", ["type"] = "blob", ["mode"] = "100644", ["sha"] = id, ["size"] = Binary.Length }) }.ToJsonString());
            }
            else if (request.RequestUri?.Host == "api.github.com")
                response.Content = new StringContent(new JsonObject { ["sha"] = Revision }.ToJsonString(), Encoding.UTF8, "application/json");
            else if (request.RequestUri?.AbsolutePath.EndsWith("/srs/ru-blocked.srs", StringComparison.Ordinal) == true)
            {
                Downloads++;
                LastOffset = request.Headers.Range?.Ranges.Single().From;
                if (InterruptNext)
                {
                    InterruptNext = false;
                    response.Content = new ByteArrayContent(Binary[..(Binary.Length / 2)]);
                    response.Content.Headers.ContentLength = Binary.Length;
                }
                else if (LastOffset is long start)
                {
                    response.StatusCode = HttpStatusCode.PartialContent;
                    response.Content = new ByteArrayContent(Binary[(int)start..]);
                    response.Content.Headers.ContentRange = new(start, Binary.Length - 1, Binary.Length);
                }
                else response.Content = new ByteArrayContent(Binary);
            }
            else
                throw new InvalidOperationException("Unexpected GeoIP fixture request");
            return Task.FromResult(response);
        }
    }

    // Called from the isolated release-check root with a working one-CIDR fixture.
    internal static async Task Run(Action<bool, string> check)
    {
        byte[] good = await File.ReadAllBytesAsync(RuleRepository.CachePath);
        var original = File.Exists(RuleRepository.MetaPath) ? await File.ReadAllBytesAsync(RuleRepository.MetaPath) : null;
        string source = Path.Combine(Store.Run, "admission-" + Guid.NewGuid().ToString("N") + ".json");
        string compiled = source + ".srs";
        var feed = new Feed(good);
        using var client = new HttpClient(feed);
        try
        {
            Store.WriteJson(RuleRepository.MetaPath, new JsonObject
            {
                ["revision"] = feed.Revision,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(good))
            });
            check(!await RuleRepository.Update(client) && feed.Downloads == 0 && RuleRepository.Metadata()?["admission"] != null,
                "A compatible legacy GeoIP cache is validated and reused without downloading the asset");
            byte[] prior = await File.ReadAllBytesAsync(RuleRepository.MetaPath);
            feed.Revision = new('b', 40);
            await File.WriteAllTextAsync(source, """{"version":3,"rules":[{"ip_cidr":"198.51.100.0/24"}]}""");
            await CoreCli.Run("rule-set", "compile", source, "-o", compiled);
            feed.Binary = await File.ReadAllBytesAsync(compiled);
            check(!good.SequenceEqual(feed.Binary), "GeoIP update fixture differs from the installed snapshot");
            bool rejected = false;
            try
            {
                await RuleRepository.UpdateCore(client, default, null, decodedLimit: 8);
            }
            catch (InvalidDataException) { rejected = true; }
            check(rejected && feed.Downloads == 1 &&
                (await File.ReadAllBytesAsync(RuleRepository.MetaPath)).SequenceEqual(prior) &&
                (await File.ReadAllBytesAsync(RuleRepository.CachePath)).SequenceEqual(good) &&
                !Directory.EnumerateFiles(Store.Run, "geoip-*.json").Any(),
                "Refresh rejects a candidate over the decoded-size budget before replacing the working cache or metadata");
            bool blocked = false;
            using (var lockMetadata = new FileStream(RuleRepository.MetaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    await RuleRepository.Update(client);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { blocked = true; }
            }
            check(blocked && (await File.ReadAllBytesAsync(RuleRepository.CachePath)).SequenceEqual(good) &&
                (await File.ReadAllBytesAsync(RuleRepository.MetaPath)).SequenceEqual(prior),
                "Failure to publish GeoIP metadata restores the working rule bytes");
            feed.InterruptNext = true;
            check(await RuleRepository.Update(client) && feed.LastOffset == feed.Binary.Length / 2 && RuleRepository.Metadata()?["revision"]?.ToString() == feed.Revision &&
                await RuleRepository.ValidCache(RuleRepository.Metadata()!) &&
                (await File.ReadAllBytesAsync(RuleRepository.CachePath)).SequenceEqual(feed.Binary),
                "An interrupted candidate resumes at its exact offset, passes Git blob and decoder checks, and can be reused");
            await CheckCrashRecovery(good, feed.Binary, prior, await File.ReadAllBytesAsync(RuleRepository.MetaPath), check);
        }
        finally
        {
            File.Delete(source);
            File.Delete(compiled);
            Store.Atomic(RuleRepository.CachePath, good);
            if (original == null)
                File.Delete(RuleRepository.MetaPath);
            else
                Store.Atomic(RuleRepository.MetaPath, original);
        }
    }

    static async Task CheckCrashRecovery(byte[] oldData, byte[] nextData, byte[] oldMetadata, byte[] nextMetadata,
        Action<bool, string> check)
    {
        string? previousDirectory = Store.DataDirectory;
        var sandbox = Directory.CreateTempSubdirectory("FlowVPN-GeoIP-recovery-");
        try
        {
            Store.DataDirectory = sandbox.FullName;
            Directory.CreateDirectory(Store.Rules);
            Directory.CreateDirectory(Store.Run);
            string payload = RuleRepository.CachePath, descriptor = RuleRepository.MetaPath;
            string pending = payload + ".pending", backup = payload + ".previous";
            string legacy = payload + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string unrelated = Path.Combine(Store.Rules, "notes.bak");
            File.WriteAllText(unrelated, "preserve");
            var source = new VpnSource();
            var profile = new VpnProfile { SourceId = source.Id };
            var settings = new Settings { BaseRulesEnabled = true, BaseDomainCategory = "none", Sources = [source] };
            string[] oldCidrs = await GeoIpRules.Prepare(oldData, default);
            bool Clean() => Directory.GetFiles(Store.Rules).Length == 3 && File.Exists(unrelated);

            // The first iteration emulates the release with UUID backups. Repeat twice
            // with the current names to catch accumulation of abandoned generations.
            foreach (string journal in new[] { legacy, pending, pending })
            {
                Store.Atomic(descriptor, oldMetadata);
                Store.Atomic(payload, nextData);
                Store.Atomic(journal == legacy ? journal + ".bak" : backup, oldData);
                Store.Atomic(journal + ".json", nextMetadata);
                var plan = await BrokerPlanBuilder.Create(settings, profile);
                check(plan.IpCidrs.SequenceEqual(oldCidrs) && await BaseRulePreparation.ValidSavedRules(BaseDomainSelection.From(settings), default) &&
                    File.ReadAllBytes(payload).SequenceEqual(oldData) && File.ReadAllBytes(descriptor).SequenceEqual(oldMetadata) && Clean(),
                    "An offline broker plan recovers the committed GeoIP generation and cleans its " + (journal == legacy ? "legacy" : "fixed") + " journal");
            }
            Store.Atomic(payload, nextData);
            Store.Atomic(backup, oldData);
            Store.Atomic(pending + ".json", nextMetadata);
            using (File.Open(descriptor, FileMode.Open, FileAccess.Read, FileShare.None))
                check(!await BaseRulePreparation.ValidSavedRules(BaseDomainSelection.From(settings), default) && File.Exists(backup),
                    "A locked GeoIP descriptor reports no available offline generation and preserves the recovery copy");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                bool stopped = false;
                try { await BaseRulePreparation.ValidSavedRules(BaseDomainSelection.From(settings), cancelled.Token); }
                catch (OperationCanceledException) { stopped = true; }
                check(stopped && File.Exists(backup), "Cancellation during GeoIP recovery preserves its journal");
            }
            check((await GeoIpPublication.ReadForPlan(default)).SequenceEqual(oldData) && Clean(),
                "Recovery retries after the metadata lock is released");
            // The final descriptor already committed. A stale backup is cleanup, not a rollback.
            Store.Atomic(descriptor, nextMetadata);
            Store.Atomic(payload, nextData);
            Store.Atomic(backup, oldData);
            check((await GeoIpPublication.ReadForPlan(default)).SequenceEqual(nextData) && Clean(),
                "Cleanup after a committed GeoIP refresh retains the new generation");

            File.Delete(payload);
            File.Delete(descriptor);
            Store.Atomic(pending, nextData);
            Store.Atomic(pending + ".json", nextMetadata);
            check(await BaseRulePreparation.ValidSavedRules(BaseDomainSelection.From(settings), default) && File.ReadAllBytes(payload).SequenceEqual(nextData) && Clean(),
                "An interrupted first installation can finish the verified candidate offline");
            Store.Atomic(descriptor, oldMetadata);
            Store.Atomic(backup, [0, 1, 2]);
            bool rejected = false;
            try { await BrokerPlanBuilder.Create(settings, profile); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected && Clean(), "An unrelated backup or payload cannot enter a broker plan under the committed GeoIP hash");
            Store.Atomic(descriptor, "{}"u8.ToArray());
            rejected = false;
            try { await BrokerPlanBuilder.Create(settings, profile); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected && !await BaseRulePreparation.ValidSavedRules(BaseDomainSelection.From(settings), default),
                "Unreadable GeoIP metadata cannot approve an offline connection");
            var feed = new Feed(nextData) { Revision = new('f', 40) };
            using var client = new HttpClient(feed);
            check(await RuleRepository.Update(client) && (await GeoIpPublication.ReadForPlan(default)).SequenceEqual(nextData) && Clean(),
                "A subsequent online refresh repairs an unavailable GeoIP generation without accumulating backups");
        }
        finally { Store.DataDirectory = previousDirectory; sandbox.Delete(recursive: true); }
    }
}
