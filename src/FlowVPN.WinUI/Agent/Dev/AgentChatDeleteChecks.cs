#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckDeleteAgentChat(string id, Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || !AgentConversationStore.IsId(id) || CurrentAgentConversationId == id ||
            !conversationTabs.Contains(id) || conversations[id].MessageCount < 2)
            throw new InvalidOperationException("Deletion checks require an inactive synthetic chat with saved messages.");
        var active = CurrentAgentConversationId;
        var open = conversationTabs.ToArray();
        var archive = conversations.Keys.ToHashSet(StringComparer.Ordinal);
        string title = conversations[id].Title;
        string file = Path.Combine(Store.Data, "agent", "conversations", id + ".dat");
        conversationStore!.Flush();
        var original = File.ReadAllBytes(file);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        async Task WaitFor(Func<bool> predicate, string step)
        {
            try
            {
                while (!predicate())
                {
                    root.UpdateLayout();
                    await Task.Delay(20, timeout.Token);
                }
            }
            catch (OperationCanceledException) { throw new InvalidOperationException("Chat deletion check timed out: " + step); }
        }
        static void Press(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        Press(AgentView<Button>("LibraryCommand"));
        await WaitFor(() => agentLibraryOpen, "open library");
        AgentView<TextBox>("FindChat").Text = title;
        var library = AgentView<ListView>("SavedChats");
        async Task Decide(bool confirm)
        {
            Button? menuButton = null;
            await WaitFor(() => (menuButton = VisualDescendants<Button>(library).FirstOrDefault(b =>
                AutomationProperties.GetName(b) == "Действия с чатом «" + title + "»" && b.IsLoaded && b.ActualWidth > 0)) != null, "find row actions");
            var menu = (MenuFlyout)menuButton!.Flyout;
            Press(menuButton);
            var remove = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "Удалить чат");
            await WaitFor(() => remove.IsLoaded && remove.IsEnabled && remove.ActualWidth > 0, "open row menu");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(remove).GetPattern(PatternInterface.Invoke)).Invoke();
            ContentDialog? dialog = null;
            try
            {
                await WaitFor(() => (dialog = FindAgentTestDialog("Удалить чат?")) != null, "show chat-scoped confirmation");
                check(dialog!.DefaultButton == ContentDialogButton.Close && dialog.Content is TextBlock prompt &&
                    prompt.Text.Contains(title, StringComparison.Ordinal) && dialog.PrimaryButtonText == "Удалить" && dialog.CloseButtonText == "Отмена",
                    "Deletion confirmation identifies the chosen conversation and defaults to cancel");
                dialog.ApplyTemplate();
                Button? decision = null;
                await WaitFor(() => (decision = VisualDescendants<Button>(dialog).FirstOrDefault(b =>
                    b.Name == (confirm ? "PrimaryButton" : "CloseButton") && b.IsEnabled && b.ActualWidth > 0)) != null, "find confirmation button");
                Press(decision!);
                await WaitFor(() => !dialogOpen && (!confirm || !conversations.ContainsKey(id)), "resolve confirmation");
            }
            finally { if (dialogOpen) dialog?.Hide(); }
        }

        await Decide(false);
        conversationStore.Flush();
        check(CurrentAgentConversationId == active && conversationTabs.SequenceEqual(open) && archive.SetEquals(conversations.Keys) &&
            library.Items.OfType<AgentConversationInfo>().Any(c => c.Id == id) && File.ReadAllBytes(file).SequenceEqual(original),
            "Cancelling from the archive preserves the transcript file, tabs and active conversation");
        await Decide(true);
        conversationStore.Flush();
        archive.Remove(id);
        check(CurrentAgentConversationId == active && conversationTabs.SequenceEqual(open.Where(other => other != id)) &&
            archive.SetEquals(conversations.Keys) && !library.Items.OfType<AgentConversationInfo>().Any(c => c.Id == id) && !File.Exists(file),
            "Confirming deletes only the named conversation, its tab and its encrypted document");
        AgentView<TextBox>("FindChat").Text = "";
        Press(AgentView<Button>("BackToChat"));
        await WaitFor(() => AgentChatIsVisible, "return to active chat");
    }
}
#endif
