namespace FlowVPN;

public enum BaseUpdateTiming
{
    AfterConnection, BeforeConnection, ApplicationStartup
}

internal sealed record BaseRefreshResult(string? RuleIdentity, bool Canceled = false, string? Error = null, bool MissingOnly = false);

// Accessed from the window dispatcher. The timer, settings page and Connect button
// share the same transfer. A category-only operation does not establish freshness.
internal sealed class BaseRefreshSchedule
{
    Task<BaseRefreshResult>? current;
    string? currentRequest;
    string? verifiedSelection;
    public Task<BaseRefreshResult>? Active => current is { IsCompleted: false } ? current : null;

    public Task<BaseRefreshResult> Run(string request, Func<Task<BaseRefreshResult>> work)
    {
        if (Active is { } active)
            return currentRequest == request ? active : RunAfter(active, request, work);
        currentRequest = request;
        return current = Track(work);
    }

    async Task<BaseRefreshResult> RunAfter(Task<BaseRefreshResult> predecessor, string request, Func<Task<BaseRefreshResult>> work)
    {
        await predecessor;
        return await Run(request, work);
    }

    async Task<BaseRefreshResult> Track(Func<Task<BaseRefreshResult>> work)
    {
        var result = await work();
        if (result.RuleIdentity != null && !result.MissingOnly)
            verifiedSelection = result.Canceled || result.Error != null ? null : result.RuleIdentity;
        return result;
    }

    public static bool Automatic(Settings settings) => settings.BaseRulesEnabled && settings.AutoUpdateRules;
    public static bool Fresh(DateTimeOffset checkedAt, DateTimeOffset now) =>
        checkedAt <= now && now - checkedAt < TimeSpan.FromHours(6);
    public static bool AfterConnection(Settings settings) => Automatic(settings) && settings.BaseUpdateTiming == BaseUpdateTiming.AfterConnection;
    public static bool OnStartup(Settings settings) => Automatic(settings) && settings.BaseUpdateTiming == BaseUpdateTiming.ApplicationStartup;

    public bool NeedsCheck(Settings settings, string selection, Func<bool> due) =>
        Automatic(settings) && settings.BaseUpdateTiming switch
        {
            BaseUpdateTiming.BeforeConnection => true,
            BaseUpdateTiming.ApplicationStartup => verifiedSelection != selection || due(),
            _ => false
        };
}
