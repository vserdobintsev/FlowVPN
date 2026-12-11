using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace FlowVPN;

internal sealed class DownloadInterruptedException(string message, Exception inner) : IOException(message, inner);

// Only hash-pinned artifacts use this cache. Unverified bytes never become installed files.
internal static class ResumableDownload
{
    const long CacheLimit = 256L * 1024 * 1024;
    const int CacheSlots = 8;
    static readonly object cacheLock = new();
    static readonly Dictionary<string, Dictionary<string, long>> reservations = new(StringComparer.OrdinalIgnoreCase);
    static TaskCompletionSource spaceAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static Task<byte[]> Download(HttpClient client, string url, string sha256, int maxBytes,
        string cacheDirectory, CancellationToken token, IProgress<TransferProgress>? progress = null, string item = "Файл",
        long? exactBytes = null, Action<Uri>? validateUri = null) =>
        WithVerifiedFile(client, url, sha256, maxBytes, cacheDirectory, async (stream, cancellation) =>
        {
            byte[] bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return bytes;
        }, token, progress, item, exactBytes, validateUri);

    // The consumer runs while the hash-checked partial and its directory chain are still pinned.
    internal static async Task<T> WithVerifiedFile<T>(HttpClient client, string url, string sha256, int maxBytes,
        string cacheDirectory, Func<Stream, CancellationToken, Task<T>> consume, CancellationToken token,
        IProgress<TransferProgress>? progress = null, string item = "Файл", long? exactBytes = null, Action<Uri>? validateUri = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (maxBytes > 128 * 1024 * 1024 || exactBytes is <= 0 || exactBytes > maxBytes ||
            sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Некорректные ограничения загрузки.");
        var original = BoundedHttp.Https(url);
        validateUri?.Invoke(original);
        cacheDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        using var directory = ModuleFiles.Open(cacheDirectory, true);
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "\n" + sha256.ToUpperInvariant()))) + ".part";
        await Reserve(directory, cacheDirectory, name, exactBytes ?? maxBytes, token).ConfigureAwait(false);
        try
        {
            using var handle = ModuleFiles.OpenChecked(Path.Combine(cacheDirectory, name), false, deleteAccess: true, resume: true);
            using var file = new FileStream(handle, FileAccess.ReadWrite, 65536);
            if (file.Length > (exactBytes ?? maxBytes))
                file.SetLength(0);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                // A previous attempt may have received all bytes immediately before cancellation.
                bool complete = file.Length > 0 && await Valid(file, sha256, exactBytes, deadline.Token).ConfigureAwait(false);
                for (int attempt = 0; !complete; attempt++)
                {
                    try
                    {
                        // Some servers cap a 206 response to a short but complete range.
                        // A successfully received range is progress, not a failed attempt.
                        while (!await Receive(client, url, file, maxBytes, exactBytes, validateUri, progress, item, deadline.Token).ConfigureAwait(false))
                            deadline.Token.ThrowIfCancellationRequested();
                        progress?.Report(new(item, TransferStage.Verifying, file.Length, file.Length));
                        if (!await Valid(file, sha256, exactBytes, deadline.Token).ConfigureAwait(false))
                        {
                            file.SetLength(0);
                            throw new InvalidDataException("Контрольная сумма загрузки не совпала. Повторите загрузку.");
                        }
                        complete = true;
                    }
                    catch (Exception error) when (!deadline.IsCancellationRequested && Retryable(error))
                    {
                        if (attempt >= 2)
                            throw new DownloadInterruptedException("Не удалось загрузить файл за три попытки. Полученные данные сохранены. Если сервер поддерживает докачку, повторная попытка продолжит загрузку; иначе файл будет загружен заново.", error);
                        await Task.Delay(TimeSpan.FromSeconds(attempt + 1), deadline.Token).ConfigureAwait(false);
                    }
                }
                // Local validation or publication failures must not trigger a new HTTP attempt.
                progress?.Report(new(item, TransferStage.Downloading, file.Length, file.Length));
                deadline.Token.ThrowIfCancellationRequested();
                file.Position = 0;
                var result = await consume(file, deadline.Token).ConfigureAwait(false);
                ModuleFiles.MarkDeleted(file.SafeFileHandle);
                return result;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new DownloadInterruptedException("Сервер загрузки долго не отвечает. Полученные данные сохранены; повторите попытку для продолжения.", error);
            }
            catch (InvalidDataException) { file.SetLength(0); throw; }
        }
        finally { Release(cacheDirectory, name); }
    }
    static bool Retryable(Exception error) => error is EndOfStreamException or OperationCanceledException ||
        error is HttpRequestException http && (http.StatusCode == null || http.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int?)http.StatusCode >= 500) ||
        error is IOException;

    static async Task<bool> Receive(HttpClient client, string url, FileStream file, int maxBytes, long? exactBytes,
        Action<Uri>? validateUri, IProgress<TransferProgress>? progress, string item, CancellationToken token)
    {
        long offset = file.Length;
        var uri = BoundedHttp.Https(url);
        HttpResponseMessage? response = null;
        try
        {
            for (int redirect = 0; redirect < 6; redirect++)
            {
                BoundedHttp.Https(uri.AbsoluteUri);
                validateUri?.Invoke(uri);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (offset > 0)
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    uri = new Uri(uri, location);
                    response.Dispose();
                    response = null;
                    continue;
                }
                break;
            }
            if (response == null)
                throw new HttpRequestException("Слишком много перенаправлений источника.");
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
            {
                file.SetLength(0);
                throw new EndOfStreamException("Сервер отклонил продолжение; загрузка будет начата заново.");
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentEncoding.Count > 0)
                throw new InvalidDataException("Источник изменил кодирование файла.");
            long? total, responseEnd;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range?.Unit != "bytes" || range.From != offset || range.To == null || range.Length == null || range.To >= range.Length ||
                    range.To < range.From || response.Content.Headers.ContentLength is long count && count != range.To - range.From + 1)
                    throw new InvalidDataException("Сервер вернул некорректный диапазон докачки.");
                total = range.Length;
                responseEnd = range.To + 1;
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                file.SetLength(0);
                offset = 0;
                responseEnd = total = response.Content.Headers.ContentLength;
            }
            else
                throw new InvalidDataException("Неожиданный ответ источника загрузки.");
            if (total > maxBytes || exactBytes != null && total != null && total != exactBytes)
                throw new InvalidDataException("Размер загрузки не совпадает с ожидаемым.");
            file.Position = offset;
            progress?.Report(new(item, TransferStage.Downloading, offset, total ?? exactBytes));
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buffer = new byte[65536];
            long lastReport = 0;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                int read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0)
                    break;
                if (file.Position + read > (responseEnd ?? exactBytes ?? maxBytes))
                    throw new InvalidDataException("Загрузка превышает допустимый размер ответа.");
                await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                if (System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 100)
                {
                    progress?.Report(new(item, TransferStage.Downloading, file.Position, total ?? exactBytes));
                    lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
            await file.FlushAsync(token).ConfigureAwait(false);
            if (file.Length != (responseEnd ?? exactBytes ?? file.Length))
                throw new EndOfStreamException("Ответ источника оборвался.");
            return file.Length == (total ?? exactBytes ?? file.Length);
        }
        finally { response?.Dispose(); }
    }
    static async Task<bool> Valid(FileStream file, string sha256, long? exactBytes, CancellationToken token)
    {
        if (exactBytes != null && file.Length != exactBytes)
            return false;
        file.Position = 0;
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }
    // Reserve the full possible size before writing. Only quota bookkeeping and
    // eviction are serialized; downloads and their consumers run independently.
    static async Task Reserve(ModuleFiles directory, string path, string name, long maximum, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task wait;
            lock (cacheLock)
            {
                if (!reservations.TryGetValue(path, out var active))
                    active = new(StringComparer.OrdinalIgnoreCase);
                long reserved = active.Values.Sum() + maximum;
                if (!active.ContainsKey(name) && active.Count < CacheSlots && reserved <= CacheLimit)
                {
                    Prune(directory, path, name, active, CacheLimit - reserved, CacheSlots - active.Count - 1);
                    active.Add(name, maximum);
                    reservations[path] = active;
                    return;
                }
                wait = spaceAvailable.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    static void Release(string path, string name)
    {
        lock (cacheLock)
        {
            var active = reservations[path];
            active.Remove(name);
            if (active.Count == 0)
                reservations.Remove(path);
            spaceAvailable.SetResult();
            spaceAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    static void Prune(ModuleFiles directory, string path, string keep, Dictionary<string, long> active, long freeBytes, int freeSlots)
    {
        var oldest = DateTime.UtcNow.AddDays(-7);
        foreach (var entry in new DirectoryInfo(path).EnumerateFiles("*.part").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (active.ContainsKey(entry.Name))
                continue;
            if (entry.Name.Equals(keep, StringComparison.OrdinalIgnoreCase))
            {
                if (entry.LastWriteTimeUtc < oldest)
                    directory.Delete(entry.Name);
                continue;
            }
            if (freeSlots == 0 || entry.Length > freeBytes || entry.LastWriteTimeUtc < oldest)
                directory.Delete(entry.Name);
            else
            {
                freeSlots--;
                freeBytes -= entry.Length;
            }
        }
    }
}
