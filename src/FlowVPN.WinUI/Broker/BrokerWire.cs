using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowVPN;

internal sealed class BrokerHandshake
{
    public int Version { get; set; } = 1;
    public string Nonce { get; set; } = "";
}

// One request/reply at a time; callers own serialization and per-operation deadlines.
internal static class BrokerWire
{
    public const int MaxFrameBytes = 64 * 1024 * 1024;
    public const int MaxReplyBytes = 4 * 1024 * 1024;
    public const int MaxControlBytes = 64 * 1024;
    public const int MaxHandshakeBytes = 1024;
    static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 32,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token, int maxBytes = MaxFrameBytes)
    {
        if (maxBytes is <= 0 or > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        token.ThrowIfCancellationRequested();
        if (value is BrokerRequest { Plan: { } plan } && LargePlan(plan))
        {
            using var frame = new PlanFrame(maxBytes, token);
            using (var writer = new Utf8JsonWriter(frame))
                JsonSerializer.Serialize(writer, value, Options);
            await frame.SendAsync(stream).ConfigureAwait(false);
            return;
        }
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        try
        {
            if (data.Length == 0 || data.Length > maxBytes)
                throw new InvalidDataException("Сообщение VPN превышает допустимый размер.");
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(data, token);
            await stream.FlushAsync(token);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    static bool LargePlan(BrokerPlan plan)
    {
        var rules = plan.BaseDomains;
        // At a few thousand entries the extra writes still cost more than a contiguous frame.
        return (plan.IpCidrs?.Length ?? 0L) + (plan.Domains?.Length ?? 0) + (plan.ProcessPatterns?.Length ?? 0) +
            (rules?.Suffix?.Length ?? 0) + (rules?.Domain?.Length ?? 0) +
            (rules?.Keyword?.Length ?? 0) + (rules?.Regex?.Length ?? 0) >= 16_384;
    }

    // Do not expose a length prefix until the complete, bounded plan is available.
    // Segments are private to one write, including the unused tail of the last segment.
    sealed class PlanFrame(int limit, CancellationToken token) : IBufferWriter<byte>, IDisposable
    {
        readonly List<Memory<byte>> chunks = [];
        byte[] buffer = [];
        int used, length;

        public void Advance(int count)
        {
            if ((uint)count > buffer.Length - used || count > limit - length)
                throw TooLarge();
            used += count;
            length += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            token.ThrowIfCancellationRequested();
            if (sizeHint < 0 || sizeHint > MaxFrameBytes)
                throw TooLarge();
            if (buffer.Length - used < Math.Max(1, sizeHint))
            {
                if (used > 0)
                    chunks.Add(buffer.AsMemory(0, used));
                buffer = GC.AllocateUninitializedArray<byte>(Math.Max(64 * 1024, sizeHint));
                used = 0;
            }
            return buffer.AsMemory(used);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public async Task SendAsync(Stream stream)
        {
            if (length == 0)
                throw TooLarge();
            token.ThrowIfCancellationRequested();
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, length);
            await stream.WriteAsync(header, token).ConfigureAwait(false);
            foreach (var chunk in chunks)
                await stream.WriteAsync(chunk, token).ConfigureAwait(false);
            if (used != 0)
                await stream.WriteAsync(buffer.AsMemory(0, used), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var chunk in chunks)
                CryptographicOperations.ZeroMemory(chunk.Span);
            CryptographicOperations.ZeroMemory(buffer);
        }

        static InvalidDataException TooLarge() => new("Сообщение VPN превышает допустимый размер.");
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token, int maxBytes = MaxFrameBytes)
    {
        if (maxBytes is <= 0 or > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes)
            throw new InvalidDataException("Некорректный размер сообщения VPN.");
        byte[] data = GC.AllocateUninitializedArray<byte>(length);
        try
        {
            await stream.ReadExactlyAsync(data, token);
            return JsonSerializer.Deserialize<T>(data, Options) ?? throw new InvalidDataException("Пустое сообщение VPN.");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public static void ValidateHandshake(BrokerHandshake value, string expectedNonce)
    {
        if (value.Version != 1 || !IsNonce(value.Nonce) || !IsNonce(expectedNonce) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(value.Nonce), Convert.FromHexString(expectedNonce)))
            throw new InvalidDataException("Не удалось проверить сеанс управления VPN.");
    }

    public static bool IsNonce(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
