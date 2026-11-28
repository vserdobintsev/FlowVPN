using System.Text.Json.Nodes;

namespace FlowVPN;

internal static class DomainRuleChecks
{
    internal static async Task CheckReconnect(Action<bool, string> check)
    {
        var edited = new VpnProfile();
        string? active = null;
        bool available = true;
        int stops = 0;
        var starts = new List<VpnProfile>();
        var stopped = new TaskCompletionSource();
        Task Stop() { stops++; return stopped.Task; }
        var connection = new DomainEditConnection(edited, () => active, () => available, Stop,
            profile => { starts.Add(profile); return Task.CompletedTask; });

        check(!connection.CanRestart, "An idle tunnel offers a plain domain save");
        active = "another";
        await connection.Restart();
        check(!connection.CanRestart && stops == 0, "Saving another profile cannot stop the active tunnel");
        active = edited.Id;
        check(connection.CanRestart, "An active editable profile offers save with restart");
        active = null;
        await connection.Restart();
        check(stops == 0 && starts.Count == 0, "Losing the connection while editing leaves the tunnel stopped");

        active = edited.Id;
        Task restart = connection.Restart();
        check(stops == 1 && starts.Count == 0 && !restart.IsCompleted, "Restart waits for the active tunnel to stop");
        active = null;
        stopped.SetResult();
        await restart;
        check(starts.Count == 1 && ReferenceEquals(starts[0], edited), "Exactly the saved profile restarts after a successful stop");

        foreach (bool switchedProfile in new[] { true, false })
        {
            active = edited.Id;
            available = true;
            stopped = new();
            restart = connection.Restart();
            active = switchedProfile ? "another" : null;
            available = switchedProfile;
            stopped.SetResult();
            await restart;
            check(starts.Count == 1, switchedProfile ? "A different tunnel established during stop is preserved" : "Closing the window or removing the profile during stop cancels the restart");
        }
        active = edited.Id;
        available = true;
        stopped = new();
        restart = connection.Restart();
        stopped.SetException(new IOException("Synthetic stop failure"));
        bool failed = false;
        try { await restart; } catch (IOException) { failed = true; }
        check(failed && starts.Count == 1, "A failed stop propagates the error without starting a second tunnel");
    }

    public static void Run(Action<bool, string> check)
    {
        BaseDomainSelectionChecks.Run(check);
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
            try { BrokerPlanBuilder.ReadDomainRules(System.Text.Encoding.UTF8.GetBytes(bad), default); }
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
            Domains = DomainCoverage.Effective(profile.Domains, null).ToArray(),
            ProcessPatterns = profile.Apps.Select(app => app.Pattern).ToArray()
        }, new("test", "127.0.0.1"), 12346, control, new ProxyAccess());
        var config = Build();
        var users = config["inbounds"]![1]!["users"]!.AsArray();
        check(users.Count == 1 && users[0]!["password"]!.GetValue<string>().Length == 64, "Every generated manager inbound requires a cryptographically random session password");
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
}
