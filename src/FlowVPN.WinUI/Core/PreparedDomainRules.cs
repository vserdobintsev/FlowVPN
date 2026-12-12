using System.Text.Json;

namespace FlowVPN;

// The editor and connection planner read the same verified payload. The index is
// short-lived: only suffixes and keywords are needed for checking manual entries.
internal sealed class PreparedDomainRules
{
    internal readonly HashSet<string> Exact = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Suffix = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> Keywords = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Expressions = new(StringComparer.Ordinal);
    readonly int[] seen = new int[4];
    int reservationBudget = BrokerConfig.MaxRules;
    internal long RetainedTextBytes
    {
        get; private set;
    }

    static InvalidDataException Invalid() => new("Некорректная локальная доменная база. Обновите её.");

    internal static PreparedDomainRules Read(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reader = new Utf8JsonReader(data.Span, new JsonReaderOptions { MaxDepth = 8 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw Invalid();

        var result = new PreparedDomainRules();
        bool hasVersion = false, hasRules = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw Invalid();
            if (!hasVersion && reader.ValueTextEquals("version"u8))
            {
                hasVersion = true;
                if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out _))
                    throw Invalid();
                continue;
            }
            if (hasRules || !reader.ValueTextEquals("rules"u8) || !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                throw Invalid();
            hasRules = true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                token.ThrowIfCancellationRequested();
                result.ReadRule(ref reader, token);
            }
        }
        token.ThrowIfCancellationRequested();
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || !hasRules)
            throw Invalid();
        if (result.Exact.Count + result.Suffix.Count + result.Keywords.Count + result.Expressions.Count == 0)
            throw new InvalidDataException("Пустая доменная база.");
        return result;
    }

    void ReadRule(ref Utf8JsonReader reader, CancellationToken token)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw Invalid();
        int fields = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw Invalid();
            var (target, kind) =
                reader.ValueTextEquals("domain_suffix"u8) ? (Suffix, DomainTermKind.Suffix) :
                reader.ValueTextEquals("domain"u8) ? (Exact, DomainTermKind.Exact) :
                reader.ValueTextEquals("domain_keyword"u8) ? (Keywords, DomainTermKind.Keyword) :
                reader.ValueTextEquals("domain_regex"u8) ? (Expressions, DomainTermKind.Regex) :
                throw Invalid();
            // ValueTextEquals also detects duplicate field names written with JSON escapes.
            int bit = 1 << (int)kind;
            if ((fields & bit) != 0 || !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                throw Invalid();
            fields |= bit;
            ReadValues(ref reader, kind, target, token);
        }
    }

    void ReadValues(ref Utf8JsonReader reader, DomainTermKind kind, HashSet<string> target, CancellationToken token)
    {
        // A reader copy can count a validated array without keeping a token table
        // for the entire file. Split arrays and duplicates still consume the input limit.
        var probe = reader;
        ref int count = ref seen[(int)kind];
        int length = 0;
        while (probe.Read() && probe.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            if (probe.TokenType != JsonTokenType.String)
                throw Invalid();
            if (++length > BrokerConfig.MaxRules - count)
                throw new InvalidDataException("База превышает допустимое число правил.");
        }
        if (count == 0 && length > 0 && length <= reservationBudget)
        {
            token.ThrowIfCancellationRequested();
            target.EnsureCapacity(length);
            reservationBudget -= length;
        }
        count += length;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            if (reader.GetString() is not { Length: > 0 and <= 4096 } value)
                throw Invalid();
            if (kind is DomainTermKind.Exact or DomainTermKind.Suffix)
                value = DomainCoverage.Normalize(value);
            else if (value.Length > (kind == DomainTermKind.Keyword ? DomainCoverage.MaximumKeywordLength : DomainCoverage.MaximumRegexLength) ||
                value.Any(char.IsControl))
                throw Invalid();
            if (target.Add(value) && kind is DomainTermKind.Suffix or DomainTermKind.Keyword)
                RetainedTextBytes += (24L + value.Length * sizeof(char) + 7) & ~7L;
        }
    }
}
