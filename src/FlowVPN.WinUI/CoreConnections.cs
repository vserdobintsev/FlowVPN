using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    bool connectionsDialogOpen;

    // Agent tools can ask for recent observations even when the traffic page is closed.
    void UpdateConnectionDemand() =>
        engine.ConnectionDetailsNeeded = connectionsDialogOpen || page == 10 || settings.AgentEnabled;

    async Task ShowCoreConnections()
    {
        if (dialogOpen)
            return;
        string? profileId = engine.ActiveProfileId;
        var status = new TextBlock { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
        var search = new TextBox { PlaceholderText = "Сайт, приложение или маршрут" };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = Math.Clamp(root.ActualHeight - 370, 160, 340) };
        var close = new Button { Content = CommandContent("\uE711", "Закрыть соединение"), IsEnabled = false };
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Width = Math.Min(480, Math.Max(320, root.ActualWidth - 120)), Spacing = 12 };
        panel.Children.Add(status);
        panel.Children.Add(search);
        panel.Children.Add(list);
        panel.Children.Add(close);
        panel.Children.Add(error);
        bool operating = false, closed = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        string Bytes(long n) => n < 1024 ? n + " Б" : n < 1024 * 1024 ? (n / 1024d).ToString("N1") + " КБ" : (n / (1024d * 1024)).ToString("N1") + " МБ";
        void Fill()
        {
            if (closed || engine.WindowHidden)
                return;
            var snapshot = Entry.VisualTest ? new CoreSnapshot("sing-box " + UpdateProtocol.ExpectedCoreVersion(), 148000, 2340000,
                [new(Guid.Empty.ToString(), "example.com", @"C:\Apps\Browser\browser.exe", "vpn", 1024, 45000)], DateTimeOffset.Now) : engine.Snapshot;
            if (!Entry.VisualTest && profileId != engine.ActiveProfileId)
                snapshot = null;
            string? selected = ((list.SelectedItem as ListViewItem)?.Tag as CoreConnection)?.Id;
            list.Items.Clear();
            status.Text = snapshot == null ? engine.ControlError.Length > 0 ? engine.ControlError : "Ожидаем ответ движка…"
                : $"Соединений: {snapshot.TotalConnectionCount ?? snapshot.Connections.Count} · ↑ {Bytes(snapshot.Uploaded)} · ↓ {Bytes(snapshot.Downloaded)}\nСтатистика всего трафика, обработанного sing-box в этом сеансе." +
                    (snapshot.TotalConnectionCount > snapshot.Connections.Count ? $"\nПоказаны {snapshot.Connections.Count} из {snapshot.TotalConnectionCount} активных соединений." : "") +
                    (!Entry.VisualTest && engine.ControlError.Length > 0 ? "\n" + engine.ControlError : "");
            foreach (var connection in snapshot?.Connections.Where(c => (c.Host + " " + c.DestinationIp + " " + c.ProcessPath + " " + c.Route).Contains(search.Text, StringComparison.OrdinalIgnoreCase)).Take(300) ?? [])
            {
                var item = Card(TrafficConnectionGroups.Address(connection), Path.GetFileName(connection.ProcessPath) + " · " + connection.Route + $" · ↓ {Bytes(connection.Downloaded)}", "\uE774", connection);
                ToolTipService.SetToolTip(item, connection.ProcessPath + "\n" + connection.DestinationIp + "\n" + connection.Route);
                list.Items.Add(item);
                if (connection.Id == selected)
                    list.SelectedItem = item;
            }
            close.IsEnabled = !Entry.Preview && !operating && list.SelectedItem != null;
        }
        list.SelectionChanged += (_, _) => close.IsEnabled = !Entry.Preview && !operating && list.SelectedItem != null;
        search.TextChanged += (_, _) => Fill();
        void OnStateChanged() => DispatcherQueue.TryEnqueue(() =>
        {
            if (!operating)
                Fill();
        });
        // The session may outlive this view. Observe its result without retaining the dialog
        // or leaving an unobserved exception when WaitAsync releases the click handler.
        static async Task<string> CloseOne(VpnEngine engine, string id, CancellationToken dialog)
        {
            try
            {
                await engine.CloseConnection(id, dialog);
                return "Соединение закрыто. Приложение может открыть его заново.";
            }
            catch (Exception e) { return e.Message; }
        }

        close.Click += async (_, _) =>
        {
            if ((list.SelectedItem as ListViewItem)?.Tag is not CoreConnection connection || operating || engine.ActiveProfileId != profileId)
                return;
            operating = true;
            close.IsEnabled = false;
            try
            {
                var message = await CloseOne(engine, connection.Id, lifetime.Token).WaitAsync(lifetime.Token);
                if (!closed)
                    error.Text = message;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally { operating = false; Fill(); }
        };
        connectionsDialogOpen = true;
        engine.Changed += OnStateChanged;
        try
        {
            UpdateConnectionDemand();
            Fill();
            await Dialog("Управление соединениями · " + (ActiveProfileName ?? "предпросмотр"), panel, "Готово", false);
        }
        finally
        {
            closed = true;
            engine.Changed -= OnStateChanged;
            connectionsDialogOpen = false;
            UpdateConnectionDemand();
            lifetime.Cancel();
        }
    }
}
