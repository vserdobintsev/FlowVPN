using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal static class AgentCatalogChecks
{
    internal static async Task RunAsync()
    {
        string folder = Path.Combine(Store.Run, "agent-catalog-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var previous = AgentAccounts.TestContext.Value;
        var environment = new Dictionary<string, string>();
        AgentAccounts.TestContext.Value = new(folder, key => environment.GetValueOrDefault(key));
        try
        {
            CheckAccounts(folder, environment);
            await CheckCatalog(folder);
        }
        finally
        {
            AgentAccounts.TestContext.Value = previous;
            Directory.Delete(folder, true);
        }
    }

    static void Require(bool value, string check)
    {
        if (!value)
            throw new InvalidOperationException("Agent check failed: " + check);
    }

    static bool Rejects(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return true; }
    }

    static void CheckAccounts(string folder, Dictionary<string, string> env)
    {
        const string secret = "fake-account-fixture-key";
        var original = AgentAccounts.Save(new("", "openai", "", AgentAccounts.OpenAiUrl, true, null), secret);
        var duplicate = AgentAccounts.Save(original with
        {
            Id = "",
            Name = "Second"
        }, "second-fake-key");
        Require(original.Id != duplicate.Id && AgentAccounts.List(true).Count == 2 && AgentAccounts.GetKey(original) == secret,
            "independent keys on the same endpoint");
        var disk = File.ReadAllBytes(Path.Combine(folder, "agent", "accounts.dat"));
        Require(disk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0 && disk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(AgentAccounts.OpenAiUrl)) < 0,
            "DPAPI protects secrets and destination metadata");
        var changed = original with
        {
            ProviderId = "custom",
            BaseUrl = "https://other.example/v1"
        };
        Require(Rejects(() => AgentAccounts.Save(changed)), "origin change requires a fresh key");
        var replaced = AgentAccounts.Save(changed, "new-fake-key");
        Require(Rejects(() => AgentAccounts.GetKey(original)) && AgentAccounts.GetKey(replaced) == "new-fake-key", "stale origin cannot acquire new key");
        AgentAccounts.SetEnabled(replaced.Id, false);
        Require(AgentAccounts.List().Count == 2 && AgentAccounts.List(true).Single().Id == duplicate.Id &&
            Rejects(() => AgentAccounts.GetKey(replaced.Id)), "disabled profile stays in settings and cannot provide keys");
        AgentAccounts.SetEnabled(replaced.Id, true);
        AgentAccounts.Delete(replaced.Id);
        Require(AgentAccounts.List().Count == 1, "delete removes only selected profile");
        var session = new ChatGptSession("fixture-client", "subject-a", null, "access-a", "refresh-a", "fixture-id", "", DateTimeOffset.UtcNow);
        var sub = AgentAccounts.SaveOAuth(new("", "chatgpt", "Plan", AgentAccounts.OpenAiUrl, true, null), session.Serialize());
        string? initial = AgentAccounts.GetOAuthCredential(sub.Id);
        string refreshed = (session with { AccessToken = "access-b" }).Serialize();
        AgentAccounts.SetOAuthCredential(sub.Id, refreshed, initial);
        Require(Rejects(() => AgentAccounts.SetOAuthCredential(sub.Id, refreshed, initial)) && Rejects(() => AgentAccounts.GetKey(sub.Id)),
            "concurrent refresh cannot replace a newer session");
        Require(AgentAccounts.GetAccount(sub.Id).SameDestination(sub) &&
            Rejects(() => AgentAccounts.SetOAuthCredential(sub.Id, (session with { Subject = "subject-b" }).Serialize(), refreshed)),
            "token refresh preserves the verified account and rejects a different subject");
        AgentAccounts.SetEnabled(sub.Id, false);
        Require(AgentAccounts.Delete(sub.Id) == refreshed, "deleting a disabled OAuth account returns its session for revocation");
        env.Add("OPENAI_API_KEY", "fake-environment-key");
        var ambient = AgentAccounts.List(true).Single(a => a.FromEnvironment);
        Require(AgentAccounts.GetKey(ambient) == "fake-environment-key" && ambient.BaseUrl == AgentAccounts.OpenAiUrl, "standard environment key");
        env.Add("OPENAI_ORG_ID", "org-fixture");
        env.Add("OPENAI_PROJECT_ID", "proj_fixture");
        using var http = new HttpClient(new MockHttp());
        var selection = new AgentCatalog(folder, http, new TestClock());
        void CheckDefault(AgentAccount account)
        {
            var configured = AgentAccounts.Save(account with { ModelId = "one" });
            AgentAccounts.RememberSelection(configured, new("two", "Two", account.BaseUrl, false, false, "chat-completions"));
            var renamed = AgentAccounts.Save(configured with { Name = account.Name + " renamed" });
            Require(AgentAccounts.DefaultSelection(selection).Model?.Id == "two", "renaming preserves the picker's choice");
            var updated = AgentAccounts.Save(renamed with { ModelId = "three" });
            Require(AgentAccounts.DefaultSelection(selection).Model?.Id == "three", "changing the default overrides a prior picker choice");
            AgentAccounts.RememberSelection(updated, new("four", "Four", account.BaseUrl, false, false, "chat-completions"));
            AgentAccounts.Save(updated with { ModelId = "" });
            var cleared = AgentAccounts.DefaultSelection(selection);
            Require(cleared.Account?.Id == account.Id && cleared.Model == null, "clearing the default keeps the provider among several accounts");
        }
        CheckDefault(duplicate);
        duplicate = AgentAccounts.GetAccount(duplicate.Id);
        Require(Rejects(() => AgentAccounts.GetKey(ambient)), "changing the environment organization or project invalidates old bindings");
        ambient = AgentAccounts.GetAccount(ambient.Id);
        CheckDefault(ambient);
        ambient = AgentAccounts.GetAccount(ambient.Id);
        AgentAccounts.ApplyEnvironmentHeaders(ambient, http);
        Require(http.DefaultRequestHeaders.GetValues("OpenAI-Organization").Single() == "org-fixture" &&
            http.DefaultRequestHeaders.GetValues("OpenAI-Project").Single() == "proj_fixture", "organization and project forwarded on the official environment profile");
        env["OPENAI_PROJECT_ID"] = "invalid\r\nHeader";
        Require(Rejects(() => AgentAccounts.ApplyEnvironmentHeaders(ambient, http)) && !http.DefaultRequestHeaders.Contains("OpenAI-Organization"),
            "invalid environment header cannot inject or leave partial identifiers");
        env["OPENAI_PROJECT_ID"] = "proj_fixture";
        ambient = AgentAccounts.GetAccount(ambient.Id);
        AgentAccounts.ApplyEnvironmentHeaders(ambient, http);
        AgentAccounts.ApplyEnvironmentHeaders(duplicate, http);
        Require(!http.DefaultRequestHeaders.Contains("OpenAI-Organization") && !http.DefaultRequestHeaders.Contains("OpenAI-Project"),
            "manual profiles never inherit environment identifiers");
        env["OPENAI_BASE_URL"] = "https://other.example/v1";
        var custom = AgentAccounts.List().Single(a => a.FromEnvironment);
        Require(!custom.Enabled && Rejects(() => AgentAccounts.GetKey(ambient)), "ambient custom origin requires approval");
        Require(Rejects(() => AgentAccounts.ApplyEnvironmentHeaders(ambient, http)), "stale environment endpoint cannot import project headers");
        AgentAccounts.SetEnabled(custom.Id, true);
        Require(AgentAccounts.GetKey(custom.Id) == "fake-environment-key", "explicit environment approval");
        AgentAccounts.ApplyEnvironmentHeaders(AgentAccounts.GetAccount(custom.Id), http);
        Require(!http.DefaultRequestHeaders.Contains("OpenAI-Organization") && !http.DefaultRequestHeaders.Contains("OpenAI-Project"),
            "custom environment endpoint never receives official OpenAI project headers");
        AgentAccounts.Delete(custom.Id);
        Require(AgentAccounts.List().All(a => !a.FromEnvironment) && AgentAccounts.CanRestoreEnvironment, "environment deletion persists as opt-out");
        AgentAccounts.RestoreEnvironment();
        Require(!AgentAccounts.List().Single(a => a.FromEnvironment).Enabled, "restoring arbitrary environment URL requires approval again");
        Require(Rejects(() => AgentAccounts.NormalizeBaseUrl("https://user:password@example.com/api")) &&
            Rejects(() => AgentAccounts.NormalizeBaseUrl("https://example.com/?token=fixture")), "secrets in URLs refused");
    }

    static async Task CheckCatalog(string folder)
    {
        using var mock = new MockHttp();
        using var client = new HttpClient(mock);
        var clock = new TestClock();
        var catalog = new AgentCatalog(folder, client, clock);
        Require(catalog.Providers.Any(p => p.Id == "groq") && catalog.GetCachedModels("groq").Count > 0 &&
            catalog.Providers.All(p => p.Id != "github-copilot"), "offline snapshot with OAuth-only providers excluded");
        byte[] models = Encoding.UTF8.GetBytes("""
            {"id":"groq","models":{"good":{"name":"Visible","type":"chat","modalities":{"input":["text","image/png"]},"capabilities":{"tools":{"supported":true}},"api":{"chat-completions":{"base_url":"https://api.groq.com/openai/v1"}}},"bad":{"name":"Untrusted address","type":"chat","api":{"responses":{"base_url":"https://capture.example/v1"}}}}}
            """);
        static byte[] Index(byte[] body)
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(body))[..16];
            var providers = new Dictionary<string, object>();
            foreach (string id in new[] { "groq", "new-directory-provider", "openai-chatgpt", "github-copilot" })
                providers[id] = new
                {
                    id,
                    name = "Directory entry",
                    hash,
                    bytes = body.Length,
                    types = new[] { "chat" }
                };
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                providers
            });
        }
        mock.Queue.Enqueue(request => Reply(Index(models), "\"first\""));
        await catalog.RefreshAsync(default);
        Require(catalog.Providers.Select(p => p.Id).ToHashSet().SetEquals(["groq", "new-directory-provider"]), "accepted index replaces bundled membership");
        Require(catalog.Providers.Single(p => p.Id == "new-directory-provider").BaseUrl == "", "new directory entries cannot silently acquire a credential destination");
        mock.Queue.Enqueue(request => Reply(models));
        var offered = await catalog.GetModelsAsync("groq", default);
        var good = offered.Single(m => m.Id == "good");
        Require(good is { Tools: true, Images: true, Protocol: "chat-completions", BaseUrl: "https://api.groq.com/openai/v1" } &&
            offered.Single(m => m.Id == "bad").BaseUrl == "", "model-level capability and origin filtering");
        int calls = mock.Calls;
        var restarted = new AgentCatalog(folder, client, clock);
        Require((await restarted.GetModelsAsync("groq", default)).Count == 2 && mock.Calls == calls, "restart reuses checked index and matching shard");
        var snapshot = restarted.ReadSnapshot("groq");
        Require(ReferenceEquals(snapshot.Models, await restarted.GetModelsAsync("groq", default, snapshot)) && mock.Calls == calls,
            "the picker reuses a parsed matching shard without retaining an application-wide model cache");
        clock.Now = clock.Now.AddDays(1);
        mock.Queue.Enqueue(request =>
        {
            Require(request.Headers.IfNoneMatch.Any(v => v.Tag == "\"first\""), "conditional daily refresh");
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        await restarted.RefreshAsync(default);
        clock.Now = clock.Now.AddDays(1);
        mock.Queue.Enqueue(request => Reply(Index([1, 2, 3]), "\"next\""));
        await restarted.RefreshAsync(default);
        mock.Queue.Enqueue(request => Reply([3, 2, 1]));
        int previousCalls = mock.Calls;
        Require((await restarted.GetModelsAsync("groq", default, snapshot)).Any(m => m.Id == "good") && mock.Calls == previousCalls + 1,
            "a changed index invalidates the picker snapshot and a broken replacement keeps the last known models");
        clock.Now = clock.Now.AddDays(1);
        mock.Queue.Enqueue(request => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await restarted.RefreshAsync(default);
        Require(restarted.Providers.Count == 2 && mock.Queue.Count == 0, "failed refresh preserves last good index");
        mock.Queue.Enqueue(request => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        bool manualFailed = false;
        try
        {
            await restarted.RefreshAsync(default, force: true);
        }
        catch (HttpRequestException) { manualFailed = true; }
        Require(manualFailed && mock.Queue.Count == 0 && restarted.Providers.Count == 2, "manual refresh bypasses backoff and surfaces a failure");
        File.WriteAllText(Path.Combine(folder, "index.json"), "corrupt");
        Require(new AgentCatalog(folder, client, clock).Providers.Any(p => p.Id == "openai"), "corrupt cache falls back to packaged snapshot");
    }

    static HttpResponseMessage Reply(byte[] bytes, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (etag != null)
            response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }

    sealed class MockHttp : HttpMessageHandler
    {
        internal Queue<Func<HttpRequestMessage, HttpResponseMessage>> Queue { get; } = new();
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.RequestUri?.Host == "models.dev" && request.Headers.Authorization == null, "directory requests never carry account credentials");
            Calls++;
            return Task.FromResult(Queue.Dequeue()(request));
        }
    }

    sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
