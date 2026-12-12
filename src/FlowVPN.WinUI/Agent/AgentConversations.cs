using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    AgentConversationStore? conversationStore;
    readonly Dictionary<string, AgentConversationInfo> conversations = new(StringComparer.Ordinal);
    readonly List<string> conversationTabs = [];
    readonly List<AgentConversationLine> conversationLines = [];
    bool conversationIndexLoaded, conversationViewLoaded, conversationNavigating;
    Task? conversationLoader;
    int conversationGeneration, navigationRequest;
    readonly SemaphoreSlim navigationGate = new(1, 1);
    string ConversationStorageNotice { get; set; } = "";
    string? currentConversation;
    string? CurrentAgentConversationId => currentConversation;
    int agentChatRevision;
    readonly record struct ChatBinding(string? Id, int Revision);
    ChatBinding CurrentChatBinding => new(currentConversation, agentChatRevision);
    bool CanDispatchChat => conversationViewLoaded && !conversationNavigating && !windowClosed && agentPane != null;

    IReadOnlyList<AgentConversationInfo> AllAgentConversations
    {
        get
        {
            EnsureConversationIndex();
            return conversations.Values.OrderByDescending(c => c.UpdatedAt).ToArray();
        }
    }

    IReadOnlyList<AgentConversationInfo> OpenAgentConversations
    {
        get
        {
            EnsureConversationIndex();
            return conversationTabs.Select(id => conversations[id]).ToArray();
        }
    }

    void EnsureConversationIndex()
    {
        if (conversationIndexLoaded)
            return;
        conversationStore ??= new(Path.Combine(Store.Data, "agent", "conversations"), error =>
            DispatcherQueue.TryEnqueue(() =>
            {
                if (windowClosed)
                    return;
                ReportBackgroundError("agent-history", error);
                ConversationStorageNotice = agentStatus = "Не удалось сохранить переписку на этом компьютере.";
                RenderAgentControls();
                RefreshAgentConversationNavigation();
            }));
        AgentConversationIndex? index;
        try
        {
            try
            {
                index = conversationStore.OpenIndex() ?? conversationStore.RecoverIndex(false);
            }
            catch (Exception error) when (AgentConversationStore.StorageError(error))
            {
                ReportBackgroundError("agent-history-index", error);
                ConversationStorageNotice = "Список чатов повреждён. Доступные переписки восстановлены из отдельных файлов.";
                index = conversationStore.RecoverIndex(true);
            }
        }
        catch (Exception error) when (AgentConversationStore.StorageError(error))
        {
            ReportBackgroundError("agent-history-access", error);
            ConversationStorageNotice = "Каталог чатов недоступен. Новые сообщения сохраняются в памяти до выхода.";
            conversationStore.UseMemoryOnly();
            index = null;
        }
        if (index != null)
        {
            foreach (var chat in index.Chats)
                conversations.Add(chat.Id, chat);
            conversationTabs.AddRange(index.Open);
            currentConversation = index.Active;
        }
        conversationIndexLoaded = true;
    }

    AgentConversationIndex ConversationIndex() => new([.. conversations.Values], [.. conversationTabs], currentConversation);

    Task LoadAgentConversations()
    {
        EnsureConversationIndex();
        if (conversationViewLoaded || agentPane == null)
            return Task.CompletedTask;
        if (currentConversation == null)
        {
            conversationViewLoaded = true;
            if (agentAccount == null)
                ApplyDefaultAgentSelection();
            RefreshAgentConversationNavigation();
            return Task.CompletedTask;
        }
        return conversationLoader ??= RestoreLastConversation(conversationGeneration);
    }

    async Task RestoreLastConversation(int generation)
    {
        SetArchiveBusy(true);
        try
        {
            var candidates = conversationTabs.Prepend(currentConversation!).Distinct().ToArray();
            var (id, document) = await ReadAvailableConversation(candidates, () => generation == conversationGeneration);
            if (generation != conversationGeneration || windowClosed || agentPane == null)
                return;
            currentConversation = id;
            if (document != null)
                RestoreConversation(document);
            else
                ApplyDefaultAgentSelection();
            conversationViewLoaded = true;
            RefreshAgentConversationNavigation();
        }
        finally
        {
            if (generation == conversationGeneration)
            {
                conversationLoader = null;
                SetArchiveBusy(false);
            }
        }
    }

    void SetArchiveBusy(bool busy)
    {
        if (agentPane == null || windowClosed)
            return;
        AgentView<TextBox>("Input").IsReadOnly = busy;
        AgentView<Button>("Attach").IsEnabled = !busy;
        AgentView<Button>("Model").IsEnabled = !busy && agentRun == null;
        foreach (string name in new[] { "Pending", "Recovery" })
            foreach (var button in VisualDescendants<Button>(AgentView<StackPanel>(name)))
                button.IsEnabled = !busy;
        UpdateAgentSend();
    }

    async Task<(string?, AgentConversationDocument?)> ReadAvailableConversation(IEnumerable<string> candidates, Func<bool> current)
    {
        foreach (string id in candidates)
        {
            try
            {
                return (id, await ReadArchivedChat(id));
            }
            catch (Exception error) when (AgentConversationStore.StorageError(error))
            {
                if (!current())
                    break;
                ReportBackgroundError("agent-history-open", error);
                conversationTabs.Remove(id);
                ConversationStorageNotice = "Не удалось открыть одну из вкладок. Файл переписки сохранён в истории.";
            }
        }
        return (null, null);
    }

    async Task<AgentConversationDocument> ReadArchivedChat(string id)
    {
#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
        if (agentTestReadBarrier != null)
            await agentTestReadBarrier(id);
#endif
        return await Task.Run(() => conversationStore!.ReadChat(id));
    }

    void RestoreConversation(AgentConversationDocument data)
    {
        ClearAgentConversation();
        if (currentConversation is { } id && conversations.TryGetValue(id, out var info))
        {
            var reconciled = AgentConversationStore.Reconcile(info, data);
            if (reconciled != info)
            {
                conversations[id] = reconciled;
                conversationStore!.Save(ConversationIndex());
            }
        }
        agentSelectionFromDefault = false;
        agentAccount = null;
        if (data.Account is { } saved)
        {
            try
            {
                agentAccount = AgentAccounts.List(true).FirstOrDefault(a => a.Id == saved.Id && a.BaseUrl == saved.BaseUrl &&
                    a.ProviderId == saved.ProviderId);
            }
            catch (Exception error) when (AgentConversationStore.StorageError(error))
            {
                ReportBackgroundError("agent-history-account", error);
                ConversationStorageNotice = "Переписка восстановлена. Для продолжения выберите доступное ИИ-подключение.";
            }
        }
        // Early archives can bind a draft or queue to Account without yet having a Context or a completed turn.
        contextAccount = data.Context ?? data.Account;
        agentContextNeedsReview = data.NeedsReview || (data.Account != null && agentAccount == null) ||
            (contextAccount != null && !contextAccount.SameDestination(agentAccount)) || (contextAccount == null && data.Turns.Length != 0);
        agentModel = agentAccount == null ? null : data.Model;
        agentTurns.AddRange(data.Turns);
        conversationLines.AddRange(data.Lines);
        foreach (var row in data.Lines)
            AddAgentLine(row.Author, row.Text);
        foreach (var item in data.Queue)
        {
            var draft = new AgentDraft(item.Text, [.. item.Files], new())
            {
                Displayed = item.Displayed,
                TurnId = item.TurnId ?? Guid.NewGuid()
            };
            foreach (var receipt in item.Receipts)
                draft.Actions.Receipts[receipt.Key] = receipt.Value;
            agentQueue.Add(draft);
        }
        agentAttachments.AddRange(data.Attachments);
        AgentView<TextBox>("Input").Text = data.Input;
        if (data.Account == null && data.Context == null)
            ApplyDefaultAgentSelection();
        agentPaused = agentQueue.Count != 0;
        if (agentPaused)
            agentStatus = "Очередь сохранена. Продолжите отправку, когда будете готовы.";
        RenderAgentControls();
    }

    static AgentConversationDraft SnapshotDraft(AgentDraft draft) =>
        new(draft.Text, [.. draft.Files], draft.Displayed, new(draft.Actions.Receipts, StringComparer.Ordinal), draft.TurnId);

    async Task PersistAgentReceipt(AgentToolSession session, ChatBinding binding)
    {
        if (binding.Id == null || CurrentChatBinding != binding || !ReferenceEquals(activeDraft?.Actions, session) ||
            !conversationViewLoaded || agentPane == null || conversationStore == null)
            return;
        SaveCurrentConversation();
        await conversationStore.FlushReceiptAsync(binding.Id);
    }

    void SaveCurrentConversation()
    {
        if (!conversationViewLoaded || agentPane == null)
            return;
        string text = AgentView<TextBox>("Input").Text;
        if (currentConversation == null)
        {
            if (text.Length == 0 && agentAttachments.Count == 0)
                return;
            CreateConversation();
            RefreshAgentConversationNavigation();
        }
        var queue = activeDraft != null && !agentQueue.Contains(activeDraft)
            ? agentQueue.Prepend(activeDraft) : agentQueue.AsEnumerable();
        var data = new AgentConversationDocument
        {
            Lines = [.. conversationLines],
            Turns = [.. agentTurns],
            Queue = [.. queue.Select(SnapshotDraft)],
            Attachments = [.. agentAttachments],
            Input = text,
            Account = agentAccount,
            Model = agentModel,
            Context = contextAccount,
            NeedsReview = agentContextNeedsReview
        };
        conversationStore!.Save(ConversationIndex(), currentConversation, data);
    }

    void FlushAgentConversation()
    {
        agentChatRevision++;
        conversationGeneration++;
        navigationRequest++;
        conversationLoader = null;
        if (!conversationViewLoaded)
            return;
        SaveCurrentConversation();
        conversationViewLoaded = false;
        try
        {
            conversationStore!.Flush();
        }
        catch (IOException error) { ReportBackgroundError("agent-history", error); }
    }

    string CreateConversation()
    {
        var id = Guid.NewGuid().ToString("N");
        conversations[id] = new(id, "Новый чат", "chat", DateTimeOffset.UtcNow);
        conversationTabs.Add(id);
        currentConversation = id;
        return id;
    }

    // With no active tab the first message adopts the current editor, including attachments and account.
    void EnsureConversationForMessage()
    {
        if (currentConversation == null)
        {
            CreateConversation();
            RefreshAgentConversationNavigation();
        }
    }

    void NoteConversationRow(string author, string text, Guid turnId, bool interrupted = false)
    {
        if (currentConversation == null || !conversationViewLoaded)
            return;
        conversationLines.Add(new(author, text, turnId, interrupted));
        var info = conversations[currentConversation];
        conversations[currentConversation] = info with
        {
            MessageCount = conversationLines.Count,
            UpdatedAt = DateTimeOffset.UtcNow,
            Title = conversationLines.Count == 1 && !info.Renamed ? FallbackConversationTitle(text) : info.Title
        };
        RefreshAgentConversationNavigation();
    }

    async Task<bool> PauseForConversationSwitch(bool discard)
    {
        if (dialogOpen || agentEditing)
            return false;
        if (!agentPumping)
            return true;
        if (!discard && agentRun != null && await Dialog("Остановить ответ и перейти в другой чат?",
            AgentLabel("Переписка и сообщения в очереди сохранятся."), "Остановить и перейти", fromAgentChat: true) != ContentDialogResult.Primary)
            return false;
        agentPaused = true;
        agentRun?.Cancel();
        DismissAgentPermission();
        while (agentPumping && !windowClosed)
            await Task.Delay(25, windowLifetime.Token);
        return !windowClosed;
    }

    Task NewAgentConversation() => NavigateConversation(null, close: false);
    Task OpenAgentConversation(string id) => NavigateConversation(id, close: false);
    Task CloseAgentConversation(string id) => NavigateConversation(id, close: true);

    async Task DeleteAgentConversation(string id)
    {
        if (conversationNavigating || !conversations.TryGetValue(id, out var chat))
            return;
        string message = "Из истории FlowVPN будут удалены переписка «" + chat.Title + "» и сохранённые в ней копии вложений.";
        if (id == currentConversation && agentPumping)
            message += " Текущий ответ остановится.";
        if (await Dialog("Удалить чат?", AgentLabel(message), "Удалить",
            configure: dialog => dialog.DefaultButton = ContentDialogButton.Close, fromAgentChat: true) == ContentDialogResult.Primary)
            await NavigateConversation(id, close: true, delete: true);
    }

    async Task NavigateConversation(string? target, bool close, bool delete = false)
    {
        if (agentPane == null)
            return;
        int request = ++navigationRequest;
        bool Current() => request == navigationRequest && !windowClosed && agentPane != null;
        await LoadAgentConversations();
        await navigationGate.WaitAsync();
        try
        {
            if (!Current() || !conversationViewLoaded || (target != null && !conversations.ContainsKey(target)) ||
                (!close && target != null && target == currentConversation) ||
                (close && (target == null || (!delete && !conversationTabs.Contains(target)))))
                return;
            conversationNavigating = true;
            if (close && target != currentConversation)
            {
                conversationTabs.Remove(target!);
                if (delete)
                    conversations.Remove(target!);
                conversationStore!.Save(ConversationIndex(), discard: delete ? target : null);
            }
            else
            {
                DismissAgentPermission();
                if (!await PauseForConversationSwitch(delete) || !Current())
                    return;
                CancelAgentWake();
                SaveCurrentConversation();
                SetArchiveBusy(true);
                string? remove = null;
                string? next = target;
                AgentConversationDocument? snapshot;
                if (close)
                {
                    var old = currentConversation!;
                    int position = conversationTabs.IndexOf(old);
                    if (delete)
                        remove = old;
                    var neighbors = conversationTabs.Skip(position + 1).Concat(conversationTabs.Take(position).Reverse()).ToArray();
                    (next, snapshot) = await ReadAvailableConversation(neighbors, Current);
                    if (!Current())
                        return;
                    conversationTabs.Remove(old);
                }
                else
                    snapshot = next == null ? null : await ReadArchivedChat(next);
                if (!Current())
                    return;
                if (remove != null)
                    conversations.Remove(remove);
                ClearAgentConversation();
                if (!close && next == null)
                {
                    CreateConversation();
                    agentAccount = contextAccount = null;
                    agentModel = null;
                    ApplyDefaultAgentSelection();
                }
                else
                {
                    currentConversation = next;
                    if (next != null && !conversationTabs.Contains(next))
                        conversationTabs.Add(next);
                    if (snapshot != null)
                        RestoreConversation(snapshot);
                    else
                        ApplyDefaultAgentSelection();
                }
                if (!close && next == null)
                    SaveCurrentConversation();
                conversationStore!.Save(ConversationIndex(), discard: remove);
                RenderAgentControls();
            }
            if (delete && target != null && conversationMetadata.TryGetValue(target, out var generation))
                generation.Cancel.Cancel();
            RefreshAgentConversationNavigation();
        }
        finally
        {
            conversationNavigating = false;
            SetArchiveBusy(false);
            navigationGate.Release();
        }
    }

    void RenameAgentConversation(string id, string title)
    {
        EnsureConversationIndex();
        title = title.Trim();
        if (title.Length == 0 || !AgentAccounts.SafeLabel(title, 100))
            throw new ArgumentException("Введите название длиной до 100 знаков.");
        if (!conversations.TryGetValue(id, out var info))
            throw new InvalidOperationException("Чат не найден.");
        if (!info.CanRename)
            throw new InvalidOperationException("Переименовать чат можно после того, как модель подберёт название и значок.");
        conversations[id] = info with
        {
            Title = title,
            Renamed = true,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        conversationStore!.Save(ConversationIndex());
        RefreshAgentConversationNavigation();
    }
}
