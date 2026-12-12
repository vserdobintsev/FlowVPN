#if !FLOWVPN_PACKAGE
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed record AppCardBenchmarkRow(int Index, string Name, bool Selected, bool Expanded, bool DetailsReady, bool IconReady, double Top);
    sealed record AppCardBenchmarkView(double ListOffset, double WindowOffset, double ViewportHeight,
        int RealizedRows, AppCardBenchmarkRow[] VisibleRows);
    sealed record AppCardBenchmarkRestore(double FirstFrameMilliseconds, double VisibleRowsReadyMilliseconds,
        bool OffsetsMatch, AppCardBenchmarkView View);

    // An opt-in GUI fixture. It only uses synthetic profile rules and local icons.
    async Task MeasureAppCardPerformance(int count, int cycles = 1)
    {
        if (count is not (4 or 40 or 100) || cycles is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(count));
        var token = windowLifetime.Token;
        bool smoke = Environment.GetEnvironmentVariable("FLOWVPN_APP_CARD_BENCH_SMOKE") == "1";
        string statusPath = Path.Combine(Store.Data, "application-cards-benchmark-status.json");
        string reportPath = Path.Combine(Store.Data, "application-cards-benchmark.json");
        void ReportStage(string stage, int cycle = 0) =>
            Store.Atomic(statusPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                Stage = stage,
                Cycle = cycle,
                Applications = count
            }));

        ReportStage("preparing");
        var source = new VpnSource { Name = "Тестовое подключение" };
        settings.Sources.Add(source);
        for (int index = 1; index <= 15; index++)
            settings.Profiles.Add(new VpnProfile { Name = $"Профиль {index}", SourceId = source.Id });
        var selected = settings.Profiles[7];
        settings.SelectedProfileId = selected.Id;
        settings.AutoUpdateRules = false;
        settings.Updates.CheckWhileOpen = false;

        string iconDirectory = Path.Combine(Store.Root, "benchmark-icons");
        Directory.CreateDirectory(iconDirectory);
        for (int index = 0; index < count; index++)
        {
            string name = AppCardBenchmarkName(index);
            string iconPath = Path.Combine(iconDirectory, $"app-{index:000}.png");
            using (var bitmap = new System.Drawing.Bitmap(48, 48))
            using (var illustration = System.Drawing.Graphics.FromImage(bitmap))
            {
                var background = System.Drawing.Color.FromArgb(255, (index * 31 + 81) % 256,
                    (index * 73 + 131) % 256, (index * 113 + 173) % 256);
                illustration.Clear(background);
                illustration.FillEllipse(System.Drawing.Brushes.White, 8, 8, 32, 32);
                bitmap.Save(iconPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            var rule = AppRule.File(Path.Combine(Store.Root, $"app-{index:000}.exe"), name);
            rule.GroupId = $"benchmark-{index:000}";
            rule.GroupName = name;
            rule.IconPath = iconPath;
            selected.Apps.Add(rule);
        }

        BindAll();
        SelectPage(0);
        var list = C<ListView>("AppList");
        var outer = C<ScrollViewer>("MainScroll");
        int anchor = count >= 40 ? count / 2 : 1;
        await PrepareAppCardBenchmark(list, anchor, token);
        if (count >= 40)
        {
            int away = count - 2;
            await ScrollAppCardBenchmark(list, away, token);
            var distant = ReadAppCardBenchmarkView(list, outer);
            if (distant.VisibleRows.Any(row => row.Index == anchor) ||
                distant.VisibleRows.Any(row => row.Selected || row.Expanded))
                throw new InvalidOperationException("Прокрутка перенесла состояние на другие карточки.");
            await ScrollAppCardBenchmark(list, anchor, token);
            await Task.Delay(100, token);
            var listScroll = VisualDescendants<ScrollViewer>(list).First();
            listScroll.ChangeView(null, listScroll.VerticalOffset + 7, null, true);
            await Task.Delay(100, token);
        }

        await AppCardBenchmarkWait("Карточки не готовы перед замером.", token, () =>
            AppCardBenchmarkReady(ReadAppCardBenchmarkView(list, outer), anchor) &&
            C<Button>("RemoveApps").IsEnabled);
        if (count >= 40 && ReadAppCardBenchmarkView(list, outer).ListOffset <= 1)
            throw new InvalidOperationException("Проверка требует прокрутки длинного списка.");

        using var process = Process.GetCurrentProcess();
        var results = new List<object>(cycles);
        for (int cycle = 1; cycle <= cycles; cycle++)
        {
            ReportStage("warming-up", cycle);
            await Task.Delay(smoke ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(3), token);
            var before = ReadAppCardBenchmarkView(list, outer);
            if (!AppCardBenchmarkReady(before, anchor))
                throw new InvalidOperationException("Видимые карточки изменились перед сворачиванием.");
            var visibleMemory = AppCardBenchmarkMemory.Read(process);

            ReportStage("hidden", cycle);
            long hiddenStarted = Stopwatch.GetTimestamp();
            AppWindow.Hide();
            await AppCardBenchmarkWait("Окно не скрылось в трей.", token, () => inTray && !AppWindow.IsVisible);
            if (smoke)
                ReleaseTrayResources();
            else
            {
                var remaining = TimeSpan.FromSeconds(135) - Stopwatch.GetElapsedTime(hiddenStarted);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, token);
            }
            if (!inTray || AppWindow.IsVisible || engine.Running || !engine.WindowHidden || trafficTimer.IsEnabled)
                throw new InvalidOperationException("Нарушены условия измерения в трее.");
            double hiddenSeconds = Stopwatch.GetElapsedTime(hiddenStarted).TotalSeconds;
            var hiddenMemory = AppCardBenchmarkMemory.Read(process);
            int retainedIcons = realizedApplicationCards.Count(view => view.Icon.Source != null);
            if (retainedIcons > MaxEagerApplicationGroups)
                throw new InvalidOperationException("В трее осталось слишком много значков приложений.");

            ReportStage("restoring", cycle);
            var restore = await MeasureAppCardBenchmarkRestore(list, outer, before, anchor, token);
            if (Profile?.Id != selected.Id || page != 0 || engine.WindowHidden)
                throw new InvalidOperationException("Восстановление потеряло профиль или вкладку.");
            results.Add(new
            {
                Cycle = cycle,
                HiddenSeconds = hiddenSeconds,
                VisibleMemory = visibleMemory,
                HiddenMemory = hiddenMemory,
                RetainedIcons = retainedIcons,
                Before = before,
                Restore = restore
            });
        }

        ReportStage("pressure-check");
        var pressureBefore = ReadAppCardBenchmarkView(list, outer);
        AppWindow.Hide();
        await AppCardBenchmarkWait("Окно не скрылось для проверки очистки ресурсов.", token,
            () => inTray && !AppWindow.IsVisible);
        RelieveMemoryPressure();
        int pressureItemsHidden = list.Items.Count;
        if (pressureItemsHidden != 0 || realizedApplicationCards.Count != 0)
            throw new InvalidOperationException("При нехватке памяти не освободились карточки приложений.");
        // Resetting ItemsSource can briefly realize row zero before the queued anchor restore.
        // Wait for the same rows as on a normal restore, without scrolling on the user's behalf.
        var pressureRestore = await MeasureAppCardBenchmarkRestore(list, outer, pressureBefore, anchor, token);
        var pressureAfter = pressureRestore.View;
        if (list.Items.Count != count)
            throw new InvalidOperationException("После очистки изменилось количество карточек.");
        bool pressureVisibleRowsPreserved = AppCardBenchmarkVisibleRowsMatch(pressureBefore, pressureAfter);
        // The virtualized extent is estimated after a reset. Judge scroll by the rows and their placement.
        bool pressureScrollPreserved = pressureVisibleRowsPreserved && AppCardBenchmarkRowPositionsMatch(pressureBefore, pressureAfter);

        Store.Atomic(reportPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            Applications = count,
            Smoke = smoke,
            TunnelStarted = engine.Running,
            Virtualized = list.ItemsSource != null,
            WindowWidth = root.ActualWidth,
            WindowHeight = root.ActualHeight,
            ScrollRoundTripPassed = true,
            Pressure = new
            {
                HiddenItems = pressureItemsHidden,
                pressureRestore.FirstFrameMilliseconds,
                pressureRestore.VisibleRowsReadyMilliseconds,
                ScrollPreserved = pressureScrollPreserved,
                OffsetsMatch = AppCardBenchmarkOffsetsMatch(pressureBefore, pressureAfter),
                VisibleRowsPreserved = pressureVisibleRowsPreserved,
                SelectionPreserved = true,
                ExpansionPreserved = true,
                Before = pressureBefore,
                After = pressureAfter
            },
            Cycles = results
        }, Store.JsonOptions));
        ReportStage("finished");
    }

    async Task PrepareAppCardBenchmark(ListView list, int anchor, CancellationToken token)
    {
        await ScrollAppCardBenchmark(list, anchor, token);
        var (_, card, selection, _) = FindAppCardBenchmarkRow(list, anchor)
            ?? throw new InvalidOperationException("Не найдена карточка для проверки.");
        selection.IsChecked = true;
        card.IsExpanded = true;
        root.UpdateLayout();
        await ScrollAppCardBenchmark(list, anchor, token);
    }

    async Task ScrollAppCardBenchmark(ListView list, int index, CancellationToken token)
    {
        await AppCardBenchmarkWait("Нет элементов для проверки прокрутки.", token, () => list.Items.Count > index);
        root.UpdateLayout();
        list.ScrollIntoView(list.Items[index], ScrollIntoViewAlignment.Leading);
        await AppCardBenchmarkWait("Прокрутка не показала нужную строку.", token, () =>
        {
            var view = ReadAppCardBenchmarkView(list, C<ScrollViewer>("MainScroll"));
            return view.VisibleRows.Any(row => row.Index == index && AppCardBenchmarkRowReady(row));
        });
    }

    async Task<AppCardBenchmarkRestore> MeasureAppCardBenchmarkRestore(ListView list, ScrollViewer outer,
        AppCardBenchmarkView before, int anchor, CancellationToken token)
    {
        var completion = new TaskCompletionSource<AppCardBenchmarkRestore>(TaskCreationOptions.RunContinuationsAsynchronously);
        long started = 0;
        double? firstFrame = null;
        void Rendered(object? sender, object args)
        {
            if (started == 0 || !AppWindow.IsVisible)
                return;
            double milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            firstFrame ??= milliseconds;
            if (inTray)
                return;
            try
            {
                var view = ReadAppCardBenchmarkView(list, outer);
                if (AppCardBenchmarkReady(view, anchor) && C<Button>("RemoveApps").IsEnabled &&
                    AppCardBenchmarkVisibleRowsMatch(before, view) && AppCardBenchmarkRowPositionsMatch(before, view))
                    completion.TrySetResult(new(firstFrame.Value, milliseconds, AppCardBenchmarkOffsetsMatch(before, view), view));
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
        CompositionTarget.Rendering += Rendered;
        try
        {
            started = Stopwatch.GetTimestamp();
            Restore();
            try
            {
                return await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            }
            catch (TimeoutException)
            {
                var after = ReadAppCardBenchmarkView(list, outer);
                throw new InvalidOperationException("После возврата изменились прокрутка, карточки или их состояние. " +
                    JsonSerializer.Serialize(new
                    {
                        Before = before,
                        After = after,
                        FirstFrame = firstFrame
                    }));
            }
        }
        finally { CompositionTarget.Rendering -= Rendered; }
    }

    static async Task AppCardBenchmarkWait(string failure, CancellationToken token, Func<bool> ready)
    {
        var timeout = Stopwatch.StartNew();
        while (!ready())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(15))
                throw new InvalidOperationException(failure);
            await Task.Delay(16, token);
        }
    }

    static (Grid Header, Expander Card, CheckBox Selection, Image Icon)? FindAppCardBenchmarkRow(ListView list, int index)
    {
        if (list.ContainerFromIndex(index) is not ListViewItem item || item.ActualHeight <= 0)
            return null;
        var card = item.Content as Expander ?? VisualDescendants<Expander>(item).FirstOrDefault();
        if (card?.Header is not Grid header)
            return null;
        var selection = header.Children.OfType<CheckBox>().FirstOrDefault();
        var icon = VisualDescendants<Image>(header).FirstOrDefault();
        return selection != null && icon != null ? (header, card, selection, icon) : null;
    }

    AppCardBenchmarkView ReadAppCardBenchmarkView(ListView list, ScrollViewer outer)
    {
        var scroll = VisualDescendants<ScrollViewer>(list).FirstOrDefault();
        if (scroll == null)
            return new(0, outer.VerticalOffset, 0, 0, []);
        var viewport = VisualDescendants<ScrollContentPresenter>(scroll).FirstOrDefault() as FrameworkElement ?? scroll;
        double viewportHeight = scroll.ViewportHeight;
        var outerBounds = new Windows.Foundation.Rect(0, 0, outer.ViewportWidth, outer.ViewportHeight);
        int realized = 0;
        var rows = new List<AppCardBenchmarkRow>();
        for (int index = 0; index < list.Items.Count; index++)
        {
            var row = FindAppCardBenchmarkRow(list, index);
            if (row is not { } card)
                continue;
            realized++;
            var inner = VisualBounds(card.Header, viewport);
            var window = VisualBounds(card.Header, outer);
            if (inner.Bottom <= 1 || inner.Top >= viewportHeight - 1 ||
                window.Bottom <= 1 || window.Top >= outerBounds.Height - 1 ||
                window.Right <= 1 || window.Left >= outerBounds.Width - 1)
                continue;
            string name = VisualDescendants<TextBlock>(card.Header).Any(text => text.Text == AppCardBenchmarkName(index))
                ? AppCardBenchmarkName(index) : "";
            rows.Add(new(index, name, card.Selection.IsChecked == true, card.Card.IsExpanded,
                !card.Card.IsExpanded || card.Card.Content is StackPanel { Children.Count: 1 }, card.Icon.Source != null, inner.Top));
        }
        return new(scroll.VerticalOffset, outer.VerticalOffset, viewportHeight, realized, [.. rows]);
    }

    static string AppCardBenchmarkName(int index) => $"Приложение {index + 1:000}";
    static bool AppCardBenchmarkRowReady(AppCardBenchmarkRow row) =>
        row.Name == AppCardBenchmarkName(row.Index) && row.DetailsReady && row.IconReady;

    static bool AppCardBenchmarkReady(AppCardBenchmarkView view, int anchor) =>
        view.VisibleRows.Any(row => row.Index == anchor && row.Selected && row.Expanded) &&
        view.VisibleRows.All(row => AppCardBenchmarkRowReady(row) &&
            (row.Index == anchor || !row.Selected && !row.Expanded));

    static bool AppCardBenchmarkOffsetsMatch(AppCardBenchmarkView first, AppCardBenchmarkView second) =>
        Math.Abs(first.ListOffset - second.ListOffset) <= 1 &&
        Math.Abs(first.WindowOffset - second.WindowOffset) <= 1;

    static bool AppCardBenchmarkVisibleRowsMatch(AppCardBenchmarkView first, AppCardBenchmarkView second) =>
        first.VisibleRows.Select(row => row.Index).SequenceEqual(second.VisibleRows.Select(row => row.Index));

    static bool AppCardBenchmarkRowPositionsMatch(AppCardBenchmarkView first, AppCardBenchmarkView second) =>
        Math.Abs(first.WindowOffset - second.WindowOffset) <= 1 &&
        first.VisibleRows.Zip(second.VisibleRows, (old, current) => Math.Abs(old.Top - current.Top) <= 1).All(match => match);

    readonly record struct AppCardBenchmarkMemory(long PrivateWorkingSetBytes, long WorkingSetBytes, long PrivateCommitBytes)
    {
        internal static AppCardBenchmarkMemory Read(Process process)
        {
            uint size = (uint)Marshal.SizeOf<AppCardBenchmarkMemoryCounters>();
            var counters = new AppCardBenchmarkMemoryCounters { Size = size };
            if (!AppCardBenchmarkGetProcessMemoryInfo(process.Handle, ref counters, size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new((long)counters.PrivateWorkingSetSize, (long)counters.WorkingSetSize, (long)counters.PrivateUsage);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AppCardBenchmarkMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AppCardBenchmarkGetProcessMemoryInfo(nint process, ref AppCardBenchmarkMemoryCounters counters, uint size);
}
#endif
