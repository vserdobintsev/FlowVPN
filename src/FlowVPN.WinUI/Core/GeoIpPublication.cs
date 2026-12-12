using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlowVPN;

// Keep the published filenames compatible with installed clients and the import utility.
// metadata.json is the commit record. All paths below are in the same directory/volume.
internal static class GeoIpPublication
{
    static readonly object gate = new();
    static string? scannedLegacyDirectory;
    static string Payload => RuleRepository.CachePath;
    static string Descriptor => RuleRepository.MetaPath;
    static string Incoming => Payload + ".pending";
    static string NextDescriptor => Incoming + ".json";
    static string Previous => Payload + ".previous";

    internal static void Recover(CancellationToken token = default)
    {
        lock (gate)
            RecoverLocked(token);
    }

    static void RecoverLocked(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var legacy = new List<string>();
        if (scannedLegacyDirectory != Store.Rules && Directory.Exists(Store.Rules))
        {
            // The previous writer used ru-blocked.srs.<32 hex>.tmp[.bak|.json].
            const string prefix = "ru-blocked.srs.";
            foreach (string path in Directory.EnumerateFiles(Store.Rules, prefix + "*.tmp*"))
            {
                var tail = Path.GetFileName(path).AsSpan(prefix.Length);
                if (tail.Length >= 36 && Guid.TryParseExact(tail[..32], "N", out _) &&
                    tail[32..] is ".tmp" or ".tmp.json" or ".tmp.bak")
                    legacy.Add(path);
            }
        }
        if (legacy.Count != 0 || File.Exists(Previous) || File.Exists(NextDescriptor) || File.Exists(Incoming))
        {
            // Never repair from an unverified backup, or use an uncommitted candidate in
            // preference to the generation named by the existing descriptor.
            if (File.Exists(Descriptor))
            {
                var expected = ReadHash(Descriptor);
                if (expected != null && !Matches(Payload, expected, token))
                    foreach (string backup in legacy.Where(p => p.EndsWith(".bak", StringComparison.Ordinal)).Prepend(Previous))
                        if (Matches(backup, expected, token, restore: true))
                            break;
            }
            else
            {
                // A first installation can stop after placing the payload and before
                // its first descriptor. Finish only the exact, already admitted candidate.
                foreach (string next in legacy.Where(p => p.EndsWith(".json", StringComparison.Ordinal)).Prepend(NextDescriptor))
                    if (ReadHash(next) is { } expected && (Matches(Payload, expected, token) ||
                        Matches(next[..^".json".Length], expected, token, restore: true)))
                    {
                        File.Move(next, Descriptor);
                        break;
                    }
            }
            foreach (string file in legacy)
                TryDelete(file);
            TryDelete(Incoming);
            TryDelete(NextDescriptor);
            TryDelete(Previous);
        }
        scannedLegacyDirectory = Store.Rules;
    }

    static string? ReadHash(string path)
    {
        try
        {
            using var handle = ModuleFiles.OpenChecked(path, false);
            using var file = new FileStream(handle, FileAccess.Read);
            if (file.Length is <= 0 or > 65536)
                return null;
            var metadata = JsonNode.Parse(file, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) as JsonObject;
            var hash = metadata?["sha256"];
            return hash is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 64 && text.All(Uri.IsHexDigit) ? text : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }

    static bool Matches(string path, string expected, CancellationToken token, bool restore = false)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var directory = ModuleFiles.Open(Store.Rules, false);
            using var handle = ModuleFiles.OpenChecked(path, false, deleteAccess: restore);
            using var file = new FileStream(handle, FileAccess.Read, 65536);
            if (file.Length is <= 0 or > GeoIpRules.MaxBinaryBytes ||
                !Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                return false;
            if (restore)
            {
                token.ThrowIfCancellationRequested();
                directory.PreparePlacement();
                ModuleFiles.Rename(handle, Payload);
            }
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    static void Stage(string path, byte[] bytes)
    {
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        target.Write(bytes);
        target.Flush(true);
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Replace(string source, string destination)
    {
        if (File.Exists(destination))
            File.Replace(source, destination, null);
        else
            File.Move(source, destination);
    }

    internal static void Publish(byte[] bytes, JsonObject descriptor, CancellationToken token)
    {
        lock (gate)
        {
            RecoverLocked(token);
            // A reader can still hold an obsolete backup. A coherent snapshot remains
            // usable offline; a new writer must not replace another recovery record.
            if (File.Exists(Previous))
                throw new IOException("Предыдущая копия IP-базы занята. Повторите обновление.");
            try
            {
                Stage(Incoming, bytes);
                Stage(NextDescriptor, JsonSerializer.SerializeToUtf8Bytes(descriptor, Store.JsonOptions));
                token.ThrowIfCancellationRequested();
                bool replacing = File.Exists(Payload);
                if (replacing)
                    File.Replace(Incoming, Payload, Previous);
                else
                    File.Move(Incoming, Payload);
                try { Replace(NextDescriptor, Descriptor); }
                catch
                {
                    if (replacing)
                        Replace(Previous, Payload);
                    else
                        File.Delete(Payload);
                    throw;
                }
                File.Delete(Previous);
            }
            finally
            {
                File.Delete(Incoming);
                File.Delete(NextDescriptor);
            }
        }
    }

    internal static async Task<byte[]> ReadForPlan(CancellationToken token)
    {
        Task<byte[]> read;
        string? expected;
        lock (gate)
        {
            RecoverLocked(token);
            expected = ReadHash(Descriptor);
            if (expected == null && File.Exists(Descriptor))
                throw new InvalidDataException("Не удалось проверить метаданные сохранённой IP-базы. Обновите базу.");
            // ReadBounded opens the snapshot before its first await, with delete sharing.
            read = BrokerPlanBuilder.ReadBounded(Payload, GeoIpRules.MaxBinaryBytes, token);
        }
        byte[] payload = await read.ConfigureAwait(false);
        if (expected != null && !Convert.ToHexString(SHA256.HashData(payload)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контрольная сумма сохранённой IP-базы не совпадает. Обновите базу.");
        return payload;
    }
}
