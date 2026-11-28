using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlowVPN;

// The editor and config generator share exactly the same suffix semantics, including label boundaries.
public sealed class DomainCoverage
{
    readonly HashSet<string> suffixes;
    readonly string[] keywords = [];
    public int Count { get; }
    // Takes ownership of validated, normalized suffixes and immutable broker keywords.
    internal DomainCoverage(HashSet<string> suffixes, string[] keywords, int otherCount)
    {
        this.suffixes = suffixes;
        this.keywords = keywords;
        Count = suffixes.Count + keywords.Length + otherCount;
    }
    public DomainCoverage(IEnumerable<string> domains)
    {
        suffixes = domains.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Count = suffixes.Count;
    }
    public DomainCoverage(IReadOnlyList<DomainTerm> terms, CancellationToken token = default) :
        this(terms.Select(term => (term.Kind, term.Value)), token) { }

    DomainCoverage(IEnumerable<(DomainTermKind Kind, string Value)> terms, CancellationToken token)
    {
        suffixes = new(StringComparer.OrdinalIgnoreCase);
        // Exact hosts and regexes contribute to Count but cannot prove coverage
        // of a user-entered host and all of its subdomains.
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueKeywords = new HashSet<string>(StringComparer.Ordinal);
        var uniqueExpressions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            token.ThrowIfCancellationRequested();
            switch (term.Kind)
            {
                case DomainTermKind.Suffix: suffixes.Add(Normalize(term.Value)); break;
                case DomainTermKind.Exact: exact.Add(Normalize(term.Value)); break;
                case DomainTermKind.Keyword: uniqueKeywords.Add(term.Value); break;
                case DomainTermKind.Regex: uniqueExpressions.Add(term.Value); break;
            }
        }
        keywords = uniqueKeywords.ToArray();
        Count = suffixes.Count + exact.Count + keywords.Length + uniqueExpressions.Count;
    }
    public static string Normalize(string domain)
    {
        string value = domain.Trim().TrimEnd('.');
        foreach (char c in value)
            if (!char.IsAscii(c))
            {
                value = new IdnMapping().GetAscii(value);
                break;
            }
        if (value.Length is 0 or > 253)
            throw new InvalidDataException("Некорректный домен: " + domain);
        int labelStart = 0;
        for (int i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] != '.')
            {
                if (!char.IsAsciiLetterOrDigit(value[i]) && value[i] is not '-' and not '_')
                    throw new InvalidDataException("Некорректный домен: " + domain);
                continue;
            }
            if (i - labelStart is 0 or > 63 || value[labelStart] == '-' || value[i - 1] == '-')
                throw new InvalidDataException("Некорректный домен: " + domain);
            labelStart = i + 1;
        }
        return value.ToLowerInvariant();
    }
    public string? Match(string domain)
    {
        return MatchNormalized(Normalize(domain));
    }
    string? MatchNormalized(string suffix, CancellationToken token = default)
    {
        foreach (string keyword in keywords)
        {
            token.ThrowIfCancellationRequested();
            if (suffix.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return "keyword:" + keyword;
        }
        return FindSuffix(suffix, suffixes);
    }
    static string? FindSuffix(ReadOnlySpan<char> suffix, HashSet<string> set)
    {
        var lookup = set.GetAlternateLookup<ReadOnlySpan<char>>();
        while (true)
        {
            if (lookup.TryGetValue(suffix, out var found))
                return found;
            int dot = suffix.IndexOf('.');
            if (dot < 0)
                return null;
            suffix = suffix[(dot + 1)..];
        }
    }
    public static List<string> Effective(IEnumerable<string> domains, DomainCoverage? activeBase, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string domain in domains)
        {
            token.ThrowIfCancellationRequested();
            normalized.Add(Normalize(domain));
        }
        var result = new List<string>();
        foreach (string domain in normalized)
        {
            token.ThrowIfCancellationRequested();
            if (activeBase?.MatchNormalized(domain, token) != null)
                continue;
            int dot = domain.IndexOf('.');
            if (dot < 0 || FindSuffix(domain.AsSpan(dot + 1), normalized) == null)
                result.Add(domain);
        }
        return result;
    }
    public static JsonObject ToRuleSet(IReadOnlyList<DomainTerm> terms)
    {
        var suffixes = Effective(terms.Where(t => t.Kind == DomainTermKind.Suffix).Select(t => t.Value), null);
        var suffixCoverage = new DomainCoverage(suffixes);
        var rule = new JsonObject();
        void Add(string key, IEnumerable<string> values)
        {
            var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length > 0)
                rule[key] = new JsonArray(distinct.Select(v => JsonValue.Create(v)).ToArray());
        }
        Add("domain_suffix", suffixes);
        Add("domain", terms.Where(t => t.Kind == DomainTermKind.Exact).Select(t => Normalize(t.Value)).Where(d => suffixCoverage.Match(d) == null));
        Add("domain_keyword", terms.Where(t => t.Kind == DomainTermKind.Keyword).Select(t => t.Value));
        Add("domain_regex", terms.Where(t => t.Kind == DomainTermKind.Regex).Select(t => t.Value));
        if (rule.Count == 0)
            throw new InvalidDataException("Категория не содержит доменных правил.");
        return new JsonObject { ["version"] = 3, ["rules"] = new JsonArray(rule) };
    }
    static readonly (string Key, DomainTermKind Kind)[] RuleFields =
    [
        ("domain_suffix", DomainTermKind.Suffix), ("domain", DomainTermKind.Exact),
        ("domain_keyword", DomainTermKind.Keyword), ("domain_regex", DomainTermKind.Regex)
    ];

    static DomainCoverage ReadTerms(IEnumerable<(DomainTermKind, string)> terms, CancellationToken token)
    {
        var coverage = new DomainCoverage(terms, token);
        return coverage.Count == 0 ? throw new InvalidDataException("Пустая доменная база.") : coverage;
    }

    public static DomainCoverage FromRuleSet(JsonNode? json, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (json?["rules"] is not JsonArray rules)
            throw new InvalidDataException("Некорректная доменная база.");
        return ReadTerms(Terms(), token);

        IEnumerable<(DomainTermKind, string)> Terms()
        {
            foreach (var rule in rules.OfType<JsonObject>())
            {
                token.ThrowIfCancellationRequested();
                foreach (var (key, kind) in RuleFields)
                    if (rule[key] is JsonArray values)
                        foreach (var value in values)
                            yield return (kind, value?.GetValue<string>() ?? throw new InvalidDataException("Пустое доменное правило."));
            }
        }
    }

    internal static DomainCoverage FromUtf8(ReadOnlyMemory<byte> json, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Некорректная доменная база.");
        return ReadTerms(Terms(), token);

        IEnumerable<(DomainTermKind, string)> Terms()
        {
            foreach (var rule in rules.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (rule.ValueKind != JsonValueKind.Object) continue;
                foreach (var (key, kind) in RuleFields)
                {
                    if (!rule.TryGetProperty(key, out var values) || values.ValueKind != JsonValueKind.Array) continue;
                    foreach (var value in values.EnumerateArray())
                        yield return (kind, value.GetString() ?? throw new InvalidDataException("Пустое доменное правило."));
                }
            }
        }
    }
}
