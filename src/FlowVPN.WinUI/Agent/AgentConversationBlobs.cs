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
    byte[]? namingKey;
    long loadedBytes;

    internal JsonSerializerOptions Options { get; }
    internal AgentConversationBlobs(string directory)
    {
        this.directory = directory;
        Options = new() { Converters = { new Images(this), new Files(this) } };
    }

    // AgentConversationStore holds its I/O lock for this entire scope, including reference cleanup.
    internal AgentConversationBlobs Open(string id)
    {
        if (!AgentConversationStore.IsId(id))
            throw new InvalidDataException("Некорректный идентификатор чата.");
        folder = Path.Combine(directory, id + ".files");
        return this;
    }

    sealed class Images(AgentConversationBlobs store) : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            // Old documents stored the image inline as a base64 string.
            if (reader.TokenType == JsonTokenType.String)
                return reader.GetBytesFromBase64();
            using var value = JsonDocument.ParseValue(ref reader);
            if (value.RootElement.ValueKind == JsonValueKind.Object && value.RootElement.TryGetProperty("Blob", out var blob))
                return store.ReadBlob(blob, MaxImage);
            throw new JsonException();
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("Blob", store.WriteBlob(value));
            writer.WriteEndObject();
        }
    }

    sealed record FileEntry(string Name, string? Text, AgentImage? Image, string? TextBlob);
    sealed class Files(AgentConversationBlobs store) : JsonConverter<AgentAttachment>
    {
        public override AgentAttachment Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var entry = JsonSerializer.Deserialize<FileEntry>(ref reader, options) ?? throw new JsonException();
            if (entry.TextBlob == null)
                return new(entry.Name, entry.Text, entry.Image);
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
                try { blob = store.WriteBlob(bytes); }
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

    byte[] ReadBlob(JsonElement value, int maximum) => value.ValueKind == JsonValueKind.String ?
        ReadBlob(value.GetString()!, maximum) : throw new JsonException();

    byte[] ReadBlob(string name, int maximum)
    {
        if (name.Length != 64 || !name.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Некорректная ссылка на вложение.");
        if (!loaded.TryGetValue(name, out var bytes))
        {
            CheckEntry(directory);
            CheckEntry(folder);
            bytes = ReadProtected(Path.Combine(folder, name + ".blob"), maximum);
            loadedBytes += bytes.Length;
            if (loadedBytes > 48L * 1024 * 1024 || BlobName(bytes, writing: false) != name)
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
        referenced.Clear();
        loadedBytes = 0;
        folder = "";
    }
}
