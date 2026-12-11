#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed record RestoreSample(int ProcessId, DateTime ProcessStarted, string Active, string Closed, string Deleted, string[] Open,
        string Title, string Icon, string ClosedTitle, string Draft, string Messages, string Rendered, int MessageCount, double PaneWidth,
        string PreferredAccountId);

    static string RestoreDigest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Read native text from the transcript so a populated model with blank rows fails the second pass.
    string[] RestoreRenderedRows()
    {
        static string InlineText(Inline inline) => inline switch
        {
            Run run => run.Text,
            Span span => string.Concat(span.Inlines.Select(InlineText)),
            LineBreak => "\n",
            _ => ""
        };
        root.UpdateLayout();
        return [.. AgentView<StackPanel>("Transcript").Children.Select(row =>
            string.Join("\n", VisualDescendants<TextBlock>(row).Select(label =>
                label.Inlines.Count > 0 ? string.Concat(label.Inlines.Select(InlineText)) : label.Text)
                .Where(text => text.Length > 0)))];
    }

    static DateTime RestoreProcessStarted()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    async Task PrepareAgentChatRestore(string active, string closed, string deleted)
    {
        if (!Entry.AgentLabVerify || Entry.AgentLabRestore || !Entry.Preview || engine.Running || engine.Busy ||
            CurrentAgentConversationId != active || active == closed || conversationLines.Count < 2 ||
            conversationLines[0].Author != "Вы" || conversationLines.Skip(1).All(line => line.Author == "Вы") ||
            !conversations[active].Renamed || !conversations[active].MetadataReady ||
            conversations[closed].MessageCount < 2 || conversations.ContainsKey(deleted))
            throw new InvalidOperationException("The restart fixture requires two completed synthetic conversations.");

        await CloseAgentConversation(closed);
        if (conversationTabs.Contains(closed) || !conversations.ContainsKey(closed) || conversationTabs.Count < 2)
            throw new InvalidOperationException("The archive comparison requires open and closed tabs.");

        string draft = "Черновик после перезапуска " + Guid.NewGuid().ToString("N");
        AgentView<TextBox>("Input").Text = draft;
        var rows = RestoreRenderedRows();
        if (rows.Length != conversationLines.Count || rows.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("The source window must show all message rows.");
        var chat = conversations[active];
        var expected = new RestoreSample(Environment.ProcessId, RestoreProcessStarted(), active, closed, deleted, [.. conversationTabs],
            chat.Title, chat.IconKey, conversations[closed].Title, draft,
            RestoreDigest(conversationLines), RestoreDigest(rows), rows.Length,
            settings.AgentPaneWidth ?? throw new InvalidOperationException("Missing persisted manual pane width."),
            AgentAccounts.List(true).Single(a => a.BaseUrl == SelectionFixtureEndpoint).Id);
        // Leave the new draft in the composer. Normal window shutdown must flush it to the encrypted document.
        Store.Atomic(Path.Combine(Store.Data, AgentLabIsolation.RestoreManifest), JsonSerializer.SerializeToUtf8Bytes(expected));
    }

    async Task VerifyAgentChatRestore()
    {
        timer.Stop();
        var tests = new List<string>();
        void Check(bool condition, string name)
        {
            if (!condition)
                throw new InvalidOperationException(name);
            tests.Add(name);
        }
        Check(Entry.Preview && Entry.AgentLabRestore && !engine.Running && !engine.Busy, "Restore uses an isolated preview process");
        var expected = JsonSerializer.Deserialize<RestoreSample>(File.ReadAllBytes(Path.Combine(Store.Data, AgentLabIsolation.RestoreManifest)))
            ?? throw new InvalidDataException("Missing chat restart fixture");
        Check(expected.ProcessId != Environment.ProcessId || expected.ProcessStarted != RestoreProcessStarted(), "A different process opened the same archive");
        Check(AgentChatIsVisible && CurrentAgentConversationId == expected.Active && conversationTabs.SequenceEqual(expected.Open),
            "Startup restored the selected conversation and ordered open tabs");
        await LoadAgentConversations().WaitAsync(TimeSpan.FromSeconds(10));
        root.UpdateLayout();
        var available = AgentPaneBounds(root.ActualWidth);
        Check(settings.AgentPaneWidth == expected.PaneWidth && Store.Load().AgentPaneWidth == expected.PaneWidth &&
            Math.Abs(agentPane!.ActualWidth - Math.Clamp(expected.PaneWidth, available.Min, available.Max)) <= 1,
            "A new process restored the preferred pane width and applied it within the current window");
        var chat = conversations[expected.Active];
        var buttons = AgentView<StackPanel>("ChatTabs").Children.OfType<Grid>().Select(tab => tab.Children.OfType<Button>().First()).ToArray();
        var selected = buttons.Where(b => AutomationProperties.GetItemStatus(b) == "Текущий чат").ToArray();
        Check(chat.Title == expected.Title && chat.Renamed && chat.IconKey == expected.Icon && chat.MetadataReady &&
            buttons.Select(AutomationProperties.GetName).SequenceEqual(expected.Open.Select(id => conversations[id].Title)) &&
            selected.Length == 1 && AutomationProperties.GetName(selected[0]) == expected.Title &&
            selected[0].Content is Grid label && label.Children.OfType<FontIcon>().Any(icon => icon.Glyph == chat.Icon),
            "The tab strip shows the saved title, model icon and selection");
        Check(AgentView<TextBox>("Input").Text == expected.Draft, "Normal shutdown saved the last unsent composer edit");
        Check(expected.MessageCount >= 2 && conversationLines.Count == expected.MessageCount &&
            RestoreDigest(conversationLines) == expected.Messages && RestoreDigest(RestoreRenderedRows()) == expected.Rendered,
            "The restored user and assistant messages match in storage and on screen");
        Check(!conversationTabs.Contains(expected.Closed) && conversations[expected.Closed].Title == expected.ClosedTitle,
            "The saved conversation with a closed tab is still archived");
        Check(AgentConversationStore.IsId(expected.Deleted) && !conversations.ContainsKey(expected.Deleted) &&
            !conversationTabs.Contains(expected.Deleted) && !File.Exists(Path.Combine(Store.Data, "agent", "conversations", expected.Deleted + ".dat")),
            "A confirmed deletion survives restart in the archive, tab strip and encrypted chat directory");
        await OpenAgentConversation(expected.Closed);
        Check(CurrentAgentConversationId == expected.Closed && conversationLines.Count >= 2, "Opening the archived conversation restores its transcript");
        await CloseAgentConversation(expected.Closed);
        await OpenAgentConversation(expected.Active);
        Check(CurrentAgentConversationId == expected.Active && AgentView<TextBox>("Input").Text == expected.Draft &&
            !agentPumping && !engine.Running && !engine.Busy, "Returning to the saved tab keeps the original draft and idle engine");
        var savedDestination = agentAccount;
        Check(savedDestination?.BaseUrl == AgentLabFixtures.Primary && savedDestination.Id != expected.PreferredAccountId,
            "The restored conversation retains its original provider even with a different application-wide model preference");
        await NewAgentConversation();
        Check(IsSelectionFixture(agentAccount, agentModel, expected.PreferredAccountId),
            "A new conversation after process restart restores the chosen account ID, model ID, protocol, tool and image settings");
        await OpenAgentConversation(expected.Active);
        Check(agentAccount == savedDestination && AgentView<TextBox>("Input").Text == expected.Draft,
            "Returning from the new chat preserves the draft's original destination");
        Store.Atomic(Path.Combine(Store.Data, "agent-restore-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            passed = tests.Count,
            tests,
            tunnelStarted = engine.Running,
            writerProcess = expected.ProcessId,
            readerProcess = Environment.ProcessId
        }, Store.JsonOptions));
    }
}
#endif
