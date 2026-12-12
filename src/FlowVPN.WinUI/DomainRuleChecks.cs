using System.Text.Json.Nodes;

namespace FlowVPN;

internal static class DomainRuleChecks
{
    internal static async Task CheckReconnect(Action<bool, string> check)
    {
        var edited = new VpnProfile();
        string? active = null;
        bool available = true;
        using var editedSession = new CancellationTokenSource();
        var restarts = new List<VpnProfile>();
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new DomainEditConnection(edited, () => active, () => available && !editedSession.IsCancellationRequested,
            profile => { restarts.Add(profile); return response.Task; });

        check(!connection.CanRestart, "An idle tunnel offers a plain domain save");
        active = "another";
        await connection.Restart();
        check(!connection.CanRestart && restarts.Count == 0, "Saving another profile cannot restart the active tunnel");
        active = edited.Id;
        check(connection.CanRestart, "An active editable profile offers save with restart");
        active = null;
        await connection.Restart();
        check(restarts.Count == 0, "Losing the connection while editing leaves the tunnel stopped");

        active = edited.Id;
        Task restart = connection.Restart();
        check(restarts.Count == 1 && ReferenceEquals(restarts[0], edited) && !restart.IsCompleted,
            "The domain editor asks once to reapply exactly the saved profile and waits for the result");
        response.SetResult();
        await restart;
        available = false;
        await connection.Restart();
        check(restarts.Count == 1, "The editor cannot restart a busy connection or a removed profile");
        available = true;
        response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        restart = connection.Restart();
        response.SetException(new IOException("Synthetic restart failure"));
        bool failed = false;
        try
        {
            await restart;
        }
        catch (IOException) { failed = true; }
        check(failed && restarts.Count == 2, "A restart error reaches the editor without a fallback new connection");
        editedSession.Cancel();
        await connection.Restart();
        check(!connection.CanRestart && restarts.Count == 2, "Closing and reopening the same profile invalidates an older editor's restart");
    }

    public static void Run(Action<bool, string> check)
    {
        BaseDomainSelectionChecks.Run(check);
        CheckPreparedRules(check);
        var (rules, index) = BrokerPlanBuilder.ReadDomainRules("""{"version":3,"rules":[{"domain":["ONLY.example"],"domain_suffix":["A.Example."],"domain_keyword":["xKey"],"domain_regex":["^r$"]},{"domain_suffix":["a.example"]}]}"""u8.ToArray(), default);
        check(rules.Suffix.SequenceEqual(["a.example"]) && rules.Domain.SequenceEqual(["only.example"]) &&
            rules.Keyword.SequenceEqual(["xKey"]) && rules.Regex.SequenceEqual(["^r$"]) && index.Count == 4 &&
            index.Match("sub.a.example") == "a.example" && index.Match("xkey.example") != null && index.Match("only.example") == null,
            "The broker plan and editor agree on normalized suffix, exact, keyword and regex rules");
        foreach (string bad in new[] { """{"extra":[],"rules":[{"domain":["a.example"]}]}""",
            """{"rules":[{"domain":[],"domain":["a.example"]}]}""", """{"rules":[{"port":[80]}]}""",
            """{"rules":[{"domain_suffix":["invalid..example"]}]}""", """{"rules":[{"domain_regex":[null]}]}""",
            """{"rules":[{"domain_keyword":[]}]}""" })
        {
            bool refused = false;
            try
            {
                BrokerPlanBuilder.ReadDomainRules(System.Text.Encoding.UTF8.GetBytes(bad), default);
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException) { refused = true; }
            check(refused, "The broker plan rejects malformed or unsupported domain rules");
        }
        var coverage = new DomainCoverage(["example.com", "пример.рф"]);
        var cached = DomainCoverage.FromUtf8("""{"rules":[{"domain":["only.example","ONLY.example"],"domain_suffix":["Example.org"],"domain_keyword":["needle"],"domain_regex":["^rx$"]}]}"""u8.ToArray());
        check(cached.Count == 4 && cached.Match("sub.example.org") == "example.org" && cached.Match("myneedle.example") == "keyword:needle" &&
            cached.Match("only.example") == null && cached.Match("rx") == null, "Reading the UTF-8 cache preserves counts, keywords and suffix-only coverage");
        check(coverage.Match("www.EXAMPLE.com.") == "example.com" && coverage.Match("notexample.com") == null, "Base lookup is case-insensitive and respects domain label boundaries");
        check(coverage.Match("sub.xn--e1afmkfd.xn--p1ai") != null, "Base matching supports IDN and subdomains");
        string[] saved = ["example.com", "www.example.com", "unique.net", "UNIQUE.net", "sub.unique.net"];
        check(DomainCoverage.Effective(saved, coverage).SequenceEqual(new[] { "unique.net" }), "Active base and parent-domain duplicates are removed from generated routing");
        check(DomainCoverage.Effective(saved, null).SequenceEqual(new[] { "example.com", "unique.net" }), "Disabled base restores additional rules without modifying saved domains");
        check(saved.Length == 5, "Deduplication leaves profile data intact until the user deletes rows");
        bool invalid = false;
        try
        {
            DomainRepository.CategoryId("../secrets");
        }
        catch (InvalidDataException) { invalid = true; }
        check(invalid, "Category IDs cannot escape the rules directory");
        var source = Importers.Outline("ss://YWVzLTEyOC1nY206dGVzdA==@127.0.0.1:12345");
        var profile = new VpnProfile { SourceId = source.Id, Domains = ["example.com", "example.com", "sub.example.com"] };
        using var control = new CoreControl(12346);
        JsonObject Build() => BrokerConfig.Build(new BrokerPlan
        {
            Kind = source.Kind,
            ConnectionJson = source.ConnectionJson,
            Mode = profile.Mode,
            Domains = [.. DomainCoverage.Effective(profile.Domains, null)],
            ProcessPatterns = [.. profile.Apps.Select(app => app.Pattern)]
        }, new("test", "127.0.0.1"), 12346, control, new ProxyAccess());
        var config = Build();
        var users = config["inbounds"]![1]!["users"]!.AsArray();
        check(users.Count == 2 && users.All(u => u!["password"]!.GetValue<string>().Length == 64) &&
            users[0]!["password"]!.ToString() != users[1]!["password"]!.ToString(), "Manager and agent SOCKS credentials are distinct and session-bound");
        var agentDns = config["route"]!["rules"]![0]!;
        check(agentDns["auth_user"]![0]!.ToString() == ProxyAccess.AgentUser && agentDns["server"]!.ToString() == "dns-vpn",
            "Agent DNS uses the tunnel without changing resolution for existing manager clients");
        var routeDomains = config["route"]!["rules"]!.AsArray().OfType<JsonObject>().Single(r => r["domain_suffix"] != null)["domain_suffix"]!.AsArray();
        check(routeDomains.Count == 1 && routeDomains[0]!.ToString() == "example.com", "The actual sing-box config contains no duplicate or covered profile domains");
        profile.Mode = "exclude";
        profile.Apps.Add(AppRule.File(@"D:\Example\app.exe"));
        var excluded = Build();
        var dnsRules = excluded["dns"]!["rules"]!.AsArray();
        check(dnsRules[0]?["domain_suffix"] != null && dnsRules[0]?["server"]?.ToString() == "dns-vpn" && dnsRules[1]?["server"]?.ToString() == "dns-direct", "Explicit VPN domains have DNS priority over app exclusions, matching traffic routing priority");
        check(StartupIntegration.Command(@"E:\Тест User\FlowVPN.exe", @"E:\Data\", true).Contains("--startup") && !StartupIntegration.Command("app.exe", "data", false).Contains("--connect-selected"), "Startup registration never requests automatic VPN connection");
        check(StartupIntegration.Quote("a\"b\\") == "\"a\\\"b\\\\\"", "Windows startup argument quoting preserves quotes and trailing backslashes");
    }

    static void CheckPreparedRules(Action<bool, string> check)
    {
        byte[] payload = """
            {"r\u0075les":[
              {"domain_suffix":[],"domain":["ONLY.example"],"domain_keyword":["TaG","tag"],"domain_regex":["^rx$"]},
              {"domain_suf\u0066ix":["пример.рф","example.org"],"domain":["only.example"],"domain_keyword":["ag"]},
              {"domain_suffix":["XN--E1AFMKFD.XN--P1AI."],"domain_regex":["^rx$"]}
            ],"version":3}
            """u8.ToArray();
        var (plan, index) = BrokerPlanBuilder.ReadDomainRules(payload, default);
        var cached = DomainCoverage.FromUtf8(payload);
        check(cached.Count == 7 && index.Count == cached.Count && plan.Keyword.SequenceEqual(["TaG", "tag", "ag"]) &&
            plan.Suffix.SequenceEqual(["xn--e1afmkfd.xn--p1ai", "example.org"]) &&
            cached.Match("sub.пример.рф") == "xn--e1afmkfd.xn--p1ai" && cached.Match("ag.tag.example") == "keyword:TaG" &&
            cached.Match("only.example") == null && cached.Match("rx") == null,
            "Editor and broker share escaped keys, split rule deduplication, IDN and first-keyword precedence");
        var transient = DomainCoverage.FromUtf8("""{"rules":[{"domain":["a.example"],"domain_regex":["^test$"]}]}"""u8.ToArray());
        check(cached.EstimatedCacheBytes > transient.EstimatedCacheBytes && transient.EstimatedCacheBytes == 0,
            "The cache charges retained suffixes and keywords but not transient exact hosts or regular expressions");
        foreach (string text in new[]
        {
            """{"rules":[{"domain":["a.org"],"dom\u0061in":["b.org"]}]}""",
            """{"rules":[],"r\u0075les":[{"domain":["a.org"]}]}""",
            """{"version":3,"rules":[{"domain":["a.org"]}],"version":3}""",
            """{"rules":[{"domain":["a.org"],"unknown":[] }]}""",
            """{"rules":[{"domain":["a.org"],"domain_regex":null}]}""",
            """{"rules":[{"domain":["a.org"],"domain_keyword":[""]}]}""",
            """{"rules":[{"domain_keyword":["ab\u0000cd"]}]}""",
            """{"rules":[{"domain_suffix":["a.org"]}]} []""",
            """{"rules":[{"domain_suffix":["a.org"]}""",
            """{"rules":[{"domain_suffix":[[[[[[[["a.org"]]]]]]]]}]}"""
        })
        {
            bool rejected = false;
            try
            {
                DomainCoverage.FromUtf8(System.Text.Encoding.UTF8.GetBytes(text));
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException) { rejected = true; }
            check(rejected, "The editor rejects ambiguous, malformed and unsupported prepared rules");
        }
        bool cancelled = false;
        try
        {
            DomainCoverage.FromUtf8(payload, new CancellationToken(true));
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "A cancelled rule read never returns a partial index");
    }
}
