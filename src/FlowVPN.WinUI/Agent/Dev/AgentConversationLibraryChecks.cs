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
    Func<string, Task>? agentTestReadBarrier;

    sealed class ConversationProviderFixture : HttpMessageHandler
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ChatCalls, Titles;
        internal string ExpectedKey = "local-history-fixture";
        internal readonly List<string> ChatInputs = [];
        internal TaskCompletionSource? ChatArrived, ChatCancelled, ReleaseChat;
        internal bool PrivateAttachmentSentToMetadata, FailNextTitle, FailNextChat;
        internal readonly List<(string Host, string Model, string FirstText)> TitleInputs = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool alternate = request.RequestUri?.AbsoluteUri == "https://alternate-history.invalid/v1/chat/completions";
            if ((!alternate && request.RequestUri?.AbsoluteUri != "https://history-test.invalid/v1/chat/completions") ||
                request.Headers.Authorization?.Parameter != (alternate ? "local-alternate-fixture" : ExpectedKey))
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
            ChatInputs.Add(messages.GetRawText());
            if (ChatArrived != null && ReleaseChat != null)
            {
                ChatArrived.TrySetResult();
                using var registration = token.Register(() => ChatCancelled?.TrySetResult());
                await ReleaseChat.Task; // Model a provider completing after cancellation.
            }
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

    async Task CheckReopenedConversationPane(string target, Action<bool, string> check)
    {
        var source = currentConversation;
        var permissions = CurrentAgentPermissions;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        agentTestReadBarrier = id =>
        {
            if (id != target)
                return Task.CompletedTask;
            reading.TrySetResult();
            return resume.Task;
        };
        try
        {
            var opening = OpenAgentConversation(target);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            settings.AgentEnabled = false;
            AgentSettingsChanged();
            settings.AgentPaneOpen = false;
            settings.AgentEnabled = true;
            AgentSettingsChanged();
            // Exercise the same lazy overview on narrow test desktops.
            if (agentPane == null)
                LoadAgentPane();
            resume.TrySetResult();
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            check(!conversationViewLoaded && navigationGate.CurrentCount == 1 && currentConversation == source,
                "A stale navigation leaves the new overview lazy and releases the navigation gate");
        }
        finally
        {
            agentTestReadBarrier = null;
            resume.TrySetResult();
        }
        await SetAgentPane(true);
        await LoadAgentConversations();
        check(CanDispatchChat && CurrentAgentPermissions == permissions && currentConversation == source &&
            AgentView<TextBox>("Input").Text == "Черновик с вложениями" && agentAttachments.Count == 2,
            "Reopening the module during a chat switch preserves the draft, attachments and permission mode");
    }

    async Task CheckUnsentAgentDraft(Action<bool, string> check)
    {
        var tabs = conversationTabs.ToArray();
        var previous = currentConversation;
        foreach (var id in tabs)
            await CloseAgentConversation(id);
        check(currentConversation == null, "Closing the last tab leaves the editor available");
        CheckTablessModelChange(check);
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
        await CheckReopenedConversationPane(blank, check);
        input = AgentView<TextBox>("Input");
        var images = Enumerable.Range(0, 4).Select(i =>
        {
            var bytes = new byte[2560 * 1024];
            new Random(42 + i).NextBytes(bytes);
            return new AgentImage("image/png", bytes);
        }).ToArray();
        conversationStore!.Save(ConversationIndex(), blank, new()
        {
            Turns = [new("user", "Изображения", images)],
            Input = "Черновик большого чата"
        });
        await Task.Run(conversationStore.Flush);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var opening = OpenAgentConversation(blank);
        var frame = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(() => frame.SetResult(started.Elapsed));
        var firstDispatch = await frame.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var returnToDraft = OpenAgentConversation(unsent);
        await Task.WhenAll(opening, returnToDraft);
        check(currentConversation == unsent && input.Text == "Черновик с вложениями" && !AgentConversationHasImages(),
            "Switching again while loading a large archive preserves the latest tab and its draft");
        started.Restart();
        await OpenAgentConversation(blank);
        check(currentConversation == blank && AgentConversationHasImages() && input.Text == "Черновик большого чата",
            "A superseded archive read can be reopened with all image references and the original draft");
        Store.Atomic(Path.Combine(Store.Data, "agent-archive-timing.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            imageBytes = 10 * 1024 * 1024,
            firstDispatcherTurnMs = firstDispatch.TotalMilliseconds,
            fullOpenMs = started.Elapsed.TotalMilliseconds
        }));
        await CloseAgentConversation(unsent);
        await CloseAgentConversation(blank);
        input.Text = "Черновик перед выходом";
        FlushAgentConversation();
        conversationIndexLoaded = false;
        conversations.Clear();
        conversationTabs.Clear();
        await LoadAgentConversations();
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
        CheckIndependentConversationSaves(check);
        await CheckHistoryCredentialConfirmation(check);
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
            await LoadAgentConversations();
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
            foreach (string buttonName in new[] { "AgentConsentDeny", "AgentConsentAllow" })
            {
                var retry = RetryAgentConversationMetadata(empty);
                Button? button = null;
                while (button == null)
                {
                    await Task.Delay(20, deadline.Token);
                    if (AgentView<ContentControl>("AgentConsentHost").Content is Border prompt)
                        button = VisualDescendants<Button>(prompt).FirstOrDefault(b =>
                            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) == buttonName && b.ActualWidth > 0);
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

    async Task CheckHistoryCredentialConfirmation(Action<bool, string> check)
    {
        var previousTab = CurrentAgentConversationId;
        var previousTransport = agentTestTransport;
        bool previousSetting = settings.ConfirmAgentHistoryTransfer;
        var fixture = AgentAccounts.Save(new("", "custom", "Старое имя", "https://history-test.invalid/v1", true, null), "local-history-fixture");
        using var provider = new ConversationProviderFixture();
        provider.Finish.SetResult(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Respond(bool transfer, bool remember)
        {
            var host = AgentView<ContentControl>("AgentConsentHost");
            while (host.Content is not Border)
                await Task.Delay(16, timeout.Token);
            var card = (Border)host.Content;
            var skip = (CheckBox)card.FindName("SkipHistoryConfirmation");
            check(skip.Visibility == Microsoft.UI.Xaml.Visibility.Visible && !dialogOpen &&
                !VisualDescendants<TextBox>(card).Any(), "Changing destination asks inline with a read-only explanation");
            skip.IsChecked = remember;
            var button = VisualDescendants<Button>(card).Single(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) ==
                (transfer ? "AgentConsentAllow" : "AgentConsentDeny"));
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        try
        {
            SetHistoryConfirmation(true);
            agentTestTransport = provider;
            await NewAgentConversation();
            var archived = CurrentAgentConversationId!;
            agentAccount = contextAccount = fixture;
            agentModel = new("dev", "История", fixture.BaseUrl, false, false, "chat-completions");
            AgentView<TextBox>("Input").Text = "unique-archived-data";
            await SubmitAgentMessage().WaitAsync(timeout.Token);
            var renamed = AgentAccounts.Save(fixture with
            {
                Name = "Новое имя"
            });
            check(renamed.SameDestination(fixture) && !agentContextNeedsReview && agentAccount == renamed && agentTurns.Count == 2,
                "Renaming a provider preserves its selection, conversation and permission");
            await CloseAgentConversation(archived);
            fixture = AgentAccounts.Save(renamed, "replacement-account-key");
            provider.ExpectedKey = "replacement-account-key";
            await OpenAgentConversation(archived);
            check(agentContextNeedsReview && agentModel?.Id == "dev", "Reopening after a same-endpoint credential change preserves the model and requires consent");
            AgentView<TextBox>("Input").Text = "next-message";
            var send = SubmitAgentMessage();
            check(provider.ChatCalls == 1 && !send.IsCompleted, "No stored content reaches replacement credentials before consent");
            await Respond(transfer: false, remember: true);
            await send.WaitAsync(timeout.Token);
            check(provider.ChatCalls == 1 && agentQueue.Count == 1 && settings.ConfirmAgentHistoryTransfer,
                "A declined transfer preserves the queue and does not disable future prompts");
            send = ResumeAgentQueue();
            await Respond(transfer: true, remember: true);
            await send.WaitAsync(timeout.Token);
            check(provider.ChatCalls == 2 && provider.ChatInputs.Last().Contains("unique-archived-data") &&
                !settings.ConfirmAgentHistoryTransfer && !Store.Load().ConfirmAgentHistoryTransfer,
                "Explicit approval enables history at the new account and persists the opt-out");
            fixture = AgentAccounts.Save(fixture, "another-account-key");
            provider.ExpectedKey = "another-account-key";
            AgentView<TextBox>("Input").Text = "auto-transfer";
            await SubmitAgentMessage().WaitAsync(timeout.Token);
            check(provider.ChatCalls == 3 && pendingAgentPermission == null, "Opting out skips only the next destination prompt");
            SetHistoryConfirmation(true);
            check(Store.Load().ConfirmAgentHistoryTransfer, "Settings can enable history confirmation again");
            await CheckPendingChatSwitch(check, provider, fixture, timeout.Token);
            await NewAgentConversation();
            string legacyId = currentConversation!;
            await CloseAgentConversation(legacyId);
            await Task.Run(conversationStore!.Flush);
            var legacy = new AgentConversationDocument
            {
                Version = 1,
                Account = fixture with { CredentialRevision = "" },
                Model = new("dev", "Legacy", fixture.BaseUrl, false, false, "chat-completions"),
                Queue = [new("legacy-queue-private", [], false, new())]
            };
            File.WriteAllBytes(Path.Combine(Store.Data, "agent", "conversations", legacyId + ".dat"),
                Native.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy)));
            await OpenAgentConversation(legacyId);
            int calls = provider.ChatCalls;
            send = ResumeAgentQueue();
            check(!send.IsCompleted && agentContextNeedsReview && provider.ChatCalls == calls,
                "A legacy account-bound queue with no Context or Turns requires consent before its first dispatch");
            await Respond(transfer: false, remember: false);
            await send.WaitAsync(timeout.Token);
            check(provider.ChatCalls == calls && agentQueue.Count == 1, "Declining preserves an unsent legacy message locally");
        }
        finally
        {
            DismissAgentPermission();
            CancelAgentConversationMetadata(fixture.Id);
            SetHistoryConfirmation(previousSetting);
            if (previousTab != null)
                await OpenAgentConversation(previousTab);
            else
                await NewAgentConversation();
            AgentAccounts.Delete(fixture.Id);
            agentTestTransport = previousTransport;
        }
    }

    async Task CheckPendingChatSwitch(Action<bool, string> check, ConversationProviderFixture provider, AgentAccount account, CancellationToken token)
    {
        string source = currentConversation!;
        await NewAgentConversation();
        string target = currentConversation!;
        const string privateTarget = "second-chat-private";
        AgentView<TextBox>("Input").Text = privateTarget;
        await OpenAgentConversation(source);
        var originalBinding = CurrentChatBinding;
        var arrived = provider.ChatArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = provider.ChatCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = provider.ReleaseChat = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        agentTestReadBarrier = id =>
        {
            if (id != target)
                return Task.CompletedTask;
            reading.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        try
        {
            int calls = provider.ChatCalls;
            AgentView<TextBox>("Input").Text = "first-chat-pending";
            var send = SubmitAgentMessage();
            await arrived.Task.WaitAsync(token);
            var change = OpenAgentConversation(target);
            Button? approve = null;
            while (approve == null)
            {
                if (FindAgentTestDialog("Остановить ответ и перейти в другой чат?") is { } prompt)
                    approve = VisualDescendants<Button>(prompt).FirstOrDefault(b => b.Name == "PrimaryButton" && b.ActualWidth > 0);
                if (approve == null)
                    await Task.Delay(16, token);
            }
            ((IInvokeProvider)new ButtonAutomationPeer(approve).GetPattern(PatternInterface.Invoke)).Invoke();
            await cancelled.Task.WaitAsync(token);
            release.SetResult();
            await send.WaitAsync(token);
            await reading.Task.WaitAsync(token);
            await ResumeAgentQueue();
            await PumpAgent();
            await EditQueuedAgentMessage(agentQueue.Single());
            check(conversationNavigating && !agentEditing && !agentPumping && provider.ChatCalls == calls + 1,
                "Resume, pump and edit cannot restart the source queue while a new archive is being read");
            finish.SetResult();
            await change.WaitAsync(token);
            var lateTool = await InvokeAgentTool(new("late", "vpn_status", "{}"), new(), account, originalBinding, token);
            StartConversationMetadata(originalBinding, "late first message", account, new("dev", "Dev", account.BaseUrl, false, false, "chat-completions"));
            check(currentConversation == target && AgentView<TextBox>("Input").Text == privateTarget &&
                agentTurns.Count == 0 && !conversations[target].MetadataAttempted && lateTool.Contains("unavailable") &&
                !provider.ChatInputs.Any(s => s.Contains(privateTarget)) && provider.ChatCalls == calls + 1,
                "Late replies, title callbacks and tools are bound to the source generation and cannot cross chats");
            await OpenAgentConversation(source);
            check(agentPaused && agentQueue.Single().Text == "first-chat-pending" && CurrentChatBinding != originalBinding,
                "Returning to the source keeps its interrupted message and creates a fresh dispatch generation");
        }
        finally
        {
            finish.TrySetResult();
            release.TrySetResult();
            agentTestReadBarrier = null;
            provider.ChatArrived = provider.ReleaseChat = provider.ChatCancelled = null;
        }
    }

    void CheckTablessModelChange(Action<bool, string> check)
    {
        var storage = AgentAccounts.TestContext.Value;
        var previous = (agentAccount, contextAccount, agentModel, agentSelectionFromDefault);
        AgentAccounts.TestContext.Value = new(Path.Combine(Store.Data, "tabless-" + Guid.NewGuid().ToString("N")), _ => null);
        try
        {
            var account = AgentAccounts.Save(new("", "custom", "Tabless", "https://tabless.invalid/v1", true, null, ModelId: "one"), "fixture");
            ApplyDefaultAgentSelection();
            account = AgentAccounts.Save(account with
            {
                ModelId = "three"
            });
            check(agentModel?.Id == "three" && currentConversation == null, "The empty tabless editor adopts a new configured default");
            account = AgentAccounts.Save(account with
            {
                ModelId = ""
            });
            check(agentModel == null && agentAccount?.Id == account.Id, "Clearing the default in settings clears the tabless editor's model");
            agentModel = new("explicit", "Explicit", account.BaseUrl, false, false, "chat-completions");
            agentSelectionFromDefault = false;
            AgentAccounts.Save(account with
            {
                ModelId = "four"
            });
            check(agentModel?.Id == "explicit", "A deliberate picker choice survives a settings edit");
        }
        finally
        {
            AgentAccounts.TestContext.Value = storage;
            (agentAccount, contextAccount, agentModel, agentSelectionFromDefault) = previous;
            RenderAgentControls();
        }
    }

    static void CheckIndependentConversationSaves(Action<bool, string> check)
    {
        string directory = Path.Combine(Store.Data, "history-writes-" + Guid.NewGuid().ToString("N"));
        string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
        var a = new AgentConversationInfo(first, "Один", "chat", DateTimeOffset.UtcNow);
        var b = new AgentConversationInfo(second, "Два", "network", DateTimeOffset.UtcNow, 2, MetadataAttempted: true, MetadataReady: true);
        AgentConversationIndex both = new([a, b], [first, second], first);
        string manifest = Path.Combine(directory, "index.dat");
        string firstPath = Path.Combine(directory, first + ".dat");
        string files = Path.Combine(directory, first + ".files");
        AgentConversationStore Fresh() => new(directory, _ => { });
        var memory = Fresh();
        memory.UseMemoryOnly();
        memory.Save(both, first, new());
        bool uncommitted = false;
        try
        {
            memory.FlushReceiptAsync(first).GetAwaiter().GetResult();
        }
        catch (IOException) { uncommitted = true; }
        check(uncommitted, "An in-memory draft cannot acknowledge a durable receipt");
        var store = Fresh();
        void ExpectFailure()
        {
            try
            {
                store.Flush();
            }
            catch (IOException) { return; }
            throw new InvalidOperationException("An exclusive file lock should leave a pending operation");
        }

        store.Save(new([a], [first], first), first, new()
        {
            Input = "old"
        });
        store.Flush();
        using (File.OpenRead(manifest))
        {
            store.Save(both, second, new()
            {
                Input = "new",
                Lines = [new("Вы", "Test"), new("Test", "Reply")]
            });
            ExpectFailure();
            string third = Guid.NewGuid().ToString("N");
            var three = both with
            {
                Chats = [a, b, a with { Id = third }]
            };
            using var journalLock = File.OpenRead(Path.Combine(directory, "changes.dat"));
            store.Save(three, third, new()
            {
                Input = "not committed"
            });
            store.Save(three, first, new()
            {
                Input = "independent"
            });
            ExpectFailure();
            check(Fresh().ReadChat(first).Input == "independent" && !File.Exists(Path.Combine(directory, third + ".dat")),
                "A blocked membership journal cannot stop an existing document update or publish an untracked insertion");
        }
        store = Fresh();
        var replayed = store.OpenIndex()!;
        store.Flush();
        var inserted = store.ReadChat(second);
        check(replayed.Chats.Single(c => c.Id == second) == b && replayed.Chats.Length == 2 && inserted.Input == "new" &&
            AgentConversationStore.Reconcile(a with
            {
                Id = second
            }, inserted) == b,
            "Recovery preserves a committed insertion's title, icon, rename eligibility and message count");
        var renamed = b with
        {
            Renamed = true,
            Title = "Оставить",
            MessageCount = 0
        };
        check(AgentConversationStore.Reconcile(renamed, inserted) == (renamed with
        {
            MessageCount = 2
        }),
            "Reading the transcript repairs stale counts without overwriting a newer title");
        Guid turnId = Guid.NewGuid();
        using (File.OpenRead(firstPath))
        {
            store.Save(both, first, new()
            {
                Input = "updated",
                Attachments = [new("sample.txt", "fixture", null)]
            });
            ExpectFailure();
            store.Save(both, second, new()
            {
                Lines = [new("Ответ прерван · Test", "partial", turnId, true), new("Test", "complete", turnId)]
            });
            ExpectFailure();
            store.FlushReceiptAsync(second).GetAwaiter().GetResult();
            var lines = Fresh().ReadChat(second).Lines;
            check(lines is [{ Interrupted: true }, { Interrupted: false }] && lines.All(l => l.TurnId == turnId),
                "A locked document cannot block another transcript or lose the interrupted reply's link to its retry");
        }
        store.Flush();
        check(Fresh().ReadChat(first).Input == "updated", "Flush retries failed operations without another edit");
        using (File.OpenRead(firstPath))
        {
            store.Save(new([b], [second], second), discard: first);
            ExpectFailure();
        }
        store = Fresh();
        var afterDelete = store.OpenIndex()!;
        store.Flush();
        check(afterDelete.Chats.Single().Id == second && afterDelete.Active == second && !File.Exists(firstPath) &&
            !Directory.Exists(files) && Fresh().RecoverIndex(true)!.Chats.Single().Id == second,
            "Interrupted deletion survives restart and removes its attachments before forced recovery");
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
            "Deleting a saved chat removes its encrypted document and updates navigation");
        File.WriteAllBytes(manifest, originalManifest);
        check(new AgentConversationStore(directory, errors.Add).OpenIndex()!.Chats.Single().Id == second,
            "Restoring access to an old primary manifest cannot supersede newer recovered navigation");
        string documentPath = Path.Combine(directory, second + ".dat");
        byte[] image = System.Security.Cryptography.RandomNumberGenerator.GetBytes(256 * 1024);
        var legacy = new AgentConversationDocument
        {
            Version = 1,
            Turns = [new("user", "image", [new("image/png", image)])],
            Attachments = [new("image.png", null, new("image/png", [.. image])), new("notes.txt", "старый текст", null)]
        };
        File.WriteAllBytes(documentPath, Native.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy)));
        var restored = store.ReadChat(second);
        check(restored.Version == 1 && restored.Turns[0].Images![0].Bytes.SequenceEqual(image), "Legacy inline images restore before migration");
        var migrated = new AgentConversationDocument { Turns = restored.Turns, Attachments = restored.Attachments, Input = "a" };
        store.Save(index, second, migrated);
        store.Flush();
        string parts = Path.Combine(directory, second + ".files");
        var files = Directory.GetFiles(parts, "*.blob");
        var before = files.ToDictionary(f => f, File.GetLastWriteTimeUtc);
        check(files.Length == 2 && new FileInfo(documentPath).Length < 4096, "Identical image content across drafts and turns uses one encrypted blob");
        var opened = store.ReadChat(second);
        check(opened.Attachments[1].Text == "старый текст" && opened.Turns[0].Images![0].Bytes.SequenceEqual(image),
            "Migrated text and image attachments restore through the public chat reader");
        var lazy = store.ReadChat(second, deferHistoryImages: true);
        check(AgentConversationBlobs.NeedsImages(lazy.Turns[0]) && lazy.Turns[0].Images![0].Length == image.Length &&
            lazy.Attachments[0].Image!.Bytes.SequenceEqual(image), "Only completed turns defer image decoding, keeping accurate draft budgets");
        var request = lazy.Turns.ToArray();
        store.ResolveHistory(second, request, CancellationToken.None);
        check(request[0].Images![0].Bytes.SequenceEqual(image) && AgentConversationBlobs.NeedsImages(lazy.Turns[0]),
            "A provider request resolves the exact image bytes without mutating its archived source");
        string imageFile = files.MaxBy(path => new FileInfo(path).Length)!;
        var original = File.ReadAllBytes(imageFile);
        try
        {
            File.WriteAllBytes(imageFile, Native.Protect(new byte[image.Length]));
            try
            {
                store.ResolveHistory(second, lazy.Turns.ToArray(), CancellationToken.None);
                throw new InvalidOperationException("A protected replacement image passed the history integrity check.");
            }
            catch (InvalidDataException) { }
        }
        finally { File.WriteAllBytes(imageFile, original); }
        store.Save(index, second, new()
        {
            Turns = lazy.Turns,
            Input = "deferred"
        });
        store.Flush();
        check(File.Exists(imageFile) && store.ReadChat(second).Turns[0].Images![0].Bytes.SequenceEqual(image),
            "Saving a deferred turn retains an image referenced only by history");
        foreach (string path in new[] { imageFile, Path.Combine(parts, "key.dat") })
        {
            File.Move(path, path + ".missing");
            try
            {
                bool refused = false;
                try
                {
                    store.ReadChat(second, deferHistoryImages: true);
                }
                catch (FileNotFoundException) { refused = true; }
                check(refused, "Missing image or key prevents edits before deferred history can block a save");
            }
            finally { File.Move(path + ".missing", path); }
        }
        store.Save(index, second, migrated);
        store.Flush();
        before = files.ToDictionary(f => f, File.GetLastWriteTimeUtc);
        store.Save(index, second, new()
        {
            Turns = opened.Turns,
            Attachments = opened.Attachments,
            Input = "ab"
        });
        store.Flush();
        check(before.All(pair => File.GetLastWriteTimeUtc(pair.Key) == pair.Value), "Editing the draft publishes a small manifest without rewriting blobs");
        bool blocked = false;
        using (File.Open(documentPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save(index, second, new()
            {
                Input = "replacement",
                Attachments = [new("changed.txt", "new blob", null)]
            });
            try
            {
                store.Flush();
            }
            catch (IOException) { blocked = true; }
        }
        var durable = new AgentConversationStore(directory, errors.Add).ReadChat(second);
        check(blocked && durable.Input == "ab" && durable.Turns[0].Images![0].Bytes.SequenceEqual(image),
            "Failed manifest replacement preserves the previously committed images for a fresh reader");
        store.Save(index, second, document);
        store.Flush();
        check(!Directory.Exists(parts) && store.ReadChat(second).Attachments.Length == 0, "Unreferenced blobs are removed only after the new document is published");
        string abandoned = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".files");
        Directory.CreateDirectory(abandoned);
        File.WriteAllBytes(Path.Combine(abandoned, new string('a', 64) + ".blob"), [1]);
        var restarted = new AgentConversationStore(directory, errors.Add);
        restarted.Save(recovered);
        restarted.Flush();
        check(!Directory.Exists(abandoned), "A later save collects a chat folder orphaned by an interrupted creation or deletion");
    }
}
#endif
