using System.Text;

namespace FlowVPN;

public enum DomainTermKind
{
    Keyword = 0, Regex = 1, Suffix = 2, Exact = 3
}
public sealed record DomainTerm(DomainTermKind Kind, string Value);
public sealed record GeoSiteData(IReadOnlyList<string> Categories, IReadOnlyList<DomainTerm> Selected);

// Minimal reader for the upstream GeoSiteList protobuf. Unknown fields are skipped; no external runtime or executable is required.
public static class GeoSiteReader
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    public static GeoSiteData Read(ReadOnlySpan<byte> bytes, string? selected = null, CancellationToken token = default) =>
        ReadMany(bytes, selected == null ? [] : [selected], token);

    public static GeoSiteData ReadMany(ReadOnlySpan<byte> bytes, IReadOnlyCollection<string> selected, CancellationToken token = default) =>
        ReadMany(new WireReader(bytes, null, 0, CheckedLength(bytes.Length)), selected, token);

    internal static GeoSiteData ReadMany(Stream source, IReadOnlyCollection<string> selected, CancellationToken token = default)
    {
        int length = CheckedLength(source.Length);
        return ReadMany(new WireReader(default, new StreamWindow(source, length), 0, length), selected, token);
    }

    internal static int WriteRuleSet(Stream source, IReadOnlyCollection<string> selected, Stream output, int maximumBytes, CancellationToken token)
    {
        int length = CheckedLength(source.Length);
        var terms = new DomainCoverage.PreparedTerms();
        ReadEntries(new WireReader(default, new StreamWindow(source, length), 0, length), selected, terms.Add, token);
        return terms.Write(output, maximumBytes, token);
    }

    static int CheckedLength(long length) => length is >= 0 and <= 128 * 1024 * 1024 ? (int)length :
        throw new InvalidDataException("Каталог GeoSite больше ожидаемого размера.");

    static GeoSiteData ReadMany(WireReader root, IReadOnlyCollection<string> selected, CancellationToken token)
    {
        var uniqueTerms = new HashSet<DomainTerm>();
        var terms = new List<DomainTerm>();
        var categories = ReadEntries(root, selected, (kind, value) =>
        {
            var term = new DomainTerm(kind, value);
            if (uniqueTerms.Add(term))
                terms.Add(term);
            return terms.Count;
        }, token);
        return new(categories, terms);
    }

    static string[] ReadEntries(WireReader root, IReadOnlyCollection<string> selected, Func<DomainTermKind, string, int> add, CancellationToken token)
    {
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = BaseDomainSelection.CanonicalCategories(selected).ToHashSet(StringComparer.Ordinal);
        while (!root.End)
        {
            token.ThrowIfCancellationRequested();
            uint tag = root.Tag();
            if (tag != 10)
            {
                root.Skip(tag);
                continue;
            }
            var category = root.Message();
            var entry = category;
            string id = "";
            while (!entry.End)
            {
                token.ThrowIfCancellationRequested();
                tag = entry.Tag();
                if (tag == 10)
                {
                    id = DomainRepository.CategoryId(entry.Text(101).ToLowerInvariant());
                    break;
                }
                else
                    entry.Skip(tag);
            }
            if (id.Length == 0)
                throw new InvalidDataException("Категория GeoSite не имеет имени.");
            if (!categories.Add(id))
                throw new InvalidDataException("Повторяющееся имя категории GeoSite.");
            if (categories.Count > 20000)
                throw new InvalidDataException("Слишком много категорий GeoSite.");
            if (!wanted.Contains(id))
                continue;
            entry = category;
            while (!entry.End)
            {
                token.ThrowIfCancellationRequested();
                tag = entry.Tag();
                if (tag != 18)
                {
                    entry.Skip(tag);
                    continue;
                }
                var domain = entry.Message();
                int type = 0;
                string value = "";
                while (!domain.End)
                {
                    token.ThrowIfCancellationRequested();
                    tag = domain.Tag();
                    if (tag == 8)
                        type = checked((int)domain.Number());
                    else if (tag == 18)
                        value = domain.Text(16384);
                    else
                        domain.Skip(tag);
                }
                if (type is < 0 or > 3 || value.Length is 0 or > 16384)
                    throw new InvalidDataException("Неизвестный формат доменного правила GeoSite.");
                if (type == (int)DomainTermKind.Exact || type == (int)DomainTermKind.Suffix)
                    value = DomainCoverage.Normalize(value);
                if (add((DomainTermKind)type, value) > 2_000_000)
                    throw new InvalidDataException("Слишком много записей в категории GeoSite.");
            }
        }
        if (categories.Count == 0 || !wanted.IsSubsetOf(categories))
            throw new InvalidDataException("Выбранной категории нет в каталоге GeoSite.");
        return [.. categories.OrderBy(c => c, StringComparer.Ordinal)];
    }

    // Nested protobuf messages are offsets, including when a category name follows its domains.
    // Only a scalar string or a byte of a varint must be contiguous in the managed window.
    sealed class StreamWindow(Stream source, int length)
    {
        readonly byte[] buffer = new byte[64 * 1024];
        int start, valid;
        public ReadOnlySpan<byte> Slice(int position, int count)
        {
            if (position < start || position + count > start + valid)
            {
                source.Position = position;
                start = position;
                valid = Math.Min(buffer.Length, length - position);
                source.ReadExactly(buffer.AsSpan(0, valid));
            }
            return buffer.AsSpan(position - start, count);
        }
    }

    ref struct WireReader(ReadOnlySpan<byte> data, StreamWindow? window, int start, int end)
    {
        readonly ReadOnlySpan<byte> data = data;
        readonly StreamWindow? window = window;
        readonly int end = end;
        int position = start;
        public readonly bool End => position == end;
        readonly ReadOnlySpan<byte> Slice(int offset, int count) =>
            window == null ? data.Slice(offset, count) : window.Slice(offset, count);
        public ulong Number()
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (position >= end)
                    throw new InvalidDataException("Оборванный файл GeoSite.");
                byte next = window == null ? data[position++] : window.Slice(position++, 1)[0];
                if (shift == 63 && (next & 0xfe) != 0)
                    throw new InvalidDataException("Некорректное число GeoSite.");
                value |= (ulong)(next & 127) << shift;
                if ((next & 128) == 0)
                    return value;
            }
            throw new InvalidDataException("Некорректное число GeoSite.");
        }
        public uint Tag()
        {
            uint tag = checked((uint)Number());
            if (tag >> 3 == 0)
                throw new InvalidDataException("Некорректное поле GeoSite.");
            return tag;
        }
        public WireReader Message()
        {
            int length = checked((int)Number());
            int start = position;
            Advance(length);
            return new(data, window, start, position);
        }
        public string Text(int maxCharacters)
        {
            var field = Message();
            int length = field.end - field.position;
            // UTF-8 uses at most three bytes per UTF-16 code unit. Limit allocation before decoding.
            if (length > maxCharacters * 3)
                throw new InvalidDataException("Слишком длинная строка в каталоге GeoSite.");
            return Utf8.GetString(Slice(field.position, length));
        }
        public void Skip(uint tag)
        {
            switch (tag & 7)
            {
                case 0:
                    Number();
                    break;
                case 1:
                    Advance(8);
                    break;
                case 2:
                    Advance(checked((int)Number()));
                    break;
                case 5:
                    Advance(4);
                    break;
                default:
                    throw new InvalidDataException("Неподдерживаемый тип поля GeoSite.");
            }
        }
        void Advance(int count)
        {
            if (count > end - position)
                throw new InvalidDataException("Оборванный файл GeoSite.");
            position += count;
        }
    }
}
