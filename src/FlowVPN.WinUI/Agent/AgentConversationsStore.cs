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
internal sealed record AgentConversationLine(string Author, string Text);
internal sealed record AgentConversationDraft(string Text, AgentAttachment[] Files, bool Displayed, Dictionary<string, string> Receipts);
internal sealed class AgentConversationDocument
{
    public int Version { get; init; } = 2;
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
    Exception? failure;

    internal static bool IsId(string id) => Guid.TryParseExact(id, "N", out _);
    internal static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException or
        CryptographicException or System.ComponentModel.Win32Exception or JsonException or InvalidDataException or System.Security.SecurityException;
    static string FileName(string id) => IsId(id) ? id + ".dat" : throw new InvalidDataException("Некорректный идентификатор чата.");
    internal AgentConversationIndex? ReadIndex()
    {
        var index = Read<AgentConversationIndex>(indexFile, 16 * 1024 * 1024);
        if (index == null)
            return null;
        if (index.Version is not (1 or 2) || index.Chats == null || index.Open == null ||
            index.Chats.Any(c => c == null || !IsId(c.Id) || string.IsNullOrWhiteSpace(c.Title) ||
                    !AgentAccounts.SafeLabel(c.Title, 100) || c.IconKey == null || !AgentChatIcons.Contains(c.IconKey) || c.MessageCount < 0 ||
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

    internal AgentConversationIndex? OpenIndex()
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
        var chats = folder.EnumerateFiles("*.dat").Select(f => (File: f, Id: Path.GetFileNameWithoutExtension(f.Name)))
            .Where(row => IsId(row.Id)).Select(row => new AgentConversationInfo(row.Id,
                "Чат от " + row.File.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), "chat", row.File.LastWriteTimeUtc)).ToArray();
        return chats.Length == 0 ? null : new(chats, [], null);
    }

    internal void UseMemoryOnly() => volatileOnly = true;

    internal AgentConversationDocument ReadChat(string id)
    {
        AgentConversationDocument data;
        lock (documentIO)
        {
            using var blobs = attachments.Open(id);
            data = Read<AgentConversationDocument>(FileName(id), 72 * 1024 * 1024, blobs.Options) ?? throw new InvalidDataException("Файл переписки отсутствует.");
        }
        if (data.Version is not (1 or 2) || data.Lines == null || data.Turns == null || data.Queue == null ||
            data.Attachments == null || data.Input == null)
            throw new InvalidDataException("Формат сохранённого чата не поддерживается.");
        static bool ValidImage(AgentImage? image) => image is { Bytes.Length: > 0 and <= 4 * 1024 * 1024 } &&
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
                pending[FileName(id)] = chat;
            if (discard != null)
                pending[FileName(discard)] = Discard;
            pending[indexFile] = index;
            failure = null;
            if (writing || volatileOnly)
                return;
            writing = true;
            writer = Task.Run(WritePending);
        }
    }

    void WritePending()
    {
        try
        {
            Directory.CreateDirectory(directory);
            if (!checkedAbandonedAttachments)
            {
                checkedAbandonedAttachments = true;
                TryPruneAbandonedAttachments();
            }
            while (true)
            {
                KeyValuePair<string, object> next;
                lock (gate)
                {
                    if (pending.Count == 0)
                    {
                        writing = false;
                        return;
                    }
                    next = pending.FirstOrDefault(p => p.Key != indexFile && p.Value != Discard);
                    if (next.Key == null)
                        next = pending.TryGetValue(indexFile, out var index) ? new(indexFile, index) : pending.First();
                }
                if (ReferenceEquals(next.Value, Discard) || next.Value is AgentConversationDocument)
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
                }
                else
                    WriteProtected(next.Key, next.Value);
                lock (gate)
                {
                    if (ReferenceEquals(pending[next.Key], next.Value))
                        pending.Remove(next.Key);
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                failure = ex;
                writing = false;
            }
            report(ex);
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
                    try { File.GetAttributes(Path.Combine(directory, manifest)); }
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
        try { Store.Atomic(Path.Combine(directory, name), Native.Protect(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Called at shutdown or explicit deactivation, never while processing streaming tokens.
    internal void Flush()
    {
        Task active;
        lock (gate)
            active = writer;
        active.GetAwaiter().GetResult();
        lock (gate)
            if (failure != null)
                throw new IOException("Не удалось сохранить чаты на этом компьютере.", failure);
    }
}
