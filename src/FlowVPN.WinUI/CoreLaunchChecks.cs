using System.Diagnostics;

namespace FlowVPN;

internal static class CoreLaunchChecks
{
    public static void Run(Action<bool, string> check)
    {
        var source = new VpnSource { Id = "selected", ConnectionJson = "original" };
        var profile = new VpnProfile { SourceId = source.Id, Apps = [new() { Pattern = "original" }], Domains = ["before.example"] };
        var settings = new Settings
        {
            Sources = [new() { Id = "other" }, source],
            Profiles = [new() { Id = profile.Id }],
            BaseRulesEnabled = false,
            BaseDomainCategory = "none",
            AdditionalDomainCategories = ["category"]
        };
        var launch = VpnEngine.CaptureConnectionSettings(settings, profile);
        source.ConnectionJson = "updated";
        profile.Apps[0].Pattern = "updated";
        profile.Domains.Clear();
        settings.AdditionalDomainCategories.Clear();
        check(launch.Settings.Sources.Count == 1 && launch.Settings.Sources[0].ConnectionJson == "original" &&
            !launch.Settings.BaseRulesEnabled && launch.Settings.AdditionalDomainCategories.SequenceEqual(["category"]) &&
            launch.Profile.Id == profile.Id && launch.Profile.Apps.Single().Pattern == "original" &&
            launch.Profile.Domains.SequenceEqual(["before.example"]), "Connection snapshots isolate the selected source, caller's profile and domain lists");
        bool restored = false;
        try
        {
            SettingsEdits.Persist(() => throw new IOException("Synthetic write failure"), () => restored = true);
        }
        catch (IOException) { }
        check(restored, "A failed settings write rolls back the value before the UI rebinds its controls");
        bool shellRejected = false, commandRejected = false;
        try
        {
            using var _ = CoreIntegrity.Start(new ProcessStartInfo { UseShellExecute = true });
        }
        catch (InvalidOperationException) { shellRejected = true; }
        try
        {
            using var _ = CoreIntegrity.Start(new ProcessStartInfo { Arguments = "version" });
        }
        catch (InvalidOperationException) { commandRejected = true; }
        check(shellRejected && commandRejected, "Core launcher rejects shell execution and unstructured command lines before opening files");

        string fixture = Path.Combine(Store.Run, "core-path-check-" + Guid.NewGuid().ToString("N"));
        string child = Path.Combine(fixture, "core"), moved = fixture + "-moved";
        Directory.CreateDirectory(child);
        try
        {
            using (CoreIntegrity.LockDirectories(child))
            {
                bool blocked = false;
                try
                {
                    Directory.Move(fixture, moved);
                }
                catch (IOException) { blocked = true; }
                check(blocked, "A leased core ancestor cannot be renamed while a child process uses its files");
                string data = Path.Combine(fixture, "ordinary-data.txt");
                File.WriteAllText(data, "fixture");
                check(File.ReadAllText(data) == "fixture", "Directory leases allow ordinary child-file creation and access");
                File.Delete(data);
            }
            Directory.Move(fixture, moved);
            Directory.Move(moved, fixture);
            check(true, "Disposing a core lease releases directory rename protection");
        }
        finally
        {
            if (Directory.Exists(fixture))
                Directory.Delete(fixture, true);
            if (Directory.Exists(moved))
                Directory.Delete(moved, true);
        }

        var brokerStart = BrokerClient.CreateStartInfo("FlowVPN.Broker." + new string('A', 64), new string('B', 64), 123);
        check(brokerStart.ArgumentList.Count == 4 && brokerStart.ArgumentList[0] == "--broker" && !brokerStart.ArgumentList.Contains("--root"),
            "Broker startup carries only a pipe name, nonce and parent PID, without user paths");
#if FLOWVPN_PACKAGE
        bool rootRejected = false;
        try
        {
            Entry.ConfigureRoot(["--root", Path.GetTempPath()]);
        }
        catch (ArgumentException) { rootRejected = true; }
        check(rootRejected && Store.Root == AppContext.BaseDirectory, "MSIX rejects engine-root overrides");
#else
        string originalRoot = Store.Root, originalBinary = Store.Bin, originalCoreDirectory = Store.CoreDirectory;
        string dataRoot = Path.Combine(Store.Run, "data-root-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "core"));
        File.WriteAllText(Path.Combine(dataRoot, "core", "sing-box.exe"), "This fixture must never become an executable path.");
        try
        {
            Entry.ConfigureRoot(["--root", dataRoot]);
            check(Store.Data == Path.Combine(dataRoot, "data") && Store.Bin == originalBinary && Store.CoreDirectory == originalCoreDirectory,
                "Portable root overrides isolate data without changing the bundled engine path");
            var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("version");
            using var core = CoreIntegrity.Start(start);
            bool exited = core.Process.WaitForExit(5000);
            check(exited && core.Process.ExitCode == 0 && start.FileName == originalBinary && start.WorkingDirectory == originalCoreDirectory,
                "A fake engine in the data root cannot replace the bundled executable or its working directory");
            if (exited)
            {
                bool stillPinned = false;
                try { using var exclusive = File.Open(originalBinary, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { stillPinned = true; }
                check(stillPinned, "The verified binary remains locked between child processes");
                var next = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
                next.ArgumentList.Add("version");
                core.StartNext(next);
                check(core.Process.WaitForExit(5000) && core.Process.ExitCode == 0 && next.FileName == originalBinary,
                    "A second command runs from the same continuously protected engine directory");
            }
        }
        finally
        {
            Store.Root = originalRoot;
            Directory.Delete(dataRoot, true);
        }
#endif
    }
}
