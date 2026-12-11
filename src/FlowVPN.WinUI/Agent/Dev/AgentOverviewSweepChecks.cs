#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed record SweepRow(string Direction, int Target, double Width, double Height, double SidebarWidth,
        double MainLeft, double MainRight, double CardRight, double RightGap, double? ToggleRight, double? ToggleRightGap,
        bool Overview, bool Toggle, double? PaneLeft, double? PaneTop, double? PaneWidth, double? PaneHeight,
        double? SpaceBeforePane, bool CommandsOK, bool Overlap, bool HeaderTrimmed, int RecentCount, int RecentTrimmed,
        double HeaderWidth, double HeaderHeight, double ModelWidth, double ModelHeight, double RecentHeight, double OpenButtonWidth,
        string Format, string Actions, double ColumnWidth, bool EntryLabelVisible, bool ModelVisible,
        double EntryCenterX, double EntryCenterY, double EntryRightGap, int TabEntries, bool EntryHittable,
        double CardLeft, double CardTop, double CardHeight, double StatusLayoutLeft, double StatusLayoutWidth, double MainRightPadding);

    sealed record SweepShot(int Target, double Width, bool Overview, string File, SweepRow Measurement);
    sealed record ProfileSweepRow(int Target, double Width, bool Overview, double AvailableWidth, double ContentWidth,
        int RoutingColumn, double SourceWidth, double RoutingWidth, double SourceLeft, double RoutingLeft,
        bool Overlap, string? File);

    async Task VerifyAgentOverviewSweep()
    {
        if (!Entry.AgentLabOverviewSweep || !Entry.Preview || !settings.AgentEnabled || engine.Running || engine.Busy)
            throw new InvalidOperationException("Overview measurements require the isolated idle AgentDev window.");
        timer.Stop();
        var presenter = AppWindow.Presenter as OverlappedPresenter ?? throw new InvalidOperationException("The sweep requires a desktop window.");
        bool maximized = presenter.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter.Restore();
            await Task.Delay(200);
        }
        var initialSize = AppWindow.Size;
        var initialPosition = AppWindow.Position;
        int initialPage = page;
        double scale = root.XamlRoot.RasterizationScale;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int chromeX = initialSize.Width - (int)Math.Round(root.ActualWidth * scale);
        int chromeY = initialSize.Height - (int)Math.Round(root.ActualHeight * scale);
        int limit = Math.Min(1800, (int)Math.Round(work.Width / scale));
        int low = Math.Min(1000, limit);
        int heightLimit = (int)Math.Floor((work.Height - chromeY) / scale);
        int height = int.TryParse(Environment.GetEnvironmentVariable("FLOWVPN_AGENT_SWEEP_HEIGHT"), out int preferred)
            ? Math.Clamp(preferred, Math.Min(560, heightLimit), heightLimit) : Math.Min(840, heightLimit);
        int heightPixels = (int)Math.Round(height * scale) + chromeY;
        var main = C<Grid>("MainArea");
        var card = C<Border>("ConnectionCard");
        var sidebar = C<ColumnDefinition>("SidebarColumn");
        var statusPanel = C<StackPanel>("OperationStatusPanel");
        int firstOverview = (int)MinAgentOverviewWindow;
        int approachStart = (int)OverviewWorkspaceWidth;
        bool Overview() => agentCompact && agentPane?.Visibility == Visibility.Visible;
        static double Dip(double value) => Math.Round(value, 2);
        bool Shown(FrameworkElement? element)
        {
            if (element == null || !element.IsLoaded)
                return false;
            for (DependencyObject? ancestor = element; ancestor != null; ancestor = VisualTreeHelper.GetParent(ancestor))
            {
                if (ancestor is UIElement { Visibility: Visibility.Collapsed })
                    return false;
                if (ReferenceEquals(ancestor, root))
                    return true;
            }
            return false;
        }
        string Format() => Overview() ? CurrentAgentOverviewFormat.ToString().ToLowerInvariant() : "shortcut";
        (string Format, bool EntryLabel, bool Model) Features() => (Format(),
            Overview() && Shown(AgentView<FrameworkElement>("OverviewEntryLabel")),
            Overview() && Shown(AgentView<FrameworkElement>("OverviewModel")));

        async Task Resize(int target)
        {
            int pixels = (int)Math.Round(target * scale);
            AppWindow.Resize(new(pixels + chromeX, heightPixels));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            (double Width, double Main, double Sidebar, double Column, double Pane, double Height, double EntryX, double EntryY)? previous = null;
            int steady = 0;
            try
            {
                while (steady < 3)
                {
                    // The production SizeChanged and composition/layout passes must settle independently.
                    // In particular, don't force Responsive or UpdateLayout here.
                    await Task.Delay(19, timeout.Token);
                    var entry = Overview() ? AgentView<Button>("ExpandOverview") : agentToggle;
                    var entryBox = VisualBounds(entry, root);
                    var now = (root.ActualWidth, main.ActualWidth, sidebar.ActualWidth, agentColumn.ActualWidth,
                        agentPane?.ActualWidth ?? 0, agentPane?.ActualHeight ?? 0, Dip(entryBox.X), Dip(entryBox.Y));
                    steady = Math.Abs(root.ActualWidth * scale - pixels) <= 1 && previous == now ? steady + 1 : 0;
                    previous = now;
                }
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException($"The window did not settle at {target} DIP ({root.ActualWidth:F2} observed).");
            }
        }

        SweepRow Measure(string direction, int target)
        {
            var page = VisualBounds(main, root);
            var realCard = VisualBounds(card, root);
            bool overview = Overview(), toggle = agentToggle.Visibility == Visibility.Visible;
            double? toggleRight = toggle ? Dip(VisualBounds(agentToggle, root).Right) : null;
            var box = overview ? VisualBounds(agentPane!, root) : default;
            var header = overview ? AgentView<TextBlock>("OverviewTitle") : null;
            var recent = overview ? AgentView<StackPanel>("RecentChats") : null;
            var model = overview ? AgentView<TextBlock>("OverviewModel") : null;
            if (!Shown(header))
                header = null;
            if (!Shown(recent))
                recent = null;
            if (!Shown(model))
                model = null;
            var open = overview ? AgentView<Button>("ExpandOverview") : null;
            var entry = open ?? agentToggle;
            var entryBox = VisualBounds(entry, root);
            var center = new Windows.Foundation.Point(entryBox.X + entryBox.Width / 2, entryBox.Y + entryBox.Height / 2);
            var hit = VisualTreeHelper.FindElementsInHostCoordinates(center, root).FirstOrDefault();
            bool hitEntry = false;
            for (DependencyObject? item = hit; item != null; item = VisualTreeHelper.GetParent(item))
                if (ReferenceEquals(item, entry))
                {
                    hitEntry = true;
                    break;
                }
            var paneEntry = agentPane?.FindName("ExpandOverview") as Button;
            int tabEntries = new[] { agentToggle, paneEntry }.Count(b => b != null && Shown(b) && b.IsEnabled && b.IsTabStop);
            bool Available(Button? button)
            {
                if (button == null || !button.IsEnabled || !Shown(button))
                    return false;
                var b = VisualBounds(button, root);
                return b.Width >= 24 && b.Height >= 24 && b.Left >= box.Left - 1 && b.Top >= box.Top - 1 &&
                    b.Right <= box.Right + 1 && b.Bottom <= box.Bottom + 1;
            }
            var features = Features();
            bool shortcut = toggle && agentToggle.IsEnabled && agentToggle.ActualWidth >= 24;
            bool canOpen = Available(open);
            bool library = overview && Available(AgentView<Button>("LibraryCommand"));
            bool fresh = overview && Available(AgentView<Button>("Fresh"));
            bool full = features.Format == "full";
            bool commands = overview ? !shortcut && canOpen && library == full && fresh == full : shortcut;
            string actions = string.Join("|", new[] { (shortcut, "Shortcut"), (canOpen, "Open"), (library, "Library"), (fresh, "New") }
                .Where(action => action.Item1).Select(action => action.Item2));
            double gap = root.ActualWidth - realCard.Right;
            return new(direction, target, Dip(root.ActualWidth), Dip(root.ActualHeight), Dip(sidebar.ActualWidth), Dip(page.Left), Dip(page.Right),
                Dip(realCard.Right), Dip(gap), toggleRight, toggleRight.HasValue ? Dip(root.ActualWidth - toggleRight.Value) : null,
                overview, toggle, overview ? Dip(box.Left) : null, overview ? Dip(box.Top) : null, overview ? Dip(box.Width) : null,
                overview ? Dip(box.Height) : null, overview ? Dip(box.Left - realCard.Right) : null, commands,
                overview && (box.Left < realCard.Right - 1 || box.Right > root.ActualWidth + 1 || box.Bottom > root.ActualHeight + 1),
                header?.IsTextTrimmed == true, recent?.Children.Count ?? 0,
                recent == null ? 0 : VisualDescendants<TextBlock>(recent).Count(t => t.IsTextTrimmed),
                Dip(header?.ActualWidth ?? 0), Dip(header?.ActualHeight ?? 0), Dip(model?.ActualWidth ?? 0), Dip(model?.ActualHeight ?? 0),
                Dip(recent?.ActualHeight ?? 0), Dip(open?.ActualWidth ?? 0), features.Format, actions,
                Dip(agentColumn.ActualWidth), features.EntryLabel, features.Model,
                Dip(center.X), Dip(center.Y), Dip(root.ActualWidth - entryBox.Right), tabEntries, hitEntry,
                Dip(realCard.Left), Dip(realCard.Top), Dip(realCard.Height),
                Dip(VisualBounds(C<ScrollViewer>("MainScroll"), root).Left + statusPanel.Margin.Left), Dip(statusPanel.Width), Dip(main.Padding.Right));
        }

        try
        {
            Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
            SelectPage(0);
            await SetAgentPane(true);
            var names = new[] { "Маршруты рабочих приложений", "Проверка подключения", "Статистика трафика" };
            for (int i = 0; i < names.Length; i++)
            {
                string id = (i + 1).ToString("x32");
                conversations.Add(id, new(id, names[i], "network", DateTimeOffset.UnixEpoch.AddMinutes(i), MessageCount: 2));
            }
            agentAccount = AgentAccounts.List(true).First(a => a.BaseUrl == AgentLabFixtures.Primary);
            agentModel = new(AgentLabFixtures.Model, "Модель лаборатории", agentAccount.BaseUrl, false, false, "chat-completions");
            await SetAgentPane(false);
            AppWindow.Move(new(work.X, work.Y));
            // A discovery pass locates every changing interval on the actual monitor in both directions.
            var coarse = new SortedSet<int> { low, limit };
            void Add(int n)
            {
                if (n >= low && n <= limit)
                    coarse.Add(n);
            }
            foreach (var n in new[] { 1100, 1200, 1231, 1249, 1344, 1360, 1400, 1440, 1450, 1536, 1544, 1600, 1688, 1707, 1710, 1750, 1800 })
                Add(n);
            for (int n = 1250; n <= 1710; n += 12)
                Add(n);
            var grid = new SortedSet<int>(coarse);
            for (int n = Math.Max(low, approachStart - 1); n <= Math.Min(limit, firstOverview + 1); n++)
                grid.Add(n);
            async Task Probe(IEnumerable<int> path)
            {
                int? last = null;
                (string Format, bool EntryLabel, bool Model)? previous = null;
                foreach (int n in path)
                {
                    await Resize(n);
                    var current = Features();
                    if (last.HasValue && current != previous)
                        for (int j = Math.Max(low, Math.Min(last.Value, n) - 3); j <= Math.Min(limit, Math.Max(last.Value, n) + 3); j++)
                            grid.Add(j);
                    previous = current;
                    last = n;
                }
            }
            await Probe(coarse);
            await Probe(coarse.Reverse());
            var requestedShots = new SortedSet<int>();
            foreach (var value in (Environment.GetEnvironmentVariable("FLOWVPN_AGENT_SWEEP_SHOTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(value.Trim(), out int n) || n < low || n > limit)
                    throw new ArgumentException($"Screenshot widths must be integers from {low} through {limit} DIP.");
                requestedShots.Add(n);
                grid.Add(n);
            }
            var samples = new List<SweepRow>();
            foreach (bool ascending in new[] { true, false })
                foreach (int n in ascending ? grid : grid.Reverse())
                {
                    await Resize(n);
                    samples.Add(Measure(ascending ? "grow" : "shrink", n));
                }
            var grow = samples.Where(s => s.Direction == "grow").ToArray();
            var shrink = samples.Where(s => s.Direction == "shrink").ToArray();
            static int[] Crossings(SweepRow[] run) => [.. run.Zip(run.Skip(1))
                .Where(pair => pair.First.Overview != pair.Second.Overview).Select(pair => pair.Second.Target)];
            int[] growthTransitions = Crossings(grow), shrinkTransitions = Crossings(shrink);
            static (string Format, bool Label, bool Model) State(SweepRow row) => (row.Format, row.EntryLabelVisible, row.ModelVisible);
            static List<object> FormatTransitions(SweepRow[] run) => [.. run.Zip(run.Skip(1))
                .Where(pair => State(pair.First) != State(pair.Second))
                .Select(pair => (object)new { from = pair.First.Format, to = pair.Second.Format, target = pair.Second.Target,
                    width = pair.Second.Width, labelVisible = pair.Second.EntryLabelVisible, modelVisible = pair.Second.ModelVisible })];
            var formatGrowthTransitions = FormatTransitions(grow);
            var formatShrinkTransitions = FormatTransitions(shrink);
            var growingPane = grow.Zip(grow.Skip(1)).Where(p => p.First.Overview && p.Second.Overview);
            var nonMonotonicWidths = growingPane.Where(p => p.Second.SidebarWidth < p.First.SidebarWidth - 1 ||
                p.Second.MainRight - p.Second.MainLeft < p.First.MainRight - p.First.MainLeft - 1 ||
                p.Second.PaneWidth < p.First.PaneWidth - 1).Select(p => p.Second.Target).ToArray();
            if (requestedShots.Count == 0)
            {
                foreach (int n in new[] { low, 1300, 1400, 1500, limit })
                    requestedShots.Add(Math.Clamp(n, low, limit));
                foreach (var change in grow.Zip(grow.Skip(1)).Where(p => p.First.Format != p.Second.Format))
                    requestedShots.Add(change.Second.Target);
                if (growthTransitions.Length != 0)
                {
                    int first = growthTransitions[0];
                    foreach (int n in new[] { first - 1, first, first + 12 })
                        requestedShots.Add(Math.Clamp(n, low, limit));
                }
            }
            var screenshots = new List<SweepShot>();
            foreach (int n in requestedShots)
            {
                await Resize(n);
                string name = "overview-sweep-" + n;
                var measurement = Measure("capture", n);
                await CaptureElement(root, name);
                screenshots.Add(new(n, measurement.Width, measurement.Overview, "design-preview/" + name + ".png", measurement));
            }
            var profileSettings = new List<ProfileSweepRow>();
            SelectPage(4);
            foreach (int n in new[] { 1344, 1360, 1400, 1440, 1536, 1688, limit }.Where(n => n >= low && n <= limit).Distinct().Order())
            {
                await Resize(n);
                var scroll = C<ScrollViewer>("ProfileSettingsScroll");
                var content = C<StackPanel>("ProfileSettingsContent");
                var source = VisualBounds(C<Border>("ProfileConnectionCard"), root);
                var routing = C<Border>("ProfileRoutingCard");
                var route = VisualBounds(routing, root);
                bool overlap = source.Left < route.Right - 1 && source.Right > route.Left + 1 &&
                    source.Top < route.Bottom - 1 && source.Bottom > route.Top + 1;
                string? file = null;
                if (n is 1360 or 1440 or 1688)
                {
                    string name = "overview-sweep-profile-" + n;
                    await CaptureElement(root, name);
                    file = "design-preview/" + name + ".png";
                }
                profileSettings.Add(new(n, Dip(root.ActualWidth), Overview(), Dip(scroll.ViewportWidth), Dip(content.ActualWidth),
                    Grid.GetColumn(routing), Dip(source.Width), Dip(route.Width), Dip(source.Left), Dip(route.Left), overlap, file));
            }
            int[] geometryDifferences = [.. grow.Zip(shrink.Reverse()).Where(pair =>
                (pair.First with { Direction = "shrink" }) != pair.Second).Select(pair => pair.First.Target)];
            var tests = new List<string>();
            var issues = new List<string>();
            void Record(bool pass, string text)
            {
                (pass ? tests : issues).Add(text);
            }
            Record(samples.Count == grid.Count * 2, "Measured every requested width in both directions");
            Record(!engine.Running && !engine.Busy, "The sweep used no VPN tunnel");
            Record(samples.All(s => s.Overview != s.Toggle), "The overview card and the standalone shortcut never appear together");
            var hiddenColumnWidths = samples.Where(s => !s.Overview && s.ColumnWidth > 1).Select(s => s.Target).Distinct().Order().ToArray();
            Record(hiddenColumnWidths.Length == 0, "A hidden overview reserves no width in the right-hand column");
            Record(samples.All(s => s.TabEntries == 1 && s.Actions.Split('|').Count(a => a is "Open" or "Shortcut") == 1),
                "Every width has exactly one visible opening action in keyboard navigation");
            var boundary = grow.Zip(grow.Skip(1)).Where(p => !p.First.Overview && p.Second.Overview).ToArray();
            var boundaryGeometry = boundary.Select(p => new
            {
                hiddenAt = p.First.Width,
                visibleAt = p.Second.Width,
                freeBefore = Dip(p.First.Width - p.First.MainRight),
                columnBefore = p.First.ColumnWidth,
                columnAfter = p.Second.ColumnWidth,
                sidebarDelta = Dip(p.Second.SidebarWidth - p.First.SidebarWidth),
                pageLeftDelta = Dip(p.Second.MainLeft - p.First.MainLeft),
                pageRightDelta = Dip(p.Second.MainRight - p.First.MainRight),
                contentRightDelta = Dip(p.Second.CardRight - p.First.CardRight),
                cardTopDelta = Dip(p.Second.CardTop - p.First.CardTop),
                cardHeightDelta = Dip(p.Second.CardHeight - p.First.CardHeight),
                entryCenterXDelta = Dip(p.Second.EntryCenterX - p.First.EntryCenterX),
                entryCenterYDelta = Dip(p.Second.EntryCenterY - p.First.EntryCenterY)
            }).ToArray();
            Record(boundaryGeometry.All(b => Math.Abs(b.pageLeftDelta) <= 1.5 &&
                Math.Abs(b.contentRightDelta) <= 1.5 && Math.Abs(b.sidebarDelta) <= 1.5 &&
                Math.Abs(b.cardTopDelta) <= 1 && Math.Abs(b.cardHeightDelta) <= 1),
                "An adjacent-DIP transition preserves the actual profile card and workspace edges");
            Record(boundaryGeometry.All(b => Math.Abs(b.entryCenterXDelta) <= 3 && Math.Abs(b.entryCenterYDelta) <= 3),
                "The chat shortcut and its rail successor share a center within three DIPs");
            var approach = samples.Where(s => s.Target >= approachStart && s.Target <= firstOverview).ToArray();
            Record(approach.All(s => s.EntryRightGap is >= -1 and <= 29 && s.EntryHittable),
                "The opening button stays clickable and within 29 DIPs of the right edge throughout the approach");
            if (approach.Length > 0)
                Record(approach.All(s => Math.Abs(s.CardTop - approach[0].CardTop) <= 1 && Math.Abs(s.CardHeight - approach[0].CardHeight) <= 1),
                    "The connection card stays at its original height and vertical position at every approach DIP in both directions");
            Record(samples.All(s => s.CommandsOK), "Visible overview commands fit within the card");
            Record(samples.All(s => !s.Overlap), "The overview clears the profile card and viewport edges");
            Record(geometryDifferences.Length == 0, "Both measurement directions agree");
            Record(samples.Where(s => s.Overview).All(s => !s.HeaderTrimmed), "Visible overview headings fit without ellipses");
            Record(grow.Zip(grow.Skip(1)).Concat(shrink.Zip(shrink.Skip(1))).Where(p => State(p.First) != State(p.Second))
                .All(p => Math.Abs(p.First.Target - p.Second.Target) == 1), "Each visible command, label or format change is sampled at adjacent DIPs");
            Record(nonMonotonicWidths.Length == 0, "Growing the overview preserves or increases page, sidebar and card width");
            var plateau = grow.Where(s => s.Target >= approachStart && s.Target <= approachStart + MaxAgentOverviewColumn).ToArray();
            if (plateau.Length > 0)
                Record(plateau.All(s => Math.Abs(s.SidebarWidth - plateau[0].SidebarWidth) <= 1 &&
                    Math.Abs(s.CardLeft - plateau[0].CardLeft) <= 1 && Math.Abs(s.CardRight - plateau[0].CardRight) <= 1 &&
                    Math.Abs(s.StatusLayoutLeft - plateau[0].StatusLayoutLeft) <= 1 && Math.Abs(s.StatusLayoutWidth - plateau[0].StatusLayoutWidth) <= 1),
                    "The profile card, sidebar and status panel retain their content alignment as the entry moves");
            Record(profileSettings.Count > 0 && profileSettings.All(s => s.ContentWidth > 0 && s.SourceWidth > 0 && s.RoutingWidth > 0 && !s.Overlap),
                "Profile settings cards remain visible and do not overlap");
            if (growthTransitions.Length > 0 || shrinkTransitions.Length > 0)
                Record(growthTransitions.Length == 1 && shrinkTransitions.Length == 1 &&
                    growthTransitions[0] == shrinkTransitions[0] + 1, "The overview changes once in each direction on adjacent DIP samples");
            var expectedFormats = new (string Format, int At)[] { ("shortcut", low), ("rail", 1232), ("compact", 1328), ("full", 1440) };
            var coveredFormats = grow.Select(s => s.Format).Distinct().ToArray();
            var outsideDisplayRange = expectedFormats.Where(f => f.At > limit).Select(f => f.Format).ToArray();
            Record(expectedFormats.Where(f => f.At <= limit).All(f => coveredFormats.Contains(f.Format)),
                "All overview formats reachable on this display are present");
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
            Store.Atomic(Path.Combine(Store.Data, "agent-overview-sweep.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                label = Environment.GetEnvironmentVariable("FLOWVPN_AGENT_SWEEP_LABEL") ?? "",
                scale,
                workAreaWidthPixels = work.Width,
                workAreaHeightPixels = work.Height,
                low,
                limit,
                screenshotHeight = height,
                passed = tests.Count,
                tests,
                issues,
                tunnelStarted = engine.Running,
                growthTransitions,
                shrinkTransitions,
                formatGrowthTransitions,
                formatShrinkTransitions,
                geometryDifferences,
                nonMonotonicWidths,
                hiddenColumnWidths,
                boundaryGeometry,
                coveredFormats,
                outsideDisplayRange,
                coverage = outsideDisplayRange.Length == 0 ? "full" : "partial",
                samples,
                screenshots,
                profileSettings
            }, options));
            WriteSweepCsv(samples, options);
        }
        finally
        {
            SelectPage(initialPage);
            AppWindow.Move(initialPosition);
            AppWindow.Resize(initialSize);
            if (maximized)
                presenter.Maximize();
        }
    }

    static void WriteSweepCsv(List<SweepRow> rows, JsonSerializerOptions options)
    {
        var output = new StringBuilder();
        foreach (var row in rows)
        {
            var fields = JsonSerializer.SerializeToElement(row, options).EnumerateObject().ToArray();
            if (output.Length == 0)
                output.AppendLine(string.Join(",", fields.Select(field => field.Name)));
            // All string columns are fixed tokens; multiple actions use a pipe.
            output.AppendLine(string.Join(",", fields.Select(field => field.Value.ValueKind == JsonValueKind.Null ? "" : field.Value.ToString())));
        }
        Store.Atomic(Path.Combine(Store.Data, "agent-overview-sweep.csv"), Encoding.UTF8.GetBytes(output.ToString()));
    }
}
#endif
