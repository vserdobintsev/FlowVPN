using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowVPN;

// A chat owns its encrypted blobs. Only publish its document after all referenced blobs exist.
internal sealed class AgentConversationBlobs : IDisposable
{
    const int MaxImage = 4 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly ConditionalWeakTable<byte[], byte[]> Digests = new();
    readonly string directory;
    string folder = "";
    readonly HashSet<string> referenced = new(StringComparer.Ordinal);
    readonly Dictionary<string, byte[]> loaded = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> lengths = new(StringComparer.Ordinal);
    byte[]? namingKey;
    long loadedBytes;
    bool deferHistoryImages;

    internal JsonSerializerOptions Options
    {
        get;
    }
    internal AgentConversationBlobs(string directory)
    {
        this.directory = directory;
        Options = new()
        {
            Converters = { new Images(this), new Files(this) }
        };
    }

    // AgentConversationStore holds its I/O lock for this entire scope, including reference cleanup.
    internal AgentConversationBlobs Open(string id, bool deferHistoryImages = false)
    {
        if (!AgentConversationStore.IsId(id))
            throw new InvalidDataException("Некорректный идентификатор чата.");
        folder = Path.Combine(directory, id + ".files");
        this.deferHistoryImages = deferHistoryImages;
        return this;
    }

    // Archive references never cross the provider boundary. Draft and queued attachments stay eager.
    sealed record StoredImage(string Owner, string Name, string Media, int Size) : AgentImage(Media, Size);
    sealed record ImageEntry(string MediaType, JsonElement Bytes);
    sealed class Images(AgentConversationBlobs store) : JsonConverter<AgentImage>
    {
        public override AgentImage Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var entry = JsonSerializer.Deserialize<ImageEntry>(ref reader, options) ?? throw new JsonException();
            var value = entry.Bytes;
            if (value.ValueKind == JsonValueKind.String)
                return new(entry.MediaType, value.GetBytesFromBase64());
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("Blob", out var blob) ||
                blob.ValueKind != JsonValueKind.String)
                throw new JsonException();
            string name = blob.GetString()!;
            // Older manifests did not store the size. Read those now, upgrading on the next save.
            if (value.TryGetProperty("Length", out var length))
            {
                if (length.ValueKind != JsonValueKind.Number || !length.TryGetInt32(out int size) || size is <= 0 or > MaxImage)
                    throw new JsonException();
                store.CountBlob(name, size);
                if (store.deferHistoryImages)
                {
                    // Do not open an unsavable draft when its history is already missing on disk.
                    var stored = new StoredImage(store.folder, name, entry.MediaType, size);
                    store.Keep(stored);
                    return stored;
                }
            }
            return new(entry.MediaType, store.ReadBlob(name, MaxImage));
        }

        public override void Write(Utf8JsonWriter writer, AgentImage value, JsonSerializerOptions options)
        {
            var name = value is StoredImage stored ? store.Keep(stored) : store.WriteBlob(value.Bytes);
            writer.WriteStartObject();
            writer.WriteString("MediaType", value.MediaType);
            writer.WriteStartObject("Bytes");
            writer.WriteString("Blob", name);
            writer.WriteNumber("Length", value.Length);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
    }

    string Keep(StoredImage image)
    {
        if (folder != image.Owner)
            throw new InvalidDataException("Вложение принадлежит другому чату.");
        if (referenced.Add(image.Name))
        {
            CheckEntry(directory);
            CheckEntry(folder);
            CheckEntry(Path.Combine(folder, "key.dat"));
            CheckEntry(Path.Combine(folder, image.Name + ".blob"));
        }
        return image.Name;
    }

    AgentImage Resolve(AgentImage image)
    {
        if (image is not StoredImage stored)
            return image;
        if (folder != stored.Owner)
            throw new InvalidDataException("Вложение принадлежит другому чату.");
        CountBlob(stored.Name, stored.Length);
        return new(image.MediaType, ReadBlob(stored.Name, stored.Length));
    }

    internal static bool NeedsImages(AgentInputMessage message) => message.Images?.Any(i => i is StoredImage) == true;

    internal void ResolveImages(AgentInputMessage[] messages, CancellationToken token)
    {
        for (int i = 0; i < messages.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var message = messages[i];
            if (NeedsImages(message))
                messages[i] = message with
                {
                    Images = message.Images!.Select(Resolve).ToArray()
                };
        }
    }

    sealed record FileEntry(string Name, string? Text, AgentImage? Image, string? TextBlob);
    sealed class Files(AgentConversationBlobs store) : JsonConverter<AgentAttachment>
    {
        public override AgentAttachment Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var entry = JsonSerializer.Deserialize<FileEntry>(ref reader, options) ?? throw new JsonException();
            if (entry.TextBlob == null)
                return new(entry.Name, entry.Text, entry.Image == null ? null : store.Resolve(entry.Image));
            if (entry.Text != null || entry.Image != null)
                throw new JsonException();
            byte[] bytes = store.ReadBlob(entry.TextBlob, 256 * 1024);
            return new(entry.Name, Utf8.GetString(bytes), null);
        }

        public override void Write(Utf8JsonWriter writer, AgentAttachment value, JsonSerializerOptions options)
        {
            string? blob = null;
            if (value.Text != null)
            {
                byte[] bytes = Utf8.GetBytes(value.Text);
                try
                {
                    blob = store.WriteBlob(bytes);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            JsonSerializer.Serialize(writer, new FileEntry(value.Name, null, value.Image, blob), options);
        }
    }

    static void CheckEntry(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Ссылка в каталоге вложений недопустима.");
    }

    static byte[] ReadProtected(string path, int maximum)
    {
        CheckEntry(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is <= 0 || input.Length > maximum + 65536L)
            throw new InvalidDataException("Некорректный размер вложения.");
        byte[] cipher = new byte[(int)input.Length];
        input.ReadExactly(cipher);
        byte[] clear = Native.Unprotect(cipher);
        if (clear.Length <= maximum)
            return clear;
        CryptographicOperations.ZeroMemory(clear);
        throw new InvalidDataException("Превышен допустимый размер вложения.");
    }

    string BlobName(byte[] value, bool writing)
    {
        if (namingKey == null)
        {
            CheckEntry(directory);
            if (writing)
                Directory.CreateDirectory(folder);
            CheckEntry(folder);
            string keyFile = Path.Combine(folder, "key.dat");
            if (writing && !File.Exists(keyFile))
            {
                namingKey = RandomNumberGenerator.GetBytes(32);
                Store.Atomic(keyFile, Native.Protect(namingKey));
            }
            else
                namingKey = ReadProtected(keyFile, 32);
            if (namingKey.Length != 32)
                throw new InvalidDataException("Повреждён ключ архива вложений.");
        }
        // Shared immutable image arrays survive ordinary draft edits. Memoize their digest, never their contents.
        byte[] digest = Digests.GetValue(value, static bytes => SHA256.HashData(bytes));
        return Convert.ToHexStringLower(HMACSHA256.HashData(namingKey, digest));
    }

    string WriteBlob(byte[] value)
    {
        if (value.Length > MaxImage)
            throw new InvalidDataException("Вложение слишком велико.");
        string name = BlobName(value, writing: true);
        string path = Path.Combine(folder, name + ".blob");
        if (referenced.Add(name) && !File.Exists(path))
            Store.Atomic(path, Native.Protect(value));
        return name;
    }

    void CountBlob(string name, int length)
    {
        if (name.Length != 64 || !name.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Некорректная ссылка на вложение.");
        if (lengths.TryAdd(name, length))
            loadedBytes += length;
        if (loadedBytes > 48L * 1024 * 1024 || lengths[name] != length)
            throw new InvalidDataException("Некорректный размер сохранённого вложения.");
    }

    byte[] ReadBlob(string name, int maximum)
    {
        if (name.Length != 64 || !name.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Некорректная ссылка на вложение.");
        if (!loaded.TryGetValue(name, out var bytes))
        {
            CheckEntry(directory);
            CheckEntry(folder);
            bytes = ReadProtected(Path.Combine(folder, name + ".blob"), maximum);
            CountBlob(name, bytes.Length);
            if (BlobName(bytes, writing: false) != name)
                throw new InvalidDataException("Не удалось проверить сохранённое вложение.");
            loaded.Add(name, bytes);
        }
        if (bytes.Length > maximum)
            throw new InvalidDataException("Вложение слишком велико.");
        return bytes;
    }

    // Called under the same I/O lock as reads, and only after publishing or deleting the manifest.
    internal void Prune()
    {
        if (!Directory.Exists(folder))
            return;
        CheckEntry(directory);
        CheckEntry(folder);
        foreach (string file in Directory.EnumerateFiles(folder, "*.blob"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == 64 && name.All(char.IsAsciiHexDigitLower) && !referenced.Contains(name))
                File.Delete(file);
        }
        if (referenced.Count == 0)
        {
            File.Delete(Path.Combine(folder, "key.dat"));
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
    }

    public void Dispose()
    {
        if (namingKey != null)
            CryptographicOperations.ZeroMemory(namingKey);
        namingKey = null;
        loaded.Clear();
        lengths.Clear();
        referenced.Clear();
        loadedBytes = 0;
        folder = "";
    }
}
