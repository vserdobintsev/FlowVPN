using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

// All remote endpoints are served by a local message handler. Only the actual OAuth callback uses loopback.
internal static class AgentProviderChecks
{
    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }

    public static async Task Run()
    {
        await ChatTools();
        await ResponsesTools();
        await StreamFramingAndImages();
        await RequestBuffers();
        CheckConnectionPool();
        await ErrorsAndModels();
        await Login();
    }

    private static readonly Uri Example = new("https://provider.example/v1");
    private static readonly IReadOnlyList<AgentToolSpec> Tools = [
        new("summary", "Read summary", JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }))];

    private static string Event(object obj) => "data: " + JsonSerializer.Serialize(obj) + "\r\n\r\n";
    private static HttpResponseMessage Stream(string events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(events, Encoding.UTF8, "text/event-stream")
    };
    private static string Choice(object delta, string? finish = null) =>
        Event(new
        {
            choices = new[] { new { index = 0, delta, finish_reason = finish } }
        });
    private static HttpResponseMessage Json(object obj, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json")
        };
    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private static async Task<JsonDocument> Body(HttpRequestMessage request, CancellationToken ct) =>
        JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));

    private sealed class BytewiseStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    sealed class PendingUpload : MemoryStream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(data, cancellationToken);
        }
    }

    static async Task RequestBuffers()
    {
        var buffers = new AgentProviderClient.TurnBuffers(0);
        using var stream = new PendingUpload();
        using var first = buffers.Encode(new()
        {
            ["text"] = "first"
        });
        var writing = first.CopyToAsync(stream);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        first.Dispose();
        using var second = buffers.Encode(new()
        {
            ["text"] = "second"
        });
        stream.Resume.SetResult();
        await writing;
        Check(Encoding.UTF8.GetString(stream.ToArray()) == """{"text":"first"}""" &&
            await second.ReadAsStringAsync() == """{"text":"second"}""", "An early response cannot recycle a pending upload");
        second.Dispose();
        using var third = buffers.Encode(new()
        {
            ["x"] = 1
        });
        Check(await third.ReadAsStringAsync() == """{"x":1}""", "Reusing request storage drops the previous payload");
    }

    static void CheckConnectionPool()
    {
        int created = 0;
        SocketsHttpHandler Create()
        {
            created++;
            return new()
            {
                UseCookies = false,
                AllowAutoRedirect = false
            };
        }
        var pool = new AgentConnectionPool();
        var account = new AgentAccount("a", "custom", "A", "https://example.test", true, null, CredentialRevision: "v1");
        pool.Rent(account, default, Create).Dispose();
        pool.Rent(account, default, Create).Dispose();
        Check(created == 2, "System routes never retain sockets across operations");
        using var route = new CancellationTokenSource();
        var routed = account with
        {
            VpnProfileId = "profile"
        };
        using (var client = pool.Rent(routed, route.Token, Create))
            client.DefaultRequestHeaders.Add("X-Test", "header");
        using (var again = pool.Rent(routed, route.Token, Create))
            Check(created == 3 && !again.DefaultRequestHeaders.Contains("X-Test"), "One route reuses a handler without reusing headers");
        routed = routed with
        {
            CredentialRevision = "v2"
        };
        pool.Rent(routed, route.Token, Create).Dispose();
        routed = routed with
        {
            VpnProfileId = "other"
        };
        pool.Rent(routed, route.Token, Create).Dispose();
        route.Cancel();
        using var next = new CancellationTokenSource();
        pool.Rent(routed, next.Token, Create).Dispose();
        Check(created == 6, "Key rotation, route and session changes isolate connections");
        var held = pool.Rent(routed, next.Token, Create);
        pool.Clear();
        held.Dispose();
        pool.Rent(routed, next.Token, Create).Dispose();
        Check(created == 7, "Retired clients cannot repopulate the connection cache");
        pool.Clear();
    }

    private static async Task StreamFramingAndImages()
    {
        // Includes '+' and '/', padding, and a remainder across several Base64 segments.
        byte[] image = [.. Enumerable.Repeat((byte)0xfb, 6200)];
        const string text = "кавычки \"\", эмодзи 🌍 и перенос\n";
        foreach (bool responses in new[] { false, true })
            foreach (string newline in new[] { "\r", "\n", "\r\n" })
            {
                using var http = new HttpClient(new Fake(async (request, token) =>
                {
                    using var body = await Body(request, token);
                    var parts = body.RootElement.GetProperty(responses ? "input" : "messages")[0].GetProperty("content");
                    var url = parts[1].GetProperty("image_url");
                    string? value = responses ? url.GetString() : url.GetProperty("url").GetString();
                    Check(value == "data:image/png;base64," + Convert.ToBase64String(image) &&
                        parts[0].GetProperty("text").GetString() == text, "Encoded request preserves text and image bytes");
                    string first = responses ? Event(new
                    {
                        type = "response.output_text.delta",
                        delta = "ответ"
                    }) :
                        Choice(new
                        {
                            content = "ответ"
                        });
                    string last = responses ? Event(new
                    {
                        type = "response.completed",
                        response = new
                        {
                            status = "completed",
                            output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "ответ" } } } }
                        }
                    }) :
                        Choice(new
                        {
                        }, "stop");
                    byte[] bytes = Encoding.UTF8.GetBytes("\uFEFF" + (first + last).Replace("\r\n", newline));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BytewiseStream(bytes)) };
                }));
                int dispatches = 0;
                string answer = await AgentProviderClient.RunAsync(http, Example, "", false, "m", "",
                    [new("user", text, [new("image/png", image)])], [], (_, _) => throw new Exception(), _ => { }, default,
                    useResponses: responses, onFirstDispatch: () => dispatches++);
                Check(answer == "ответ" && dispatches == 1, "Fragmented UTF-8 BOM and SSE line boundaries preserve the first event");
            }
    }

    private static async Task ChatTools()
    {
        int round = 0, actions = 0;
        using var http = new HttpClient(new Fake(async (req, ct) =>
        {
            Check(req.RequestUri!.AbsoluteUri == "https://provider.example/v1/chat/completions" &&
                req.Headers.Authorization?.Parameter == "fake-key", "Chat Completions endpoint and credential");
            using var doc = await Body(req, ct);
            var messages = doc.RootElement.GetProperty("messages");
            if (round++ == 0)
            {
                var image = messages[1].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString();
                Check(messages[0].GetProperty("role").GetString() == "system" && image == "data:image/png;base64,AQID",
                    "Local image is inline and prompt is separate");
            }
            else
                Check(messages[messages.GetArrayLength() - 1].GetProperty("role").GetString() == "tool", "Tool replies are forwarded");
            if (round == 3)
                return Stream(Choice(new
                {
                    content = "готово"
                }) + Choice(new
                {
                }, "stop") + "data: [DONE]\n\n");
            return Stream(Choice(new
            {
                tool_calls = new[] { new { index = 0, id = "abc", type = "function", function = new { name = "summary", arguments = "{" } } }
            }) +
                Choice(new
                {
                    tool_calls = new[] { new { index = 0, function = new { arguments = "}" } } }
                }, "tool_calls") + "data: [DONE]\n\n");
        }));
        var shown = new StringBuilder();
        string answer = await AgentProviderClient.RunAsync(http, Example, "fake-key", false, "demo", "instructions",
            [new("user", "hi", [new("image/png", [1, 2, 3])])], Tools, (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Check(call == new AgentToolCall("abc", "summary", "{}"), "Deltas reassemble the complete action");
                actions++;
                return Task.FromResult("read-only");
            }, s => shown.Append(s), default);
        Check(round == 3 && actions == 1 && shown.ToString() == answer && answer == "готово", "Repeated call ID executes only once");

        using var truncated = new HttpClient(new Fake((req, ct) => Task.FromResult(Stream(
            Choice(new
            {
                tool_calls = new[] { new { index = 0, id = "x", function = new { name = "summary", arguments = "{}" } } }
            })))));
        await ExpectError(AgentProviderError.InvalidResponse, () => AgentProviderClient.RunAsync(truncated, Example, "", false, "x", "",
            [new("user", "x")], Tools, (_, _) => throw new Exception("A partial tool request executed"), _ => { }, default));
    }

    private static async Task ResponsesTools()
    {
        foreach (bool plan in new[] { false, true })
        {
            int round = 0;
            using var http = new HttpClient(new Fake(async (req, ct) =>
            {
                using var doc = await Body(req, ct);
                var root = doc.RootElement;
                Check(req.RequestUri!.LocalPath == "/v1/responses" && !root.GetProperty("store").GetBoolean() && root.GetProperty("stream").GetBoolean(),
                    "Stateless Responses request");
                string? type = root.GetProperty("tools")[0].GetProperty("type").GetString();
                Check(type == (plan ? "namespace" : "function"), "Plan adapter namespaces its tools");
                if (round++ == 0)
                {
                    object[] output =
                    [
                        new { type = "reasoning", encrypted_content = "fake", summary = Array.Empty<object>() },
                        new { type = "function_call", id = "fc1", call_id = "c1", name = "summary", arguments = "{}" }
                    ];
                    return Stream(Event(new
                    {
                        type = "response.completed",
                        response = new
                        {
                            status = "completed",
                            output
                        }
                    }));
                }
                var input = root.GetProperty("input");
                Check(input[1].GetProperty("type").GetString() == "reasoning" && input[3].GetProperty("call_id").GetString() == "c1",
                    "Stateless continuation preserves reasoning, tool call and correlated result");
                object[] message = [new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "yes" } } }];
                return Stream(Event(new
                {
                    type = "response.output_text.delta",
                    delta = "yes"
                }) +
                    Event(new
                    {
                        type = "response.completed",
                        response = new
                        {
                            status = "completed",
                            output = message
                        }
                    }));
            }));
            string output = await AgentProviderClient.RunAsync(http, plan ? AgentProviderClient.ChatGptBase : Example, "token", plan,
                "test", "", [new("user", "test")], Tools, (_, _) => Task.FromResult("result"), _ => { }, default, useResponses: true);
            Check(output == "yes" && round == 2, "Responses adapter completes tool round trip");
        }
    }

    private static async Task ErrorsAndModels()
    {
        using var models = new HttpClient(new Fake((req, ct) => Task.FromResult(Json(new
        {
            models = new[] {
            new { visibility = "hide", slug = "private" }, new { visibility = "list", slug = "first" }, new { visibility = "list", slug = "first" } }
        }))));
        var choices = await AgentProviderClient.ListModelsAsync(models, AgentProviderClient.ChatGptBase, "token", true, default);
        Check(choices.SequenceEqual(new[] { "first" }), "Account-specific model order, visibility and deduplication");
        try
        {
            await AgentProviderClient.ListModelsAsync(models, Example, "never-send", true, default);
            throw new Exception("ChatGPT token sent to another origin");
        }
        catch (ArgumentException) { }
        using var quota = new HttpClient(new Fake((req, ct) => Task.FromResult(
            Json(new
            {
                error = new
                {
                    code = "subscription_sharing_usage_limit_exceeded"
                }
            }, HttpStatusCode.TooManyRequests))));
        var e = await ExpectError(AgentProviderError.Quota, () => AgentProviderClient.ListModelsAsync(quota, Example, "", false, default));
        Check(e.RetryAt is null, "Unknown quota reset is preserved");
        using var limited = new HttpClient(new Fake((req, ct) =>
        {
            var res = Json(new
            {
            }, HttpStatusCode.TooManyRequests);
            res.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(res);
        }));
        e = await ExpectError(AgentProviderError.RateLimit, () => AgentProviderClient.ListModelsAsync(limited, Example, "", false, default));
        Check(e.RetryAt > DateTimeOffset.UtcNow, "Rate limiting preserves Retry-After");
        using var oversized = new HttpClient(new Fake((req, ct) => Task.FromResult(Stream("data: " + new string('a', 2 * 1024 * 1024 + 1)))));
        await ExpectError(AgentProviderError.InvalidResponse, () => AgentProviderClient.RunAsync(oversized, Example, "", false,
            "m", "", [new("user", "x")], [], (_, _) => throw new Exception(), _ => { }, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await AgentProviderClient.RunAsync(models, Example, "", false, "m", "", [new("user", "x")], [], (_, _) => throw new Exception(), _ => { }, cancelled.Token);
            throw new Exception("Cancelled turn was sent");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<AgentProviderException> ExpectError(AgentProviderError kind, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (AgentProviderException ex) when (ex.Kind == kind) { return ex; }
        throw new InvalidOperationException("Expected provider failure " + kind);
    }

    private static Dictionary<string, string> Query(string encoded) => encoded.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]), StringComparer.Ordinal);

    private static async Task Login()
    {
        const string issuer = "https://auth.openai.com", client = "oaiapp_test";
        using var rsa = RSA.Create(2048);
        var pub = rsa.ExportParameters(false);
        var keys = JsonSerializer.SerializeToElement(new
        {
            keys = new[] { new { alg = "RS256", use = "sig", kid = "key", kty = "RSA",
            n = ChatGptSessionClient.Base64(pub.Modulus!), e = ChatGptSessionClient.Base64(pub.Exponent!) } }
        });
        string Sign(string nonce, string audience = client, string iss = issuer, long? expiration = null)
        {
            string header = ChatGptSessionClient.Base64(JsonSerializer.SerializeToUtf8Bytes(new
            {
                alg = "RS256",
                kid = "key"
            }));
            string payload = ChatGptSessionClient.Base64(JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss,
                aud = audience,
                nonce,
                exp = expiration ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300,
                sub = "fake-sub"
            }));
            string message = header + "." + payload;
            return message + "." + ChatGptSessionClient.Base64(rsa.SignData(Encoding.ASCII.GetBytes(message), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        foreach (var invalid in new[] { Sign("wrong"), Sign("expected", "other-client"), Sign("expected", iss: "https://other.example"),
            Sign("expected", expiration: 0), Sign("expected").Split('.')[0] + ".Zm9v.YmFy" })
            await ExpectError(AgentProviderError.Authentication, () => Task.FromResult(ChatGptSessionClient.VerifyIdToken(invalid, keys, client, "expected")));

        Dictionary<string, string>? authorize = null;
        string? previousRefresh = null;
        bool revoked = false;
        using var http = new HttpClient(new Fake(async (req, ct) =>
        {
            Check(req.RequestUri!.Host == "auth.openai.com", "OAuth endpoints use the official issuer");
            switch (req.RequestUri.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    return Json(new
                    {
                        issuer,
                        authorization_endpoint = issuer + "/authorize",
                        token_endpoint = issuer + "/token",
                        jwks_uri = issuer + "/keys",
                        revocation_endpoint = issuer + "/revoke"
                    });
                case "/keys":
                    return Json(keys);
                case "/token":
                    var form = Query(await req.Content!.ReadAsStringAsync(ct));
                    Check(form["client_id"] == client && form["resource"] == "https://api.openai.com/v1" && !form.ContainsKey("client_secret"), "Public client exchange");
                    if (form["grant_type"] == "refresh_token")
                    {
                        previousRefresh = form["refresh_token"];
                        return Json(new
                        {
                            access_token = "token2",
                            refresh_token = "rotated",
                            token_type = "Bearer",
                            expires_in = 1800
                        });
                    }
                    string verifier = form["code_verifier"];
                    Check(authorize!["code_challenge"] == ChatGptSessionClient.Base64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) &&
                        authorize["redirect_uri"] == form["redirect_uri"] && form["code"] == "local-fixture", "PKCE, code and exact redirect verified");
                    return Json(new
                    {
                        access_token = "token1",
                        refresh_token = "first",
                        id_token = Sign(authorize["nonce"]),
                        scope = "openid chatgpt.tokens.use.direct",
                        token_type = "Bearer",
                        expires_in = 3600
                    });
                case "/revoke":
                    var revocation = Query(await req.Content!.ReadAsStringAsync(ct));
                    revoked = revocation["token"] == "rotated" && revocation["token_type_hint"] == "refresh_token";
                    return new HttpResponseMessage(HttpStatusCode.OK);
                default:
                    throw new Exception("Unexpected OAuth destination");
            }
        }));
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        Task? callback = null;
        async Task ReturnCode(string url, string state)
        {
            using var invalid = await browser.GetAsync(url + "?state=unrelated&code=ignored&client_id=x");
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Foreign state ignored by loopback receiver");
            using var valid = await browser.GetAsync(url + "?state=" + Uri.EscapeDataString(state) + "&code=local-fixture&client_id=" + client);
            valid.EnsureSuccessStatusCode();
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var session = await ChatGptSessionClient.SignInAsync(http, "urn:uuid:" + Guid.NewGuid(), uri =>
        {
            authorize = Query(uri.Query);
            Check(authorize["client_id"] == "dynamic_agent_client" && authorize["code_challenge_method"] == "S256", "Dynamic registration and S256");
            callback = ReturnCode(authorize["redirect_uri"], authorize["state"]);
            return Task.CompletedTask;
        }, limit.Token);
        await callback!;
        Check(session.CanUsePlan && session.Subject == "fake-sub" && ChatGptSession.Parse(session.Serialize()) == session && !session.ToString().Contains("token1"),
            "Verified plan permission and protected-store round trip");
        var renewed = await ChatGptSessionClient.RefreshAsync(http, session, default);
        Check(previousRefresh == "first" && renewed.RefreshToken == "rotated" && renewed.CanUsePlan && renewed.AccessToken == "token2", "Refresh token rotation");
        await ChatGptSessionClient.RevokeAsync(http, renewed, default);
        Check(revoked, "Revocation uses current refresh token");
    }
}
