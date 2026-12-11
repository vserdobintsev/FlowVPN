using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;
using Windows.System;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    readonly CancellationTokenSource windowLifetime = new();
    bool windowClosed, ticking;
    bool inTray, monitoringMemoryPressure, refreshBaseOnRestore, refreshStateOnRestore;
    SafeWaitHandle? lowMemorySignal;
    bool lowMemoryObserved;
    (string Area, Type Error, int Code) lastBackgroundError;
    long lastErrorTimestamp;
    readonly DispatcherTimer trayIdleTimer = new() { Interval = TimeSpan.FromMinutes(2) };

    void HookWindowActivity()
    {
        AppWindow.Changed += WindowActivityChanged;
        trayIdleTimer.Tick += (_, _) => ReleaseTrayResources();
        try
        {
            MemoryManager.AppMemoryUsageIncreased += MemoryPressureChanged;
            monitoringMemoryPressure = true;
        }
        catch (Exception error) when (MemoryMonitoringUnavailable(error))
        {
            // Unpackaged desktop processes may lack an AppMemoryUsage budget.
            lowMemorySignal = CreateMemoryResourceNotification(0); // LowMemoryResourceNotification
        }
    }

    void WindowActivityChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (windowClosed || !args.DidVisibilityChange)
            return;
        bool hidden = !sender.IsVisible;
        if (inTray == hidden)
            return;
        inTray = hidden;
        engine.WindowHidden = inTray;
        if (inTray)
        {
            activeAgentDialog?.Hide();
            DismissAgentPermission();
            trafficTimer.Stop();
            // Keep scheduled updates alive without waking the UI every four seconds.
            timer.Interval = TimeSpan.FromMinutes(1);
            if (HighMemoryUsage())
                ReleaseTrayResources(underPressure: true);
            else
                trayIdleTimer.Start();
            return;
        }
        trayIdleTimer.Stop();
        DomainRepository.CacheCoverage = true;
        timer.Interval = TimeSpan.FromSeconds(4);
        if (refreshBaseOnRestore)
            UpdateBase();
        RestoreAppCards();
        if (page == 3)
            UpdateLog();
        if (page == 8)
            RestoreSetCards();
        if (refreshStateOnRestore)
            UpdateState();
        else
            UpdateTrafficPage();
    }

    static bool MemoryMonitoringUnavailable(Exception error) =>
        error is COMException or UnauthorizedAccessException or NotSupportedException || error.HResult == unchecked((int)0x80073D54); // No package identity.

    bool HighMemoryUsage()
    {
        if (!monitoringMemoryPressure)
            return lowMemorySignal is { IsInvalid: false } signal && QueryMemoryResourceNotification(signal, out bool low) && low;
        try
        {
            return MemoryManager.AppMemoryUsageLevel is AppMemoryUsageLevel.High or AppMemoryUsageLevel.OverLimit;
        }
        catch (Exception error) when (MemoryMonitoringUnavailable(error)) { return false; }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern SafeWaitHandle CreateMemoryResourceNotification(int notificationType);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryMemoryResourceNotification(SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] out bool low);

    void MemoryPressureChanged(object? sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (windowClosed || !HighMemoryUsage())
                return;
            RelieveMemoryPressure();
        });
    }

    void RelieveMemoryPressure()
    {
        if (inTray)
            ReleaseTrayResources(underPressure: true);
        else
            ReleaseCaches();
    }

    static void ReleaseCaches()
    {
        AppIcons.ClearCache();
        DomainRepository.ClearCoverageCache();
    }

    void ReportBackgroundError(string area, Exception error)
    {
        var key = (area, error.GetType(), error.HResult);
        if (key == lastBackgroundError && System.Diagnostics.Stopwatch.GetElapsedTime(lastErrorTimestamp) < TimeSpan.FromMinutes(5))
            return;
        lastBackgroundError = key;
        lastErrorTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            string path = Path.Combine(Store.Data, "background-errors.log");
            if (File.Exists(path) && new FileInfo(path).Length >= 128 * 1024)
                File.Move(path, path + ".previous", true);
            // Network exception messages can contain a private URL. Keep the operation and failing method.
            var method = error.TargetSite;
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {area} {error.GetType().Name} (0x{error.HResult:X8}) {method?.DeclaringType?.Name}.{method?.Name}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ReleaseTrayResources(bool underPressure = false)
    {
        trayIdleTimer.Stop();
        if (!inTray || windowClosed)
            return;
        DomainRepository.CacheCoverage = false;
        ReleaseAppCards(underPressure);
        ReleaseSetCards();
        ReleaseTrafficVisuals();
        C<TextBox>("LogText").Text = "";
        ReleaseCaches();
    }

    async void OnRootLoaded(object sender, RoutedEventArgs args)
    {
        root.Loaded -= OnRootLoaded;
        Responsive();
        var startupPresets = InitializePresets();
        if (Entry.VisualTest || Entry.ReleaseUiTest)
        {
            try
            {
                await startupPresets;
#if !FLOWVPN_PACKAGE
                if (Entry.AppCardCount > 0)
                    await MeasureAppCardPerformance(Entry.AppCardCount);
                else if (Entry.TrayPerformanceTest)
                    await MeasureTrayPerformance();
                else
#endif
                if (Entry.ReleaseUiTest)
#if FLOWVPN_AGENT_DEV
                        if (Entry.AgentLabRestore)
                            await VerifyAgentChatRestore();
                        else if (Entry.AgentLabOverviewSweep)
                            await VerifyAgentOverviewSweep();
                        else if (Entry.AgentLabVerify)
                            await VerifyAgentDevelopmentBuild();
                        else
                            await ReleaseUiChecks();
#else
                    await ReleaseUiChecks();
#endif
                else
                    await VisualChecks();
            }
            catch (Exception e)
            {
                Entry.VerificationFailed = true;
                File.WriteAllText(Path.Combine(Store.Data, Entry.ReleaseUiTest ? "release-ui-error.txt" : "visual-error.txt"), e.ToString());
            }
            finally { closing = true; Close(); Application.Current.Exit(); }
        }
        else if (settings.Sources.Count == 0)
        {
            SelectPage(2);
            if (!Entry.Startup)
                C<Microsoft.UI.Xaml.Controls.Button>("AddConnectionButton").Focus(FocusState.Programmatic);
        }
        else if (settings.Profiles.Count == 0)
            SelectPage(0);
        if (!windowClosed && !Entry.Preview && !Entry.ReleaseUiTest && !Entry.VisualTest && BaseRefreshSchedule.OnStartup(settings))
            await UpdateRules(false);
        if (!Entry.VisualTest && !Entry.ReleaseUiTest)
            await startupPresets;
    }

    void EngineChanged() => DispatcherQueue.TryEnqueue(() => { if (!windowClosed) UpdateState(); });

    void CloseResources(object sender, WindowEventArgs args)
    {
        windowClosed = true;
        DomainRepository.CacheCoverage = true;
        AppWindow.Changed -= WindowActivityChanged;
        if (monitoringMemoryPressure)
            MemoryManager.AppMemoryUsageIncreased -= MemoryPressureChanged;
        lowMemorySignal?.Dispose();
        trayIdleTimer.Stop();
        DisposeOperations();
        DisposeProfileSets();
        DisposeModules();
        DisposeAgent();
        DisposeTraffic();
        timer.Stop();
        engine.Changed -= EngineChanged;
        engine.Dispose();
        windowLifetime.Cancel();
        motion.Dispose();
        taskbar.Dispose();
        sizing.Dispose();
        updateCancellation?.Cancel();
        DisposeApplicationCards();
        tray.Visible = false;
        tray.Dispose();
        foreach (var image in trayImages)
            image.Dispose();
        trayImages.Clear();
    }

    async void BackgroundTick(object? sender, object args)
    {
        if (ticking || windowClosed)
            return;
        ticking = true;
        try
        {
            if (lowMemorySignal != null)
            {
                bool low = HighMemoryUsage();
                if (low && !lowMemoryObserved)
                    RelieveMemoryPressure();
                lowMemoryObserved = low;
            }
            if (!inTray)
                UpdateState();
            ScheduleAgentCatalog();
            await BackgroundAppUpdate();
            if (windowClosed)
                return;
            if (!inTray && page == 3)
                UpdateLog();
            if (!Entry.Preview && BaseRefreshSchedule.AfterConnection(settings) && engine.Running && !engine.Busy && !preparingConnection && baseRefresh.Active == null
                && DateTime.Now > nextUpdate && BaseCheckDue())
            {
                nextUpdate = DateTime.Now.AddMinutes(30);
                await UpdateRules(false);
            }
        }
        catch (OperationCanceledException) when (windowClosed) { }
        catch (Exception e)
        {
            ReportBackgroundError("background", e);
        }
        finally { ticking = false; }
    }
}
