using System.Text.Json;

namespace FlowVPN;

internal static class AuditChecks
{
    public static void Run(Action<bool, string> check)
    {
        var rule = AppRule.File(@"E:\App\engine.exe", "Engine");
        rule.GroupId = "preset:old";
        var replacement = AppRule.File(rule.Path, "Extension");
        replacement.GroupId = "preset:new";
        replacement.GroupName = "Extension · Host";
        replacement.ScopeNote = "Exact engine only";
        List<DetectedPreset> catalog = [new(new() { Id = "new", LegacyGroupIds = ["preset:old"] }, [new(replacement, replacement.Path)])];
        string saved = JsonSerializer.Serialize(rule);
        var group = ApplicationGroups.Create([rule], catalog);
        check(JsonSerializer.Serialize(rule) == saved && ReferenceEquals(group.Single().Rules.Single(), rule), "Rendering groups does not mutate rules and preserves identity for removal");
        check(CatalogRuleMigration.Apply([rule], catalog) && !CatalogRuleMigration.Apply([rule], catalog), "Catalogue metadata migration is explicit and idempotent");
        check(rule.Pattern == replacement.Pattern && rule.Path == replacement.Path, "Catalogue migration preserves saved network scope");
        var one = new VpnProfile();
        var two = new VpnProfile();
        ApplicationGroups.Add(one, [rule]);
        ApplicationGroups.Add(two, [rule]);
        one.Apps[0].Name = "Edited";
        check(two.Apps[0].Name == rule.Name && !ReferenceEquals(one.Apps[0], two.Apps[0]), "Adding a preset gives each profile its own independent rule objects");
        var repeated = rule.Copy();
        repeated.Pattern = repeated.Pattern.ToUpperInvariant();
        repeated.GroupName = "Updated group";
        ApplicationGroups.Add(two, [rule, repeated, repeated]);
        check(two.Apps.Count == 1 && two.Apps[0].GroupName == "Updated group", "Rule merge deduplicates case-insensitively across existing and incoming batches while updating metadata");
        string pipeName = "FlowVPN.Broker." + new string('A', 64), nonce = new('B', 64);
        var start = BrokerClient.CreateStartInfo(pipeName, nonce, 42);
        check(start.FileName == Path.Combine(AppContext.BaseDirectory, "FlowVPN.exe") && start.WorkingDirectory == AppContext.BaseDirectory &&
            start.ArgumentList.SequenceEqual(new[] { "--broker", pipeName, nonce, "42" }) && start.Verb == "runas",
            "Elevation targets only the bundled broker with structured session arguments");
        string directory = Path.Combine(Store.Run, "atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "state.dat");
            Store.Atomic(path, [1, 2, 3]);
            Store.Atomic(path, [4, 5]);
            check(File.ReadAllBytes(path).SequenceEqual(new byte[] { 4, 5 }) && Directory.GetFiles(directory).Length == 1, "Atomic replacement leaves only the complete final file");
            string blocked = Path.Combine(directory, "directory");
            Directory.CreateDirectory(blocked);
            bool failed = false;
            try
            {
                Store.Atomic(blocked, [6]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
            check(failed && Directory.Exists(blocked) && Directory.GetFiles(directory).Length == 1, "Failed atomic replacement cleans its own temporary file and preserves the destination");
        }
        finally { Directory.Delete(directory, true); }
        CheckSettingsDuringTunnel(check);
        using var oldSession = new CancellationTokenSource();
        using var newSession = new CancellationTokenSource();
        string? failure = null;
        check(!VpnEngine.FailSession(newSession, oldSession.Token, "late", ref failure) && !newSession.IsCancellationRequested && failure == null,
            "A delayed terminal heartbeat cannot cancel or mark a newer VPN session as failed");
        check(VpnEngine.FailSession(newSession, newSession.Token, "lost", ref failure) && newSession.IsCancellationRequested && failure == "lost" &&
            !VpnEngine.FailSession(newSession, newSession.Token, "second", ref failure) && failure == "lost",
            "Only the current session is canceled and its initial failure reason survives duplicate callbacks");
        check(VpnConnectivity.Assess(true, true, true) == VpnHealth.Online, "A successful tunnel probe reports online");
        check(VpnConnectivity.Assess(true, true, false) == VpnHealth.Unreachable, "A living core with a failed probe does not report online");
        check(VpnConnectivity.Assess(false, true, false) == VpnHealth.NoNetwork, "Missing physical network has a separate state");
        check(VpnConnectivity.Assess(true, false, true) == VpnHealth.NetworkChanged, "Changed uplink requires reconnection even after a previous success");
        check(VpnConnectivity.ParseAddress("203.0.113.10\n") == "203.0.113.10" && VpnConnectivity.ParseAddress("fl=123\nip=2001:db8::1\n") == "2001:db8::1", "Connectivity responses accept both independent endpoints and IPv6");
        check(VpnConnectivity.ParseAddress("<html>error</html>") == null, "HTTP success without an IP is not a successful VPN probe");
        check(new[] { "503", "ip=1.2", "010.0.0.1", "[::1]", "ip=fe80::1%2" }.All(value => VpnConnectivity.ParseAddress(value) == null),
            "Connectivity requires an unambiguous IP literal from plain and trace endpoints");
        using var handler = new ProbeHandler();
        using var client = new HttpClient(handler);
        string? ip = VpnConnectivity.Probe(client, CancellationToken.None).GetAwaiter().GetResult();
        check(ip == "203.0.113.20" && handler.Requests == 2, "Tunnel probe falls back to an independent endpoint when the first fails");
        using var oversized = new ProbeHandler(new string('x', 8193));
        using var oversizedClient = new HttpClient(oversized);
        check(VpnConnectivity.Probe(oversizedClient, default).GetAwaiter().GetResult() == ip && oversized.Requests == 2,
            "An oversized successful response does not skip the remaining connectivity endpoint");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool cancelledProbe = false;
        try
        {
            VpnConnectivity.Probe(client, cancelled.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { cancelledProbe = true; }
        check(cancelledProbe, "Stopping a VPN session cancels its connectivity probe");
        check(RuleRepository.Describe(new System.Text.Json.Nodes.JsonObject { ["revision"] = "abc", ["fetched"] = "corrupt" }).Contains("неизвестно"), "Incomplete blocklist metadata does not break application startup");
    }

    static void CheckSettingsDuringTunnel(Action<bool, string> check)
    {
        string? originalDirectory = Store.DataDirectory;
        string directory = Path.Combine(Store.Run, "settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Store.DataDirectory = directory;
            var profile = new VpnProfile { Domains = ["old.example"] };
            var settings = new Settings { Profiles = [profile] };
            byte[] previous = Native.Protect(JsonSerializer.SerializeToUtf8Bytes(settings, Store.JsonOptions));
            string legacy = Path.Combine(directory, "settings.dat");
            File.WriteAllBytes(legacy, previous);
            Store.Init();
            check(!File.Exists(legacy) && File.ReadAllBytes(Store.SettingsPath).SequenceEqual(previous) &&
                Store.Load().Profiles.Single().Id == profile.Id, "Upgrade moves the existing encrypted settings without changing their contents");

            using var lease = ModuleFiles.Open(Path.Combine(directory, "modules", "outline-transport", "fixture"), true);
            using (var snapshot = Store.OpenSettings())
            {
                Store.SaveDomains(settings, profile, ["new.example"]);
                byte[] bytes = new byte[checked((int)snapshot.Length)];
                snapshot.ReadExactly(bytes);
                check(bytes.SequenceEqual(previous) && Store.Load().Profiles.Single().Domains.SequenceEqual(["new.example"]),
                    "Saving domains with the real module directory lease and an open reader preserves both snapshots");
            }
            UpdateTransport.BackupSettings("1.5.3.0");
            string backup = Directory.GetFiles(Path.Combine(directory, "updates", "settings-backups"), "*.dat").Single();
            check(File.ReadAllBytes(backup).SequenceEqual(File.ReadAllBytes(Store.SettingsPath)), "Update backup contains the current encrypted settings during an active module lease");
            string backupFolder = Path.GetDirectoryName(backup)!;
            string unrelated = Path.Combine(backupFolder, "my-settings.dat");
            string abandoned = backup + ".tmp";
            File.WriteAllBytes(unrelated, [13]);
            File.WriteAllBytes(abandoned, [1]);
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(backup, DateTime.UtcNow.AddDays(-1));
            using (var retained = File.OpenRead(backup))
                for (int i = 0; i < 3; i++)
                    UpdateTransport.BackupSettings("1.5.3.0");
            UpdateTransport.BackupSettings("1.5.3.0");
            check(File.Exists(unrelated) && !File.Exists(backup) && !File.Exists(abandoned) && Directory.GetFiles(backupFolder, "*.dat").Length == 4,
                "Backup retention ignores unrelated DAT files, tolerates locked old backups and retries cleanup after release");
            using (var blocked = new FileStream(Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool failed = false;
                try
                {
                    Store.SaveDomains(settings, profile, ["retry.example"]);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
                check(failed && profile.Domains.SequenceEqual(["new.example"]) && Store.Load().Profiles.Single().Domains.SequenceEqual(["new.example"]),
                    "A failed domain save rolls back the profile and keeps the previous settings on disk");
            }
            Store.SaveDomains(settings, profile, ["retry.example"]);
            check(Store.Load().Profiles.Single().Domains.SequenceEqual(["retry.example"]), "Retrying the domain save succeeds after an external lock is released");
            CheckLibraryEdits(settings, profile, check);
        }
        finally
        {
            Store.DataDirectory = originalDirectory;
            Directory.Delete(directory, true);
        }
    }

    static void CheckLibraryEdits(Settings settings, VpnProfile profile, Action<bool, string> check)
    {
        var other = new VpnProfile();
        var first = new VpnSource { Name = "First", ConnectionJson = "first" };
        var second = new VpnSource { Name = "Second", ConnectionJson = "second" };
        settings.Sources = [first, second];
        settings.Profiles.Add(other);
        settings.SelectedProfileId = profile.Id;
        Store.Save(settings);
        using (var reader = new FileStream(Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            static void Fails(Action edit)
            {
                try
                {
                    edit();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
                throw new InvalidOperationException("Expected a refused settings write.");
            }
            Fails(() => SettingsEdits.DeleteProfile(settings, profile));
            Fails(() => SettingsEdits.AddProfile(settings, new VpnProfile(), true));
            Fails(() => SettingsEdits.DeleteSource(settings, first));
            Fails(() => SettingsEdits.RenameSource(settings, second, "Changed"));
            Fails(() => SettingsEdits.ImportSources(settings, [new() { ConnectionJson = "new" }]));
            check(settings.Profiles.SequenceEqual([profile, other]) && settings.SelectedProfileId == profile.Id && !settings.ProfileOnboardingCompleted,
                "Failed deletion or creation preserves profile order, selection and onboarding");
            check(settings.Sources.SequenceEqual([first, second]) && second.Name == "Second",
                "Failed source import, rename and delete preserve all original objects and names");
            var repeated = SettingsEdits.ImportSources(settings, [new() { ConnectionJson = "second" }]);
            check(repeated.Added == 0 && repeated.Duplicates == 1 && repeated.Selected == second, "A duplicate-only import succeeds without attempting a settings write");
        }
        SettingsEdits.DeleteProfile(settings, other);
        var saved = Store.Load();
        check(saved.Profiles.Single().Id == profile.Id && saved.Sources.Count == 2 && saved.Sources[1].Name == "Second",
            "A later successful save cannot commit previously failed changes");
    }

    sealed class ProbeHandler(string? firstBody = null) : HttpMessageHandler
    {
        public int Requests
        {
            get; private set;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            return Task.FromResult(new HttpResponseMessage(Requests == 1 && firstBody == null ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Requests == 1 ? firstBody ?? "" : "ip=203.0.113.20\n")
            });
        }
    }
}
