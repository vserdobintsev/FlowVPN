using System.Buffers;
using System.Net;
using System.Text.Json;

namespace FlowVPN;

internal static partial class AgentProviderClient
{
    // A single, sequential tool loop owns this slot. Never share transcripts between turns.
    internal sealed class TurnBuffers(int base64Bytes)
    {
        ArrayBufferWriter<byte>? available;

        public HttpContent Encode(Dictionary<string, object> body)
        {
            var buffer = available ?? new ArrayBufferWriter<byte>(base64Bytes == 0 ? 4096 : base64Bytes + 32 * 1024);
            available = null;
            try
            {
                using (var writer = new Utf8JsonWriter(buffer, new()
                {
                    Encoder = WireJson.Encoder
                }))
                    JsonSerializer.Serialize(writer, body, WireJson);
                if (buffer.WrittenCount > MaxRequestBytes)
                    throw InvalidResponse("История и вложения превышают допустимый размер запроса.");
                return new Payload(this, buffer);
            }
            catch
            {
                buffer.Clear();
                throw;
            }
        }

        // ResponseHeadersRead can finish while an upload is still in progress. In that
        // case retire the buffer rather than recycling it into a concurrent upload.
        sealed class Payload(TurnBuffers owner, ArrayBufferWriter<byte> buffer) : HttpContent
        {
            readonly Lock gate = new();
            bool disposed;
            int writers;

            protected override bool TryComputeLength(out long length)
            {
                length = buffer.WrittenCount;
                return true;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    writers++;
                }
                try
                {
                    await stream.WriteAsync(buffer.WrittenMemory, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (gate)
                        if (--writers == 0 && disposed)
                            buffer.Clear();
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    lock (gate)
                    {
                        if (!disposed && writers == 0)
                        {
                            buffer.Clear();
                            if (buffer.Capacity <= MaxRequestBytes)
                                owner.available = buffer;
                        }
                        disposed = true;
                    }
                }
                base.Dispose(disposing);
            }
        }
    }
}
