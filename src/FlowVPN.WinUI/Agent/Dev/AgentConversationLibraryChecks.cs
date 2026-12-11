#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed class ConversationProviderFixture : HttpMessageHandler
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ChatCalls, Titles;
        internal bool PrivateAttachmentSentToMetadata, FailNextTitle, FailNextChat;
        internal readonly List<(string Host, string Model, string FirstText)> TitleInputs = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool alternate = request.RequestUri?.AbsoluteUri == "https://alternate-history.invalid/v1/chat/completions";
            if ((!alternate && request.RequestUri?.AbsoluteUri != "https://history-test.invalid/v1/chat/completions") ||
                request.Headers.Authorization?.Parameter != (alternate ? "local-alternate-fixture" : "local-history-fixture"))
                throw new InvalidOperationException("Unexpected history test destination");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            string model = payload.RootElement.GetProperty("model").GetString()!;
            if (model != (alternate ? "dev-alt" : "dev"))
                throw new InvalidOperationException("Unexpected conversation model");
            var messages = payload.RootElement.GetProperty("messages");
            if (messages[0].GetProperty("content").GetString()!.StartsWith(ConversationMetadataTask, StringComparison.Ordinal))
            {
                Titles++;
                using var data = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                TitleInputs.Add((request.RequestUri!.Host, model, data.RootElement.GetProperty("firstMessage").GetString()!));
                PrivateAttachmentSentToMetadata |= payload.RootElement.TryGetProperty("tools", out _) || messages.GetArrayLength() != 2 ||
                    messages[1].GetProperty("content").GetString()!.Contains("secret-attachment-fixture", StringComparison.Ordinal);
                Started.TrySetResult(true);
                await Finish.Task.WaitAsync(token);
                if (FailNextTitle)
                {
                    FailNextTitle = false;
                    return new(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("{}")
                    };
                }
                return AgentLabTransport.MetadataReply(false);
            }
            ChatCalls++;
            if (FailNextChat)
            {
                FailNextChat = false;
                return new(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{}")
                };
            }
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Ответ по **маршрутам**\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                Encoding.UTF8, "text/event-stream")
            };
        }
    }

    async Task CheckUnsentAgentDraft(Action<bool, string> check)
    {
        var tabs = conversationTabs.ToArray();
        var previous = currentConversation;
        foreach (var id in tabs)
            await CloseAgentConversation(id);
        check(currentConversation == null, "Closing the last tab leaves the editor available");
        var input = AgentView<TextBox>("Input");
        input.Text = "Черновик с вложениями";
        string sample = new('я', 50_000);
        agentAttachments.AddRange([new("первый.txt", sample, null), new("второй.txt", sample, null)]);
        var draft = new AgentDraft(input.Text, [.. agentAttachments], new());
        CheckAgentDraftBudget(draft);
        using (var envelope = JsonDocument.Parse(draft.Message.Text))
            check(draft.Message.Text.Length < 110_000 &&
                envelope.RootElement.GetProperty("attachedTextFiles")[1].GetProperty("content").GetString() == sample,
                "Two valid Cyrillic text attachments retain their content without exhausting the wire text budget");
        agentTurns.Add(new("assistant", new string('x', AgentProviderClient.MaxHistoryChars - draft.Message.Text.Length)));
        CheckAgentDraftBudget(draft);
        bool rejected = false;
        try
        {
            CheckAgentDraftBudget(new(draft.Text + "x", draft.Files, new()));
        }
        catch (InvalidOperationException) { rejected = true; }
        agentTurns.Clear();
        check(rejected && input.Text == draft.Text && agentAttachments.Count == 2,
            "A draft over the shared provider text limit remains editable before entering the queue");
        await NewAgentConversation();
        string blank = currentConversation!;
        var unsent = conversationTabs.Single(id => id != blank);
        await OpenAgentConversation(unsent);
        check(input.Text == "Черновик с вложениями" && agentAttachments.Count == 2 && conversationLines.Count == 0,
            "The first unsent draft survives opening another tab without an HTTP request");
        await CloseAgentConversation(unsent);
        await CloseAgentConversation(blank);
        input.Text = "Черновик перед выходом";
        FlushAgentConversation();
        conversationIndexLoaded = false;
        conversations.Clear();
        conversationTabs.Clear();
        LoadAgentConversations();
        check(currentConversation != null && input.Text == "Черновик перед выходом" && agentQueue.Count == 0,
            "Exiting from a tabless editor restores its nonempty draft on the next launch");
        await CloseAgentConversation(currentConversation!);
        foreach (var id in tabs)
            await OpenAgentConversation(id);
        if (previous != null)
            await OpenAgentConversation(previous);
    }

    async Task CheckAgentConversationLibrary(Action<bool, string> check)
    {
        CheckConversationStoreRecovery(check);
        await CheckUnsentAgentDraft(check);
        var previous = CurrentAgentConversationId;
        var previousTransport = agentTestTransport;
        var originalAccount = agentAccount;
        var originalModel = agentModel;
        var fixture = AgentAccounts.Save(new("", "custom", "История", "https://history-test.invalid/v1", true, null), "local-history-fixture");
        var alternate = AgentAccounts.Save(new("", "custom", "Другая модель", "https://alternate-history.invalid/v1", true, null), "local-alternate-fixture");
        using var provider = new ConversationProviderFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await NewAgentConversation();
            string first = CurrentAgentConversationId!;
            agentTestTransport = provider;
            agentAccount = contextAccount = fixture;
            agentModel = new("dev", "Модель лаборатории", fixture.BaseUrl, false, false, "chat-completions");
            AgentView<TextBox>("Input").Text = "Почему выбраны такие маршруты?";
            agentAttachments.Add(new("test.txt", "secret-attachment-fixture", null));
            await SubmitAgentMessage();
            await provider.Started.Task.WaitAsync(deadline.Token);
            bool blocked = false;
            try
            {
                RenameAgentConversation(first, "Преждевременное имя");
            }
            catch (InvalidOperationException) { blocked = true; }
            check(blocked && !conversations[first].MetadataReady && !conversations[first].CanRename,
                "A pending model request cannot unlock renaming");
            await NewAgentConversation();
            string second = CurrentAgentConversationId!;
            agentAccount = contextAccount = fixture;
            agentModel = new("dev", "Модель лаборатории", fixture.BaseUrl, false, false, "chat-completions");
            provider.Finish.SetResult(true);
            while (conversationMetadata.ContainsKey(first))
                await Task.Delay(20, deadline.Token);
            check(first != second && conversations[first].Title == "Проверка маршрутов" && conversations[first].IconKey == "network" &&
                conversations[first].CanRename && agentTurns.Count == 0 && conversationLines.Count == 0,
                "A validated late title and icon reach only their original tab and unlock renaming");
            RenameAgentConversation(first, "Моя проверка");
            provider.FailNextTitle = true;
            AgentView<TextBox>("Input").Text = "Статистика маршрутов";
            await SubmitAgentMessage();
            while (conversationMetadata.ContainsKey(second))
                await Task.Delay(20, deadline.Token);
            check(conversations[second].MetadataAttempted && !conversations[second].CanRename && CanRetryConversationMetadata(second),
                "A failed metadata request keeps rename locked and offers explicit retry");
            var savedModel = agentModel;
            agentAccount = null;
            agentModel = null;
            AgentAccounts.Save(fixture with
            {
                Name = "Переименованное подключение"
            });
            await RetryAgentConversationMetadata(second);
            AgentAccounts.Save(fixture);
            agentAccount = fixture;
            agentModel = savedModel;
            check(conversations[second].Title == "Проверка маршрутов" && conversations[second].MessageCount == 2 &&
                conversations[second].CanRename && !CanRetryConversationMetadata(second) && provider.Titles == 3 &&
                provider.ChatCalls == 2 && !provider.PrivateAttachmentSentToMetadata,
                "An explicit retry tolerates a renamed provider while preserving its original model, route and first message");
            await OpenAgentConversation(first);
            check(conversationLines.Count == 2 && conversationLines[1].Text == "Ответ по **маршрутам**" &&
                agentTurns.Count == 2 && agentTurns[0].Text.Contains("secret-attachment-fixture") && agentAccount == fixture,
                "Reopening restores the original Markdown source, provider context, and acknowledged attachment");
            AgentView<TextBox>("Input").Text = "Черновик для этого чата";
            await CloseAgentConversation(first);
            check(CurrentAgentConversationId == second && !conversationTabs.Contains(first) && conversations.ContainsKey(first),
                "Closing a tab leaves its saved conversation in the library and selects its neighbor");
            FlushAgentConversation();
            conversationIndexLoaded = false;
            conversations.Clear();
            conversationTabs.Clear();
            LoadAgentConversations();
            check(CurrentAgentConversationId == second && !conversationTabs.Contains(first) && conversations[first].Title == "Моя проверка",
                "A fresh load restores the active tab, closed conversations and custom title");
            await OpenAgentConversation(first);
            check(AgentView<TextBox>("Input").Text == "Черновик для этого чата" && !agentPumping && provider.Titles == 3 &&
                provider.ChatCalls == 2 && conversations[first].MetadataReady && conversations[first].IconKey == "network",
                "Reopening a renamed chat after restarting preserves its generated icon and draft without a second metadata request");
            var encrypted = File.ReadAllBytes(Path.Combine(Store.Data, "agent", "conversations", first + ".dat"));
            check(encrypted.Length > 0 && !Encoding.UTF8.GetString(encrypted).Contains("secret-attachment-fixture"), "Persisted chat content is protected on disk");
            await NewAgentConversation();
            string empty = CurrentAgentConversationId!;
            await CloseAgentConversation(empty);
            check(conversations.ContainsKey(empty) && !conversationTabs.Contains(empty), "Closing even an unused blank tab preserves its archived conversation");
            await OpenAgentConversation(empty);
            check(CurrentAgentConversationId == empty && conversationLines.Count == 0, "An explicitly created blank conversation can be reopened");
            agentAccount = contextAccount = fixture;
            agentModel = savedModel;
            int priorTitleRequests = provider.TitleInputs.Count;
            const string firstPrompt = "Почему не отвечает DNS?";
            provider.FailNextChat = provider.FailNextTitle = true;
            AgentView<TextBox>("Input").Text = firstPrompt;
            await SubmitAgentMessage();
            while (conversationMetadata.ContainsKey(empty))
                await Task.Delay(20, deadline.Token);
            check(agentFailure && agentQueue.Count == 1 && CanRetryConversationMetadata(empty) &&
                conversations[empty].MetadataSource == new AgentConversationMetadataSeed(firstPrompt, fixture, savedModel!),
                "A dispatched request that receives a 503 still owns this chat's first text, provider, model and route");
            var remove = ((Grid)AgentView<StackPanel>("Pending").Children.Single()).Children.OfType<Button>().Last();
            var removePeer = new ButtonAutomationPeer(remove);
            ((IInvokeProvider)removePeer.GetPattern(PatternInterface.Invoke)).Invoke();
            while (agentQueue.Count != 0)
                await Task.Delay(20, deadline.Token);
            agentAccount = contextAccount = alternate;
            agentModel = new("dev-alt", "Другая модель", alternate.BaseUrl, false, false, "chat-completions");
            AgentView<TextBox>("Input").Text = "Теперь обсудим фотографии";
            await SubmitAgentMessage();
            check(!agentFailure && agentTurns.Count == 2 && provider.TitleInputs.Count == priorTitleRequests + 1,
                "Removing the failed draft and sending a different topic through a second provider cannot replace the first dispatch");
            provider.FailNextTitle = true;
            bool retryFailed = false;
            try
            {
                await RetryAgentConversationMetadata(empty);
            }
            catch (InvalidOperationException) { retryFailed = true; }
            check(retryFailed && CanRetryConversationMetadata(empty) && provider.TitleInputs.Skip(priorTitleRequests).SequenceEqual(
                new[] { ("history-test.invalid", "dev", firstPrompt), ("history-test.invalid", "dev", firstPrompt) }),
                "Automatic generation and its explicit retry both use the original endpoint and first text");
            AgentAccounts.SetEnabled(fixture.Id, false);
            foreach (string buttonName in new[] { "CloseButton", "PrimaryButton" })
            {
                var retry = RetryAgentConversationMetadata(empty);
                Button? button = null;
                while (button == null)
                {
                    await Task.Delay(20, deadline.Token);
                    if (FindAgentTestDialog("Выбрать другое подключение для названия?") is { } prompt)
                        button = VisualDescendants<Button>(prompt).FirstOrDefault(b => b.Name == buttonName && b.ActualWidth > 0);
                }
                check(provider.TitleInputs.Count == priorTitleRequests + 2, "No text reaches the alternate destination before consent");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                await retry.WaitAsync(deadline.Token);
            }
            check(conversations[empty].CanRename && provider.TitleInputs.Count == priorTitleRequests + 3 &&
                provider.TitleInputs[^1] == ("alternate-history.invalid", "dev-alt", firstPrompt),
                "Only an explicitly approved fallback receives the original first message after disabling its provider");
            check(!TryReadConversationMetadata("""{"title":"X","icon":"not-an-icon"}""", out _, out _) &&
                !TryReadConversationMetadata("""{"title":"two\nlines","icon":"chat"}""", out _, out _), "Model labels and icon IDs are validated");
        }
        finally
        {
            provider.Finish.TrySetResult(true);
            CancelAgentConversationMetadata(fixture.Id);
            if (previous != null)
                await OpenAgentConversation(previous);
            agentTestTransport = previousTransport;
            AgentAccounts.Delete(fixture.Id);
            AgentAccounts.Delete(alternate.Id);
            agentAccount = originalAccount;
            agentModel = originalModel;
            RenderAgentControls();
        }
    }

    static void CheckConversationStoreRecovery(Action<bool, string> check)
    {
        string directory = Path.Combine(Store.Data, "history-fixture-" + Guid.NewGuid().ToString("N"));
        var errors = new List<Exception>();
        var store = new AgentConversationStore(directory, errors.Add);
        string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
        var firstChat = new AgentConversationInfo(first, "Один", "chat", DateTimeOffset.UtcNow);
        var secondChat = new AgentConversationInfo(second, "Два", "chat", DateTimeOffset.UtcNow);
        AgentConversationIndex index = new([firstChat, secondChat], [first, second], first);
        var document = new AgentConversationDocument { Lines = [new("Вы", "Тестовое сообщение")] };
        store.Save(index, first, document);
        store.Save(index, second, document);
        store.Flush();
        string manifest = Path.Combine(directory, "index.dat"), firstFile = Path.Combine(directory, first + ".dat");
        var originalManifest = File.ReadAllBytes(manifest);
        byte[] invalid = [7, 11, 13];
        File.WriteAllBytes(manifest, invalid);
        try
        {
            _ = store.ReadIndex();
            throw new InvalidOperationException("Damaged chat index unexpectedly accepted");
        }
        catch (Exception error) when (AgentConversationStore.StorageError(error)) { }
        var recovered = store.RecoverIndex(true)!;
        check(recovered.Chats.Select(c => c.Id).ToHashSet().SetEquals([first, second]), "An unreadable manifest does not hide other conversations");
        store.Save(recovered);
        store.Flush();
        check(File.ReadAllBytes(manifest).SequenceEqual(invalid) && Directory.GetFiles(directory, "index-recovered-*.dat").Length == 1,
            "Recovered navigation uses a separate manifest and preserves the original bytes");
        store = new(directory, errors.Add);
        recovered = store.OpenIndex()!;
        File.WriteAllBytes(firstFile, invalid);
        try
        {
            _ = store.ReadChat(first);
            throw new InvalidOperationException("Damaged chat document unexpectedly accepted");
        }
        catch (Exception error) when (AgentConversationStore.StorageError(error)) { }
        check(store.ReadChat(second).Lines.Single().Text == document.Lines[0].Text, "A damaged chat does not affect a healthy transcript");
        store.Save(recovered with
        {
            Chats = [secondChat]
        }, discard: first);
        store.Flush();
        check(!File.Exists(firstFile) && store.ReadIndex()!.Chats.Single().Id == second && errors.Count == 0,
            "Deleting a saved chat removes only its encrypted document after updating navigation");
        File.WriteAllBytes(manifest, originalManifest);
        check(new AgentConversationStore(directory, errors.Add).OpenIndex()!.Chats.Single().Id == second,
            "Restoring access to an old primary manifest cannot supersede newer recovered navigation");
    }
}
#endif
