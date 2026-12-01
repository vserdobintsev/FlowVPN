#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Text.Json;
namespace FlowVPN;

internal static class AgentLabIsolation
{
    internal const string RestoreManifest = "agent-restore-expected.json";
    const string Marker = ".flowvpn-agent-lab";
    const string Identity = "FlowVPN AgentDev test data v1";
    internal static async Task<int> RunContracts(string[] args)
    {
        try
        {
            Entry.ConfigureRoot(args);
            if (args.Contains("--root") && Directory.Exists(Store.Root) && Directory.EnumerateFileSystemEntries(Store.Root).Any())
                throw new InvalidOperationException("Для автоматической проверки нужен новый пустой каталог.");
            Prepare(args);
            await AgentCatalogChecks.RunAsync();
            await AgentProviderChecks.Run();
            await AgentLabChecks.Run();
            Store.Atomic(Path.Combine(Store.Root, "agent-contract-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                catalog = true, providers = true, scenarios = true
            }));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    internal static void Prepare(string[] args)
    {
        if (!args.Contains("--root"))
            Store.Root = Path.Combine(Path.GetTempPath(), "FlowVPN-AgentDev", Guid.NewGuid().ToString("N"));
        var directory = Directory.CreateDirectory(Store.Root);
        var marker = Path.Combine(directory.FullName, Marker);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            (Directory.EnumerateFileSystemEntries(directory.FullName).Any() &&
             (!File.Exists(marker) || File.ReadAllText(marker) != Identity)))
            throw new InvalidOperationException("Для лаборатории агента нужен пустой каталог или ранее созданная тестовая папка FlowVPN AgentDev.");
        if (!File.Exists(marker)) File.WriteAllText(marker, Identity);
        foreach (string key in new[] { "OPENAI_API_KEY", "OPENAI_BASE_URL", "OPENAI_ORG_ID", "OPENAI_PROJECT_ID" })
            Environment.SetEnvironmentVariable(key, null, EnvironmentVariableTarget.Process);
    }
}

internal sealed partial class FluentWindow
{
    async Task VerifyAgentDevelopmentBuild()
    {
        var passed = new List<string>();
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            passed.Add(description);
        }
        timer.Stop();
        Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
        await CheckInteractiveAgentLab(Check);
        await CheckAgentTabStripGesture(Check);
        await CheckAgentMarkdown(Check);
        await CheckAgentRouteRecovery(Check);
        await AgentCatalogChecks.RunAsync();
        Check(true, "Catalog caching, pinned origin and account lifecycle checks passed");
        await AgentProviderChecks.Run();
        Check(true, "Synthetic streaming, OAuth and tool contract checks passed");
        await AgentLabChecks.Run();
        Check(true, "Interactive lab scenarios exercise both provider adapters, cancellation, retries, tools and attachments");
        await CheckAgentChat(Check);
        await CheckAgentSettingsDialogs(Check);
        await CheckAgentToolConsent(Check);
        CheckAgentConversationIcons(Check);
        await CheckAgentConversationLibrary(Check);
        await CheckAgentModelSelection(Check);
        await CheckAgentWorkspace(Check);
        Check(!engine.Running && !engine.Busy && Entry.Preview, "The isolated lab cannot start the VPN");
        Store.Atomic(Path.Combine(Store.Data, "agent-dev-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new { passed = passed.Count, tests = passed, tunnelStarted = engine.Running }, Store.JsonOptions));
    }
}
#endif
