namespace FlowVPN;

internal static class BaseRulePreparation
{
    internal static async Task<bool> ValidSavedRules(BaseDomainSelection selection, CancellationToken token)
    {
        try
        {
            GeoIpPublication.Recover(token);
            return RuleRepository.Metadata() is { } metadata && await RuleRepository.ValidCache(metadata, token).ConfigureAwait(false)
                && await DomainRepository.ValidSavedSelection(Store.Rules, selection.Categories, token).ConfigureAwait(false);
        }
        catch (Exception error) when (DomainRepository.CacheError(error)) { return false; }
    }

    public static async Task Ensure(Settings settings, CancellationToken token, IProgress<TransferProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (!settings.BaseRulesEnabled)
            return;
        var categories = BaseDomainSelection.From(settings).Categories;
        if (Missing(categories) == (false, false))
            return;
        using var client = BoundedHttp.Client(TimeSpan.FromSeconds(45));
        await EnsureMissing(client, categories, token, progress);
    }

    internal static (bool Ip, bool Domains) Missing(IReadOnlyCollection<string> categories) =>
        (!File.Exists(Path.Combine(Store.Rules, "ru-blocked.srs")), categories.Count > 0 && !File.Exists(DomainRepository.RulePath(categories)));

    internal static Task EnsureMissing(HttpClient client, IReadOnlyCollection<string> categories, CancellationToken token, IProgress<TransferProgress>? progress)
    {
        var missing = Missing(categories);
        return Prepare(true, missing.Ip, missing.Domains,
            async cancellation => { await RuleRepository.Update(client, cancellation, progress); },
            async cancellation => { await DomainRepository.Update(client, categories, cancellation, progress); }, token);
    }

    internal static async Task Prepare(bool enabled, bool missingIp, bool missingDomains,
        Func<CancellationToken, Task> prepareIp, Func<CancellationToken, Task> prepareDomains, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!enabled)
            return;
        try
        {
            if (missingIp)
                await prepareIp(token);
            if (missingDomains)
                await prepareDomains(token);
        }
        catch (DownloadInterruptedException) { throw; }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("Сервер общей базы не ответил вовремя. Повторите подключение для продолжения загрузки.", error);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException)
        {
            throw new InvalidOperationException("Не удалось подготовить общую базу для подключения. Проверьте интернет и повторите попытку или обновите базу в настройках. VPN не запущен.", error);
        }
    }
}
