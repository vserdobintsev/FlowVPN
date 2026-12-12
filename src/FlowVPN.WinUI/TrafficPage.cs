using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    TrafficTimeline Timeline => engine.Timeline;
    readonly DispatcherTimer trafficTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer trafficSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly HashSet<string> expandedTrafficGroups = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, TrafficGroupRow> realizedTrafficRows = [];
    IReadOnlyList<TrafficConnectionGroup> trafficGroups = [];
    TrafficGrouping trafficGrouping;
    readonly record struct TrafficAnchor(string Key, double Top);
    TrafficAnchor? savedTrafficAnchor;
    TrafficPoint[] trafficPlotPoints = [], pausedTrafficPoints = [];
    CoreTrafficSnapshot? pausedTraffic;
    string displayedTrafficSession = "";
    CoreSnapshot? pausedConnections, renderedConnections, observedConnections;
    bool trafficSearchDirty;
    long observedConnectionsAt, observedConnectionsAge, pausedConnectionsAge;
    string pausedControlError = "";
    DateTimeOffset trafficPlotStart, trafficPlotEnd, pausedTrafficEnd;
    int trafficQueued, trafficHoverIndex = -1;
    bool trafficHooked, trafficPaused;
    bool? trafficPauseRendered;
    readonly record struct TrafficChartKey(string Session, bool Paused, TrafficPoint[]? FrozenPoints, int Minutes, double Width, double Height, long EndSecond);
    TrafficChartKey? renderedTrafficChart;
    DateTimeOffset TrafficNow => Timeline.Now;
    bool TrafficVisible => trafficHooked && !windowClosed && page == 10 && AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    sealed class TrafficGroupRow(Expander? control = null)
    {
        public int Index;
        public required TrafficConnectionGroup Group
        {
            get; set;
        }
        public readonly Expander Control = control ?? new();
        public readonly TextBlock Name = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        public readonly TextBlock Summary = new() { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
        public readonly StackPanel Connections = new() { Spacing = 10 };
        public readonly Dictionary<(string Id, int Occurrence), TrafficConnectionRow> Items = [];
    }

    sealed class TrafficConnectionRow
    {
        public readonly StackPanel Panel = new() { Spacing = 3 };
        readonly TextBlock name = new() { TextWrapping = TextWrapping.Wrap };
        readonly TextBlock counters = new() { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
        CoreConnection? previous;

        public TrafficConnectionRow()
        {
            Panel.Children.Add(name);
            Panel.Children.Add(counters);
        }

        public void Update(CoreConnection connection, TrafficGrouping grouping)
        {
            if (previous == connection)
                return;
            if (previous == null || previous.ProcessPath != connection.ProcessPath || previous.Host != connection.Host ||
                previous.DestinationIp != connection.DestinationIp)
            {
                string address = TrafficConnectionGroups.Address(connection);
                name.Text = grouping == TrafficGrouping.Application ? address : TrafficConnectionGroups.Application(connection);
                ToolTipService.SetToolTip(Panel, $"{connection.ProcessPath}\n{address}\n{connection.DestinationIp}");
            }
            string route = connection.Route switch
            {
                "vpn" => "VPN",
                "direct" => "Напрямую",
                _ => connection.Route
            };
            string ip = connection.DestinationIp.Length > 0 && connection.Host.Length > 0 ? connection.DestinationIp + " · " : "";
            counters.Text = $"{ip}{route} · ↓ {TrafficBytes(connection.Downloaded)} · ↑ {TrafficBytes(connection.Uploaded)}";
            previous = connection;
        }
    }

    void HookTraffic()
    {
        trafficHooked = true;
        engine.TrafficChanged += TrafficChanged;
        trafficTimer.Tick += (_, _) => UpdateTrafficPage();
        C<ComboBox>("TrafficRange").SelectionChanged += (_, _) => RenderTrafficChart();
        C<Button>("TrafficPause").Click += (_, _) =>
        {
            if (trafficPaused)
                ResumeTraffic();
            else if (engine.Traffic is { } snapshot && engine.ActiveProfileId == Profile?.Id)
            {
                pausedTraffic = snapshot with
                {
                    SampleAgeMilliseconds = TrafficAge(snapshot),
                    TotalsAgeMilliseconds = TrafficAge(snapshot, totals: true)
                };
                pausedConnections = engine.Snapshot;
                pausedConnectionsAge = ConnectionAge(pausedConnections);
                pausedControlError = engine.ControlError;
                renderedConnections = null;
                pausedTrafficPoints = Timeline.Copy();
                pausedTrafficEnd = TrafficNow;
                trafficPaused = true;
            }
            UpdateTrafficPage();
        };
        C<Button>("TrafficActiveProfileButton").Click += (_, _) =>
        {
            var list = C<ListView>("ProfileList");
            var item = list.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag is VpnProfile p && p.Id == engine.ActiveProfileId);
            if (item != null)
            {
                list.SelectedItem = item;
                SelectPage(10);
            }
        };
        C<Expander>("TrafficDetails").Expanding += (_, _) => UpdateTrafficConnections(force: true);
        C<ComboBox>("TrafficGrouping").SelectionChanged += (_, _) => UpdateTrafficConnections(force: true);
        C<ComboBox>("TrafficSort").SelectionChanged += (_, _) => UpdateTrafficConnections(force: true);
        var groups = C<ItemsRepeater>("TrafficGroups");
        groups.ElementPrepared += PrepareTrafficRow;
        groups.ElementClearing += ClearTrafficRow;
        trafficSearchTimer.Tick += (_, _) =>
        {
            trafficSearchTimer.Stop();
            if (C<Expander>("TrafficDetails").IsExpanded)
                UpdateTrafficConnections(force: true, searchEdited: true);
        };
        C<TextBox>("TrafficSearch").TextChanged += (_, _) =>
        {
            trafficSearchTimer.Stop();
            // A hidden tab stops the debounce timer. A null snapshot on return must
            // still replace stale results from the previous filter.
            trafficSearchDirty = true;
            if (TrafficVisible && C<Expander>("TrafficDetails").IsExpanded)
                trafficSearchTimer.Start();
        };
        C<Grid>("TrafficPlot").SizeChanged += (_, _) => RenderTrafficChart();
        C<Grid>("TrafficDetailsControls").SizeChanged += (_, _) => LayoutTrafficControls();
        var chart = C<ContentControl>("TrafficChart");
        chart.PointerMoved += TrafficPointerMoved;
        chart.PointerExited += (_, _) => HideTrafficCursor();
        chart.LostFocus += (_, _) => HideTrafficCursor();
        chart.KeyDown += TrafficChartKeyDown;
        UpdateTrafficPage();
    }

    void DisposeTraffic()
    {
        engine.TrafficChanged -= TrafficChanged;
        trafficTimer.Stop();
        trafficHooked = false;
        ClearTrafficGroups();
        var groups = C<ItemsRepeater>("TrafficGroups");
        groups.ElementPrepared -= PrepareTrafficRow;
        groups.ElementClearing -= ClearTrafficRow;
        trafficPlotPoints = pausedTrafficPoints = [];
        pausedTraffic = null;
        pausedConnections = renderedConnections = observedConnections = null;
        renderedTrafficChart = null;
    }

    void ReleaseTrafficVisuals()
    {
        ClearTrafficGroups(keepExpansion: true);
        renderedConnections = observedConnections = null;
        renderedTrafficChart = null;
        trafficPlotPoints = [];
        foreach (string name in new[] { "TrafficDownloadLine", "TrafficDownloadArea", "TrafficUploadLine", "TrafficUploadArea" })
            C<ShapePath>(name).Data = null;
        HideTrafficCursor();
    }

    void TrafficChanged()
    {
        if (engine.WindowHidden || Interlocked.Exchange(ref trafficQueued, 1) != 0)
            return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref trafficQueued, 0);
            if (windowClosed || !trafficHooked || engine.WindowHidden)
                return;
            CaptureTraffic();
            if (Timeline.Count <= 1 || engine.Traffic == null)
                UpdateTrafficPage();
        }))
            Interlocked.Exchange(ref trafficQueued, 0);
    }

    void CaptureTraffic()
    {
        string session = Timeline.SessionId;
        if (session == displayedTrafficSession)
            return;
        displayedTrafficSession = session;
        ResumeTraffic();
        observedConnections = renderedConnections = null;
        ClearTrafficGroups();
        trafficPlotPoints = [];
    }

    long TrafficAge(CoreTrafficSnapshot snapshot, bool totals = false) => Timeline.Age(snapshot, totals);

    bool FreshTraffic(CoreTrafficSnapshot snapshot) => snapshot.HasSample && TrafficAge(snapshot) <= 3000 &&
        double.IsFinite(snapshot.UploadedPerSecond) && double.IsFinite(snapshot.DownloadedPerSecond) && snapshot.UploadedPerSecond >= 0 && snapshot.DownloadedPerSecond >= 0;

    void ResumeTraffic()
    {
        trafficPaused = false;
        pausedTraffic = null;
        pausedConnections = null;
        renderedConnections = null;
        pausedTrafficPoints = [];
        renderedTrafficChart = null;
        HideTrafficCursor();
    }

    void UpdateTrafficPage()
    {
        UpdateConnectionDemand();
        if (!TrafficVisible)
        {
            trafficTimer.Stop();
            trafficSearchTimer.Stop();
            return;
        }
        if (engine.Running && !trafficTimer.IsEnabled)
            trafficTimer.Start();
        else if (!engine.Running)
            trafficTimer.Stop();
        CaptureTraffic();
        bool sameProfile = engine.Running && engine.ActiveProfileId == Profile?.Id;
        C<Border>("TrafficEmpty").Visibility = sameProfile ? Visibility.Collapsed : Visibility.Visible;
        C<StackPanel>("TrafficContent").Visibility = sameProfile ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("TrafficActiveProfileButton").Visibility = engine.Running && !sameProfile ? Visibility.Visible : Visibility.Collapsed;
        if (!sameProfile)
        {
            C<TextBlock>("TrafficEmptyTitle").Text = engine.Running ? "Сейчас подключён другой профиль" : "Трафик появится после подключения";
            C<TextBlock>("TrafficEmptyHint").Text = engine.Running ? $"Откройте профиль «{ActiveProfileName}», чтобы увидеть его сеанс." :
                "Подключите этот профиль. График хранит последние 15 минут только в памяти и очищается при новом сеансе.";
            if (!engine.Running)
            {
                ResumeTraffic();
                ClearTrafficGroups();
                renderedConnections = null;
            }
            return;
        }
        var snapshot = trafficPaused ? pausedTraffic : engine.Traffic;
        bool fresh = snapshot != null && FreshTraffic(snapshot);
        C<TextBlock>("TrafficDownloadSpeed").Text = fresh ? TrafficBytes(snapshot!.DownloadedPerSecond) + "/с" : "—";
        C<TextBlock>("TrafficUploadSpeed").Text = fresh ? TrafficBytes(snapshot!.UploadedPerSecond) + "/с" : "—";
        bool totals = snapshot?.HasTotals == true;
        C<TextBlock>("TrafficDownloadTotal").Text = totals ? TrafficBytes(snapshot!.DownloadedTotal) + " за сеанс" : "Объём сеанса пока недоступен";
        C<TextBlock>("TrafficUploadTotal").Text = totals ? TrafficBytes(snapshot!.UploadedTotal) + " за сеанс" : "Объём сеанса пока недоступен";
        var connections = trafficPaused ? pausedConnections : engine.Snapshot;
        DateTimeOffset now = trafficPaused ? pausedTrafficEnd : TrafficNow;
        TimeSpan elapsed = snapshot != null && now >= snapshot.StartedAt ? now - snapshot.StartedAt : TimeSpan.Zero;
        string duration = elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
        C<TextBlock>("TrafficSessionInfo").Text = snapshot == null ? "Ожидаем данные движка…" :
            $"Сеанс {duration} · Открытых соединений: {(connections == null ? "—" : (connections.TotalConnectionCount ?? connections.Connections.Count).ToString())}" +
            (totals && TrafficAge(snapshot, totals: true) > 10_000 ? " · Объём ожидает обновления" : "") +
            (connections != null && ConnectionAge(connections) > 10_000 ? " · Список соединений ожидает обновления" : "");
        if (trafficPauseRendered != trafficPaused)
        {
            C<Button>("TrafficPause").Content = CommandContent(trafficPaused ? "\uE768" : "\uE769", trafficPaused ? "Продолжить" : "Пауза просмотра");
            trafficPauseRendered = trafficPaused;
        }
        C<Button>("TrafficPause").IsEnabled = snapshot != null;
        C<TextBlock>("TrafficViewStatus").Text = trafficPaused ? $"Просмотр на {pausedTrafficEnd.ToLocalTime():HH:mm:ss}. Сбор данных продолжается." :
            !fresh ? "Нет свежих измерений. Пропуски остаются разрывами на графике." : "В реальном времени · История только в памяти, до 15 минут.";
        RenderTrafficChart();
        UpdateTrafficConnections();
    }

    static readonly string[] trafficUnits = ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ", "ЭиБ"];
    static string TrafficBytes(double bytes)
    {
        if (!double.IsFinite(bytes) || bytes < 0)
            return "—";
        int unit = 0;
        while (bytes >= 1024 && unit < trafficUnits.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return bytes.ToString(unit == 0 ? "N0" : bytes >= 100 ? "N0" : "N1") + " " + trafficUnits[unit];
    }

    void RenderTrafficChart()
    {
        if (!TrafficVisible || !engine.Running || engine.ActiveProfileId != Profile?.Id)
            return;
        var canvas = C<Canvas>("TrafficCanvas");
        double width = canvas.ActualWidth, height = canvas.ActualHeight;
        if (width <= 0 || height <= 0)
            return;
        int minutes = C<ComboBox>("TrafficRange").SelectedIndex switch
        {
            0 => 1,
            2 => 15,
            _ => 5
        };
        var end = trafficPaused ? pausedTrafficEnd : TrafficNow;
        var key = new TrafficChartKey(Timeline.SessionId, trafficPaused, trafficPaused ? pausedTrafficPoints : null,
            minutes, width, height, end.UtcTicks / TimeSpan.TicksPerSecond);
        if (renderedTrafficChart == key)
            return;
        renderedTrafficChart = key;
        trafficPlotEnd = end;
        trafficPlotStart = trafficPlotEnd.AddMinutes(-minutes);
        DateTimeOffset? hovered = trafficHoverIndex >= 0 && trafficHoverIndex < trafficPlotPoints.Length ? trafficPlotPoints[trafficHoverIndex].At : null;
        trafficPlotPoints = trafficPaused ? TrafficHistory.Window(pausedTrafficPoints, trafficPlotStart, trafficPlotEnd) :
            Timeline.Window(key.Session, trafficPlotStart, trafficPlotEnd);
        double maximum = 1024;
        foreach (var point in trafficPlotPoints)
            if (point.Available)
                maximum = Math.Max(maximum, Math.Max(point.Uploaded!.Value, point.Downloaded!.Value));
        double scale = maximum <= double.MaxValue / 1.1 ? maximum * 1.1 : maximum;
        C<TextBlock>("TrafficScale").Text = TrafficBytes(scale) + "/с";
        C<TextBlock>("TrafficAxisStart").Text = trafficPlotStart.ToLocalTime().ToString("HH:mm:ss");
        C<TextBlock>("TrafficAxisEnd").Text = trafficPaused ? trafficPlotEnd.ToLocalTime().ToString("HH:mm:ss") : "Сейчас";
        bool hasValues = trafficPlotPoints.Any(p => p.Available);
        C<TextBlock>("TrafficChartHint").Visibility = hasValues ? Visibility.Collapsed : Visibility.Visible;
        C<TextBlock>("TrafficChartHint").Text = Timeline.Count == 0 ? "Ожидаем измерения…" : "В этом интервале нет измерений";
        (PathGeometry down, PathGeometry downFill) = TrafficGeometry(trafficPlotPoints, false, width, height, scale);
        (PathGeometry up, PathGeometry upFill) = TrafficGeometry(trafficPlotPoints, true, width, height, scale);
        C<ShapePath>("TrafficDownloadLine").Data = down;
        C<ShapePath>("TrafficDownloadArea").Data = downFill;
        C<ShapePath>("TrafficUploadLine").Data = up;
        C<ShapePath>("TrafficUploadArea").Data = upFill;
        int keep = hovered.HasValue ? Array.FindIndex(trafficPlotPoints, p => p.At == hovered.Value) : -1;
        if (keep >= 0)
            ShowTrafficCursor(keep);
        else
            HideTrafficCursor();
    }

    (PathGeometry Line, PathGeometry Area) TrafficGeometry(TrafficPoint[] points, bool upload, double width, double height, double scale)
    {
        var line = new PathGeometry();
        var area = new PathGeometry();
        var run = new List<Point>();
        TrafficPoint? previous = null;
        void Finish()
        {
            if (run.Count == 0)
                return;
            var segment = new PolyLineSegment();
            foreach (var point in run.Skip(1))
                segment.Points.Add(point);
            var figure = new PathFigure { StartPoint = run[0], IsFilled = false };
            figure.Segments.Add(segment);
            line.Figures.Add(figure);
            var fill = new PathFigure { StartPoint = new(run[0].X, height), IsClosed = true, IsFilled = true };
            var fillSegment = new PolyLineSegment();
            foreach (var point in run)
                fillSegment.Points.Add(point);
            fillSegment.Points.Add(new(run[^1].X, height));
            fill.Segments.Add(fillSegment);
            area.Figures.Add(fill);
            run.Clear();
        }
        double seconds = (trafficPlotEnd - trafficPlotStart).TotalSeconds;
        foreach (var point in points)
        {
            if (!point.Available)
            {
                Finish();
                previous = null;
                continue;
            }
            if (previous is { } before && !TrafficHistory.Continuous(before, point))
                Finish();
            double x = (point.At - trafficPlotStart).TotalSeconds / seconds * width;
            double value = (upload ? point.Uploaded : point.Downloaded)!.Value;
            run.Add(new(x, Math.Clamp(height - value / scale * height, 0, height)));
            previous = point;
        }
        Finish();
        return (line, area);
    }

    void TrafficPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (trafficPlotPoints.Length == 0)
            return;
        double width = C<Canvas>("TrafficCanvas").ActualWidth;
        if (width <= 0)
            return;
        double x = args.GetCurrentPoint(C<Grid>("TrafficPlot")).Position.X;
        DateTimeOffset target = trafficPlotStart + TimeSpan.FromTicks((long)((trafficPlotEnd - trafficPlotStart).Ticks * Math.Clamp(x / width, 0, 1)));
        int nearest = TrafficHistory.Nearest(trafficPlotPoints, target);
        if ((trafficPlotPoints[nearest].At - target).Duration() > TimeSpan.FromSeconds(3))
        {
            HideTrafficCursor();
            return;
        }
        ShowTrafficCursor(nearest);
    }

    void TrafficChartKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (trafficPlotPoints.Length == 0)
            return;
        int index = trafficHoverIndex < 0 ? trafficPlotPoints.Length - 1 : trafficHoverIndex;
        index = args.Key switch
        {
            VirtualKey.Left => Math.Max(0, index - 1),
            VirtualKey.Right => Math.Min(trafficPlotPoints.Length - 1, index + 1),
            VirtualKey.Home => 0,
            VirtualKey.End => trafficPlotPoints.Length - 1,
            _ => -1
        };
        if (index < 0)
            return;
        args.Handled = true;
        ShowTrafficCursor(index);
    }

    void ShowTrafficCursor(int index)
    {
        trafficHoverIndex = index;
        var point = trafficPlotPoints[index];
        var canvas = C<Canvas>("TrafficCanvas");
        double x = (point.At - trafficPlotStart).TotalSeconds / (trafficPlotEnd - trafficPlotStart).TotalSeconds * canvas.ActualWidth;
        var cursor = C<Line>("TrafficCursor");
        cursor.X1 = cursor.X2 = x;
        cursor.Y1 = 0;
        cursor.Y2 = canvas.ActualHeight;
        cursor.Visibility = Visibility.Visible;
        string text = point.At.ToLocalTime().ToString("HH:mm:ss") + (point.Available ? $"\n↓ {TrafficBytes(point.Downloaded!.Value)}/с · ↑ {TrafficBytes(point.Uploaded!.Value)}/с" : "\nНет измерения");
        C<TextBlock>("TrafficHoverText").Text = text;
        C<Border>("TrafficHover").Visibility = Visibility.Visible;
        AutomationProperties.SetName(C<ContentControl>("TrafficChart"), "График трафика. " + text.Replace('\n', ' '));
    }

    void HideTrafficCursor()
    {
        trafficHoverIndex = -1;
        C<Line>("TrafficCursor").Visibility = Visibility.Collapsed;
        C<Border>("TrafficHover").Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(C<ContentControl>("TrafficChart"), "График приёма и отправки. Стрелки влево и вправо — значения по секундам; Home и End — края диапазона.");
    }

    void LayoutTrafficControls()
    {
        var grid = C<Grid>("TrafficDetailsControls");
        bool narrow = grid.ActualWidth < 460;
        if (grid.RowDefinitions.Count == 2)
            grid.RowDefinitions.Add(new()
            {
                Height = GridLength.Auto
            });
        Grid.SetRow(C<ComboBox>("TrafficSort"), narrow ? 1 : 0);
        Grid.SetColumn(C<ComboBox>("TrafficSort"), narrow ? 0 : 1);
        Grid.SetColumnSpan(C<ComboBox>("TrafficGrouping"), narrow ? 2 : 1);
        Grid.SetColumnSpan(C<ComboBox>("TrafficSort"), narrow ? 2 : 1);
        Grid.SetRow(C<TextBox>("TrafficSearch"), narrow ? 2 : 1);
    }

    void UpdateTrafficConnections(bool force = false, bool searchEdited = false)
    {
        if (!TrafficVisible || !engine.Running || engine.ActiveProfileId != Profile?.Id || (!force && !C<Expander>("TrafficDetails").IsExpanded))
            return;
        var snapshot = trafficPaused ? pausedConnections : engine.Snapshot;
        bool stale = snapshot != null && ConnectionAge(snapshot) > 10_000;
        bool controlError = (trafficPaused ? pausedControlError : engine.ControlError).Length > 0;
        var coverage = C<InfoBar>("TrafficConnectionsCoverage");
        int total = snapshot?.TotalConnectionCount ?? snapshot?.Connections.Count ?? 0;
        bool truncated = snapshot != null && total > snapshot.Connections.Count;
        coverage.IsOpen = truncated || stale || controlError;
        coverage.Message = string.Join(" ", new[] {
            truncated ? $"Показаны {snapshot!.Connections.Count} из {total} активных соединений. Суммы групп относятся только к показанным." : "",
            stale || controlError ? "Список ожидает обновления. Время последнего снимка указано ниже." : "" }.Where(s => s.Length > 0));
        if (!force && (trafficSearchTimer.IsEnabled || !trafficSearchDirty && ReferenceEquals(snapshot, renderedConnections)))
            return;
        trafficSearchTimer.Stop();
        renderedConnections = snapshot;
        var grouping = (TrafficGrouping)Math.Max(0, C<ComboBox>("TrafficGrouping").SelectedIndex);
        var sort = (TrafficSort)Math.Max(0, C<ComboBox>("TrafficSort").SelectedIndex);
        var search = C<TextBox>("TrafficSearch").Text.Trim();
        var groups = TrafficConnectionGroups.Build(snapshot?.Connections ?? [], grouping, sort, search);
        C<TextBlock>("TrafficDetailsHint").Text = trafficPaused ? $"Соединения на {pausedTrafficEnd.ToLocalTime():HH:mm:ss}. Просмотр приостановлен; это не история закрытых соединений." :
            "Только открытые соединения, обновление примерно раз в 4 секунды. Их объём не равен полному объёму сеанса.";
        C<TextBlock>("TrafficConnectionsSummary").Text = snapshot == null ? "Ожидаем список соединений…" :
            $"Показано соединений: {groups.Sum(g => g.Connections.Count)} из {snapshot.Connections.Count} · Снимок {snapshot.CapturedAt.ToLocalTime():HH:mm:ss}";
        C<TextBlock>("TrafficConnectionsEmpty").Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        C<TextBlock>("TrafficConnectionsEmpty").Text = search.Length > 0 ? "Совпадений не найдено." : "Сейчас нет активных соединений.";
        BindTrafficGroups(groups, grouping, search.Length != 0, searchEdited);
        trafficSearchDirty = false;
    }

    void ClearTrafficGroups(bool keepExpansion = false)
    {
        trafficSearchTimer.Stop();
        if (keepExpansion)
            savedTrafficAnchor ??= CaptureTrafficAnchor();
        else
        {
            expandedTrafficGroups.Clear();
            savedTrafficAnchor = null;
        }
        if (trafficGroups.Count == 0)
            return;
        C<ItemsRepeater>("TrafficGroups").ItemsSource = null;
        realizedTrafficRows.Clear();
        trafficGroups = [];
    }

    void PrepareTrafficRow(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var control = (Expander)args.Element;
        if (control.Tag is not TrafficGroupRow row)
        {
            row = new(control)
            {
                Group = trafficGroups[args.Index]
            };
            var header = new StackPanel { Spacing = 4 };
            header.Children.Add(row.Name);
            header.Children.Add(row.Summary);
            control.Header = header;
            control.Tag = row;
            control.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
            {
                if (control.Content == null)
                    return; // Programmatic change while rebinding a recycled control.
                if (control.IsExpanded)
                {
                    expandedTrafficGroups.Add(row.Group.Key);
                    FillTrafficGroup(row, trafficGrouping);
                }
                else
                {
                    expandedTrafficGroups.Remove(row.Group.Key);
                    row.Items.Clear();
                    row.Connections.Children.Clear();
                }
            });
        }
        row.Index = args.Index;
        realizedTrafficRows.Add(row.Index, row);
        BindTrafficRow(row, trafficGroups[args.Index]);
    }

    void ClearTrafficRow(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not Expander { Tag: TrafficGroupRow row })
            return;
        realizedTrafficRows.Remove(row.Index);
        row.Control.Content = null;
        row.Items.Clear();
        row.Connections.Children.Clear();
        row.Group = new("", "", "", 0, 0, []);
    }

    void BindTrafficRow(TrafficGroupRow row, TrafficConnectionGroup group)
    {
        var old = row.Group;
        bool changed = row.Control.Content == null || !StringComparer.OrdinalIgnoreCase.Equals(old.Key, group.Key);
        if (changed)
        {
            row.Items.Clear();
            row.Connections.Children.Clear();
            row.Control.Content = null;
            row.Control.IsExpanded = expandedTrafficGroups.Contains(group.Key);
            row.Control.Content = row.Connections;
        }
        row.Group = group;
        if (changed || old.Name != group.Name || old.Detail != group.Detail)
        {
            row.Name.Text = group.Name;
            ToolTipService.SetToolTip(row.Control, group.Detail.Length > 0 ? group.Detail : group.Name);
        }
        if (changed || old.Downloaded != group.Downloaded || old.Uploaded != group.Uploaded || old.Connections.Count != group.Connections.Count)
            row.Summary.Text = $"Соединений: {group.Connections.Count} · ↓ {TrafficBytes(group.Downloaded)} · ↑ {TrafficBytes(group.Uploaded)}";
        if (row.Control.IsExpanded && (changed || !old.Connections.SequenceEqual(group.Connections)))
            FillTrafficGroup(row, trafficGrouping);
    }

    TrafficAnchor? CaptureTrafficAnchor()
    {
        if (realizedTrafficRows.Count == 0)
            return null;
        var scroll = C<ScrollViewer>("MainScroll");
        if (scroll.VerticalOffset == 0)
            return null;
        foreach (var row in realizedTrafficRows.Values)
        {
            double top = row.Control.TransformToVisual(scroll).TransformPoint(new Point()).Y;
            if (top <= 0 && top + row.Control.ActualHeight > 0)
                return new(row.Group.Key, top);
        }
        return null;
    }

    void RestoreTrafficAnchor(ItemsRepeater repeater, TrafficAnchor anchor)
    {
        var scroll = C<ScrollViewer>("MainScroll");
        for (int index = 0; index < trafficGroups.Count; index++)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(trafficGroups[index].Key, anchor.Key))
                continue;
            var control = (FrameworkElement)repeater.GetOrCreateElement(index);
            scroll.UpdateLayout();
            double top = control.TransformToVisual(scroll).TransformPoint(new Point()).Y;
            double offset = Math.Clamp(scroll.VerticalOffset + top - anchor.Top, 0, scroll.ScrollableHeight);
            if (Math.Abs(offset - scroll.VerticalOffset) > .5)
                scroll.ChangeView(null, offset, null, true);
            return;
        }
    }

    void BindTrafficGroups(IReadOnlyList<TrafficConnectionGroup> groups, TrafficGrouping grouping, bool filtered, bool searchEdited)
    {
        var repeater = C<ItemsRepeater>("TrafficGroups");
        bool regroup = trafficGrouping != grouping;
        if (regroup)
        {
            expandedTrafficGroups.Clear();
            savedTrafficAnchor = null;
        }
        else if (!filtered && expandedTrafficGroups.Count > 0)
            expandedTrafficGroups.IntersectWith(groups.Select(group => group.Key));

        bool resize = groups.Count != trafficGroups.Count;
        bool reorder = !resize && !regroup && realizedTrafficRows.Any(pair =>
            !StringComparer.OrdinalIgnoreCase.Equals(pair.Value.Group.Key, groups[pair.Key].Key));
        var anchor = !regroup && (resize || reorder) ? CaptureTrafficAnchor() : null;
        if (filtered)
            savedTrafficAnchor ??= anchor;
        else if (savedTrafficAnchor is { } saved)
        {
            anchor = saved;
            savedTrafficAnchor = null;
        }

        // If the search field is above the viewport, bring it back before shrinking
        // the extent. Otherwise WinUI may reset the page above the filtered results.
        if (searchEdited && filtered && groups.Count < trafficGroups.Count && anchor != null)
        {
            var scroll = C<ScrollViewer>("MainScroll");
            var search = C<TextBox>("TrafficSearch");
            double top = search.TransformToVisual(scroll).TransformPoint(new Point()).Y;
            scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + top - scroll.ViewportHeight / 2), null, true);
            anchor = null;
        }

        // MainScroll supplies the viewport. Keep its slots stable during re-sorts
        // and counter updates. Only a different item count needs a new source.
        trafficGrouping = grouping;
        trafficGroups = groups;
        if (resize || regroup)
            repeater.ItemsSource = groups.Count == 0 ? null : Enumerable.Range(0, groups.Count).ToArray();
        else
            foreach (var (index, row) in realizedTrafficRows)
                BindTrafficRow(row, groups[index]);

        if (anchor is { } position && groups.Count != 0)
        {
            // A shorter list changes the scroll extent on the next layout pass.
            // Let MainScroll finish clamping its previous offset before restoring.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (TrafficVisible && ReferenceEquals(trafficGroups, groups) && C<Expander>("TrafficDetails").IsExpanded)
                    RestoreTrafficAnchor(repeater, position);
            });
        }
    }

    long ConnectionAge(CoreSnapshot? snapshot)
    {
        if (snapshot == null)
            return long.MaxValue;
        if (trafficPaused && ReferenceEquals(snapshot, pausedConnections))
            return pausedConnectionsAge;
        if (!ReferenceEquals(snapshot, observedConnections))
        {
            observedConnections = snapshot;
            observedConnectionsAt = Stopwatch.GetTimestamp();
            observedConnectionsAge = Math.Max(0, (long)(DateTimeOffset.UtcNow - snapshot.CapturedAt).TotalMilliseconds);
        }
        return TrafficConnectionGroups.Sum(observedConnectionsAge, (long)Stopwatch.GetElapsedTime(observedConnectionsAt).TotalMilliseconds);
    }

    static void FillTrafficGroup(TrafficGroupRow row, TrafficGrouping grouping)
    {
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var children = row.Connections.Children;
        for (int index = 0; index < row.Group.Connections.Count; index++)
        {
            var connection = row.Group.Connections[index];
            int occurrence = occurrences.GetValueOrDefault(connection.Id);
            occurrences[connection.Id] = occurrence + 1;
            var key = (connection.Id, occurrence);
            if (!row.Items.TryGetValue(key, out var item))
                row.Items[key] = item = new TrafficConnectionRow();
            item.Update(connection, grouping);
            if (index < children.Count && ReferenceEquals(children[index], item.Panel))
                continue;
            children.Remove(item.Panel);
            children.Insert(index, item.Panel);
        }
        while (children.Count > row.Group.Connections.Count)
            children.RemoveAt(children.Count - 1);
        foreach (var key in row.Items.Keys.Where(key => key.Occurrence >= occurrences.GetValueOrDefault(key.Id)).ToArray())
            row.Items.Remove(key);
    }
}
