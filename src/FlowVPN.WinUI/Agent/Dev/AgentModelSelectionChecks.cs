#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    const string SelectionFixtureEndpoint = "https://preferred-model.invalid/v1";
    const string SelectionFixtureModel = "restart-with-image-input";

    sealed class SelectionOfflineTransport : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("A model selection unexpectedly attempted a provider request.");
        }
    }

    static bool IsSelectionFixture(AgentAccount? account, AgentModel? model, string accountId) =>
        account is { BaseUrl: SelectionFixtureEndpoint } && account.Id == accountId &&
        model is { Id: SelectionFixtureModel, Protocol: "responses", Tools: false, Images: true };

    async Task CheckAgentModelSelection(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.ReleaseUiTest || !Entry.Preview || engine.Running || engine.Busy)
            throw new InvalidOperationException("The model selection fixture requires an isolated AgentDev verification.");
        using var offline = new SelectionOfflineTransport();
        var originalTransport = agentTestTransport;
        var originalChat = CurrentAgentConversationId;
        var enabledBefore = AgentAccounts.List(true).ToArray();
        var original = AgentAccounts.Save(new("", "custom", "Первая модель", "https://first-model.invalid/v1", true, null), "fixture-first-model");
        var preferred = AgentAccounts.Save(new("", "custom", "Вторая модель", SelectionFixtureEndpoint, true, null), "fixture-second-model");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task WaitFor(Func<bool> ready, string step)
        {
            try
            {
                while (!ready())
                {
                    root.UpdateLayout();
                    await Task.Delay(25, timeout.Token);
                }
            }
            catch (OperationCanceledException) { throw new InvalidOperationException("Model selection timed out: " + step); }
        }
        static void Press(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        async Task NewFromButton()
        {
            var previous = CurrentAgentConversationId;
            Press(AgentView<Button>("Fresh"));
            await WaitFor(() => !conversationNavigating && AgentChatIsVisible && CurrentAgentConversationId != null &&
                CurrentAgentConversationId != previous, "new chat");
        }
        ContentDialog? ActivePicker() => FindAgentTestDialog("Выбор модели", "Подключение и модель");
        async Task Choose(AgentAccount account, string modelId, bool tools, bool images, bool verifyOnly = false)
        {
            Press(AgentView<Button>("Model"));
            ContentDialog? picker = null;
            await WaitFor(() => (picker = ActivePicker()) != null &&
                VisualDescendants<Button>(picker).Any(b => b.Name == "CloseButton" && b.IsLoaded && b.ActualWidth > 0), "open the model picker");
            var dialog = picker!;
            try
            {
                var form = (StackPanel)((ScrollViewer)dialog.Content).Content;
                T Field<T>(string id) where T : FrameworkElement =>
                    VisualDescendants<T>(form).Single(control => AutomationProperties.GetAutomationId(control) == id);
                var selector = VisualDescendants<ComboBox>(form).FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "AgentModelAccount");
                if (AgentAccounts.List(true).Count > 1)
                {
                    check(selector is { Visibility: Visibility.Visible }, "Multiple enabled connections expose an explicit account selector");
                    selector!.SelectedItem = selector.Items.OfType<AgentAccount>().Single(a => a.Id == account.Id);
                }
                else
                    check(selector == null || selector.Visibility == Visibility.Collapsed || !selector.IsEnabled,
                    "The only usable connection requires no account-selection step");
                var search = Field<TextBox>("AgentModelId");
                await WaitFor(() => search.IsLoaded && search.ActualWidth > 0 && search.IsEnabled, "enable the model ID field");
                if (!verifyOnly)
                    search.Text = modelId;
                await WaitFor(() => search.Text == modelId && VisualDescendants<ComboBox>(form).Any(c =>
                    AutomationProperties.GetAutomationId(c) == "AgentModelProtocol" && c.IsLoaded && c.ActualWidth > 0 &&
                    c.Parent is StackPanel { Visibility: Visibility.Visible }), "show manual model capabilities");
                var protocol = Field<ComboBox>("AgentModelProtocol");
                var tool = Field<CheckBox>("AgentModelTools");
                var image = Field<CheckBox>("AgentModelImages");
                if (verifyOnly)
                {
                    check(search.Text == modelId && protocol.SelectedIndex == 1 && tool.IsChecked == tools && image.IsChecked == images,
                        "Reopening the picker preserves the manual model ID, adapter and both independent capabilities");
                }
                else
                {
                    protocol.SelectedIndex = 1;
                    tool.IsChecked = tools;
                    image.IsChecked = images;
                }
                dialog.UpdateLayout();
                string name = verifyOnly ? "CloseButton" : "PrimaryButton";
                Button? action = null;
                await WaitFor(() => (action = VisualDescendants<Button>(dialog).FirstOrDefault(b => b.Name == name && b.IsLoaded && b.IsEnabled)) != null,
                    "find the picker's confirmation button");
                Press(action!);
                await WaitFor(() => !dialogOpen && (verifyOnly || agentAccount?.Id == account.Id && agentModel?.Id == modelId), "apply the chosen model");
            }
            catch (Exception error)
            {
                string Shape(FrameworkElement? item) => item == null ? "missing" :
                    $"{item.GetType().Name} {item.Visibility} loaded={item.IsLoaded} {item.ActualWidth:F1}x{item.ActualHeight:F1}";
                var children = VisualDescendants<FrameworkElement>(dialog).ToArray();
                var input = children.OfType<TextBox>().FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "AgentModelId");
                var protocol = children.OfType<ComboBox>().FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "AgentModelProtocol");
                var background = children.FirstOrDefault(c => c.Name == "BackgroundElement");
                string state = $"root={Shape(root)}, host={Shape(agentDialogHost)}, dialog={Shape(dialog)}, card={Shape(background)}, " +
                    $"input={Shape(input)} enabled={input?.IsEnabled} matches={input?.Text == modelId}, " +
                    $"protocol={Shape(protocol)}, parent={Shape(protocol?.Parent as FrameworkElement)}, active={dialogOpen}, accounts={AgentAccounts.List(true).Count}";
                try
                {
                    await CaptureElement(root, "agent-model-selection-failure");
                }
                catch (Exception capture) { state += $", capture={capture.GetType().Name}"; }
                throw new InvalidOperationException(error.Message + ". " + state, error);
            }
            finally { if (dialogOpen) dialog.Hide(); }
        }
        try
        {
            agentTestTransport = offline;
            await ShowAgentWorkspace(false);
            foreach (var existing in enabledBefore)
                AgentAccounts.SetEnabled(existing.Id, false);
            await NewFromButton();
            check(agentAccount == null && agentModel == null, "Two new enabled accounts never silently select the first destination");
            AgentAccounts.SetEnabled(preferred.Id, false);
            await NewFromButton();
            check(agentAccount == original && agentModel == null, "One enabled account is preselected among disabled accounts, with its unknown model left open");
            await Choose(original, "first-custom-tools", tools: true, images: false);
            await Choose(original, "first-custom-tools", tools: true, images: false, verifyOnly: true);
            string pinned = CurrentAgentConversationId!;
            AgentView<TextBox>("Input").Text = "Черновик только для первого подключения";
            AgentAccounts.SetEnabled(preferred.Id, true);
            await NewFromButton();
            check(agentAccount == original && agentModel is { Id: "first-custom-tools", Tools: true, Images: false, Protocol: "responses" },
                "A new chat inherits the chosen model even when another account is available");
            AgentAccounts.SetEnabled(original.Id, false);
            await OpenAgentConversation(pinned);
            check(agentAccount == null && agentModel == null && agentContextNeedsReview && AgentView<TextBox>("Input").Text.Length > 0,
                "Reopening a draft pinned to a disabled connection never redirects it to the single enabled account");
            await NewFromButton();
            check(agentAccount?.Id == preferred.Id, "A newly created chat skips the disabled remembered account");
            AgentAccounts.Delete(original.Id);
            await OpenAgentConversation(pinned);
            check(agentAccount == null && agentModel == null && agentContextNeedsReview,
                "Removing the pinned connection also leaves its saved draft without a substitute destination");
            foreach (var existing in enabledBefore)
                AgentAccounts.SetEnabled(existing.Id, true);
            await NewFromButton();
            check(agentAccount == null, "Deleting the remembered destination never promotes another account when several are enabled");
            await Choose(preferred, SelectionFixtureModel, tools: false, images: true);
            await NewFromButton();
            check(IsSelectionFixture(agentAccount, agentModel, preferred.Id) && offline.Calls == 0,
                "The confirmed multi-account picker choice survives a new tab without sending any API requests");
        }
        finally
        {
            foreach (var existing in enabledBefore)
                if (AgentAccounts.List().Any(a => a.Id == existing.Id && !a.Enabled))
                    AgentAccounts.SetEnabled(existing.Id, true);
            if (AgentAccounts.List().Any(a => a.Id == original.Id))
                AgentAccounts.Delete(original.Id);
            if (originalChat != null)
                await OpenAgentConversation(originalChat);
            agentTestTransport = originalTransport;
        }
        // The synthetic preferred account is left in this isolated root for the second-process restore test.
    }
}
#endif
