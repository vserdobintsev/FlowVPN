#if FLOWVPN_AGENT_DEV
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal enum AgentLabScenario
{
    Reply, Slow, RateLimit, Quota, Disconnect, Tool, Attachments
}

internal sealed record AgentLabOption(AgentLabScenario Value, string Title, string Prompt)
{
    public override string ToString() => Title;
}

internal static class AgentLabFixtures
{
    internal const string Primary = "https://primary.flowvpn-agent.invalid/v1";
    internal const string Secondary = "https://reserve.flowvpn-agent.invalid/v1";
    internal const string Model = "flowvpn-lab";
    internal const string TextModel = "flowvpn-lab-text";
    internal const string PrimaryProfile = "00000000000000000000f10a1ab00001";
    internal const string SecondaryProfile = "00000000000000000000f10a1ab00002";
    internal const string PrimaryKey = "fixture-primary-no-service";
    internal const string SecondaryKey = "fixture-reserve-no-service";
}

// In-process HTTP boundary. This handler has no inner transport, DNS, sockets or fallback.
internal sealed class AgentLabTransport : HttpMessageHandler
{
    internal static readonly IReadOnlyList<AgentLabOption> Scenarios = Array.AsReadOnly(new AgentLabOption[]
    {
        new(AgentLabScenario.Reply, "Обычный ответ", "Покажи короткий ответ."),
        new(AgentLabScenario.Slow, "Медленный ответ", "Дай мне время проверить остановку и очередь."),
        new(AgentLabScenario.RateLimit, "429 · частота запросов", "Проверь повтор после ограничения частоты."),
        new(AgentLabScenario.Quota, "429 · исчерпан лимит", "Проверь переход на резервное подключение."),
        new(AgentLabScenario.Disconnect, "Обрыв в середине ответа", "Проверь восстановление после обрыва."),
        new(AgentLabScenario.Tool, "Подтверждение действия", "Предложи добавить тестовый домен в лабораторный профиль."),
        new(AgentLabScenario.Attachments, "Текст и изображение", "Какие вложения пришли в последнем сообщении?")
    });
    private readonly object gate = new();
    private AgentLabScenario scenario;
    private bool armed = true;
    private string domain = NewDomain();
    internal AgentLabScenario Selected
    {
        get
        {
            lock (gate)
                return scenario;
        }
    }
    internal void Select(AgentLabScenario value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value));
        lock (gate)
        {
            scenario = value;
            armed = true;
            domain = NewDomain();
        }
    }
    private static string NewDomain() => "demo-" + Guid.NewGuid().ToString("N")[..10] + ".example";
    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Uri? target = request.RequestUri;
        if (target is not { IsAbsoluteUri: true } || target.Scheme != "https" || !target.IsDefaultPort ||
            target.UserInfo.Length > 0 || target.Query.Length > 0 || target.Fragment.Length > 0 ||
            target.Host is not ("primary.flowvpn-agent.invalid" or "reserve.flowvpn-agent.invalid"))
            return Json(new
            {
                error = new
                {
                    code = "lab_destination_unavailable"
                }
            }, HttpStatusCode.Forbidden);
        bool primary = target.Host == "primary.flowvpn-agent.invalid";
        if (request.Headers.Authorization?.Scheme != "Bearer" ||
            request.Headers.Authorization.Parameter != (primary ? AgentLabFixtures.PrimaryKey : AgentLabFixtures.SecondaryKey))
            return Json(new
            {
                error = new
                {
                    code = "invalid_api_key"
                }
            }, HttpStatusCode.Unauthorized);
        if (request.Method == HttpMethod.Get && target.AbsolutePath == "/v1/models")
            return Json(new
            {
                data = new[] { new { id = AgentLabFixtures.Model }, new { id = AgentLabFixtures.TextModel } }
            });
        bool responses = target.AbsolutePath == "/v1/responses";
        if (request.Method != HttpMethod.Post || !responses && target.AbsolutePath != "/v1/chat/completions" || request.Content == null)
            return Json(new
            {
                error = new
                {
                    code = "not_found"
                }
            }, HttpStatusCode.NotFound);
        using var doc = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        string? model = Field(root, "model");
        if (model is not (AgentLabFixtures.Model or AgentLabFixtures.TextModel))
            return Json(new
            {
                error = new
                {
                    code = "model_not_found"
                }
            }, HttpStatusCode.NotFound);
        var input = root.GetProperty(responses ? "input" : "messages");
        var instruction = responses ? Field(root, "instructions") : Field(input[0], "content");
        if (instruction?.StartsWith(FluentWindow.ConversationMetadataTask, StringComparison.Ordinal) == true)
            return MetadataReply(responses);
        var last = input[input.GetArrayLength() - 1];
        bool receipt = Field(last, "role") == "tool" || Field(last, "type") == "function_call_output";
        if (receipt)
            return Reply(responses, [Receipt(Field(last, responses ? "output" : "content"))]);

        AgentLabScenario selected;
        bool first;
        string currentDomain;
        lock (gate)
        {
            selected = scenario;
            first = armed;
            armed = false;
            currentDomain = domain;
        }
        if (first && selected is AgentLabScenario.RateLimit or AgentLabScenario.Quota)
        {
            bool rate = selected == AgentLabScenario.RateLimit;
            var rejected = Json(new
            {
                error = new
                {
                    code = rate ? "rate_limit_exceeded" : "insufficient_quota"
                }
            }, HttpStatusCode.TooManyRequests);
            if (rate)
                rejected.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return rejected;
        }
        if (selected == AgentLabScenario.Disconnect && first)
            return Reply(responses, ["Начало ответа получено. ", "Сейчас соединение прервётся…"], delay: 400, disconnect: true);
        if (selected == AgentLabScenario.Tool)
        {
            bool enabled = model == AgentLabFixtures.Model && root.TryGetProperty("tools", out var tools) && tools.EnumerateArray().Any(HasDomainTool);
            return enabled ? CallTool(responses, currentDomain) :
                Reply(responses, ["Выберите модель flowvpn-lab и включите «Модель поддерживает действия в FlowVPN»."]);
        }
        var (text, images) = Contents(last);
        if (images > 0 && model == AgentLabFixtures.TextModel)
            return Json(new
            {
                error = new
                {
                    code = "unsupported_input"
                }
            }, HttpStatusCode.BadRequest);
        if (selected == AgentLabScenario.Attachments)
        {
            int attachments = 0;
            if (text.StartsWith('{'))
            {
                try
                {
                    using var content = JsonDocument.Parse(text);
                    if (content.RootElement.TryGetProperty("attachedTextFiles", out var files) && files.ValueKind == JsonValueKind.Array)
                        attachments = files.GetArrayLength();
                }
                catch (JsonException) { }
            }
            return Reply(responses, [$"В последнем сообщении текстовых файлов: {attachments}. ", $"Изображений: {images}."]);
        }
        if (selected == AgentLabScenario.Slow)
            return Reply(responses, ["Начинаю отвечать. ", "Пока приходит текст, ", "можно изменить очередь ", "или нажать «Стоп». ",
                "Этот ответ ", "передаётся ", "по частям. ", "Последняя часть получена."], delay: 1100);
        string connection = primary ? "Основное" : "Резервное";
        return Reply(responses, [$"«{connection}» приняло сообщение. ", "Ответ завершён."]);
    }

    private static bool HasDomainTool(JsonElement tool)
    {
        if (Field(tool, "name") == "vpn_add_domain")
            return true;
        if (tool.TryGetProperty("function", out var f) && Field(f, "name") == "vpn_add_domain")
            return true;
        return tool.TryGetProperty("tools", out var nested) && nested.EnumerateArray().Any(HasDomainTool);
    }

    private static (string Text, int Images) Contents(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String)
            return (content.GetString() ?? "", 0);
        int count = 0;
        var text = new StringBuilder();
        foreach (var piece in content.EnumerateArray())
        {
            if (Field(piece, "type") is "image_url" or "input_image")
                count++;
            else
                text.Append(Field(piece, "text"));
        }
        return (text.ToString(), count);
    }

    private static string? Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Receipt(string? json)
    {
        using var receipt = JsonDocument.Parse(json ?? "{}");
        return Field(receipt.RootElement, "status") switch
        {
            "saved" => "FlowVPN подтвердил сохранение домена в тестовом профиле.",
            "denied_by_user" => "Вы отменили изменение. Домен не добавлен.",
            "already_saved" => "Этот домен уже есть в тестовом профиле. Кнопка «Пример» подготовит новый домен.",
            _ => "FlowVPN не подтвердил изменение тестового профиля."
        };
    }

    internal static HttpResponseMessage MetadataReply(bool responses) =>
        Reply(responses, ["""{"title":"Проверка маршрутов","icon":"network"}"""]);

    private static HttpResponseMessage CallTool(bool responses, string currentDomain)
    {
        string id = "lab-" + Guid.NewGuid().ToString("N");
        string args = JsonSerializer.Serialize(new
        {
            profile_id = AgentLabFixtures.PrimaryProfile,
            domain = currentDomain
        });
        string frame = responses ? Event(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new[]
            { new { type = "function_call", call_id = id, name = "vpn_add_domain", arguments = args } }
            }
        }) :
            Choice(new
            {
                tool_calls = new[] { new { index = 0, id, type = "function", function = new { name = "vpn_add_domain", arguments = args } } }
            }, "tool_calls");
        return Frames([frame, "data: [DONE]\n\n"], 0, false);
    }

    private static HttpResponseMessage Reply(bool responses, string[] pieces, int delay = 90, bool disconnect = false)
    {
        var frames = pieces.Select(s => responses ? Event(new { type = "response.output_text.delta", delta = s }) : Choice(new { content = s })).ToList();
        if (!disconnect)
        {
            object[] output = [new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = string.Concat(pieces) } } }];
            frames.Add(responses ? Event(new
            {
                type = "response.completed",
                response = new
                {
                    status = "completed",
                    output
                }
            })
                : Choice(new
                {
                }, "stop") + "data: [DONE]\n\n");
        }
        return Frames(frames, delay, disconnect);
    }

    private static string Event(object o) => "data: " + JsonSerializer.Serialize(o) + "\n\n";
    private static string Choice(object delta, string? finish = null) =>
        Event(new
        {
            choices = new[] { new { index = 0, delta, finish_reason = finish } }
        });
    private static HttpResponseMessage Frames(IReadOnlyList<string> frames, int delay, bool disconnect)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new LabStream(frames, delay, disconnect)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    private sealed class LabStream(IReadOnlyList<string> frames, int delay, bool disconnect) : Stream
    {
        private int index;
        private ReadOnlyMemory<byte> pending;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override void Flush()
        {
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.Length == 0)
                return 0;
            if (pending.IsEmpty)
            {
                if (index == frames.Count)
                {
                    if (disconnect)
                        throw new IOException("Разрыв тестового потока.");
                    return 0;
                }
                if (index > 0 && delay > 0)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                pending = Encoding.UTF8.GetBytes(frames[index++]);
            }
            int count = Math.Min(pending.Length, buffer.Length);
            pending[..count].CopyTo(buffer);
            pending = pending[count..];
            return count;
        }
    }
}
#endif
