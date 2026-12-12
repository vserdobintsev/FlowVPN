using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace FlowVPN;

internal static class AgentRoutingStamp
{
    // The UI may edit a profile while the engine is connecting. Compare to its detached launch settings.
    internal static string From(Settings settings, VpnProfile profile) => Store.Hash(JsonSerializer.Serialize(new
    {
        profile.SourceId,
        profile.Mode,
        profile.Domains,
        processes = profile.Apps.Select(app => app.Pattern),
        settings.BaseRulesEnabled,
        categories = BaseDomainSelection.From(settings).Categories
    }));
}

internal sealed partial class FluentWindow
{
    static AgentToolSpec AgentTool(string name, string description, params string[] required)
    {
        var properties = required.ToDictionary(key => key, _ => new { type = "string", minLength = 1, maxLength = 253 });
        return new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties,
            required,
            additionalProperties = false
        }));
    }

    static readonly Lazy<AgentToolSpec[]> AgentTools = new(() =>
    [
        AgentTool("vpn_status", "FlowVPN API v1. Return engine health and active/selected profile IDs."),
        AgentTool("vpn_profiles", "List local profile IDs and names."),
        AgentTool("vpn_rules", "Read saved routing policy, names of applications and explicit domains. Compare saved settings to the running session.", "profile_id"),
        AgentTool("vpn_observations", "Find recent open connections for one executable filename or exact hostname in this profile. Report observed outbound, without IPs or full paths.", "profile_id", "query"),
        AgentTool("vpn_explain_app", "Explain saved routing for one detected application, with per-component selection, recent observed outbounds and pending profile changes. Use a preset_id from vpn_app_catalog.", "profile_id", "preset_id"),
        AgentTool("vpn_traffic", "Report measured session totals and available rate samples over the requested 1, 5 or 15 minutes.", "profile_id", "minutes"),
        AgentTool("vpn_base", "Report selected shared rule lists and local availability."),
        AgentTool("vpn_log_summary", "Count recent warnings and errors in this profile's local engine journal. Raw journal content stays on this computer.", "profile_id"),
        AgentTool("vpn_app_catalog", "List installed preset IDs and names available to the local profile editor."),
        AgentTool("vpn_add_domain", "Add one domain to the specified VPN profile. FlowVPN applies the user's permission settings. Automatic saving takes effect on the next connection.", "profile_id", "domain"),
        AgentTool("vpn_add_app", "Add one locally detected application by preset ID to a VPN profile, subject to the user's permission settings.", "profile_id", "preset_id")
    ]);

    sealed class AgentToolSession
    {
        internal readonly Dictionary<string, string> Receipts = new(StringComparer.Ordinal);
    }

    Task<string> InvokeAgentTool(AgentToolCall call, AgentToolSession session, AgentAccount account, ChatBinding binding, CancellationToken token)
    {
        if (DispatcherQueue.HasThreadAccess)
            return ExecuteAgentTool(call, session, account, binding, token);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                result.TrySetResult(await ExecuteAgentTool(call, session, account, binding, token));
            }
            catch (OperationCanceledException) { result.TrySetCanceled(token); }
            catch (Exception e) { result.TrySetException(e); }
        }))
            result.TrySetCanceled();
        return result.Task.WaitAsync(token);
    }

    async Task<string> ExecuteAgentTool(AgentToolCall call, AgentToolSession session, AgentAccount account, ChatBinding binding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AgentToolContextCurrent(account, binding))
            return """{"status":"unavailable"}""";
        var spec = AgentTools.Value.FirstOrDefault(t => t.Name == call.Name);
        if (spec == null || call.Arguments.Length > 4096)
            return """{"status":"invalid_tool"}""";
        using var doc = ParseAgentArguments(call.Arguments);
        if (doc == null)
            return """{"status":"invalid_arguments"}""";
        var args = doc.RootElement;
        var fields = spec.Parameters.GetProperty("required").EnumerateArray().Select(j => j.GetString()!).ToList();
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Count() != fields.Count ||
            fields.Any(k => !args.TryGetProperty(k, out var p) || p.ValueKind != JsonValueKind.String || p.GetString()!.Length is 0 or > 253))
            return """{"status":"invalid_arguments"}""";
        string Arg(string k) => args.GetProperty(k).GetString()!;
        VpnProfile? profile = fields.Contains("profile_id") ? settings.Profiles.FirstOrDefault(p => p.Id == Arg("profile_id")) : null;
        if (fields.Contains("profile_id") && profile == null)
            return await AgentReadResult(new
            {
                status = "profile_not_found"
            }, account, binding, call.Name, token);

        object result;
        switch (call.Name)
        {
            case "vpn_add_domain":
            case "vpn_add_app":
                return await ConfirmAgentEdit(profile!, call.Name == "vpn_add_domain" ? Arg("domain") : null,
                    call.Name == "vpn_add_app" ? Arg("preset_id") : null, session, account, binding, token);
            case "vpn_status":
                result = new
                {
                    apiVersion = 1,
                    engine.Running,
                    engine.Busy,
                    health = engine.Health.ToString(),
                    engine.ActiveProfileId,
                    selectedProfileId = settings.SelectedProfileId
                };
                break;
            case "vpn_profiles":
                result = new
                {
                    total = settings.Profiles.Count,
                    profiles = settings.Profiles.Take(100).Select(p => new { p.Id, p.Name })
                };
                break;
            case "vpn_rules":
                result = new
                {
                    profile!.Name,
                    profile.Mode,
                    domainCount = profile.Domains.Count,
                    domains = profile.Domains.Take(60),
                    apps = profile.Apps.Select(a => a.GroupName.Length == 0 ? a.Name : a.GroupName).Distinct().Take(80),
                    savedRulesDifferFromActive = engine.ActiveProfileId == profile.Id ? (bool?)(engine.AppliedRoutingStamp != AgentRoutingStamp.From(settings, profile)) : null
                };
                break;
            case "vpn_base":
                var categories = BaseDomainSelection.From(settings).Categories;
                result = new
                {
                    settings.BaseRulesEnabled,
                    categories,
                    ipFileAvailable = File.Exists(Path.Combine(Store.Rules, "ru-blocked.srs")),
                    domainFileAvailable = DomainRepository.HasSelection(categories)
                };
                break;
            case "vpn_traffic":
                if (!int.TryParse(Arg("minutes"), out int minutes) || minutes is not (1 or 5 or 15))
                    return """{"status":"invalid_range"}""";
                if (engine.WindowHidden && engine.ActiveProfileId == profile!.Id)
                {
                    var sessionToken = engine.SessionToken;
                    await engine.RefreshTrafficAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (sessionToken.IsCancellationRequested || !AgentToolContextCurrent(account, binding))
                        return """{"status":"unavailable"}""";
                }
                var traffic = engine.Traffic;
                if (engine.ActiveProfileId != profile!.Id || traffic == null)
                {
                    result = new
                    {
                        status = "no_current_sample"
                    };
                    break;
                }
                var now = TrafficNow;
                var points = Timeline.Window(traffic.SessionId, now.AddMinutes(-minutes), now);
                var rates = points.Where(p => p.Available).ToArray();
                long? totalsAge = traffic.HasTotals ? TrafficAge(traffic, totals: true) : null;
                result = new
                {
                    traffic.StartedAt,
                    traffic.SampledAt,
                    traffic.HasTotals,
                    traffic.UploadedTotal,
                    traffic.DownloadedTotal,
                    totalsAgeMilliseconds = totalsAge,
                    totalsFresh = totalsAge is >= 0 and <= 10_000,
                    totalsSampledAt = totalsAge is >= 0 && totalsAge < (now - DateTimeOffset.MinValue).TotalMilliseconds
                        ? (DateTimeOffset?)now.AddMilliseconds(-totalsAge.Value) : null,
                    requestedMinutes = minutes,
                    sampleCount = rates.Length,
                    firstSample = rates.Length == 0 ? (DateTimeOffset?)null : rates[0].At,
                    lastSample = rates.Length == 0 ? (DateTimeOffset?)null : rates[^1].At,
                    meanUploadedBytesPerSecond = rates.Length == 0 ? (double?)null : rates.Average(p => p.Uploaded),
                    meanDownloadedBytesPerSecond = rates.Length == 0 ? (double?)null : rates.Average(p => p.Downloaded)
                };
                break;
            case "vpn_observations":
                if (engine.ActiveProfileId != profile!.Id || engine.Snapshot is not { } snapshot)
                {
                    result = new
                    {
                        status = "no_current_snapshot"
                    };
                    break;
                }
                string query = Arg("query");
                var connections = snapshot.Connections.Where(c => string.Equals(c.Host, query, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(c.ProcessPath), query, StringComparison.OrdinalIgnoreCase)).ToList();
                result = new
                {
                    snapshot.CapturedAt,
                    matches = connections.Count,
                    outbounds = connections.GroupBy(c => c.Route).Select(g => new { route = g.Key, count = g.Count() })
                };
                break;
            case "vpn_explain_app":
                var app = detectedPresets.FirstOrDefault(p => p.Available && p.Id == Arg("preset_id"));
                if (app == null)
                {
                    result = new
                    {
                        status = "unknown_preset"
                    };
                    break;
                }
                var configured = profile!.Apps.Select(a => a.Pattern).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var processes = app.Components.Where(c => c.Available).Select(c => c.Executable).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var current = engine.ActiveProfileId == profile.Id ? engine.Snapshot : null;
                result = new
                {
                    profile.Name,
                    profile.Mode,
                    app = app.Definition.Name,
                    components = app.Rules.Select(r => new { r.Name, matchesPresetRule = configured.Contains(r.Pattern) }),
                    settings.BaseRulesEnabled,
                    explicitDomainCount = profile.Domains.Count,
                    changedSinceConnect = current == null ? (bool?)null : engine.AppliedRoutingStamp != AgentRoutingStamp.From(settings, profile),
                    observedAt = current?.CapturedAt,
                    observedRoutes = current?.Connections.Where(c => processes.Contains(c.ProcessPath))
                        .GroupBy(c => c.Route).Select(g => new { route = g.Key, count = g.Count() }),
                    note = "Preset membership compares exact component rules. Broader custom rules, destination rules and private addresses can change routing. Missing observations are inconclusive."
                };
                break;
            case "vpn_log_summary":
                var lines = Store.Tail(Path.Combine(Store.ProfileLogs(profile!.Id), "sing-box.log"), 150).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                result = new
                {
                    lines = lines.Length,
                    warnings = lines.Count(l => l.Contains("WARN", StringComparison.OrdinalIgnoreCase)),
                    errors = lines.Count(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                };
                break;
            case "vpn_app_catalog":
                detectedPresets = await DiscoverPresets(token);
                result = detectedPresets.Where(p => p.Available).Take(100).Select(p => new { p.Id, p.Definition.Name });
                break;
            default:
                return """{"status":"invalid_tool"}""";
        }
        return await AgentReadResult(result, account, binding, call.Name, token);
    }

    bool AgentToolContextCurrent(AgentAccount account, ChatBinding binding) =>
        !inTray && CanDispatchChat && settings.AgentEnabled && CurrentChatBinding == binding &&
        account.SameDestination(AgentAccounts.List(true).FirstOrDefault(a => a.Id == account.Id));

    static JsonDocument? ParseAgentArguments(string json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3, AllowDuplicateProperties = false });
        }
        catch (JsonException) { return null; }
    }

    async Task<string> AgentReadResult(object result, AgentAccount account, ChatBinding binding, string tool, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AgentToolContextCurrent(account, binding))
            return """{"status":"state_changed"}""";
        var snapshot = JsonSerializer.SerializeToElement(result);
        string json = snapshot.GetRawText();
        if (json.Length > 16000)
            return """{"status":"result_too_large"}""";
        if (CurrentAgentPermissions is AgentPermissionMode.Read or AgentPermissionMode.Full)
            return json;
        string title = tool switch
        {
            "vpn_status" => "Передать состояние VPN?",
            "vpn_profiles" => "Передать список профилей?",
            "vpn_rules" => "Передать правила профиля?",
            "vpn_traffic" => "Передать статистику трафика?",
            "vpn_observations" => "Передать сведения о соединениях?",
            "vpn_explain_app" => "Передать маршруты приложения?",
            "vpn_log_summary" => "Передать сводку журнала?",
            "vpn_base" => "Передать сведения о базе правил?",
            "vpn_app_catalog" => "Передать список приложений?",
            _ => "Передать результат проверки?"
        };
        var permission = await AskAgentPermission(title, account, "", JsonSerializer.Serialize(snapshot, AgentConsentFormat),
            "Передать", false, token);
        token.ThrowIfCancellationRequested();
        if (permission == AgentConsent.Unavailable)
            return """{"status":"confirmation_unavailable"}""";
        if (permission == AgentConsent.Deny)
            return """{"status":"denied_by_user"}""";
        return AgentToolContextCurrent(account, binding) ? json : """{"status":"state_changed"}""";
    }

    static readonly JsonSerializerOptions AgentConsentFormat = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };

    // Older receipts include the provider in the key. A retry can move to another
    // provider, but the rule still belongs to the same turn, chat and VPN profile.
    static bool SameAgentEdit(string key, string profileId, string? chatId, string? domain, string? presetId)
    {
        try
        {
            using var json = JsonDocument.Parse(key, new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            var root = json.RootElement;
            return root.GetProperty("Id").GetString() == profileId && root.GetProperty("chatId").GetString() == chatId &&
                string.Equals(root.GetProperty("domain").GetString(), domain, StringComparison.OrdinalIgnoreCase) &&
                root.GetProperty("presetId").GetString() == presetId;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    async Task<string> ConfirmAgentEdit(VpnProfile profile, string? domain, string? presetId, AgentToolSession session,
        AgentAccount account, ChatBinding binding, CancellationToken token)
    {
        var preset = presetId == null ? null : detectedPresets.FirstOrDefault(p => p.Id == presetId && p.Available);
        if (domain != null)
        {
            var parsed = DomainInput.Parse(domain);
            if (parsed.InvalidLines.Count != 0 || parsed.Domains.Count != 1)
                return """{"status":"invalid_domain"}""";
            domain = parsed.Domains[0];
        }
        else if (preset == null)
            return await AgentReadResult(new
            {
                status = "unavailable_app"
            }, account, binding, "vpn_add_app", token);
        string operation = JsonSerializer.Serialize(new
        {
            profile.Id,
            account = account.Id,
            account.BaseUrl,
            chatId = binding.Id,
            domain,
            presetId
        });
        bool IsSaved() => domain != null ? profile.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase) :
            preset!.Rules.All(rule => profile.Apps.Any(existing => existing.Pattern == rule.Pattern));
        const string saved = """{"status":"saved"}""";
        const string applied = """{"status":"saved_and_applied"}""";
        const string changed = """{"status":"state_changed"}""";
        bool active = engine.Running && !engine.Busy && engine.ActiveProfileId == profile.Id && !Entry.Preview;
        bool AppliedNow() => engine.Running && !engine.Busy && engine.ActiveProfileId == profile.Id &&
            engine.AppliedRoutingStamp == AgentRoutingStamp.From(settings, profile);
        if (session.Receipts.TryGetValue(operation, out var previous))
        {
            // A receipt prevents re-execution. The user may have undone the action since then.
            token.ThrowIfCancellationRequested();
            if (!AgentToolContextCurrent(account, binding) || !settings.Profiles.Contains(profile) || !IsSaved())
                return changed;
            return previous switch
            {
                saved => saved,
                applied when AppliedNow() => applied,
                _ => changed
            };
        }
        if (session.Receipts.Keys.Any(key => SameAgentEdit(key, profile.Id, binding.Id, domain, presetId)))
            return changed;
        string stamp = AgentRoutingStamp.From(settings, profile);
        var originalSession = engine.SessionToken;
        string change = domain != null ? "Добавить домен " + domain : "Добавить приложение «" + preset!.Definition.Name + "»";
        var result = CurrentAgentPermissions == AgentPermissionMode.Full ? AgentConsent.Allow :
            await AskAgentPermission("Изменить профиль «" + profile.Name + "»?", account, change, null, "Сохранить", active, token);
        token.ThrowIfCancellationRequested();
        if (result == AgentConsent.Unavailable)
            return """{"status":"confirmation_unavailable"}""";
        if (result == AgentConsent.Deny)
            return """{"status":"denied_by_user"}""";
        if (!AgentToolContextCurrent(account, binding) || !settings.Profiles.Contains(profile) || AgentRoutingStamp.From(settings, profile) != stamp)
            return """{"status":"state_changed"}""";
        if (IsSaved())
            return """{"status":"already_saved"}""";

        // The settings and the draft are separate atomic files. Record a conservative
        // outcome first: after a crash between commits a replay must never redo an edit
        // that the user might already have undone. Only a new turn can request it again.
        var consentMode = CurrentAgentPermissions;
        session.Receipts[operation] = changed;
        await PersistAgentReceipt(session, binding);
        token.ThrowIfCancellationRequested();
        if (CurrentAgentPermissions != consentMode || !AgentToolContextCurrent(account, binding) ||
            !settings.Profiles.Contains(profile) || AgentRoutingStamp.From(settings, profile) != stamp)
            return changed;

        if (domain != null)
            Store.SaveDomains(settings, profile, [.. profile.Domains, domain]);
        else
        {
            var original = profile.Apps;
            profile.Apps = [.. original.Select(a => a.Copy())];
            try
            {
                ApplicationGroups.Add(profile, preset!.Rules.Select(r => r.Copy()));
                Store.Save(settings);
            }
            catch { profile.Apps = original; throw; }
        }
        session.Receipts[operation] = saved;
        var reconnectStamp = active && result == AgentConsent.Apply ? AgentRoutingStamp.From(settings, profile) : null;
        BindProfile();
        if (engine.ActiveProfileId == profile.Id)
            Pending();
        await PersistAgentReceipt(session, binding);
        token.ThrowIfCancellationRequested();
        if (!AgentToolContextCurrent(account, binding) || !settings.Profiles.Contains(profile) || !IsSaved())
            return changed;
        if (reconnectStamp != null && !originalSession.IsCancellationRequested && !engine.Busy &&
            engine.ActiveProfileId == profile.Id && AgentRoutingStamp.From(settings, profile) == reconnectStamp)
        {
            await Connect(profile, reconnect: true);
            if (!AgentToolContextCurrent(account, binding) || !settings.Profiles.Contains(profile) || !IsSaved())
                return changed;
            if (AppliedNow())
            {
                session.Receipts[operation] = applied;
                await PersistAgentReceipt(session, binding);
                token.ThrowIfCancellationRequested();
                if (!AgentToolContextCurrent(account, binding) || !settings.Profiles.Contains(profile) || !IsSaved() || !AppliedNow())
                    return changed;
            }
        }
        return session.Receipts[operation];
    }
}
