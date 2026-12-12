using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task ReleaseUiChecks()
    {
        timer.Stop();
        var passed = new List<string>();
        void Check(bool value, string name)
        {
            if (!value)
                throw new InvalidOperationException(name);
            passed.Add(name);
        }
        Check(!Entry.Preview, "Working build is not in preview mode");
        Check(Profile != null && settings.Sources.Any(s => s.Id == Profile.SourceId), "Selected profile has a connection source");
        UpdateState();
        Check(C<Button>("ConnectButton").IsEnabled, "Connect button is enabled");
        Check(C<TextBlock>("StatusText").Text == "Отключено", "Working disconnected status is displayed");
        Check(trayToggle?.Enabled == true, "Tray connection command is enabled");
        bool blocked = false;
        try
        {
            await Connect();
        }
        catch (InvalidOperationException e) when (e.Message == "Подключение недоступно во время проверки сборки.") { blocked = true; }
        Check(blocked && !engine.Running && !engine.Busy, "UI verification cannot elevate or start a tunnel");
        await Connect(reconnect: true);
        Check(!engine.Running && !engine.Busy, "Reconnect without an active session does not fall back to elevation");
        await CheckBaseConnectionWait(Check);
        await CheckModuleConnectionWait(Check);
        await CheckSharedPresetScan(Check);
#if FLOWVPN_AGENT_DEV
        await CheckAgentChat(Check);
#endif
        await CheckPickerRendering(Check);
#if FLOWVPN_AGENT_DEV
        await CheckAgentSettingsDialogs(Check);
#endif
        using (CoreIntegrity.Acquire())
            passed.Add("Bundled core matches the pinned hashes");
        if (settings.BaseRulesEnabled)
        {
            var metadata = JsonNode.Parse(await File.ReadAllTextAsync(RuleRepository.MetaPath))!.AsObject();
            Check(await RuleRepository.ValidCache(metadata), "GeoIP cache is intact");
            var categories = BaseDomainSelection.From(settings).Categories;
            Check(categories.Count == 0 || DomainRepository.Current(categories) != null, "Selected domain categories are available or domain policy is explicitly empty");
        }
        int validatedProfiles = 0;
        foreach (var profile in settings.Profiles)
        {
            Directory.CreateDirectory(Store.ProfileLogs(profile.Id));
            var snapshot = ProfileValidator.Capture(settings, profile.Id);
            var configuration = await ProfileValidator.BuildConfiguration(snapshot, new("Release validation", "127.0.0.1"), windowLifetime.Token);
            // Check the saved profile over stdin; never create a TUN or contact its server.
            await CoreCli.Check(configuration, windowLifetime.Token);
            validatedProfiles++;
        }
        Check(validatedProfiles == settings.Profiles.Count, "All saved profiles pass the bundled core configuration check");
        string folder = Path.Combine(Store.Root, "design-preview");
        Directory.CreateDirectory(folder);
        await Task.Delay(300);
        await CaptureElement(root, "working-release");
        Store.Atomic(Path.Combine(Store.Data, "release-ui-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            Passed = passed.Count,
            ProfilesValidated = validatedProfiles,
            Entry.Preview,
            TUNStarted = engine.Running,
            Tests = passed
        }, Store.JsonOptions));
    }

    async Task CheckModuleConnectionWait(Action<bool, string> check)
    {
        using var session = new CancellationTokenSource();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = Dialog("Проверка переподключения", new TextBlock { Text = "Проверка отмены запроса модуля." },
            configure: dialog => dialog.Opened += (_, _) => opened.TrySetResult(), cancellation: session.Token);
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { session.Cancel(); }
        check(await prompt.WaitAsync(TimeSpan.FromSeconds(5)) == ContentDialogResult.None && !dialogOpen,
            "Disconnect dismisses a session-bound prompt and releases the dialog for subsequent actions");

        var installation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        moduleInstallTask = installation.Task;
        moduleTransferId = moduleManager.FindByCapability(ModuleTransport.OutlineCapability)!.Id;
        try
        {
            using var waitingSession = new CancellationTokenSource();
            var waiting = EnsureModuleAvailableAsync(ModuleTransport.OutlineCapability, waitingSession.Token);
            waitingSession.Cancel();
            bool canceled = false;
            try
            {
                await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && !installation.Task.IsCompleted, "Disconnect releases the connection waiting for a module while its transfer continues");
        }
        finally { installation.TrySetResult(true); moduleInstallTask = null; moduleTransferId = null; }
    }

    async Task CheckSharedPresetScan(Action<bool, string> check)
    {
        var barrier = new TaskCompletionSource<List<DetectedPreset>>(TaskCreationOptions.RunContinuationsAsynchronously);
        presetScan = barrier.Task;
        var first = DiscoverPresets(default);
        using var cancel = new CancellationTokenSource();
        var withdrawn = DiscoverPresets(cancel.Token);
        cancel.Cancel();
        bool canceled = false;
        try
        {
            await withdrawn;
        }
        catch (OperationCanceledException) { canceled = true; }
        check(canceled && !first.IsCompleted, "Closing a picker stops its wait without canceling another inventory consumer");
        var second = DiscoverPresets(default);
        barrier.SetResult(detectedPresets);
        check(ReferenceEquals(await first, await second), "Concurrent catalog requests share the same detection result");
    }

    async Task CheckPickerRendering(Action<bool, string> check)
    {
        var search = new TextBox();
        var delay = DispatcherQueue.CreateTimer();
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        HookPickerSearch(search, delay, () => { calls++; completed.TrySetResult(search.Text); }, default);
        var app = new CatalogApp { Name = "Example", Path = @"C:\Apps\example.exe" };
        var item = ProcessCard(new(app, ProcessCategory.Application, []), new ApplicationSelection(new VpnProfile()), () => { }, []);
        var expander = (Expander)item.Content;
        var panel = new StackPanel();
        panel.Children.Add(search);
        panel.Children.Add(item);
        root.Children.Add(panel);
        try
        {
            search.Text = "a";
            search.Text = "ab";
            search.Text = "abc";
            string result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check(result == "abc" && calls == 1, "A burst of picker input runs one filter with the final query");
            check(expander.Content == null, "Collapsed process cards allocate no detail controls");
            expander.IsExpanded = true;
            var content = expander.Content;
            expander.IsExpanded = false;
            expander.IsExpanded = true;
            check(content is StackPanel { Children.Count: > 0 } && ReferenceEquals(expander.Content, content),
                "Process details are created on expansion and reused on reopening");
        }
        finally { delay.Stop(); root.Children.Remove(panel); }
    }

    async Task CheckBaseConnectionWait(Action<bool, string> check)
    {
        var timing = settings.BaseUpdateTiming;
        bool enabled = settings.BaseRulesEnabled, automatic = settings.AutoUpdateRules;
        try
        {
            settings.BaseRulesEnabled = settings.AutoUpdateRules = true;
            settings.BaseUpdateTiming = BaseUpdateTiming.BeforeConnection;
            UpdateBase();
            check(C<ComboBox>("BaseUpdateTimingCombo").SelectedIndex == 1, "Settings display the saved preconnection policy");
            preparingConnection = true;
            UpdateState();
            check(!C<Button>("ConnectButton").IsEnabled && trayToggle?.Enabled == false, "Connect commands are disabled during rule preparation");
            await Connect(); // The duplicate request must return before reaching the release-test engine guard.
            using (var oldSession = new CancellationTokenSource())
            {
                var transfer = new TaskCompletionSource<BaseRefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var shared = baseRefresh.Run("refresh", () => transfer.Task);
                var waiting = PrepareConnectionRules(oldSession.Token);
                oldSession.Cancel();
                bool canceled = false;
                try
                {
                    await waiting;
                }
                catch (OperationCanceledException) { canceled = true; }
                check(canceled && !shared.IsCompleted, "Disconnect cancels a queued restart without aborting a shared rule transfer");
                transfer.SetResult(new(BaseDomainSelection.From(settings).RuleIdentity, Canceled: true));
                await shared;
            }
            foreach (bool cancel in new[] { true, false })
            {
                var source = new TaskCompletionSource<BaseRefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var running = baseRefresh.Run("refresh", () => source.Task);
                var waiting = PrepareConnectionRules();
                check(!waiting.IsCompleted, "Connection awaits the existing rule transfer");
                source.SetResult(new(BaseDomainSelection.From(settings).RuleIdentity, Canceled: cancel));
                await running;
                check(await waiting == !cancel, cancel ? "Canceling the transfer prevents connection" : "A completed retry permits connection");
            }
        }
        finally
        {
            preparingConnection = false;
            settings.BaseUpdateTiming = timing;
            settings.BaseRulesEnabled = enabled;
            settings.AutoUpdateRules = automatic;
            UpdateBase();
            UpdateState();
        }
    }
}
