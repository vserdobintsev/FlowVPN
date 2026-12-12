#if FLOWVPN_AGENT_DEV
using System.Net;
using System.Text.Json;

namespace FlowVPN;

internal static class AgentLabChecks
{
    internal static async Task Run()
    {
        using var fixture = new AgentLabTransport();
        using var http = new HttpClient(fixture, disposeHandler: false);
        var primary = new Uri(AgentLabFixtures.Primary);
        var spare = new Uri(AgentLabFixtures.Secondary);
        IReadOnlyList<AgentToolSpec> tools = [new("vpn_add_domain", "Fixture tool", JsonSerializer.SerializeToElement(new { type = "object" }))];
        IReadOnlyList<AgentInputMessage> text = [new("user", "hello")];
        int calls = 0;
        Task<string> Execute(AgentToolCall call, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var args = JsonDocument.Parse(call.Arguments);
            Check(call.Name == "vpn_add_domain" && args.RootElement.GetProperty("profile_id").GetString() == AgentLabFixtures.PrimaryProfile &&
                args.RootElement.GetProperty("domain").GetString()!.EndsWith(".example", StringComparison.Ordinal), "Tool asks the real host for a test-only edit");
            calls++;
            return Task.FromResult("""{"status":"denied_by_user"}""");
        }
        Task<string> Turn(bool responses = false, IReadOnlyList<AgentInputMessage>? input = null, CancellationToken token = default,
            Action<string>? receive = null, bool other = false) =>
            AgentProviderClient.RunAsync(http, other ? spare : primary, other ? AgentLabFixtures.SecondaryKey : AgentLabFixtures.PrimaryKey,
                false, AgentLabFixtures.Model, "", input ?? text, tools, Execute, receive ?? (_ => { }), token, responses);

        foreach (var (url, key) in new[] { (primary, AgentLabFixtures.PrimaryKey), (spare, AgentLabFixtures.SecondaryKey) })
        {
            var models = await AgentProviderClient.ListModelsAsync(http, url, key, false, default);
            Check(models.SequenceEqual(new[] { AgentLabFixtures.Model, AgentLabFixtures.TextModel }), "Both providers support account model discovery");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, "https://unexpected.example/v1/models"))
        using (var rejected = await http.SendAsync(request))
            Check(rejected.StatusCode == HttpStatusCode.Forbidden, "Unrecognized hosts never reach a network transport");
        await Expect(AgentProviderError.Authentication, () => AgentProviderClient.ListModelsAsync(http, spare, AgentLabFixtures.PrimaryKey, false, default));

        foreach (bool responses in new[] { false, true })
        {
            fixture.Select(AgentLabScenario.Slow);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await Turn(responses, token: cancel.Token, receive: _ => cancel.Cancel());
                throw new InvalidOperationException("Stop did not interrupt the streaming reply");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

            fixture.Select(AgentLabScenario.RateLimit);
            var rate = await Expect(AgentProviderError.RateLimit, () => Turn(responses));
            Check(rate.RetryAt is not null, "Rate limit advertises retry time");
            Check((await Turn(responses)).Contains("Основное"), "Retry uses the original connection");
            fixture.Select(AgentLabScenario.Quota);
            var quota = await Expect(AgentProviderError.Quota, () => Turn(responses));
            Check(quota.RetryAt == null && (await Turn(responses, other: true)).Contains("Резервное"), "Quota supports switching to second account");

            fixture.Select(AgentLabScenario.Disconnect);
            int fragments = 0;
            await Expect(AgentProviderError.Unavailable, () => Turn(responses, receive: _ => fragments++));
            Check(fragments > 0 && (await Turn(responses)).Contains("завершён"), "Partial reply followed by a clean retry");
            fixture.Select(AgentLabScenario.Tool);
            string denied = await Turn(responses);
            Check(denied.Contains("отменили"), "Denied receipt determines final answer");
            fixture.Select(AgentLabScenario.Attachments);
            IReadOnlyList<AgentInputMessage> attachments = [new("user", """{"message":"hello","attachedTextFiles":[{"name":"demo","content":"sample"}]}""",
                [new AgentImage("image/png", [1])])];
            string seen = await Turn(responses, attachments);
            Check(seen.Contains("файлов: 1") && seen.Contains("Изображений: 1"), "Attachment scenario reads both input modalities");
        }
        Check(calls == 2, "Exactly one host tool call in each protocol");
    }

    private static async Task<AgentProviderException> Expect(AgentProviderError kind, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (AgentProviderException ex) when (ex.Kind == kind) { return ex; }
        throw new InvalidOperationException("Expected fixture error " + kind);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }
}
#endif
