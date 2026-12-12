using System.Security.Cryptography;
using System.Text.Json;

namespace FlowVPN;

internal sealed record AgentConversationInfo(string Id, string Title, string IconKey, DateTimeOffset UpdatedAt,
    int MessageCount = 0, bool Renamed = false, bool MetadataAttempted = false, bool MetadataReady = false,
    AgentConversationMetadataSeed? MetadataSource = null)
{
    internal string Icon => AgentChatIcons.Glyph(IconKey);
    internal bool CanRename => MetadataReady;
}

internal sealed record AgentConversationMetadataSeed(string FirstMessage, AgentAccount Account, AgentModel Model);

internal sealed record AgentConversationIndex(AgentConversationInfo[] Chats, string[] Open, string? Active, int Version = 2);
internal sealed record AgentConversationLine(string Author, string Text, Guid? TurnId = null, bool Interrupted = false);
internal sealed record AgentConversationDraft(string Text, AgentAttachment[] Files, bool Displayed,
    Dictionary<string, string> Receipts, Guid? TurnId = null);
internal sealed record AgentConversationDocument
{
    public int Version { get; init; } = 2;
    public AgentConversationInfo? Summary
    {
        get; init;
    }
    public AgentConversationLine[] Lines { get; init; } = [];
    public AgentInputMessage[] Turns { get; init; } = [];
    public AgentConversationDraft[] Queue { get; init; } = [];
    public AgentAttachment[] Attachments { get; init; } = [];
    public string Input { get; init; } = "";
    public AgentAccount? Account
    {
        get; init;
    }
    public AgentAccount? Context
    {
        get; init;
    }
    public AgentModel? Model
    {
        get; init;
    }
    public bool NeedsReview
    {
        get; init;
    }
}

// A queue entry is an immutable snapshot. The writer coalesces newer snapshots for the same file.
// Atomic replacement keeps an old snapshot readable until its successor has been fully protected.
internal sealed class AgentConversationStore(string directory, Action<Exception> report)
{
    // Only durable membership changes belong here. Never journal titles, prompts or attachments.
    const string Journal = "changes.dat";
    sealed record Changes(string[] Added, string[] Removed);
    sealed record DocumentHeader(AgentConversationInfo? Summary);
    Changes? staged;
    string indexFile = "index.dat";
    static readonly object Discard = new();
    readonly object gate = new();
    readonly object documentIO = new();
    readonly AgentConversationBlobs attachments = new(directory);
    readonly Dictionary<string, object> pending = new(StringComparer.Ordinal);
    Task writer = Task.CompletedTask;
    bool writing;
    bool checkedAbandonedAttachments;
    bool volatileOnly;
    long revision;
    Exception? failure;

    internal static bool IsId(string id) => Guid.TryParseExact(id, "N", out _);
    internal static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException or
        CryptographicException or System.ComponentModel.Win32Exception or JsonException or InvalidDataException or System.Security.SecurityException;
    static string FileName(string id) => IsId(id) ? id + ".dat" : throw new InvalidDataException("Некорректный идентификатор чата.");
    static bool ValidSummary(AgentConversationInfo? info) => info != null && IsId(info.Id) &&
        !string.IsNullOrWhiteSpace(info.Title) && AgentAccounts.SafeLabel(info.Title, 100) &&
        info.IconKey != null && AgentChatIcons.Contains(info.IconKey) && info.MessageCount >= 0;

    internal static AgentConversationInfo Reconcile(AgentConversationInfo current, AgentConversationDocument data)
    {
        var summary = data.Summary;
        if (!current.MetadataReady && !current.Renamed && summary is { MetadataReady: true, MetadataSource: null } &&
            summary.Id == current.Id && ValidSummary(summary))
            current = summary;
        return current.MessageCount == data.Lines.Length ? current : current with
        {
            MessageCount = data.Lines.Length
        };
    }

    internal AgentConversationIndex? ReadIndex()
    {
        var index = Read<AgentConversationIndex>(indexFile, 16 * 1024 * 1024);
        if (index == null)
            return null;
        if (index.Version is not (1 or 2) || index.Chats == null || index.Open == null ||
            index.Chats.Any(c => !ValidSummary(c) ||
                    c.MetadataSource is { } seed && (seed.FirstMessage == null || seed.FirstMessage.Length > 1400 ||
                        seed.Account == null || seed.Model == null || string.IsNullOrWhiteSpace(seed.Model.Id))))
            throw new InvalidDataException("Не удалось открыть список чатов.");
        var ids = index.Chats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != index.Chats.Length || index.Open.Distinct().Count() != index.Open.Length ||
            index.Open.Any(id => !ids.Contains(id)) || (index.Active == null ? index.Open.Length != 0 : !index.Open.Contains(index.Active)))
            throw new InvalidDataException("Не удалось восстановить вкладки чатов.");
        if (index.Version == 1)
        {
            // Only the prior metadata parser could assign a non-default icon. Keep other legacy titles verbatim.
            var chats = index.Chats.Select(c => c with { MetadataReady = c.MetadataAttempted && c.IconKey != "chat" }).ToArray();
            return index with
            {
                Version = 2,
                Chats = chats
            };
        }
        return index;
    }

    internal AgentConversationIndex? OpenIndex() => ReadBestIndex() is { } index ? Replay(index) : null;

    AgentConversationIndex? ReadBestIndex()
    {
        var folder = new DirectoryInfo(directory);
        if (folder.Exists)
        {
            bool found = false;
            foreach (var candidate in folder.EnumerateFiles("index-recovered-*.dat").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                found = true;
                indexFile = candidate.Name;
                try
                {
                    if (ReadIndex() is { } valid)
                        return valid;
                }
                catch (Exception error) when (StorageError(error)) { }
            }
            // Once recovery has published an index, the older primary may be readable but stale.
            if (found)
                throw new InvalidDataException("Не удалось прочитать восстановленный список чатов.");
        }
        indexFile = "index.dat";
        return ReadIndex();
    }

    internal AgentConversationIndex? RecoverIndex(bool damaged)
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists)
            return null;
        // Never replace a damaged manifest. Documents are loaded individually when the user opens one.
        indexFile = damaged ? "index-recovered-" + Guid.NewGuid().ToString("N") + ".dat" : "index.dat";
        var chats = folder.EnumerateFiles("*.dat").Where(f => IsId(Path.GetFileNameWithoutExtension(f.Name)))
            .Select(RecoveredChat).ToArray();
        return chats.Length == 0 && !File.Exists(Path.Combine(directory, Journal)) ? null : Replay(new(chats, [], null), rebuilding: true);
    }

    static AgentConversationInfo RecoveredChat(FileInfo file) => new(Path.GetFileNameWithoutExtension(file.Name),
        "Чат от " + file.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), "chat", file.LastWriteTimeUtc);

    Changes? ReadChanges()
    {
        var changes = Read<Changes>(Journal, 16 * 1024 * 1024);
        if (changes == null)
            return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (changes.Added == null || changes.Removed == null ||
            changes.Added.Concat(changes.Removed).Any(id => !IsId(id) || !seen.Add(id)))
            throw new InvalidDataException("Не удалось проверить незавершённые изменения списка чатов.");
        return changes;
    }

    // Parse only the header of interrupted additions. No attachment decoding or transcript materialization at startup.
    AgentConversationInfo RecoverAddition(FileInfo file, string id)
    {
        try
        {
            var summary = Read<DocumentHeader>(file.Name, 72 * 1024 * 1024)?.Summary;
            if (summary is { MetadataSource: null } && summary.Id == id && ValidSummary(summary))
                return summary;
        }
        catch (Exception error) when (StorageError(error)) { }
        return RecoveredChat(file);
    }

    AgentConversationIndex Replay(AgentConversationIndex index, bool rebuilding = false)
    {
        if (ReadChanges() is not { } changes)
            return index;
        var removed = changes.Removed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chats = index.Chats.Where(c => !removed.Contains(c.Id)).ToList();
        if (rebuilding)
        {
            var added = changes.Added.ToHashSet(StringComparer.OrdinalIgnoreCase);
            chats.RemoveAll(c => added.Contains(c.Id));
        }
        var known = chats.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string id in changes.Added)
        {
            if (known.Contains(id))
                continue;
            var file = new FileInfo(Path.Combine(directory, FileName(id)));
            // FileInfo.Exists also returns false on access errors. Do not forget an inaccessible document.
            try
            {
                File.GetAttributes(file.FullName);
            }
            catch (FileNotFoundException) { continue; }
            chats.Add(RecoverAddition(file, id));
        }
        var open = index.Open.Where(id => !removed.Contains(id)).ToArray();
        var restored = index with
        {
            Chats = [.. chats],
            Open = open,
            Active = index.Active != null && removed.Contains(index.Active) ? open.FirstOrDefault() : index.Active
        };
        lock (gate)
        {
            staged = changes;
            foreach (string id in changes.Removed)
                pending[FileName(id)] = Discard;
            Save(restored);
        }
        return restored;
    }

    internal void UseMemoryOnly() => volatileOnly = true;

    internal AgentConversationDocument ReadChat(string id, bool deferHistoryImages = false)
    {
        AgentConversationDocument data;
        lock (documentIO)
        {
            using var blobs = attachments.Open(id, deferHistoryImages);
            data = Read<AgentConversationDocument>(FileName(id), 72 * 1024 * 1024, blobs.Options) ?? throw new InvalidDataException("Файл переписки отсутствует.");
        }
        if (data.Version is not (1 or 2) || data.Lines == null || data.Turns == null || data.Queue == null ||
            data.Attachments == null || data.Input == null)
            throw new InvalidDataException("Формат сохранённого чата не поддерживается.");
        static bool ValidImage(AgentImage? image) => image is { Length: > 0 and <= 4 * 1024 * 1024 } &&
            image.MediaType is "image/png" or "image/jpeg";
        static bool ValidFile(AgentAttachment? file) => file?.Name is { Length: > 0 } &&
            (file.Text != null && file.Image == null || file.Text == null && ValidImage(file.Image));
        if (data.Lines.Length > 160 || data.Lines.Any(line => line == null || line.Author == null || line.Text == null) ||
            data.Turns.Length > 84 || data.Turns.Any(turn => turn == null || turn.Role is not ("user" or "assistant") || turn.Text == null ||
                turn.Images is { } images && (images.Count > 4 || images.Any(image => !ValidImage(image)))) ||
            data.Attachments.Length > 4 || data.Attachments.Any(file => !ValidFile(file)) || data.Queue.Length > 9 ||
            data.Queue.Any(q => q == null || q.Text == null || q.Files == null || q.Files.Length > 4 ||
                q.Files.Any(file => !ValidFile(file)) || q.Receipts == null))
            throw new InvalidDataException("Не удалось прочитать сообщения сохранённого чата.");
        return data;
    }

    internal void ResolveHistory(string id, AgentInputMessage[] request, CancellationToken token)
    {
        lock (documentIO)
        {
            using var blobs = attachments.Open(id);
            blobs.ResolveImages(request, token);
        }
    }

    internal bool IsDurable(string id)
    {
        lock (gate)
            return !volatileOnly && failure == null && !pending.ContainsKey(FileName(id));
    }

    T? Read<T>(string fileName, int maximum, JsonSerializerOptions? options = null) where T : class
    {
        lock (gate)
        {
            if (pending.TryGetValue(fileName, out object? queued))
                return queued as T;
        }
        byte[] encrypted;
        try
        {
            using var stream = new FileStream(Path.Combine(directory, fileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length < 1 || stream.Length > maximum)
                throw new InvalidDataException("Размер файла переписки превышает допустимый.");
            encrypted = new byte[(int)stream.Length];
            stream.ReadExactly(encrypted);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var bytes = Native.Unprotect(encrypted);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, options) ?? throw new InvalidDataException("Файл переписки пуст.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Save(AgentConversationIndex index, string? id = null, AgentConversationDocument? chat = null, string? discard = null)
    {
        lock (gate)
        {
            if (id != null && chat != null)
            {
                // Embed recovery metadata in the encrypted document only when the document itself changes.
                var info = index.Chats.FirstOrDefault(c => c.Id == id);
                var summary = info == null ? null : info with
                {
                    MessageCount = chat.Lines.Length,
                    MetadataSource = null
                };
                pending[FileName(id)] = chat with
                {
                    Summary = summary
                };
            }
            if (discard != null)
                pending[FileName(discard)] = Discard;
            pending[indexFile] = index;
            revision++;
            failure = null;
            if (writing || volatileOnly)
                return;
            writing = true;
            writer = Task.Run(() => WritePending(finalAttempt: false));
        }
    }

    async Task WritePending(bool finalAttempt)
    {
        int retries = 0;
        while (true)
        {
            long snapshot;
            lock (gate)
            {
                if (pending.Count == 0)
                {
                    writing = false;
                    failure = null;
                    return;
                }
                snapshot = revision;
            }
            try
            {
                Directory.CreateDirectory(directory);
                if (!checkedAbandonedAttachments)
                {
                    TryPruneAbandonedAttachments();
                    checkedAbandonedAttachments = true;
                }
                WriteBatch();
                retries = 0;
            }
            catch (Exception error)
            {
                if (!finalAttempt && error is IOException && retries < 2)
                {
                    await Task.Delay(++retries * 50).ConfigureAwait(false);
                    continue;
                }
                lock (gate)
                {
                    if (snapshot != revision)
                        continue;
                    failure = error;
                    writing = false;
                }
                if (!finalAttempt)
                    report(error);
                return;
            }
        }
    }

    void WriteBatch()
    {
        KeyValuePair<string, object>[] documents;
        KeyValuePair<string, object> navigation;
        lock (gate)
        {
            navigation = new(indexFile, pending[indexFile]);
            documents = pending.Where(p => p.Key != navigation.Key).ToArray();
        }
        Exception? failed = null;
        try
        {
            StageChanges(documents);
        }
        catch (Exception error) when (StorageError(error)) { failed = error; }
        bool journalBlocked = failed != null;
        foreach (var next in documents)
        {
            // Updating an existing document does not depend on publishing new membership changes.
            if (journalBlocked && (next.Value == Discard || !File.Exists(Path.Combine(directory, next.Key))))
                continue;
            try
            {
                lock (documentIO)
                {
                    using var blobs = attachments.Open(Path.GetFileNameWithoutExtension(next.Key));
                    if (ReferenceEquals(next.Value, Discard))
                        File.Delete(Path.Combine(directory, next.Key));
                    else
                        WriteProtected(next.Key, next.Value, blobs.Options);
                    blobs.Prune();
                }
                Complete(next);
            }
            catch (Exception error) when (StorageError(error)) { failed ??= error; }
        }
        if (failed != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        lock (gate)
            if (pending.Count > 1 || !ReferenceEquals(pending[navigation.Key], navigation.Value))
                return;
        WriteProtected(navigation.Key, navigation.Value);
        if (staged != null)
        {
            File.Delete(Path.Combine(directory, Journal));
            staged = null;
        }
        Complete(navigation);
    }

    void StageChanges(KeyValuePair<string, object>[] documents)
    {
        HashSet<string>? added = null, removed = null;
        foreach (var (name, value) in documents)
        {
            if (value != Discard && File.Exists(Path.Combine(directory, name)))
                continue;
            added ??= new(staged?.Added ?? [], StringComparer.OrdinalIgnoreCase);
            removed ??= new(staged?.Removed ?? [], StringComparer.OrdinalIgnoreCase);
            string id = Path.GetFileNameWithoutExtension(name);
            if (value == Discard)
            {
                added.Remove(id);
                removed.Add(id);
            }
            else
            {
                removed.Remove(id);
                added.Add(id);
            }
        }
        if (added == null || removed == null ||
            staged != null && added.SetEquals(staged.Added) && removed.SetEquals(staged.Removed))
            return;
        Changes changes = new([.. added], [.. removed]);
        WriteProtected(Journal, changes);
        staged = changes;
    }

    void Complete(KeyValuePair<string, object> item)
    {
        lock (gate)
        {
            // A caller may reuse the same navigation snapshot while another document is being published.
            if (item.Value is AgentConversationIndex && pending.Count > 1)
                return;
            if (ReferenceEquals(pending[item.Key], item.Value))
                pending.Remove(item.Key);
        }
    }

    // A process can exit after writing its first blob or after removing a deleted chat's manifest.
    // Inspect only chat-owned directories. A damaged or unreadable manifest still owns its blobs.
    void TryPruneAbandonedAttachments()
    {
        try
        {
            lock (documentIO)
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    return;
                var folders = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string folder in Directory.EnumerateDirectories(directory, "*.files", folders))
                {
                    string id = Path.GetFileNameWithoutExtension(folder);
                    if (!IsId(id))
                        continue;
                    string manifest = FileName(id);
                    lock (gate)
                        if (pending.ContainsKey(manifest))
                            continue;
                    try
                    {
                        File.GetAttributes(Path.Combine(directory, manifest));
                    }
                    catch (FileNotFoundException)
                    {
                        using var abandoned = attachments.Open(id);
                        abandoned.Prune();
                    }
                }
            }
        }
        catch (Exception error) when (StorageError(error)) { } // Cleanup can be retried on a later launch.
    }

    void WriteProtected(string name, object value, JsonSerializerOptions? options = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), options);
        try
        {
            Store.Atomic(Path.Combine(directory, name), Native.Protect(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Called at shutdown or explicit deactivation, never while processing streaming tokens.
    internal void Flush() => FlushAsync().GetAwaiter().GetResult();

    internal Task FlushAsync() => FlushReceiptAsync(null);

    // A completed document is recoverable even if another chat or the navigation
    // index is still locked. Only a full flush needs every outstanding write.
    internal async Task FlushReceiptAsync(string? chatId)
    {
        Task active;
        lock (gate)
            active = writer;
        await active.ConfigureAwait(false);
        lock (gate)
        {
            if (!writing && failure != null && !volatileOnly)
            {
                writing = true;
                failure = null;
                writer = Task.Run(() => WritePending(finalAttempt: true));
            }
            active = writer;
        }
        await active.ConfigureAwait(false);
        lock (gate)
            // A later Save can clear the shared failure before this continuation runs.
            // Never confirm an outstanding receipt, including in memory-only mode.
            if (chatId == null ? failure != null : pending.ContainsKey(FileName(chatId)))
                throw new IOException("Не удалось сохранить чаты на этом компьютере.", failure);
    }
}
