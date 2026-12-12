using System.Text.Json;

namespace FlowVPN;

// Runs only in the unelevated UI. The broker receives rule values, never cache paths.
internal static class BrokerPlanBuilder
{
    const int MaxTerms = BrokerConfig.MaxRules;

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
        token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => p.Name is not ("version" or "rules")) ||
            !root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Некорректная локальная доменная база. Обновите её.");
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var suffix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keywords = new HashSet<string>(StringComparer.Ordinal);
        var expressions = new HashSet<string>(StringComparer.Ordinal);
        Span<int> seen = stackalloc int[4];
        seen.Clear();
        int reservationBudget = MaxTerms;
        foreach (var rule in rules.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (rule.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Некорректный формат доменного правила.");
            foreach (var field in rule.EnumerateObject())
            {
                var (target, kind) = field.Name switch
                {
                    "domain" => (exact, DomainTermKind.Exact),
                    "domain_suffix" => (suffix, DomainTermKind.Suffix),
                    "domain_keyword" => (keywords, DomainTermKind.Keyword),
                    "domain_regex" => (expressions, DomainTermKind.Regex),
                    _ => throw new InvalidDataException("Неподдерживаемые правила в локальной доменной базе.")
                };
                if (field.Value.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Некорректный формат доменного правила.");
                int length = field.Value.GetArrayLength();
                if (length > MaxTerms - seen[(int)kind])
                    throw new InvalidDataException("База превышает допустимое число правил.");
                // Preserve the per-kind input limits even for split arrays and duplicate values.
                // Bound eager allocation across all four sets by the broker's combined output limit.
                if (length > 0 && length <= reservationBudget && seen[(int)kind] == 0)
                {
                    token.ThrowIfCancellationRequested();
                    target.EnsureCapacity(length);
                    reservationBudget -= length;
                }
                seen[(int)kind] += length;
                foreach (var item in field.Value.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 4096 } value)
                        throw new InvalidDataException("Некорректное значение в локальной базе.");
                    target.Add(kind is DomainTermKind.Exact or DomainTermKind.Suffix ? DomainCoverage.Normalize(value) : value);
                }
            }
        }
        if (exact.Count + suffix.Count + keywords.Count + expressions.Count == 0)
            throw new InvalidDataException("Пустая доменная база.");
        var result = new BrokerDomainRules { Domain = [.. exact], Suffix = [.. suffix], Keyword = [.. keywords], Regex = [.. expressions] };
        return (result, new DomainCoverage(suffix, result.Keyword, exact.Count + expressions.Count));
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
