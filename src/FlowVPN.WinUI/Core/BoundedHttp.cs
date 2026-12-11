namespace FlowVPN;

internal static class BoundedHttp
{
    internal static string UserAgent { get; } = $"FlowVPN/{typeof(BoundedHttp).Assembly.GetName().Version!.ToString(3)}";

    public static HttpClient Client(TimeSpan timeout, CoreProxy? proxy = null) =>
        new(proxy?.CreateHandler() ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = timeout
        };
    public static Uri Https(string text) => Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        ? uri : throw new InvalidDataException("Источник должен использовать HTTPS без учётных данных в адресе.");
    // A new location for a built-in publisher requires a reviewed application update.
    internal static Action<Uri> PinResource(string address)
    {
        var original = Https(address);
        return target =>
        {
            if (!string.Equals(target.AbsoluteUri, original.AbsoluteUri, StringComparison.Ordinal))
                throw new InvalidDataException("Адрес источника правил изменился. Загрузка остановлена.");
        };
    }

    public static async Task<HttpResponseMessage> Open(HttpClient client, Uri uri, CancellationToken token,
        Action<Uri>? validateUri = null)
    {
        for (int redirect = 0; redirect < 6; redirect++)
        {
            Https(uri.AbsoluteUri);
            validateUri?.Invoke(uri);
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            try
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)
                {
                    uri = new Uri(uri, response.Headers.Location);
                    response.Dispose();
                    continue;
                }
                response.EnsureSuccessStatusCode();
                return response;
            }
            catch { response.Dispose(); throw; }
        }
        throw new HttpRequestException("Слишком много перенаправлений источника.");
    }
    public static async Task<byte[]> Download(HttpClient client, string url, int maxBytes, CancellationToken token,
        IProgress<TransferProgress>? progress = null, string item = "Файл", Action<Uri>? validateUri = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        using var response = await Open(client, Https(url), token, validateUri);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Ответ источника больше ожидаемого размера.");
        using var stream = await response.Content.ReadAsStreamAsync(token);
        long? total = response.Content.Headers.ContentLength;
        long lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        void Report(long received, bool final = false)
        {
            if (progress == null || (!final && received > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds < 100))
                return;
            lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
            progress.Report(new(item, TransferStage.Downloading, received, total));
        }
        Report(0);
        if (response.Content.Headers.ContentLength is long length)
        {
            var bytes = new byte[checked((int)length)];
            int received = 0;
            while (received < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(received, Math.Min(65536, bytes.Length - received)), token);
                if (read == 0)
                    throw new EndOfStreamException("Ответ источника оборвался до завершения загрузки.");
                received += read;
                Report(received);
            }
            if (await stream.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("Размер ответа источника не совпал.");
            Report(received, final: true);
            return bytes;
        }
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + count > maxBytes)
                throw new InvalidDataException("Ответ источника больше ожидаемого размера.");
            buffer.Write(chunk, 0, count);
            Report(buffer.Length);
        }
        Report(buffer.Length, final: true);
        return buffer.ToArray();
    }

    public static async Task<byte[]> DownloadRule(HttpClient client, string url, int maxBytes, CancellationToken token,
        IProgress<TransferProgress>? progress, string item)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try { return await Download(client, url, maxBytes, deadline.Token, progress, item, PinResource(url)).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new DownloadInterruptedException("Источник базы не ответил вовремя. Повторите загрузку.", error);
        }
    }
}
