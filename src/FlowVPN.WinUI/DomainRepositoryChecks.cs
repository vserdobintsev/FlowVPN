using System.Text;
using System.Text.Json.Nodes;

namespace FlowVPN;

internal static class DomainRepositoryChecks
{
    sealed class CancelOnApply(CancellationTokenSource cancel) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            if (value.Stage == TransferStage.Applying)
                cancel.Cancel();
        }
    }
    public static async Task Run(Action<bool, string> check)
    {
        CheckWindowedArchive(check);
        CheckCompactRules(check);
        var fixtureDirectory = Directory.CreateTempSubdirectory("FlowVPN-domain-cache-");
        string fixture = fixtureDirectory.FullName;
        string rules = Path.Combine(fixture, "rules"), run = Path.Combine(fixture, "run"), archive = Path.Combine(fixture, "geosite.dat");
        int compilations = 0;
        DateTime? lastCandidateStamp = null;
        Task Compile(string input, string output, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            check(DomainCoverage.FromRuleSet(JsonNode.Parse(File.ReadAllBytes(input))).Count > 0, "Prepared cache validation receives a real, nonempty rule set");
            lastCandidateStamp = File.GetLastWriteTimeUtc(input);
            compilations++;
            return File.WriteAllTextAsync(output, "synthetic compiled fixture", token);
        }
        Task<bool> Prepare(string[] categories, CancellationToken token = default) => DomainRepository.Prepare(categories, archive, rules, run, Compile, token);
        string PathFor(params string[] categories) => DomainRepository.RulePath(rules, BaseDomainSelection.CanonicalCategories(categories));
        async Task Reject(Func<Task> action, string label)
        {
            bool rejected = false;
            try
            {
                await action();
            }
            catch (Exception error) when (error is InvalidDataException or OperationCanceledException or IOException or UnauthorizedAccessException) { rejected = true; }
            check(rejected, label);
        }
        try
        {
            Directory.CreateDirectory(rules);
            Directory.CreateDirectory(run);
            string abandoned = Path.Combine(rules, "preparing-" + Guid.NewGuid().ToString("N") + ".json");
            string freshCandidate = Path.Combine(rules, "preparing-" + Guid.NewGuid().ToString("N") + ".json");
            await File.WriteAllTextAsync(abandoned, "interrupted candidate");
            await File.WriteAllTextAsync(freshCandidate, "recent candidate");
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
            byte[] original = Fixture(("ru-blocked", "alpha.example"), ("youtube", "video.example"), ("discord", "chat.example"));
            await File.WriteAllBytesAsync(archive, original);
            check(await Prepare(["ru-blocked"]), "First category preparation produces a usable cache");
            check(!File.Exists(abandoned) && File.Exists(freshCandidate), "Preparing a selection removes abandoned candidates but preserves recent work");
            File.Delete(freshCandidate);
            check(await DomainRepository.ValidSavedSelection(rules, ["ru-blocked"], default) &&
                !await DomainRepository.ValidSavedSelection(rules, ["youtube"], default),
                "Offline fallback requires the verified payload for the exact selected categories");
            string a = PathFor("ru-blocked"), metaA = DomainRepository.MetaPath(rules, ["ru-blocked"]);
            check(File.GetLastWriteTimeUtc(a) == lastCandidateStamp && Directory.GetFiles(rules, "preparing-*").Length == 0,
                "Successful publication preserves the compiled candidate's last-write timestamp");
            using (File.Open(a, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                check(DomainRepository.Description(rules, ["ru-blocked"]).Contains("правила: 1"),
                    "The base settings page displays the prepared count while the payload is locked");
                bool needsRead = false;
                try
                {
                    DomainRepository.CurrentAt(rules, ["ru-blocked"]);
                }
                catch (InvalidDataException) { needsRead = true; }
                check(needsRead, "Preparation and the settings summary leave the full coverage index unloaded");
            }
            byte[] savedA = File.ReadAllBytes(a), savedMetadataA = File.ReadAllBytes(metaA);
            DateTime at = DateTime.UtcNow.AddDays(-2);
            File.SetLastWriteTimeUtc(a, at);
            File.SetLastWriteTimeUtc(metaA, at);
            var coverageA = DomainRepository.CurrentAt(rules, ["ru-blocked"]);
            if (DomainRepository.CacheCoverage)
                check(coverageA != null && ReferenceEquals(coverageA, DomainRepository.CurrentAt(rules, ["ru-blocked"])),
                    "Reopening the same verified publication reuses its editor index");
            async Task RejectReaders(string scenario)
            {
                await Reject(() => Task.FromResult(DomainRepository.ReadForPlan(rules, ["ru-blocked"], default)), "Connection refuses " + scenario);
                await Reject(() => Task.FromResult(DomainRepository.CurrentAt(rules, ["ru-blocked"])), "Editor refuses " + scenario);
            }
            string inactive = Path.Combine(rules, "domains-ru-blocked.json");
            check(inactive != a, "First publication uses slot one");
            File.WriteAllText(inactive, """{"version":3,"rules":[{"domain_suffix":["inactive.example"]}]}""");
            using (File.Open(metaA, FileMode.Open, FileAccess.Read, FileShare.None))
                await RejectReaders("locked metadata despite a readable old slot");
            File.WriteAllText(metaA, "{");
            await RejectReaders("corrupt metadata despite a readable old slot");
            File.WriteAllBytes(metaA, savedMetadataA);
            File.Delete(inactive);
            File.WriteAllText(a, File.ReadAllText(a).Replace("alpha.example", "bravo.example"));
            File.SetLastWriteTimeUtc(a, at);
            await RejectReaders("a same-size substitution with preserved timestamp and a warm coverage cache");
            File.WriteAllBytes(a, savedA);
            File.SetLastWriteTimeUtc(a, at);
            File.SetLastWriteTimeUtc(metaA, at);
            check(DomainRepository.ReadForPlan(rules, ["ru-blocked"], default).SequenceEqual(savedA), "Verification recovers after the original pair is restored");
            check(await Prepare(["youtube"]), "A second category prepares independently of the first");
            check(!await Prepare(["ru-blocked"]) && compilations == 2, "A to B to A reuses verified prepared rules without compiling again");
            check(File.GetLastWriteTimeUtc(a) == at && File.GetLastWriteTimeUtc(metaA) == at
                && File.ReadAllBytes(a).SequenceEqual(savedA) && File.ReadAllBytes(metaA).SequenceEqual(savedMetadataA), "Returning to a cached category does not rewrite payload or metadata");
            check(ReferenceEquals(coverageA, DomainRepository.CurrentAt(rules, ["ru-blocked"])), "The two-entry coverage cache avoids parsing A again after B");
            DomainRepository.ClearCoverageCache();
            var reloaded = DomainRepository.CurrentAt(rules, ["ru-blocked"]);
            check(reloaded != null && !ReferenceEquals(coverageA, reloaded) && reloaded.Count == coverageA!.Count &&
                File.GetLastWriteTimeUtc(a) == at, "Tray eviction reloads the same saved rules without rewriting the prepared database");

            var oldPrepared = JsonNode.Parse(File.ReadAllBytes(metaA))!.AsObject();
            oldPrepared["fetched"] = DateTimeOffset.UtcNow.AddDays(-2).ToString("O");
            Store.WriteJson(metaA, oldPrepared);
            byte[] oldPreparedBytes = File.ReadAllBytes(metaA);
            DateTime oldPreparedStamp = File.GetLastWriteTimeUtc(metaA);
            string archiveMetadataPath = Path.Combine(rules, "geosite-metadata.json");
            var archiveMetadata = new JsonObject
            {
                ["sha256"] = oldPrepared["sourceSha256"]!.GetValue<string>(),
                ["fetched"] = DateTimeOffset.UtcNow.ToString("O")
            };
            await File.WriteAllBytesAsync(Path.Combine(rules, "geosite.dat"), original);
            Store.WriteJson(archiveMetadataPath, archiveMetadata);
            check(!DomainRepository.Due(rules, ["ru-blocked"]), "An old prepared selection stays current when its matching source archive was recently checked");
            check(!await Prepare(["ru-blocked"]) && !DomainRepository.Due(rules, ["ru-blocked"])
                && File.GetLastWriteTimeUtc(metaA) == oldPreparedStamp && File.ReadAllBytes(metaA).SequenceEqual(oldPreparedBytes),
                "Repeated freshness checks and cache hits do not rewrite old prepared metadata");
            archiveMetadata["fetched"] = DateTimeOffset.UtcNow.AddHours(-7).ToString("O");
            Store.WriteJson(archiveMetadataPath, archiveMetadata);
            check(DomainRepository.Due(rules, ["ru-blocked"]), "A stale source archive makes the prepared selection due for refresh");
            archiveMetadata["fetched"] = DateTimeOffset.UtcNow.ToString("O");
            archiveMetadata["sha256"] = new string('0', 64);
            Store.WriteJson(archiveMetadataPath, archiveMetadata);
            check(DomainRepository.Due(rules, ["ru-blocked"]), "A changed source hash invalidates freshness even when the archive was just checked");
            archiveMetadata["sha256"] = oldPrepared["sourceSha256"]!.GetValue<string>();
            archiveMetadata["fetched"] = "invalid-date";
            Store.WriteJson(archiveMetadataPath, archiveMetadata);
            check(DomainRepository.Due(rules, ["ru-blocked"]), "Invalid source freshness metadata requests a refresh instead of hiding stale data");

            check(await Prepare(["youtube", "ru-blocked"]), "Multiple categories prepare one union");
            string union = PathFor("ru-blocked", "youtube");
            check(DomainRepository.CurrentAt(rules, ["ru-blocked", "youtube"]) is { Count: 2 } merged && merged.Match("alpha.example") != null && merged.Match("video.example") != null,
                "Prepared union contains both selected categories");
            int before = compilations;
            check(!await Prepare(["ru-blocked", "youtube", "ru-blocked"]) && compilations == before
                && union == PathFor("youtube", "ru-blocked"), "Equivalent category order and duplicates share one prepared cache");
            await Prepare(["discord"]);
            before = compilations;
            check(!await Prepare(["youtube", "ru-blocked"]) && compilations == before, "Composite selection A to B to A also avoids compilation");

            byte[] corrupt = (byte[])savedA.Clone();
            corrupt[0] = (byte)'!';
            await File.WriteAllBytesAsync(a, corrupt);
            check(!await DomainRepository.ValidSavedSelection(rules, ["ru-blocked"], default),
                "Offline fallback rejects a saved selection with a mismatched payload hash");
            File.SetLastWriteTimeUtc(a, at);
            before = compilations;
            check(await Prepare(["ru-blocked"]) && compilations == before + 1 && File.ReadAllBytes(PathFor("ru-blocked")).SequenceEqual(savedA),
                "Same-size payload corruption with preserved mtime is hash-detected and repaired");
            a = PathFor("ru-blocked");
            check(DomainRepository.CurrentAt(rules, ["ru-blocked"])?.Match("alpha.example") != null, "Repair replaces any stale in-memory coverage");
            await File.WriteAllTextAsync(metaA, new string(' ', 16385));
            before = compilations;
            check(!await Prepare(["ru-blocked"]) && compilations == before + 1, "Oversized metadata is repaired while unchanged valid rules are retained");
            var malformedMetadata = JsonNode.Parse(File.ReadAllBytes(metaA))!.AsObject();
            malformedMetadata["schemaVersion"] = long.MaxValue;
            await File.WriteAllTextAsync(metaA, malformedMetadata.ToJsonString());
            before = compilations;
            check(!await Prepare(["ru-blocked"]) && compilations == before + 1, "An out-of-range metadata version is a cache miss rather than a blocked update");

            await File.WriteAllBytesAsync(archive, Fixture(("ru-blocked", "changed.example"), ("youtube", "video.example"), ("discord", "chat.example")));
            before = compilations;
            check(await Prepare(["ru-blocked"]) && compilations == before + 1 && DomainRepository.CurrentAt(rules, ["ru-blocked"])?.Match("changed.example") != null,
                "Changed archive identity invalidates an otherwise valid prepared category");
            a = PathFor("ru-blocked");
            await Prepare(["youtube"]);
            check(compilations == before + 2, "An unchanged category payload is revalidated after its source archive changes");

            byte[] committed = File.ReadAllBytes(a), committedMeta = File.ReadAllBytes(metaA);
            await File.WriteAllBytesAsync(archive, original);
            using (File.OpenRead(metaA))
            {
                await Reject(() => Prepare(["ru-blocked"]), "A reader may block the atomic generation pointer switch");
            }
            check(PathFor("ru-blocked") == a && File.ReadAllBytes(a).SequenceEqual(committed) &&
                File.ReadAllBytes(metaA).SequenceEqual(committedMeta) &&
                await DomainRepository.ValidSavedSelection(rules, ["ru-blocked"], default),
                "Failure between staging rules and publishing metadata preserves the complete offline generation");
            using (File.Open(metaA, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Reject(() => Prepare(["ru-blocked"]), "An unreadable generation pointer cannot be guessed when preparing new rules");
            }
            check(File.ReadAllBytes(a).SequenceEqual(committed), "Exclusive metadata access preserves the active payload slot");
            await Reject(() => DomainRepository.Prepare(["ru-blocked"], archive, rules, run,
                (_, _, _) => throw new IOException("Synthetic compiler failure")), "Compile failure is propagated without publishing the candidate");
            check(File.ReadAllBytes(a).SequenceEqual(committed) && File.ReadAllBytes(metaA).SequenceEqual(committedMeta) &&
                Directory.GetFiles(run).Length == 0 && Directory.GetFiles(rules, "preparing-*").Length == 0,
                "Failed preparation preserves previous rules and cleans temporary files");
            await Reject(() => DomainRepository.Prepare(["ru-blocked"], archive, rules, run,
                (input, _, _) => File.WriteAllTextAsync(input, "changed during validation")),
                "Compiler input stays read-only while it is being validated");
            check(File.ReadAllBytes(a).SequenceEqual(committed) && File.ReadAllBytes(metaA).SequenceEqual(committedMeta)
                && Directory.GetFiles(rules, "preparing-*").Length == 0, "A failed compiler input write leaves the published selection intact");
            using var cancelled = new CancellationTokenSource();
            await Reject(() => DomainRepository.Prepare(["ru-blocked"], archive, rules, run,
                (_, _, _) => { cancelled.Cancel(); return Task.CompletedTask; }, cancelled.Token), "Cancellation after compile prevents publication");
            check(File.ReadAllBytes(a).SequenceEqual(committed) && Directory.GetFiles(run).Length == 0 &&
                Directory.GetFiles(rules, "preparing-*").Length == 0, "Cancelled preparation leaves the prior cache intact");
            using var cancelApplying = new CancellationTokenSource();
            await Reject(() => DomainRepository.Prepare(["ru-blocked"], archive, rules, run, Compile,
                cancelApplying.Token, new CancelOnApply(cancelApplying)), "Cancellation at the Applying notification stops publication");
            check(cancelApplying.IsCancellationRequested && File.ReadAllBytes(a).SequenceEqual(committed)
                && File.ReadAllBytes(metaA).SequenceEqual(committedMeta) && Directory.GetFiles(rules, "preparing-*").Length == 0,
                "Canceling at the last progress notification preserves both existing cache files");
            await File.WriteAllBytesAsync(archive, [255, 255, 255]);
            await Reject(() => Prepare(["ru-blocked"]), "A corrupted archive cannot reuse metadata from its previous identity");
            check(File.ReadAllBytes(a).SequenceEqual(committed), "Archive corruption preserves the last prepared rules");
            await File.WriteAllBytesAsync(archive, original);
            await Reject(() => Prepare(["missing"]), "A missing selected category fails rather than silently reducing the union");
            check(!await Prepare([]) && DomainRepository.Current(Array.Empty<string>()) == null && !DomainRepository.Due(Array.Empty<string>()), "No domain categories requires neither source access nor a domain rule file");

            var many = Enumerable.Range(0, 12).Select(index => ($"category-{index}", $"host{index}.example")).ToArray();
            await File.WriteAllBytesAsync(archive, Fixture(many));
            string unrelated = Path.Combine(rules, "user-notes.json");
            await File.WriteAllTextAsync(unrelated, "must remain");
            await Prepare([many[0].Item1]);
            string protectedPath = PathFor(many[0].Item1);
            for (int index = 1; index < many.Length; index++)
                await DomainRepository.Prepare([many[index].Item1], archive, rules, run, Compile, protectedPath: protectedPath);
            check(Directory.GetFiles(rules, "domain-cache-*.json").Length == DomainRepository.MaximumPreparedSelections,
                "Prepared selection cache is bounded to eight entries across repeated choices");
            check(File.Exists(PathFor("category-11")) && File.ReadAllText(unrelated) == "must remain" && Directory.GetFiles(run).Length == 0,
                "Cache pruning preserves the requested output, unrelated files and no compiler scratch data");
            check(File.Exists(protectedPath), "Pruning preserves the prior saved selection until the new settings are committed");
            string updatedPath = PathFor("category-11");
            byte[] previousSnapshot = await File.ReadAllBytesAsync(updatedPath);
            using (var snapshot = new FileStream(updatedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                await File.WriteAllBytesAsync(archive, Fixture(("category-11", "new.example")));
                check(await Prepare(["category-11"]), "A selection can be replaced while a reader holds the old snapshot");
                byte[] oldBytes = new byte[snapshot.Length];
                await snapshot.ReadExactlyAsync(oldBytes);
                check(oldBytes.SequenceEqual(previousSnapshot) && DomainRepository.CurrentAt(rules, ["category-11"])?.Match("new.example") != null &&
                    Directory.GetFiles(rules, "preparing-*").Length == 0, "An active reader sees complete old rules and new readers see the complete replacement");
            }
            string legacyDirectory = Directory.CreateDirectory(Path.Combine(fixture, "version2")).FullName;
            string legacyPath = Path.Combine(legacyDirectory, "domains-category-11.json");
            File.Copy(PathFor("category-11"), legacyPath);
            await Reject(() => Task.FromResult(DomainRepository.ReadForPlan(legacyDirectory, ["category-11"], default)),
                "An unpaired old file cannot become the active selection");
            var singleMetadata = Path.Combine(legacyDirectory, "domains-category-11-metadata.json");
            byte[] single = File.ReadAllBytes(legacyPath);
            Store.WriteJson(singleMetadata, new JsonObject
            {
                ["category"] = "category-11",
                ["bytes"] = single.Length,
                ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(single))
            });
            check(DomainRepository.ReadForPlan(legacyDirectory, ["category-11"], default).SequenceEqual(single)
                && DomainRepository.CurrentAt(legacyDirectory, ["category-11"])?.Match("new.example") != null,
                "A verified legacy pair still works offline before the next refresh");
            File.WriteAllText(DomainRepository.MetaPath(legacyDirectory, ["category-11"]), "{}");
            await Reject(() => Task.FromResult(DomainRepository.ReadForPlan(legacyDirectory, ["category-11"], default)),
                "A broken modern descriptor never falls back to a previous valid legacy pair");
            var legacy = JsonNode.Parse(File.ReadAllBytes(DomainRepository.MetaPath(rules, ["category-11"])))!.AsObject();
            legacy["schemaVersion"] = 2;
            legacy.Remove("slot");
            Store.WriteJson(DomainRepository.MetaPath(legacyDirectory, ["category-11"]), legacy);
            check(await DomainRepository.ValidSavedSelection(legacyDirectory, ["category-11"], default) &&
                DomainRepository.ReadForPlan(legacyDirectory, ["category-11"], default).SequenceEqual(single) &&
                DomainRepository.RulePath(legacyDirectory, ["category-11"]) == legacyPath,
                "Existing version 2 installations retain their original offline rules without a migration write");
            await File.WriteAllBytesAsync(archive, Fixture(("category-11", "migration.example")));
            await DomainRepository.Prepare(["category-11"], archive, legacyDirectory, run, Compile);
            check(DomainCoverage.FromUtf8(File.ReadAllBytes(legacyPath), default)?.Match("new.example") != null &&
                DomainRepository.CurrentAt(legacyDirectory, ["category-11"])?.Match("migration.example") != null &&
                await DomainRepository.ValidSavedSelection(legacyDirectory, ["category-11"], default),
                "Refreshing a legacy selection publishes the alternate generation and preserves its previous payload");
        }
        finally { fixtureDirectory.Delete(recursive: true); }
    }

    // Deliberately return short reads. A selected entry is larger than one window and its name comes last.
    sealed class ShortReads(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> destination) => base.Read(destination[..Math.Min(127, destination.Length)]);
    }

    static void CheckCompactRules(Action<bool, string> check)
    {
        var terms = new DomainCoverage.PreparedTerms();
        terms.Add(DomainTermKind.Suffix, "child.parent.example");
        terms.Add(DomainTermKind.Suffix, "other.parent.example");
        terms.Add(DomainTermKind.Suffix, "parent.example");
        terms.Add(DomainTermKind.Exact, "api.child.parent.example");
        terms.Add(DomainTermKind.Exact, "api.other.example");
        terms.Add(DomainTermKind.Keyword, "Other");
        terms.Add(DomainTermKind.Regex, "^mail$");
        using var output = new MemoryStream();
        int count = terms.Write(output, 1024, default);
        var bytes = output.ToArray();
        var (rules, brokerIndex) = BrokerPlanBuilder.ReadDomainRules(bytes, default);
        check(!bytes.Contains((byte)'\n') && rules.Suffix.SequenceEqual(["parent.example"])
            && rules.Domain.SequenceEqual(["api.other.example"]) && rules.Keyword.SequenceEqual(["Other"])
            && rules.Regex.SequenceEqual(["^mail$"]) && count == 4 && brokerIndex.Count == 4,
            "Compact publication preserves route semantics, typed exact hosts and the same count as the broker");
        bool tooLarge = false;
        try
        {
            terms.Write(Stream.Null, bytes.Length - 1, default);
        }
        catch (InvalidDataException) { tooLarge = true; }
        check(tooLarge, "Streaming prepared domain output enforces its byte limit including the closing JSON tokens");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool stopped = false;
        try
        {
            terms.Write(Stream.Null, 1024, canceled.Token);
        }
        catch (OperationCanceledException) { stopped = true; }
        check(stopped, "Canceled compact publication does not emit a replacement rule set");
        foreach (var (kind, value) in new[] { (DomainTermKind.Keyword, new string('x', 1025)),
            (DomainTermKind.Regex, new string('x', 4097)), (DomainTermKind.Keyword, "line\nbreak") })
        {
            bool rejected = false;
            try
            {
                terms.Add(kind, value);
            }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "Preparation rejects expressions the broker cannot accept");
        }
    }

    static void CheckWindowedArchive(Action<bool, string> check)
    {
        using var root = new MemoryStream();
        using var entry = new MemoryStream();
        using var domain = new MemoryStream();
        string keyword = new('я', 16000);
        Field(domain, 18, Encoding.UTF8.GetBytes(keyword));
        Field(entry, 26, new byte[63000]); // Unknown field; string crosses the first window.
        Field(entry, 18, domain.ToArray());
        Field(entry, 18, domain.ToArray()); // Preserve the original deduplication rules.
        Field(entry, 10, Encoding.UTF8.GetBytes("window"));
        Field(root, 10, entry.ToArray());
        root.Write(Fixture(("other", "other.example")));
        byte[] bytes = root.ToArray();
        var memory = GeoSiteReader.ReadMany(bytes, ["window"]);
        using var input = new ShortReads(bytes);
        input.Position = input.Length; // The production handle has just been hashed.
        var streamed = GeoSiteReader.ReadMany(input, ["window"]);
        check(memory.Selected.Count == 1 && memory.Selected[0].Value == keyword &&
            streamed.Categories.SequenceEqual(memory.Categories) && streamed.Selected.SequenceEqual(memory.Selected),
            "The windowed parser preserves category order, selected terms and UTF-8 across short reads and late entry names");
        bool truncated = false;
        using var incomplete = new ShortReads(bytes[..^1]);
        try
        {
            GeoSiteReader.ReadMany(incomplete, ["window"]);
        }
        catch (InvalidDataException) { truncated = true; }
        check(truncated, "The windowed parser rejects a truncated final field");
        bool cancelled = false;
        try
        {
            GeoSiteReader.ReadMany(input, ["window"], new CancellationToken(true));
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "The windowed parser observes cancellation on the hashed input handle");
    }

    // Minimal genuine GeoSite protobuf fixture: entries contain one suffix each.
    internal static byte[] Fixture(params (string Category, string Domain)[] categories)
    {
        using var file = new MemoryStream();
        foreach (var (category, value) in categories)
        {
            using var domain = new MemoryStream();
            domain.WriteByte(8);
            domain.WriteByte(2);
            Field(domain, 18, Encoding.UTF8.GetBytes(value));
            using var entry = new MemoryStream();
            Field(entry, 10, Encoding.UTF8.GetBytes(category));
            Field(entry, 18, domain.ToArray());
            Field(file, 10, entry.ToArray());
        }
        return file.ToArray();
    }
    static void Field(Stream destination, byte tag, byte[] bytes)
    {
        destination.WriteByte(tag);
        uint size = (uint)bytes.Length;
        while (size >= 128)
        {
            destination.WriteByte((byte)(size | 128));
            size >>= 7;
        }
        destination.WriteByte((byte)size);
        destination.Write(bytes);
    }
}
