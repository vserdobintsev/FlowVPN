#if FLOWVPN_AGENT_DEV
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    private readonly Lazy<AgentLabTransport> agentLabTransport = new(() => new());

    private void InstallAgentLab()
    {
        if (!Entry.AgentLab || agentPane == null)
            return;
        var layout = chatBody!;
        var transport = agentLabTransport.Value;
        var picker = new ComboBox
        {
            ItemsSource = AgentLabTransport.Scenarios,
            SelectedItem = AgentLabTransport.Scenarios.First(option => option.Value == transport.Selected),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0
        };
        AutomationProperties.SetName(picker, "Сценарий лаборатории");
        AutomationProperties.SetAutomationId(picker, "AgentLabScenario");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is AgentLabOption option)
                transport.Select(option.Value);
        };
        var sample = new Button { Content = "Пример" };
        AutomationProperties.SetName(sample, "Запустить пример выбранного сценария");
        AutomationProperties.SetAutomationId(sample, "AgentLabSample");
        ToolTipService.SetToolTip(sample, "Подставить сообщение и запустить сценарий");
        sample.Click += async (_, _) => await AgentUi(async () =>
        {
            if (picker.SelectedItem is not AgentLabOption option)
                return;
            transport.Select(option.Value);
            var input = AgentView<TextBox>("Input");
            if (string.IsNullOrWhiteSpace(input.Text))
                input.Text = option.Prompt;
            if (option.Value == AgentLabScenario.Attachments && agentAttachments.Count == 0)
            {
                // A self-contained, 1x1 PNG. Tests never open a developer's picture or text file.
                const string pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY2BoaPgPAAOEAgB4DFxuAAAAAElFTkSuQmCC";
                agentAttachments.Add(new("пример.txt", "Тестовое вложение FlowVPN.", null));
                agentAttachments.Add(new("пример.png", null, new AgentImage("image/png", Convert.FromBase64String(pixel))));
            }
            await SubmitAgentMessage();
        });
        var caption = new TextBlock { Text = "Лаборатория · локальный сценарий", FontSize = 12 };
        var bar = new Grid { ColumnSpacing = 6, RowSpacing = 4 };
        AutomationProperties.SetAutomationId(bar, "AgentLabControls");
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumnSpan(caption, 2);
        Grid.SetRow(picker, 1);
        Grid.SetRow(sample, 1);
        Grid.SetColumn(sample, 1);
        bar.Children.Add(caption);
        bar.Children.Add(picker);
        bar.Children.Add(sample);
        foreach (var child in layout.Children.OfType<FrameworkElement>())
        {
            int row = Grid.GetRow(child);
            if (row > 0)
                Grid.SetRow(child, row + 1);
        }
        layout.RowDefinitions.Insert(1, new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(bar, 1);
        layout.Children.Add(bar);
        SelectAgentLabAccount();
        RenderAgentControls();
    }

    void SelectAgentLabAccount()
    {
        if (agentAccount == null)
        {
            var accounts = AgentAccounts.List(true);
            agentAccount = accounts.FirstOrDefault(a => a.BaseUrl == AgentLabFixtures.Primary) ??
                accounts.FirstOrDefault(a => a.BaseUrl == AgentLabFixtures.Secondary);
            if (agentAccount != null)
                agentModel = new AgentModel(AgentLabFixtures.Model, "Модель лаборатории", agentAccount.BaseUrl, true, true, "chat-completions");
        }
    }

    private async Task CheckInteractiveAgentLab(Action<bool, string> check)
    {
        // Inspect the window as opened by the real startup path, before any other test changes the pane or account.
        root.UpdateLayout();
        void CheckIdleLayout()
        {
            bool wide = root.ActualWidth >= MinAgentOverviewWindow;
            check(settings.AgentEnabled && settings.AgentPaneOpen == null && !inTray &&
                (wide ? agentCompact && agentPane is { Visibility: Visibility.Visible, ActualWidth: > 0 } &&
                        agentToggle.Visibility == Visibility.Collapsed
                      : agentPane?.Visibility != Visibility.Visible && agentToggle.Visibility == Visibility.Visible),
                "A fresh lab shows the overview or the open-chat button according to available space");
        }
        CheckIdleLayout();
        var presenter = AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        if (presenter != null)
        {
            bool restored = presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Restored;
            if (restored)
                presenter.Maximize();
            await Task.Delay(300);
            root.UpdateLayout();
            CheckIdleLayout();
            await CaptureElement(root, "agent-first-launch-maximized");
            if (restored)
            {
                presenter.Restore();
                await Task.Delay(220);
                root.UpdateLayout();
            }
        }
        await CheckAgentOverviewMotion(check);
        await SetAgentPane(true);
        root.UpdateLayout();
        check(agentAccount?.BaseUrl == AgentLabFixtures.Primary && agentModel is { Id: AgentLabFixtures.Model, Tools: true, Images: true } &&
              AgentAccounts.List(true).Any(a => a.BaseUrl == AgentLabFixtures.Secondary), "First launch selects the main fixture and offers a reserve account");
        var pane = agentPane!;
        var layout = chatBody!;
        T Control<T>(string id) where T : FrameworkElement =>
            VisualDescendants<T>(pane).Single(element => AutomationProperties.GetAutomationId(element) == id);
        var bar = Control<Grid>("AgentLabControls");
        var picker = Control<ComboBox>("AgentLabScenario");
        var sample = Control<Button>("AgentLabSample");
        try
        {
            check(agentTestTransport == null && agentQueue.Count == 0 && agentTurns.Count == 0 && picker.ActualWidth > 0 && sample.IsEnabled,
                "Interactive controls start enabled without the automatic UI fixture");
            picker.SelectedItem = AgentLabTransport.Scenarios.Single(option => option.Value == AgentLabScenario.Attachments);
            check(agentLabTransport.Value.Selected == AgentLabScenario.Attachments, "Changing the scenario ComboBox changes the active provider simulation");
            var peer = new ButtonAutomationPeer(sample);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!agentFailure && (agentTurns.Count < 2 || agentPumping))
                await Task.Delay(30, timeout.Token);
            const string expected = "В последнем сообщении текстовых файлов: 1. Изображений: 1.";
            check(agentTurns.Count == 2 && agentTurns.Last().Role == "assistant" && agentTurns.Last().Text == expected &&
                  agentTurns[0].Images?.Count == 1 && agentQueue.Count == 0 && !agentFailure,
                "Invoking the lab example submits text and image through the live composer and receives the streamed reply");
            root.UpdateLayout();
            check(VisualDescendants<TextBlock>(AgentView<StackPanel>("Transcript")).Any(block => block.Text == expected && block.ActualHeight > 0),
                "The interactive lab reply is visible in the transcript");
            await CaptureElement(root, "agent-lab-interactive");
        }
        finally
        {
            // Subsequent release-style screenshots should contain exactly the normal composer and its empty state.
            agentRun?.Cancel();
            agentAccount = null;
            agentModel = null;
            ClearAgentConversation();
            agentLabTransport.Value.Select(AgentLabScenario.Reply);
            int row = Grid.GetRow(bar);
            layout.Children.Remove(bar);
            layout.RowDefinitions.RemoveAt(row);
            foreach (var child in layout.Children.OfType<FrameworkElement>())
            {
                int current = Grid.GetRow(child);
                if (current > row)
                    Grid.SetRow(child, current - 1);
            }
            RenderAgentControls();
        }
    }
}
#endif
