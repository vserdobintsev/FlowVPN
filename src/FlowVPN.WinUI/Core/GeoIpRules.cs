using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace FlowVPN;

internal static class GeoIpRules
{
    internal const int MaxBinaryBytes = 16 * 1024 * 1024;
    // Reserve the other half of a broker frame for domains, the profile and envelope.
    internal const int MaxDecodedBytes = BrokerWire.MaxFrameBytes / 2;
    const int DecoderCommitLimit = 512 * 1024 * 1024;

    internal static async Task<string[]> Prepare(ReadOnlyMemory<byte> binary, CancellationToken token, int decodedLimit = MaxDecodedBytes)
    {
        token.ThrowIfCancellationRequested();
        if (decodedLimit is <= 0 or > MaxDecodedBytes)
            throw new ArgumentOutOfRangeException(nameof(decodedLimit));
        if (binary.Length is 0 or > MaxBinaryBytes)
            throw new InvalidDataException("IP-база пуста или превышает допустимый размер.");
        string output = Path.Combine(Store.Run, "geoip-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await Decompile(binary, output, token).ConfigureAwait(false);
            byte[] decoded = await BrokerPlanBuilder.ReadBounded(output, decodedLimit, token).ConfigureAwait(false);
            return Parse(decoded, token);
        }
        finally { File.Delete(output); }
    }

    static async Task Decompile(ReadOnlyMemory<byte> binary, string output, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--disable-color", "rule-set", "decompile", "stdin", "-o", output }
        };
        using var core = await Task.Run(() => CoreIntegrity.Start(start), token).ConfigureAwait(false);
        var process = core.Process;
        // Install the quota before giving the decoder any untrusted input.
        using var job = new CoreJob(process, DecoderCommitLimit);
        Task drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(binary, deadline.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidDataException("Движок не смог прочитать IP-базу в пределах допустимых ресурсов.");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Движок не успел обработать IP-базу.", error);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
    }

    internal static string[] Parse(ReadOnlySpan<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is 0 or > MaxDecodedBytes)
            throw new InvalidDataException("Распакованная IP-база пуста или превышает допустимый размер.");
        var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 8 });
        var cidrs = new List<string>();
        int wireBytes = 2;
        bool sawRules = false, sawVersion = false;
        Require(ref reader, JsonTokenType.StartObject);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("version"u8) && !sawVersion)
            {
                sawVersion = true;
                Require(ref reader, JsonTokenType.Number);
                if (!reader.TryGetInt32(out _))
                    throw Invalid();
                continue;
            }
            if (!reader.ValueTextEquals("rules"u8) || sawRules)
                throw Invalid();
            sawRules = true;
            Require(ref reader, JsonTokenType.StartArray);
            while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
            {
                Require(ref reader, JsonTokenType.PropertyName);
                if (!reader.ValueTextEquals("ip_cidr"u8) || !reader.Read())
                    throw Invalid();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    int before = cidrs.Count;
                    while (reader.Read() && reader.TokenType == JsonTokenType.String)
                        Add(ref reader);
                    if (cidrs.Count == before || reader.TokenType != JsonTokenType.EndArray)
                        throw Invalid();
                }
                else
                    Add(ref reader);
                Require(ref reader, JsonTokenType.EndObject);
            }
            if (reader.TokenType != JsonTokenType.EndArray)
                throw Invalid();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || cidrs.Count == 0)
            throw Invalid();
        return [.. cidrs];

        void Add(ref Utf8JsonReader item)
        {
            token.ThrowIfCancellationRequested();
            if (item.TokenType != JsonTokenType.String || item.ValueSpan.Length > 6 * 64 || cidrs.Count >= BrokerConfig.MaxRules)
                throw Invalid();
            string text = item.GetString()!;
            // sing-box emits numeric address/prefix notation; these ASCII characters encode
            // verbatim in both the broker request and the generated sing-box configuration.
            if (text.Length is 0 or > 64 || text.AsSpan().ContainsAnyExcept("0123456789abcdefABCDEF:./") || !IPNetwork.TryParse(text, out _))
                throw Invalid();
            wireBytes += text.Length + (cidrs.Count == 0 ? 2 : 3);
            if (wireBytes > MaxDecodedBytes)
                throw Invalid();
            cidrs.Add(text);
        }
    }

    static void Require(ref Utf8JsonReader reader, JsonTokenType type)
    {
        if (!reader.Read() || reader.TokenType != type)
            throw Invalid();
    }

    static InvalidDataException Invalid() => new("Некорректная таблица IP-подсетей или превышен допустимый размер.");
}
