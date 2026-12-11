using System.Net;

namespace FlowVPN;

public enum VpnHealth
{
    Stopped, Checking, Online, Unreachable, NoNetwork, NetworkChanged
}

public static class VpnConnectivity
{
    static readonly string[] endpoints = ["https://api.ipify.org", "https://www.cloudflare.com/cdn-cgi/trace"];

    // A process being alive is not evidence of a working tunnel. Probe through its private SOCKS inbound.
    public static async Task<string?> Probe(HttpClient client, CancellationToken token)
    {
        foreach (string url in endpoints)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var buffer = new MemoryStream();
                var bytes = new byte[1024];
                int count;
                while ((count = await stream.ReadAsync(bytes, deadline.Token)) > 0)
                {
                    if (buffer.Length + count > 8192)
                        throw new InvalidDataException("Unexpected connectivity response size");
                    buffer.Write(bytes, 0, count);
                }
                string? ip = ParseAddress(System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
                if (ip != null)
                    return ip;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    public static string? ParseAddress(string response)
    {
        string value = response.Trim();
        if (Literal(value) is { } address)
            return address;
        foreach (string line in value.Split('\n'))
            if (line.StartsWith("ip=", StringComparison.Ordinal) && Literal(line[3..].Trim()) is { } traceAddress)
                return traceAddress;
        return null;
    }

    static string? Literal(string value)
    {
        if (!IPAddress.TryParse(value, out var address))
            return null;
        string normalized = address.ToString();
        // TryParse also accepts numeric HTTP status codes, abbreviated IPv4 and octal notation.
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return value == normalized ? normalized : null;
        return value.Contains(':') && value.IndexOfAny(['[', ']', '%']) < 0 ? normalized : null;
    }

    public static VpnHealth Assess(bool physicalNetwork, bool sameInterface, bool probeSucceeded) =>
        !physicalNetwork ? VpnHealth.NoNetwork : !sameInterface ? VpnHealth.NetworkChanged : probeSucceeded ? VpnHealth.Online : VpnHealth.Unreachable;
}
