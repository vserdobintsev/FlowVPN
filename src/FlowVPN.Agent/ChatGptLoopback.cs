using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace FlowVPN;

// Bind directly to an exclusive loopback socket so a desktop user needs no HTTP URL reservation or elevation.
internal sealed class ChatGptLoopback : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public Uri Uri
    {
        get;
    }

    public ChatGptLoopback()
    {
        _listener.ExclusiveAddressUse = true;
        _listener.Start(4);
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Uri = new Uri($"http://127.0.0.1:{port}/auth/callback");
    }

    public async Task<Dictionary<string, string>> WaitAsync(string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                string headers = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
                var parameters = Parameters(headers);
                bool matches = parameters is not null && parameters.TryGetValue("state", out var value) &&
                    CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(value));
                string message = matches ? "Вернитесь в FlowVPN, чтобы завершить вход." : "Недействительный запрос.";
                byte[] body = Encoding.UTF8.GetBytes(message);
                string status = matches ? "200 OK" : "400 Bad Request";
                string reply = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
                    "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, timeout.Token).ConfigureAwait(false);
                if (matches)
                    return parameters!;
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new byte[16 * 1024];
        int consumed = 0;
        while (consumed < bytes.Length)
        {
            int count = await stream.ReadAsync(bytes.AsMemory(consumed), ct).ConfigureAwait(false);
            if (count == 0)
                break;
            int start = Math.Max(0, consumed - 3);
            consumed += count;
            if (bytes.AsSpan(start, consumed - start).IndexOf("\r\n\r\n"u8) >= 0)
                return Encoding.ASCII.GetString(bytes, 0, consumed);
        }
        return "";
    }

    private Dictionary<string, string>? Parameters(string headers)
    {
        var lines = headers.Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal) ||
            !request[1].StartsWith("/auth/callback?", StringComparison.Ordinal) || request[1].Contains('#'))
            return null;
        var hosts = lines.Skip(1).TakeWhile(l => l.Length > 0).Where(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length != 1 || !hosts[0][5..].Trim().Equals(Uri.Authority, StringComparison.Ordinal))
            return null;
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in request[1][(request[1].IndexOf('?') + 1)..].Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq < 1)
                return null;
            string key = WebUtility.UrlDecode(part[..eq]), value = WebUtility.UrlDecode(part[(eq + 1)..]);
            if (!data.TryAdd(key, value))
                return null;
        }
        return data;
    }

    public void Dispose() => _listener.Stop();
}
