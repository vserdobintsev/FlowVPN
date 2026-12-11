using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlowVPN;

// The editor and config generator share exactly the same suffix semantics, including label boundaries.
public sealed class DomainCoverage
{
    internal const int MaximumKeywordLength = 1024, MaximumRegexLength = 4096;
    readonly HashSet<string> suffixes;
    readonly string[] keywords = [];
    public int Count
    {
        get;
    }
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
        this(terms.Select(term => (term.Kind, term.Value)), token)
    {
    }

    DomainCoverage(IEnumerable<(DomainTermKind Kind, string Value)> terms, CancellationToken token)
    {
        suffixes = new(StringComparer.OrdinalIgnoreCase);
        // Exact hosts and regexes contribute to Count but cannot prove coverage
        // of a user-entered host and all of its subdomains.
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueKeywords = new HashSet<string>(StringComparer.Ordinal);
        var uniqueExpressions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, value) in terms)
        {
            token.ThrowIfCancellationRequested();
            switch (kind)
            {
                case DomainTermKind.Suffix:
                    suffixes.Add(Normalize(value));
                    break;
                case DomainTermKind.Exact:
                    exact.Add(Normalize(value));
                    break;
                case DomainTermKind.Keyword:
                    uniqueKeywords.Add(value);
                    break;
                case DomainTermKind.Regex:
                    uniqueExpressions.Add(value);
                    break;
            }
        }
        keywords = [.. uniqueKeywords];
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
        var prepared = new PreparedTerms();
        foreach (var term in terms)
            prepared.Add(term.Kind, term.Kind is DomainTermKind.Exact or DomainTermKind.Suffix ? Normalize(term.Value) : term.Value);
        using var stream = new MemoryStream();
        prepared.Write(stream, int.MaxValue, default);
        stream.Position = 0;
        return JsonNode.Parse(stream)!.AsObject();
    }

    // GeoSite has already normalized domain names. The sets are needed only
    // until writing completes. The editor builds its index on demand.
    internal sealed class PreparedTerms
    {
        readonly HashSet<string> suffix = new(StringComparer.OrdinalIgnoreCase), exact = new(StringComparer.Ordinal);
        readonly HashSet<string> keyword = new(StringComparer.Ordinal), regex = new(StringComparer.Ordinal);

        public int Add(DomainTermKind kind, string value)
        {
            if (kind is DomainTermKind.Keyword or DomainTermKind.Regex)
            {
                int maximum = kind == DomainTermKind.Keyword ? MaximumKeywordLength : MaximumRegexLength;
                if (value.Length == 0 || value.Length > maximum || value.Any(char.IsControl))
                    throw new InvalidDataException("Доменная категория содержит слишком длинное правило или управляющий символ.");
            }
            var target = kind switch
            {
                DomainTermKind.Exact => exact,
                DomainTermKind.Suffix => suffix,
                DomainTermKind.Keyword => keyword,
                DomainTermKind.Regex => regex,
                _ => throw new InvalidDataException("Неизвестный тип доменного правила.")
            };
            target.Add(value);
            return suffix.Count + exact.Count + keyword.Count + regex.Count;
        }

        public int Write(Stream output, int maximumBytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            suffix.RemoveWhere(value =>
            {
                token.ThrowIfCancellationRequested();
                int dot = value.IndexOf('.');
                return dot >= 0 && FindSuffix(value.AsSpan(dot + 1), suffix) != null;
            });
            exact.RemoveWhere(value =>
            {
                token.ThrowIfCancellationRequested();
                return FindSuffix(value, suffix) != null;
            });
            int count = suffix.Count + exact.Count + keyword.Count + regex.Count;
            if (count == 0)
                throw new InvalidDataException("Категория не содержит доменных правил.");
            using var writer = new Utf8JsonWriter(output);
            writer.WriteStartObject();
            writer.WriteNumber("version", 3);
            writer.WriteStartArray("rules");
            writer.WriteStartObject();
            WriteArray("domain_suffix", suffix);
            WriteArray("domain", exact);
            WriteArray("domain_keyword", keyword);
            WriteArray("domain_regex", regex);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            CheckSize();
            writer.Flush();
            return count;

            void WriteArray(string key, HashSet<string> values)
            {
                if (values.Count == 0)
                    return;
                writer.WriteStartArray(key);
                foreach (string value in values)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteStringValue(value);
                    if (writer.BytesPending >= 64 * 1024)
                    {
                        CheckSize();
                        writer.Flush();
                    }
                }
                writer.WriteEndArray();
            }

            void CheckSize()
            {
                if (writer.BytesCommitted + writer.BytesPending > maximumBytes)
                    throw new InvalidDataException("Выбранные категории содержат слишком много доменных правил. Уменьшите их количество.");
            }
        }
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
                if (rule.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var (key, kind) in RuleFields)
                {
                    if (!rule.TryGetProperty(key, out var values) || values.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var value in values.EnumerateArray())
                        yield return (kind, value.GetString() ?? throw new InvalidDataException("Пустое доменное правило."));
                }
            }
        }
    }
}
