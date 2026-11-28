using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlowVPN;

// Runs only in the unelevated UI. The broker receives rule values, never cache paths.
internal static class BrokerPlanBuilder
{
    const int MaxSourceBytes = 32 * 1024 * 1024;
    const int MaxTerms = 2_000_000;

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
            ProcessPatterns = profile.Apps.Select(a => a.Pattern).Distinct(StringComparer.Ordinal).ToArray(),
            BaseEnabled = settings.BaseRulesEnabled
        };
        // Capture editable values before yielding; a profile can be edited while rules are prepared.
        var categories = plan.BaseEnabled ? BaseDomainSelection.From(settings).Categories : Array.Empty<string>();
        string[] domains = profile.Domains.ToArray();
        return await Task.Run(() => PrepareRules(plan, categories, domains, token), token).ConfigureAwait(false);
    }

    static async Task<BrokerPlan> PrepareRules(BrokerPlan plan, IReadOnlyList<string> categories, string[] domains, CancellationToken token)
    {
        DomainCoverage? coverage = null;
        if (plan.BaseEnabled)
        {
            string candidate = Path.Combine(Store.Run, "broker-rules-" + Guid.NewGuid().ToString("N") + ".srs");
            string decoded = candidate + ".json";
            try
            {
                byte[] binary = await ReadBounded(Path.Combine(Store.Rules, "ru-blocked.srs"), 16 * 1024 * 1024, token).ConfigureAwait(false);
                await File.WriteAllBytesAsync(candidate, binary, token).ConfigureAwait(false);
                await CoreCli.Run(token, "rule-set", "decompile", candidate, "-o", decoded).ConfigureAwait(false);
                var ips = await ReadRules(decoded, token).ConfigureAwait(false);
                plan.IpCidrs = RuleRepository.ParseIpRules(ips, token);
            }
            finally { File.Delete(candidate); File.Delete(decoded); }

            if (categories.Count > 0)
            {
                var data = await ReadBounded(DomainRepository.RulePath(categories), DomainRepository.MaximumPreparedBytes, token).ConfigureAwait(false);
                (plan.BaseDomains, coverage) = ReadDomainRules(data, token);
            }
        }
        plan.Domains = DomainCoverage.Effective(domains, coverage, token).ToArray();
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
        int[] seen = new int[4];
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
                foreach (var item in field.Value.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (++seen[(int)kind] > MaxTerms) throw new InvalidDataException("База превышает допустимое число правил.");
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 4096 } value)
                        throw new InvalidDataException("Некорректное значение в локальной базе.");
                    target.Add(kind is DomainTermKind.Exact or DomainTermKind.Suffix ? DomainCoverage.Normalize(value) : value);
                }
            }
        }
        if (exact.Count + suffix.Count + keywords.Count + expressions.Count == 0)
            throw new InvalidDataException("Пустая доменная база.");
        var result = new BrokerDomainRules { Domain = exact.ToArray(), Suffix = suffix.ToArray(), Keyword = keywords.ToArray(), Regex = expressions.ToArray() };
        return (result, new DomainCoverage(suffix, result.Keyword, exact.Count + expressions.Count));
    }
    static async Task<JsonArray> ReadRules(string path, CancellationToken token)
    {
        var data = await ReadBounded(path, MaxSourceBytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var json = JsonNode.Parse(data, documentOptions: new JsonDocumentOptions { MaxDepth = 8 });
        token.ThrowIfCancellationRequested();
        if (json is not JsonObject root || root.Any(p => p.Key is not ("version" or "rules")) || root["rules"] is not JsonArray rules || rules.Count == 0)
            throw new InvalidDataException("Некорректная локальная база. Загрузите её заново в настройках.");
        return rules;
    }
    static async Task<byte[]> ReadBounded(string path, int limit, CancellationToken token)
    {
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
