using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowVPN;

internal sealed record AgentInputMessage(string Role, string Text, IReadOnlyList<AgentImage>? Images = null);
internal sealed record AgentImage(string MediaType, byte[] Bytes);
internal sealed record AgentToolSpec(string Name, string Description, JsonElement Parameters);
internal sealed record AgentToolCall(string Id, string Name, string Arguments);

internal enum AgentProviderError
{
    RateLimit, Quota, Authentication, Unavailable, Capability, InvalidResponse
}

internal sealed class AgentProviderException(AgentProviderError kind, string message, DateTimeOffset? retryAt = null) : Exception(message)
{
    public AgentProviderError Kind { get; } = kind;
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

internal static partial class AgentProviderClient
{
    internal const int MaxCalls = 12;
    internal const int MaxImageHistoryBytes = 10 * 1024 * 1024;
    internal const int MaxHistoryChars = 512 * 1024;
    private const int MaxRounds = 8;
    private const int MaxRequestBytes = 16 * 1024 * 1024;
    internal static readonly Uri ChatGptBase = new("https://api.openai.com/v1");

    // Only for JSON sent to a provider. This content is never inserted into HTML.
    internal static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [JsonConverter(typeof(ImageUrlConverter))]
    private sealed record ImageUrl(AgentImage Image);

    private sealed class ImageUrlConverter : JsonConverter<ImageUrl>
    {
        public override ImageUrl Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ImageUrl value, JsonSerializerOptions options)
        {
            writer.WriteStringValueSegment(Encoding.ASCII.GetBytes($"data:{value.Image.MediaType};base64,"), false);
            ReadOnlySpan<byte> remaining = value.Image.Bytes;
            // A multiple of three keeps padding confined to the last segment.
            Span<byte> encoded = stackalloc byte[4096];
            while (!remaining.IsEmpty)
            {
                int take = Math.Min(3072, remaining.Length);
                Base64.EncodeToUtf8(remaining[..take], encoded, out _, out int written);
                remaining = remaining[take..];
                writer.WriteStringValueSegment(encoded[..written], remaining.IsEmpty);
            }
        }
    }

    // The host owns the client, binds its route for this turn, and disables HTTP redirects.
    public static async Task<string> RunAsync(HttpClient http, Uri baseUri, string bearer, bool chatGptPlan,
        string model, string instructions, IReadOnlyList<AgentInputMessage> history, IReadOnlyList<AgentToolSpec> tools,
        Func<AgentToolCall, CancellationToken, Task<string>> executeToolAsync, Action<string> onText, CancellationToken ct,
        bool useResponses = false, Action? onFirstDispatch = null)
    {
        bool responses = chatGptPlan || useResponses;
        Uri endpoint = Endpoint(baseUri, chatGptPlan, responses ? "responses" : "chat/completions");
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256)
            throw new ArgumentException("Выберите модель.", nameof(model));
        var input = BuildHistory(history, instructions, responses, out int base64Bytes);
        var allowed = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var completed = new Dictionary<string, (AgentToolCall Call, string Result)>(StringComparer.Ordinal);
        int callCount = 0;
        var transcript = new StringBuilder();
        void Emit(string delta)
        {
            if (transcript.Length + delta.Length > 256 * 1024)
                throw InvalidResponse("Ответ слишком большой. Сократите запрос.");
            transcript.Append(delta);
            onText(delta);
        }

        for (int round = 0; round < MaxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            var body = new Dictionary<string, object> { ["model"] = model, ["stream"] = true };
            body[responses ? "input" : "messages"] = input;
            if (responses)
            {
                body["store"] = false;
                body["instructions"] = instructions;
            }
            if (tools.Count > 0)
            {
                var funcs = tools.Select(t => new { type = "function", name = t.Name, description = t.Description, parameters = t.Parameters }).ToArray();
                body["tools"] = chatGptPlan
                    ? new[] { new { type = "namespace", name = "flowvpn", description = "Approved operations in FlowVPN.", tools = funcs } }
                    : responses ? funcs : (object)tools.Select(t => new { type = "function", function = new { name = t.Name, description = t.Description, parameters = t.Parameters } }).ToArray();
            }
            // Resume on the calling context for the first dispatch and its host callback.
            var json = await Task.Run(() => SerializeRequest(body, base64Bytes), ct);
            ct.ThrowIfCancellationRequested();
            using var request = Request(HttpMethod.Post, endpoint, bearer);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = new ReadOnlyMemoryContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var sending = SendAsync(http, request, ct);
            // The first dispatch is synchronous on the host's calling thread, after all local validation.
            if (round == 0)
                onFirstDispatch?.Invoke();
            using var response = await sending.ConfigureAwait(false);
            StreamTurn turn = await ReadTurnAsync(response.Content, responses, Emit, ct).ConfigureAwait(false);
            if (turn.Calls.Count == 0)
                return transcript.ToString();
            callCount += turn.Calls.Count;
            if (callCount > MaxCalls || round + 1 == MaxRounds)
                throw InvalidResponse("Достигнут предел действий за один запрос.");
            var roundIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in turn.Calls)
            {
                if (call.Id.Length is 0 or > 256 || !roundIds.Add(call.Id) || !allowed.ContainsKey(call.Name))
                    throw InvalidResponse("Провайдер запросил неизвестное действие или повторил его идентификатор.");
                if (completed.TryGetValue(call.Id, out var prior) && prior.Call != call)
                    throw InvalidResponse("Провайдер изменил ранее запрошенное действие.");
                using var args = Parse(call.Arguments);
                if (args.RootElement.ValueKind != JsonValueKind.Object)
                    throw InvalidResponse("Провайдер вернул некорректные аргументы действия.");
            }
            if (responses)
                input.AddRange(turn.Replay);
            else
                input.Add(new
                {
                    role = "assistant",
                    content = turn.Text.ToString(),
                    tool_calls = turn.Calls.Select(c =>
                new
                {
                    id = c.Id,
                    type = "function",
                    function = new
                    {
                        name = c.Name,
                        arguments = c.Arguments
                    }
                }).ToArray()
                });
            foreach (var call in turn.Calls)
            {
                ct.ThrowIfCancellationRequested();
                if (!completed.TryGetValue(call.Id, out var cached))
                {
                    string value = await executeToolAsync(call, ct).ConfigureAwait(false);
                    if (value.Length > 128 * 1024)
                        throw InvalidResponse("Результат действия слишком большой.");
                    cached = (call, value);
                    completed.Add(call.Id, cached);
                }
                input.Add(responses
                    ? new
                    {
                        type = "function_call_output",
                        call_id = call.Id,
                        output = cached.Result
                    }
                    : (object)new
                    {
                        role = "tool",
                        tool_call_id = call.Id,
                        content = cached.Result
                    });
            }
        }
        throw InvalidResponse("Достигнут предел действий за один запрос.");
    }

    private static ReadOnlyMemory<byte> SerializeRequest(Dictionary<string, object> body, int base64Bytes)
    {
        var buffer = new ArrayBufferWriter<byte>(base64Bytes == 0 ? 4096 : base64Bytes + 32 * 1024);
        using var writer = new Utf8JsonWriter(buffer, new()
        {
            Encoder = WireJson.Encoder
        });
        JsonSerializer.Serialize(writer, body, WireJson);
        writer.Flush();
        if (buffer.WrittenCount > MaxRequestBytes)
            throw InvalidResponse("История и вложения превышают допустимый размер запроса.");
        return buffer.WrittenMemory;
    }

    private static List<object> BuildHistory(IReadOnlyList<AgentInputMessage> messages, string instructions, bool plan,
        out int base64Bytes)
    {
        base64Bytes = 0;
        if (messages.Count is 0 or > 256 || instructions.Length > 64 * 1024)
            throw InvalidResponse("История диалога превышает допустимый объём или пуста.");
        var input = new List<object>();
        if (!plan && instructions.Length > 0)
            input.Add(new
            {
                role = "system",
                content = instructions
            });
        long textSize = 0, imageBytes = 0;
        foreach (var message in messages)
        {
            textSize += message.Text.Length;
            if (message.Role is not ("user" or "assistant") || textSize > MaxHistoryChars)
                throw InvalidResponse("История содержит неподдерживаемые данные или слишком много текста.");
            if (message.Images is null or { Count: 0 })
            {
                input.Add(new
                {
                    role = message.Role,
                    content = message.Text
                });
                continue;
            }
            if (message.Role != "user" || message.Images.Count > 8)
                throw InvalidResponse("Слишком много изображений или вложение прикреплено к ответу.");
            var content = new List<object> { new { type = plan ? "input_text" : "text", text = message.Text } };
            foreach (var image in message.Images)
            {
                imageBytes += image.Bytes.Length;
                if (image.MediaType is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif") ||
                    image.Bytes.Length == 0 || imageBytes > MaxImageHistoryBytes)
                    throw InvalidResponse("Размер или формат изображения не поддерживается.");
                base64Bytes += Base64.GetMaxEncodedToUtf8Length(image.Bytes.Length);
                var url = new ImageUrl(image);
                content.Add(plan ? new
                {
                    type = "input_image",
                    image_url = url
                }
                    : (object)new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url
                        }
                    });
            }
            input.Add(new
            {
                role = message.Role,
                content
            });
        }
        return input;
    }

    public static async Task<IReadOnlyList<string>> ListModelsAsync(HttpClient http, Uri baseUri, string bearer,
        bool chatGptPlan, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, Endpoint(baseUri, chatGptPlan, "models"), bearer);
        using var response = await SendAsync(http, request, ct).ConfigureAwait(false);
        using var doc = Parse(await ReadBytesAsync(response.Content, 4 * 1024 * 1024, ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty(chatGptPlan ? "models" : "data", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw InvalidResponse("Провайдер вернул неизвестный формат списка моделей.");
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateArray())
        {
            if (chatGptPlan && StringField(entry, "visibility") != "list")
                continue;
            string? id = StringField(entry, chatGptPlan ? "slug" : "id");
            if (!string.IsNullOrWhiteSpace(id) && id.Length <= 256 && seen.Add(id))
                ids.Add(id);
        }
        return ids;
    }

    private static Uri Endpoint(Uri baseUri, bool plan, string path)
    {
        if (!baseUri.IsAbsoluteUri || baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0 ||
            (baseUri.Scheme != "https" && !(baseUri.Scheme == "http" && baseUri.IsLoopback)) ||
            (plan && baseUri.AbsoluteUri.TrimEnd('/') != ChatGptBase.AbsoluteUri))
            throw new ArgumentException("Недопустимый адрес провайдера.", nameof(baseUri));
        return new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/" + path);
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, string bearer)
    {
        if (bearer.Length > 96 * 1024 || bearer.Any(c => c < '!' || c > '~'))
            throw new AgentProviderException(AgentProviderError.Authentication, "Некорректный формат учётных данных провайдера.");
        var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrEmpty(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException) { throw new AgentProviderException(AgentProviderError.Unavailable, "Не удалось связаться с провайдером."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentProviderException(AgentProviderError.Unavailable, "Провайдер не ответил вовремя.");
        }
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            string? code = null;
            try
            {
                using var details = Parse(await ReadBytesAsync(response.Content, 64 * 1024, ct).ConfigureAwait(false));
                if (details.RootElement.ValueKind == JsonValueKind.Object && details.RootElement.TryGetProperty("error", out var error))
                    code = error.ValueKind == JsonValueKind.String ? error.GetString() : StringField(error, "code") ?? StringField(error, "type");
            }
            catch (Exception ex) when (ex is JsonException or AgentProviderException or IOException) { }
            var retry = response.Headers.RetryAfter;
            var when = retry?.Date ?? (retry?.Delta is TimeSpan d ? DateTimeOffset.UtcNow + d : (DateTimeOffset?)null);
            throw Failure((int)response.StatusCode, code, when);
        }
    }

    private static AgentProviderException Failure(int status, string? code, DateTimeOffset? when = null)
    {
        if (code == "subscription_sharing_user_not_eligible")
            return new(AgentProviderError.Capability, "Выбранный аккаунт или рабочая область не поддерживает использование плана ChatGPT в этом приложении.");
        if (code is "subscription_sharing_unsupported_capability" or "subscription_sharing_route_not_supported" or "model_not_found")
            return new(AgentProviderError.Capability, "Выбранный способ подключения не поддерживает эту модель или операцию.");
        if (status == 402 || code is "insufficient_quota" or "billing_hard_limit_reached" or "subscription_sharing_usage_limit_exceeded")
            return new(AgentProviderError.Quota, "Достигнут лимит использования подключения.", when);
        if (status == 429 || code is "rate_limit_exceeded" or "rate_limit_error")
            return new(AgentProviderError.RateLimit, "Провайдер временно ограничил частоту запросов.", when);
        if (status is 401 or 403 || code is "invalid_grant" or "invalid_api_key" or "access_denied" or "invalid_refresh_token" or
            "token_expired" or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused" or "subscription_sharing_invalid_user")
            return new(AgentProviderError.Authentication, "Проверьте авторизацию и права подключения.");
        if (status is 408 or >= 500 || code is "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" or "server_error")
            return new(AgentProviderError.Unavailable, "Провайдер временно недоступен.");
        if (status is 400 or 404 or 422)
            return new(AgentProviderError.Capability, "Проверьте адрес, модель и поддерживаемые возможности провайдера.");
        return InvalidResponse("Провайдер вернул неожиданный ответ.");
    }

    internal static AgentProviderException InvalidResponse(string message) => new(AgentProviderError.InvalidResponse, message);
    internal static string? StringField(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    internal static JsonDocument Parse(string text)
    {
        try
        {
            return JsonDocument.Parse(text, StrictJson);
        }
        catch (JsonException) { throw InvalidResponse("Некорректный JSON в ответе провайдера."); }
    }
    internal static JsonDocument Parse(byte[] bytes)
    {
        try
        {
            return JsonDocument.Parse(bytes, StrictJson);
        }
        catch (JsonException) { throw InvalidResponse("Некорректный JSON в ответе провайдера."); }
    }

    internal static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    internal static async Task<byte[]> ReadBytesAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit)
            throw InvalidResponse("Ответ превысил допустимый размер.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var input = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + count > limit)
                    throw InvalidResponse("Ответ превысил допустимый размер.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        catch (IOException) { throw new AgentProviderException(AgentProviderError.Unavailable, "Соединение с провайдером прервалось."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentProviderException(AgentProviderError.Unavailable, "Истекло время ожидания ответа.");
        }
    }
}
