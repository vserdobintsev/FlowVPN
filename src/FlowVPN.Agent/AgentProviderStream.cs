using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal static partial class AgentProviderClient
{
    private sealed class StreamTurn
    {
        internal StringBuilder Text { get; } = new();
        internal List<AgentToolCall> Calls { get; } = [];
        internal List<object> Replay { get; } = [];
    }

    private sealed class ChatCallParts
    {
        public StringBuilder Id { get; } = new();
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private static async Task<StreamTurn> ReadTurnAsync(HttpContent content, bool plan, Action<string> emit, CancellationToken ct)
    {
        var result = new StreamTurn();
        var parts = new SortedDictionary<int, ChatCallParts>();
        string? finish = null;
        bool complete = false;
        void TextDelta(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            result.Text.Append(value);
            emit(value);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            await foreach (string data in ReadEventsAsync(content, deadline.Token).ConfigureAwait(false))
            {
                if (data == "[DONE]")
                    break;
                using var doc = Parse(data);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("error", out var failure) && failure.ValueKind != JsonValueKind.Null)
                    throw Failure(0, StringField(failure, "code") ?? StringField(failure, "type"));
                if (plan)
                {
                    switch (StringField(root, "type"))
                    {
                        case "response.output_text.delta":
                        case "response.refusal.delta":
                            TextDelta(StringField(root, "delta"));
                            break;
                        case "response.completed":
                            var final = root.GetProperty("response");
                            if (StringField(final, "status") != "completed")
                                throw InvalidResponse("Ответ был прерван провайдером.");
                            string canonical = ReadCompleted(final.GetProperty("output"), result);
                            if (result.Text.Length == 0)
                                TextDelta(canonical);
                            else if (!string.Equals(result.Text.ToString(), canonical, StringComparison.Ordinal))
                                throw InvalidResponse("Итоговый ответ провайдера отличается от полученного потока.");
                            complete = true;
                            break;
                        case "response.failed":
                        case "error":
                            var error = root.TryGetProperty("response", out var failResponse) && failResponse.TryGetProperty("error", out var failDetail)
                                ? failDetail : root;
                            throw Failure(0, StringField(error, "code"));
                        case "response.incomplete":
                            throw InvalidResponse("Провайдер прервал ответ до завершения.");
                    }
                    if (complete)
                        break;
                }
                else
                {
                    JsonElement choices = root.GetProperty("choices");
                    if (choices.GetArrayLength() == 0)
                        continue; // An optional usage-only chunk.
                    if (choices.GetArrayLength() != 1)
                        throw InvalidResponse("Провайдер вернул несколько ответов.");
                    var choice = choices[0];
                    if (finish is not null)
                        throw InvalidResponse("После завершения ответа получены дополнительные данные.");
                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        TextDelta(StringField(delta, "content"));
                        TextDelta(StringField(delta, "refusal"));
                        if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                            foreach (var call in calls.EnumerateArray())
                                AppendChatCall(parts, call);
                    }
                    finish = StringField(choice, "finish_reason");
                }
            }
            if (!plan && (finish == "stop" && parts.Count == 0 || finish == "tool_calls" && parts.Count > 0))
            {
                foreach (var p in parts.Values)
                    result.Calls.Add(new(p.Id.ToString(), p.Name.ToString(), p.Arguments.ToString()));
                complete = true;
            }
            if (!complete || result.Calls.Count == 0 && result.Text.Length == 0)
                throw InvalidResponse("Поток ответа завершился раньше времени или ответ пуст.");
            return result;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or DecoderFallbackException or FormatException)
        {
            throw InvalidResponse("Провайдер вернул неизвестный формат потока.");
        }
        catch (IOException) { throw new AgentProviderException(AgentProviderError.Unavailable, "Соединение с провайдером прервалось."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentProviderException(AgentProviderError.Unavailable, "Истекло время ожидания ответа.");
        }
    }

    private static string ReadCompleted(JsonElement output, StreamTurn turn)
    {
        var text = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            switch (StringField(item, "type"))
            {
                case "function_call":
                    if (StringField(item, "namespace") is string ns && ns != "flowvpn")
                        throw InvalidResponse("Неизвестная группа действий.");
                    if (turn.Calls.Count >= MaxCalls)
                        throw InvalidResponse("Слишком много действий.");
                    string args = StringField(item, "arguments") ?? "";
                    if (args.Length > 32 * 1024)
                        throw InvalidResponse("Аргументы действия слишком велики.");
                    turn.Calls.Add(new(StringField(item, "call_id") ?? "", StringField(item, "name") ?? "", args));
                    turn.Replay.Add(item.Clone());
                    break;
                case "message":
                    if (StringField(item, "role") != "assistant")
                        throw InvalidResponse("Недопустимая роль в ответе.");
                    foreach (var part in item.GetProperty("content").EnumerateArray())
                    {
                        if (StringField(part, "type") == "output_text")
                            text.Append(StringField(part, "text"));
                        if (StringField(part, "type") == "refusal")
                            text.Append(StringField(part, "refusal"));
                    }
                    turn.Replay.Add(item.Clone());
                    break;
                case "reasoning":
                    turn.Replay.Add(item.Clone());
                    break;
                default:
                    throw InvalidResponse("Провайдер вернул неподдерживаемое действие.");
            }
        }
        return text.ToString();
    }

    private static void AppendChatCall(SortedDictionary<int, ChatCallParts> parts, JsonElement call)
    {
        int index = call.GetProperty("index").GetInt32();
        if (index < 0 || index >= MaxCalls || StringField(call, "type") is string type && type != "function")
            throw InvalidResponse("Недопустимое действие в ответе.");
        if (!parts.TryGetValue(index, out var p))
            parts.Add(index, p = new());
        p.Id.Append(StringField(call, "id"));
        if (call.TryGetProperty("function", out var function))
        {
            p.Name.Append(StringField(function, "name"));
            p.Arguments.Append(StringField(function, "arguments"));
        }
        if (p.Arguments.Length > 32 * 1024 || p.Id.Length > 256 || p.Name.Length > 128)
            throw InvalidResponse("Аргументы действия слишком велики.");
    }

    // A provider can send a single unterminated line. Bound bytes before decoding, not after ReadLine.
    private static async IAsyncEnumerable<string> ReadEventsAsync(HttpContent content, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var line = new MemoryStream();
        var utf8 = new UTF8Encoding(false, true);
        var buffer = new byte[8192];
        var data = new StringBuilder();
        int size = 0;
        bool firstLine = true, skipLineFeed = false;
        const int maxEvent = 2 * 1024 * 1024;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(90));
            int count = await stream.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (count == 0)
            {
                // SSE dispatches only complete events, terminated by a blank line.
                yield break;
            }
            size += count;
            if (size > 8 * 1024 * 1024)
                throw InvalidResponse("Поток ответа превысил допустимый размер.");
            int start = 0;
            while (start < count)
            {
                if (skipLineFeed)
                {
                    skipLineFeed = false;
                    if (buffer[start] == '\n')
                    {
                        start++;
                        continue;
                    }
                }
                int delimiter = buffer.AsSpan(start, count - start).IndexOfAny((byte)'\r', (byte)'\n');
                int end = delimiter < 0 ? count : start + delimiter;
                if (line.Length + end - start > maxEvent)
                    throw InvalidResponse("Слишком большой фрагмент ответа.");
                line.Write(buffer, start, end - start);
                if (delimiter < 0)
                    break;
                int length = (int)line.Length;
                byte[] bytes = line.GetBuffer();
                int field = firstLine && bytes.AsSpan(0, length).StartsWith("\uFEFF"u8) ? 3 : 0;
                firstLine = false;
                skipLineFeed = buffer[end] == '\r';
                if (length == field && data.Length > 0)
                {
                    string frame = data.ToString(0, data.Length - 1);
                    data.Clear();
                    yield return frame;
                }
                else if (bytes.AsSpan(field, length - field).StartsWith("data:"u8))
                {
                    int offset = field + 5;
                    if (offset < length && bytes[offset] == ' ')
                        offset++;
                    if (data.Length + length > maxEvent)
                        throw InvalidResponse("Слишком большое событие ответа.");
                    data.Append(utf8.GetString(bytes, offset, length - offset)).Append('\n');
                }
                line.SetLength(0);
                start = end + 1;
            }
        }
    }
}
