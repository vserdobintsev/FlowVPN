namespace FlowVPN;

internal static class BaseRulePreparationChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var calls = new List<string>();
        Task Ip(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add("ip");
            return Task.CompletedTask;
        }
        Task Domains(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add("domains");
            return Task.CompletedTask;
        }
        foreach (var scenario in new[] { (false, true, true, ""), (true, false, false, ""), (true, true, false, "ip"), (true, false, true, "domains"), (true, true, true, "ip,domains") })
        {
            calls.Clear();
            await BaseRulePreparation.Prepare(scenario.Item1, scenario.Item2, scenario.Item3, Ip, Domains, default);
            check(string.Join(',', calls) == scenario.Item4, "Connection prepares only missing enabled base components: " + scenario);
        }
        calls.Clear();
        bool rejected = false;
        try
        {
            await BaseRulePreparation.Prepare(true, true, true, _ => throw new HttpRequestException("offline"), Domains, default);
        }
        catch (InvalidOperationException error) { rejected = error.InnerException is HttpRequestException && error.Message.Contains("VPN не запущен"); }
        check(rejected && calls.Count == 0, "Failed base preparation stops connection and does not silently disable rules");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool canceled = false;
        try
        {
            await BaseRulePreparation.Prepare(true, true, true, Ip, Domains, cancellation.Token);
        }
        catch (OperationCanceledException) { canceled = true; }
        check(canceled && calls.Count == 0, "Canceled preparation does not download or convert cancellation to a network error");
        await CheckSchedule(check);
    }

    static async Task CheckSchedule(Action<bool, string> check)
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<Settings>("{}")!;
        var now = DateTimeOffset.UnixEpoch;
        check(BaseRefreshSchedule.Fresh(now, now) && BaseRefreshSchedule.Fresh(now.AddHours(-6).AddTicks(1), now) &&
            !BaseRefreshSchedule.Fresh(now.AddHours(-6), now) && !BaseRefreshSchedule.Fresh(now.AddMinutes(1), now),
            "All rule caches expire at six hours and reject freshness timestamps from a clock in the future");
        var schedule = new BaseRefreshSchedule();
        check(BaseRefreshSchedule.AfterConnection(settings) && !schedule.NeedsCheck(settings, "a", () => true),
            "Existing settings connect immediately and check for updates in the background");
        settings.BaseUpdateTiming = BaseUpdateTiming.ApplicationStartup;
        check(BaseRefreshSchedule.OnStartup(settings) && schedule.NeedsCheck(settings, "a", () => false),
            "Startup verifies source revisions once even when disk metadata is fresh");
        var pending = new TaskCompletionSource<BaseRefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = schedule.Run("refresh", () => pending.Task);
        var connect = schedule.Run("refresh", () => throw new InvalidOperationException("Duplicate refresh"));
        check(ReferenceEquals(startup, connect) && !connect.IsCompleted, "Connecting joins the active startup transfer");
        bool applied = false;
        var selectionChange = schedule.Run("new selection", () =>
        {
            applied = true;
            return Task.FromResult(new BaseRefreshResult(null));
        });
        check(!applied && !selectionChange.IsCompleted, "Changing category waits for a conflicting full refresh");
        pending.SetResult(new("a"));
        await connect;
        await selectionChange;
        check(applied, "The queued category is applied after the shared transfer");
        check(schedule.Active == null && !schedule.NeedsCheck(settings, "a", () => false) &&
            schedule.NeedsCheck(settings, "a", () => true) && schedule.NeedsCheck(settings, "b", () => false),
            "Verified startup rules are reused only for the current selection and freshness interval");
        await schedule.Run("refresh", () => Task.FromResult(new BaseRefreshResult("a", Error: "offline")));
        check(schedule.NeedsCheck(settings, "a", () => false), "A failed update cannot satisfy the next connection");
        await schedule.Run("refresh", () => Task.FromResult(new BaseRefreshResult(null)));
        check(schedule.NeedsCheck(settings, "a", () => false), "A catalog-only operation cannot satisfy connection checks");
        await schedule.Run("missing", () => Task.FromResult(new BaseRefreshResult("a", MissingOnly: true)));
        check(schedule.NeedsCheck(settings, "a", () => false), "Preparing missing files does not mark existing components as checked upstream");
        await schedule.Run("refresh", () => Task.FromResult(new BaseRefreshResult("a", Canceled: true)));
        check(schedule.NeedsCheck(settings, "a", () => false), "Canceling does not mark the base as verified");
        await schedule.Run("refresh", () => Task.FromResult(new BaseRefreshResult("a")));
        settings.BaseUpdateTiming = BaseUpdateTiming.BeforeConnection;
        check(schedule.NeedsCheck(settings, "a", () => false) && !BaseRefreshSchedule.AfterConnection(settings),
            "Before-connection mode checks again even after a successful refresh");
        foreach (var timing in Enum.GetValues<BaseUpdateTiming>())
        {
            settings.BaseUpdateTiming = timing;
            settings.AutoUpdateRules = false;
            check(!schedule.NeedsCheck(settings, "a", () => true) && !BaseRefreshSchedule.OnStartup(settings) &&
                !BaseRefreshSchedule.AfterConnection(settings), "Manual mode suppresses all scheduled refreshes: " + timing);
            settings.AutoUpdateRules = true;
            settings.BaseRulesEnabled = false;
            check(!schedule.NeedsCheck(settings, "a", () => true) && !BaseRefreshSchedule.OnStartup(settings) &&
                !BaseRefreshSchedule.AfterConnection(settings), "Disabled base never initiates automatic downloads: " + timing);
            settings.BaseRulesEnabled = true;
        }
    }
}
