using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal static class Entry
{
    public static bool Preview, VisualTest, ReleaseUiTest, VerificationFailed, Startup;
#if FLOWVPN_AGENT_DEV
    internal static bool AgentLab, AgentLabVerify, AgentLabRestore, AgentLabOverviewSweep;
    static bool agentLabRootReady;
#endif
#if !FLOWVPN_PACKAGE
    internal static bool TrayPerformanceTest;
    internal static int AppCardCount
    {
        get; private set;
    }
#endif
    internal static void ConfigureRoot(string[] args)
    {
        int root = Array.IndexOf(args, "--root");
#if FLOWVPN_PACKAGE
        if (root >= 0)
            throw new ArgumentException("Установленная версия использует только свой каталог MSIX; параметр --root недоступен.");
#else
        if (root >= 0)
        {
            if (root + 1 >= args.Length)
                throw new ArgumentException("Не указан каталог --root.");
            Store.Root = Path.GetFullPath(args[root + 1]);
        }
#endif
    }
    internal static void ValidateUiPrivilege(bool elevated, bool utilityTest)
    {
#if FLOWVPN_PACKAGE
        if (utilityTest)
            throw new InvalidOperationException("Изолированные проверки доступны только в отдельной сборке разработчика.");
#endif
        if (elevated && !utilityTest)
            throw new InvalidOperationException("Откройте FlowVPN без прав администратора. Интерфейс и настройки работают от вашей учётной записи; Windows запросит разрешение отдельно при подключении VPN.");
    }
    static Mutex? singleton;
    internal static bool DeveloperUiOption(string value) =>
        value is "--visual-test" or "--release-ui-test" or "--measure-tray" or "--measure-app-cards" or "--preview";
    [STAThread]
    static int Main(string[] args)
    {
        // The privileged entry point must never initialize user storage or WinUI.
        if (args.Contains("--broker"))
            return BrokerHost.Run(args);
#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
        if (args.Contains("--agent-contract-checks"))
            return AgentLabIsolation.RunContracts(args).GetAwaiter().GetResult();
#endif
        bool releaseTests = args.Contains("--release-self-test") || args.Contains("--self-test");
        bool performance = args.Contains("--performance-test");
        bool updateTests = args.Contains("--update-self-test") || releaseTests;
        try
        {
#if FLOWVPN_PACKAGE
            if (args.Any(DeveloperUiOption))
                throw new ArgumentException("Для проверки интерфейса запустите сборку разработчика с отдельным каталогом данных.");
#endif
            ValidateUiPrivilege(Native.IsAdmin, updateTests || performance);
            if (args.Any(value => value is "--handoff-user-sid" or "--handoff-parent" or "--connect-selected"))
                throw new ArgumentException("Перезапуск интерфейса с повышением прав больше не поддерживается. Откройте FlowVPN обычным способом.");
        }
        catch (Exception error)
        {
            if (!updateTests && !performance)
                System.Windows.Forms.MessageBox.Show(error.Message, "FlowVPN");
            return 1;
        }
        try
        {
            ConfigureRoot(args);
#if FLOWVPN_AGENT_DEV
            AgentLab = args.Contains("--agent-lab");
            AgentLabRestore = args.Contains("--verify-chat-restore");
            AgentLabOverviewSweep = args.Contains("--verify-overview-sweep");
            if (AgentLabOverviewSweep && (!AgentLab || !args.Contains("--root") || args.Contains("--verify-agent") || AgentLabRestore ||
                Directory.Exists(Store.Root) && Directory.EnumerateFileSystemEntries(Store.Root).Any()))
                return 1;
            if (AgentLabRestore && (!AgentLab || !args.Contains("--root") || args.Contains("--verify-agent") ||
                !File.Exists(Path.Combine(Store.Data, AgentLabIsolation.RestoreManifest))))
                return 1;
            AgentLabVerify = AgentLab && (args.Contains("--verify-agent") || AgentLabRestore || AgentLabOverviewSweep);
            if (AgentLab)
            {
                AgentLabIsolation.Prepare(args);
                agentLabRootReady = true;
            }
#endif
            VisualTest = args.Contains("--visual-test");
#if !FLOWVPN_PACKAGE
            TrayPerformanceTest = VisualTest && args.Contains("--measure-tray");
            int cardCountOption = Array.IndexOf(args, "--measure-app-cards");
            if (cardCountOption >= 0)
            {
                if (!VisualTest || TrayPerformanceTest || cardCountOption + 1 >= args.Length ||
                    !int.TryParse(args[cardCountOption + 1], out int count) || count is not (4 or 40 or 100))
                    throw new ArgumentException("Для замера карточек используйте --visual-test --measure-app-cards 4, 40 или 100.");
                AppCardCount = count;
            }
            if ((TrayPerformanceTest || AppCardCount > 0) && (!args.Contains("--root") ||
                Directory.Exists(Store.Root) && Directory.EnumerateFileSystemEntries(Store.Root).Any()))
                throw new ArgumentException("Для измерений укажите новый пустой каталог через --root.");
#endif
            ReleaseUiTest = args.Contains("--release-ui-test");
            Preview = args.Contains("--preview") || VisualTest || File.Exists(Path.Combine(Store.Root, "preview-only.flag"));
#if FLOWVPN_AGENT_DEV
            Preview |= AgentLab;
            ReleaseUiTest |= AgentLabVerify;
#endif
            bool refreshBase = args.Contains("--refresh-base");
            bool utility = updateTests || refreshBase || performance;
#if FLOWVPN_PACKAGE
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Store.DataDirectory = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "data");
#endif
#if FLOWVPN_PACKAGE_PREVIEW
            Preview = true;
#endif
            Startup = !utility && !VisualTest && !ReleaseUiTest && StartupIntegration.WasStartupActivation();
            if (!utility)
            {
                string instance = VisualTest || ReleaseUiTest ? "-test-" + Environment.ProcessId
                    : Preview && args.Contains("--root") ? "-preview-" + Store.Hash(Path.TrimEndingDirectorySeparator(Store.Root).ToUpperInvariant()) : "";
#if FLOWVPN_AGENT_DEV
                if (AgentLab)
                {
                    Startup = false;
                    instance = "-agentdev-" + Store.Hash(Path.TrimEndingDirectorySeparator(Store.Root).ToUpperInvariant());
                }
#endif
                singleton = new Mutex(true, "Local\\FlowVPN-Fluent-" + Environment.UserName + instance, out bool first);
                if (!first)
                {
                    if (!Startup)
                    {
#if FLOWVPN_AGENT_DEV
                        if (AgentLabVerify)
                            return 1;
#endif
                        System.Windows.Forms.MessageBox.Show("FlowVPN уже запущен. Откройте его значок в трее.", "FlowVPN");
                    }
                    return 0;
                }
            }
            Store.Init();
#if FLOWVPN_AGENT_DEV
            if (AgentLab && !AgentLabRestore)
                AgentLabBootstrap.Initialize();
#endif
            // Older releases generated a plaintext runtime file in user storage.
            // The broker never reads it; remove only this obsolete generated file.
            if (!utility)
            {
                File.Delete(Path.Combine(Store.Run, "runtime.json"));
                File.Delete(Path.Combine(Store.Run, "validation.json"));
            }
            TraceStartup("Store initialized", reset: true);
            if (utility)
            {
                if (performance)
                {
                    PerformanceChecks.Run();
                    return 0;
                }
                if (refreshBase)
                {
                    using var client = BoundedHttp.Client(TimeSpan.FromSeconds(45));
                    DomainCategories.Update(client).GetAwaiter().GetResult();
                    DomainRepository.Update(client, BaseDomainSelection.From(Store.Load()).Categories).GetAwaiter().GetResult();
                    return 0;
                }
                if (updateTests)
                {
                    UpdateChecks.Run().GetAwaiter().GetResult();
                    if (releaseTests)
                    {
                        ReleaseChecks.Run().GetAwaiter().GetResult();
                        CoreControlChecks.Run().GetAwaiter().GetResult();
                        CoreTrafficChecks.Run().GetAwaiter().GetResult();
                        DeveloperAvatarChecks.Run().GetAwaiter().GetResult();
                        BrokerChecks.Run().GetAwaiter().GetResult();
                        Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
                        FeatureChecks.Run(AppPresets.Discover()).GetAwaiter().GetResult();
                    }
                }
                return 0;
            }
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Entry.TraceStartup("COM wrappers ready");
            Application.Start(_ =>
            {
                try
                {
                    TraceStartup("Application callback");
                    var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                    SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(queue));
                    new FluentApp();
                }
                catch (Exception error)
                {
                    WriteDiagnostic("winui-initialize-error.txt", error.ToString());
                    throw;
                }
            });
            return VerificationFailed ? 1 : 0;
        }
        catch (Exception e)
        {
#if FLOWVPN_AGENT_DEV
            if (AgentLab && !agentLabRootReady)
            {
                if (!AgentLabVerify)
                    System.Windows.Forms.MessageBox.Show(e.Message, "FlowVPN AgentDev");
                return 1;
            }
#endif
            try
            {
                Directory.CreateDirectory(Store.Data);
                File.WriteAllText(Path.Combine(Store.Data, "startup-error-winui.txt"), e.ToString());
            }
            catch { }
            bool unattended = updateTests || performance || args.Any(value => value is "--refresh-base" or "--visual-test" or "--release-ui-test");
#if FLOWVPN_AGENT_DEV
            unattended |= AgentLabVerify;
#endif
            if (!unattended)
                System.Windows.Forms.MessageBox.Show(e.Message, "FlowVPN");
            return 1;
        }
        finally { singleton?.Dispose(); }
    }
    internal static void TraceStartup(string message, bool reset = false)
    {
        bool enabled = VisualTest || ReleaseUiTest || System.Diagnostics.Debugger.IsAttached;
#if FLOWVPN_AGENT_DEV
        enabled |= AgentLab;
#endif
        if (enabled)
            WriteDiagnostic("winui-startup-trace.txt", message + "\n", append: !reset);
    }

    internal static void WriteDiagnostic(string name, string message, bool append = false)
    {
        try
        {
            string path = Path.Combine(Store.Data, name);
            if (append)
                File.AppendAllText(path, message);
            else
                File.WriteAllText(path, message);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

}
public sealed partial class FluentApp : Application
{
    Window? window;
    public FluentApp()
    {
        Entry.TraceStartup("Application created");
        UnhandledException += (_, e) => { Entry.WriteDiagnostic("ui-error.txt", e.Exception.ToString()); };
        InitializeComponent();
        Entry.TraceStartup("Resources ready");
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Entry.TraceStartup("Creating window");
            window = new FluentWindow();
            window.Activate();
            ((FluentWindow)window).ApplyStartupVisibility();
            Entry.TraceStartup("Window activated");
        }
        catch (Exception e) { Entry.WriteDiagnostic("winui-window-error.txt", e.ToString()); throw; }
    }
}
