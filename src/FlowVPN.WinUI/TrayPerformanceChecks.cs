#if !FLOWVPN_PACKAGE
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    // Run manually with --visual-test --measure-tray --root <empty directory>.
    // This fixture uses only the GUI process and never starts the tunnel.
    async Task MeasureTrayPerformance()
    {
        var source = new VpnSource { Name = "Тестовое подключение" };
        settings.Sources.Add(source);
        for (int i = 1; i <= 15; i++)
            settings.Profiles.Add(new VpnProfile { Name = $"Профиль {i}", SourceId = source.Id });
        var selected = settings.Profiles[7];
        settings.SelectedProfileId = selected.Id;
        for (int i = 1; i <= 40; i++)
            selected.Apps.Add(AppRule.File(Path.Combine(Store.Root, $"app{i}.exe"), $"Приложение {i}"));
        var domains = Enumerable.Range(0, 100_000).Select(i => $"site{i}.example");
        Store.Atomic(DomainRepository.RulePath("ru-blocked"), JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                version = 3,
                rules = new[] { new { domain_suffix = domains } }
            }));
        BindAll();
        SelectPage(0);
        using var process = Process.GetCurrentProcess();
        var results = new List<object>();
        var clock = Stopwatch.StartNew();
        TimeSpan lastTime = clock.Elapsed, lastCpu = process.TotalProcessorTime;
        void Sample(int cycle, string phase, double? layoutMs = null)
        {
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var now = clock.Elapsed;
            results.Add(new
            {
                Cycle = cycle,
                Phase = phase,
                Seconds = (now - lastTime).TotalSeconds,
                CpuMilliseconds = (cpu - lastCpu).TotalMilliseconds,
                process.PrivateMemorySize64,
                process.WorkingSet64,
                ManagedBytes = GC.GetTotalMemory(false),
                RestoreLayoutMilliseconds = layoutMs
            });
            lastCpu = cpu;
            lastTime = now;
        }
        async Task LayoutReady()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ready.TrySetResult()))
                throw new InvalidOperationException("Окно закрыто во время измерения.");
            await ready.Task;
            root.UpdateLayout();
        }
        for (int cycle = 1; cycle <= 3; cycle++)
        {
            if (DomainRepository.Current("ru-blocked")?.Count != 100_000)
                throw new InvalidOperationException("Не удалось прочитать тестовую базу.");
            await Task.Delay(TimeSpan.FromSeconds(5));
            Sample(cycle, "visible");
            AppWindow.Hide();
            await Task.Delay(TimeSpan.FromSeconds(135));
            if (AppWindow.IsVisible || engine.Running)
                throw new InvalidOperationException("Нарушены условия измерения в трее.");
            Sample(cycle, "hidden");
            var restore = Stopwatch.StartNew();
            Restore();
            await LayoutReady();
            if (!AppWindow.IsVisible || Profile?.Id != selected.Id || page != 0)
                throw new InvalidOperationException("После возврата изменились профиль или страница.");
            Sample(cycle, "restored", restore.Elapsed.TotalMilliseconds);
        }
        Store.Atomic(Path.Combine(Store.Data, "tray-performance.json"), JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                TunnelStarted = engine.Running,
                Results = results
            }, Store.JsonOptions));
    }
}
#endif
