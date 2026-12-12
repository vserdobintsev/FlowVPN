namespace FlowVPN;

// Runs only in the unelevated UI. The broker receives rule values, never cache paths.
internal static class BrokerPlanBuilder
{
    public static async Task<BrokerPlan> Create(Settings settings, VpnProfile profile, CancellationToken token = default, BrokerLocalTransport? transport = null)
    {
        token.ThrowIfCancellationRequested();
        var source = settings.Sources.FirstOrDefault(s => s.Id == profile.SourceId)
            ?? throw new InvalidOperationException("Выберите подключение.");
        string? required = ModuleTransport.RequiredModule(source);
        if (required != transport?.ModuleId)
            throw new InvalidOperationException("Для проверки этого подключения требуется запущенный модуль Outline. Установите модуль и подключите профиль.");
        var plan = new BrokerPlan
        {
            Kind = source.Kind,
            ConnectionJson = source.ConnectionJson,
            LocalTransport = transport,
            Mode = profile.Mode,
            ProcessPatterns = [.. profile.Apps.Select(a => a.Pattern).Distinct(StringComparer.Ordinal)],
            BaseEnabled = settings.BaseRulesEnabled
        };
        // Capture editable values before yielding; a profile can be edited while rules are prepared.
        var categories = plan.BaseEnabled ? BaseDomainSelection.From(settings).Categories : Array.Empty<string>();
        string[] domains = [.. profile.Domains];
        return await Task.Run(() => PrepareRules(plan, categories, domains, token), token).ConfigureAwait(false);
    }

    static async Task<BrokerPlan> PrepareRules(BrokerPlan plan, IReadOnlyList<string> categories, string[] domains, CancellationToken token)
    {
        DomainCoverage? coverage = null;
        if (plan.BaseEnabled)
        {
            byte[] binary = await GeoIpPublication.ReadForPlan(token).ConfigureAwait(false);
            plan.IpCidrs = await GeoIpRules.Prepare(binary, token).ConfigureAwait(false);

            if (categories.Count > 0)
            {
                var data = DomainRepository.ReadForPlan(Store.Rules, categories, token);
                (plan.BaseDomains, coverage) = ReadDomainRules(data, token);
            }
        }
        plan.Domains = [.. DomainCoverage.Effective(domains, coverage, token)];
        token.ThrowIfCancellationRequested();
        return plan;
    }

    internal static (BrokerDomainRules, DomainCoverage) ReadDomainRules(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var rules = PreparedDomainRules.Read(data, token);
        var result = new BrokerDomainRules
        {
            Domain = [.. rules.Exact],
            Suffix = [.. rules.Suffix],
            Keyword = [.. rules.Keywords],
            Regex = [.. rules.Expressions]
        };
        return (result, new DomainCoverage(rules.Suffix, result.Keyword, rules.Exact.Count + rules.Expressions.Count));
    }
    internal static async Task<byte[]> ReadBounded(string path, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
        if (stream.Length is <= 0 || stream.Length > limit)
            throw new InvalidDataException("Локальная база пуста или превышает допустимый размер.");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Локальная база изменилась во время чтения. Повторите подключение.");
        return bytes;
    }
}
