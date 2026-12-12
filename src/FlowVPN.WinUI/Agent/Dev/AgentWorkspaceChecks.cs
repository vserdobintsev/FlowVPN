#if FLOWVPN_AGENT_DEV
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentWorkspace(Action<bool, string> check)
    {
        async Task WaitFor(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (!ready())
            {
                root.UpdateLayout();
                await Task.Delay(25, timeout.Token);
            }
        }
        async Task Press(Button button)
        {
            await WaitFor(() => button.IsLoaded && button.IsEnabled && button.ActualWidth > 0);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        async Task Capture(string view)
        {
            root.UpdateLayout();
            await Task.Delay(280);
            await CaptureElement(agentPane!, "agent-workspace-" + view);
        }

        var originalTheme = root.RequestedTheme;
        try
        {
            root.RequestedTheme = ElementTheme.Light;
            await SetAgentPane(true);
            await WaitFor(() => AgentChatIsVisible);

            var plus = AgentView<Button>("Fresh");
            var ids = new List<string>();
            foreach (string title in new[] { "Приложения профиля", "Маршрут доменов", "Статистика трафика", "Проверка настроек" })
            {
                var before = CurrentAgentConversationId;
                await Press(plus);
                await WaitFor(() => AgentChatIsVisible && CurrentAgentConversationId != null && CurrentAgentConversationId != before);
                string id = CurrentAgentConversationId!;
                var tab = AgentView<StackPanel>("ChatTabs").Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>())
                    .Single(button => AutomationProperties.GetName(button) == "Новый чат" && button.ContextFlyout != null &&
                        AutomationProperties.GetItemStatus(button) == "Текущий чат");
                var menu = (MenuFlyout)tab.ContextFlyout;
                check(!((MenuFlyoutItem)menu.Items[0]).IsEnabled && !conversations[id].CanRename,
                    "A new tab offers no rename command before receiving its model title and icon");
                agentAccount = contextAccount = AgentAccounts.List(true).First(a => a.BaseUrl == AgentLabFixtures.Primary);
                agentModel = new(AgentLabFixtures.Model, "Модель лаборатории", agentAccount.BaseUrl, true, true, "chat-completions");
                agentLabTransport.Value.Select(AgentLabScenario.Reply);
                AgentView<TextBox>("Input").Text = title;
                await SubmitAgentMessage();
                await WaitFor(() => conversations[id].CanRename);
                RenameAgentConversation(id, title);
                ids.Add(id);
            }
            check(ids.Distinct().Count() == 4 && ids.All(id => OpenAgentConversations.Any(c => c.Id == id)),
                "The plus button creates separate open tabs");

            var prior = AgentView<StackPanel>("ChatTabs").Children.OfType<Grid>()
                .SelectMany(row => row.Children.OfType<Button>()).Single(b => AutomationProperties.GetName(b) == "Маршрут доменов");
            prior.StartBringIntoView();
            await Press(prior);
            await WaitFor(() => CurrentAgentConversationId == ids[1]);
            check(AgentChatIsVisible, "An earlier tab reopens its own conversation");

            var close = AgentView<StackPanel>("ChatTabs").Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>())
                .Single(b => AutomationProperties.GetName(b) == "Закрыть вкладку «Маршрут доменов»");
            await Press(close);
            await WaitFor(() => OpenAgentConversations.All(c => c.Id != ids[1]));
            check(AllAgentConversations.Any(c => c.Id == ids[1]), "Closing a tab keeps its named conversation in the archive");
            await Press(AgentView<Button>("LibraryCommand"));
            await WaitFor(() => agentLibraryOpen && AgentView<ListView>("SavedChats").ActualWidth > 0);
            await Capture("library");
            var search = AgentView<TextBox>("FindChat");
            search.Text = "маршрут дом";
            await WaitFor(() => AgentView<ListView>("SavedChats").Items.Count == 1);
            var list = AgentView<ListView>("SavedChats");
            await WaitFor(() => VisualDescendants<Button>(list).Any(b => AutomationProperties.GetName(b) == "Маршрут доменов"));
            await Press(VisualDescendants<Button>(list).Single(b => AutomationProperties.GetName(b) == "Маршрут доменов"));
            await WaitFor(() => CurrentAgentConversationId == ids[1] && !agentLibraryOpen);
            check(OpenAgentConversations.Any(c => c.Id == ids[1]), "The searchable archive reopens a closed tab");
            await CheckAdaptiveAgentOverview(check);
            await CheckAgentChatTransitions(check);
            await CheckAgentModelDialog(check);
            root.RequestedTheme = ElementTheme.Dark;
            var scroller = AgentView<ScrollViewer>("TabScroller");
            var selected = AgentView<StackPanel>("ChatTabs").Children.OfType<Grid>().Single(t => Equals(t.Tag, ids[1]));
            await WaitFor(() =>
            {
                double x = selected.TransformToVisual(scroller).TransformPoint(default).X;
                return x >= -1 && x + selected.ActualWidth <= scroller.ActualWidth + 1;
            });
            check(true, "The reopened active tab and its close button are fully visible in an overflowing strip");
            await Capture("tabs-dark");
            await CheckDeleteAgentChat(ids[3], check);
            await CheckAgentPaneWidth(check);
            await PrepareAgentChatRestore(ids[1], ids[0], ids[3]);
        }
        finally
        {
            root.RequestedTheme = originalTheme;
        }
    }
}
#endif
