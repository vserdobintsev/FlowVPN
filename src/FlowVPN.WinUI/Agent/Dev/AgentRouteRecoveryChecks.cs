#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentRouteRecovery(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || engine.Running || engine.Busy || agentQueue.Count != 0)
            throw new InvalidOperationException("Route recovery checks require the isolated, idle AgentDev chat.");

        var profile = settings.Profiles.Single(p => p.Id == AgentLabFixtures.PrimaryProfile);
        const string message = "Проверь маршрут тестового сообщения";
        var originalAccount = agentAccount;
        var originalModel = agentModel;
        var originalTransport = agentTestTransport;
        using var transport = new AgentChatFixture();
        var fixture = AgentAccounts.Save(new("", "custom", "Проверка маршрута", "https://flowvpn-agent.invalid/v1", true, profile.Id), "public-test-credential");

        static async Task Invoke(Button button, CancellationToken token)
        {
            // TextChanged and dialog commands update IsEnabled on the next UI dispatcher turn.
            while (!button.IsLoaded || !button.IsEnabled || button.ActualWidth <= 0)
                await Task.Delay(20, token);
            var peer = new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }

        async Task EditRoute(bool save)
        {
            root.UpdateLayout();
            var recovery = AgentView<StackPanel>("Recovery").Children.OfType<Button>()
                .Single(button => Equals(button.Content, "Изменить маршрут"));
            check(recovery.IsEnabled && recovery.ActualWidth > 0, "A blocked message offers the enabled route editor inside the chat");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Invoke(recovery, timeout.Token);
            ContentDialog? dialog = null;
            try
            {
                while ((dialog = FindAgentTestDialog("Настройки подключения ИИ")) == null)
                    await Task.Delay(20, timeout.Token);
                dialog.ApplyTemplate();
                dialog.UpdateLayout();
                var route = VisualDescendants<ComboBox>(dialog).Single(box => Equals(box.Header, "Маршрут запросов"));
                check(route.SelectedItem is AgentRouteOption selected && selected.Id == profile.Id,
                    "The recovery editor starts with the currently pinned VPN profile");
                route.SelectedItem = route.Items.OfType<AgentRouteOption>().Single(choice => choice.Id == null);
                string label = save ? dialog.PrimaryButtonText : dialog.CloseButtonText;
                var button = VisualDescendants<Button>(dialog).Single(item =>
                    item.Name == (save ? "PrimaryButton" : "CloseButton") && Equals(item.Content, label) && item.ActualWidth > 0);
                await Invoke(button, timeout.Token);
                while (dialogOpen)
                    await Task.Delay(20, timeout.Token);
            }
            finally { if (dialogOpen) dialog?.Hide(); }
        }

        try
        {
            agentAccount = contextAccount = fixture;
            agentModel = new("fixture", "Тестовая модель", fixture.BaseUrl, true, false, "chat-completions");
            agentTestTransport = transport;
            AgentView<TextBox>("Input").Text = message;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Invoke(AgentView<Button>("Send"), timeout.Token);
            while (!agentPaused || agentPumping)
                await Task.Delay(20, timeout.Token);
            check(agentFailure && agentQueue.Count == 1 && agentQueue[0].Text == message && transport.Requests == 0,
                "Sending through an unavailable VPN retains one draft without contacting the provider");
            var draft = agentQueue[0];
            await EditRoute(false);
            check(AgentAccounts.GetAccount(fixture.Id) == fixture && agentQueue.Count == 1 && ReferenceEquals(agentQueue[0], draft) &&
                agentPaused && transport.Requests == 0, "Canceling route recovery preserves the pinned route and original unsent draft");
            await EditRoute(true);
            check(AgentAccounts.GetAccount(fixture.Id).VpnProfileId == null && agentQueue.Count == 1 && ReferenceEquals(agentQueue[0], draft) &&
                agentPaused && transport.Requests == 0, "Saving the system route preserves the draft until the user explicitly continues");
        }
        finally
        {
            agentRun?.Cancel();
            agentAccount = originalAccount;
            agentModel = originalModel;
            agentTestTransport = originalTransport;
            ClearAgentConversation();
            AgentAccounts.Delete(fixture.Id);
            RenderAgentControls();
        }
    }
}
#endif
