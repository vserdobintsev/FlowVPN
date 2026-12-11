using System.Text;

namespace FlowVPN;

internal static class OpenVpnSyntax
{
    internal const int MaxRemotes = 64;
    internal const int MaxCiphers = 32;
    internal const int MaxMaterialChars = 262144;
    internal const int MaxConfigurationSize = 4 * 1024 * 1024;

    internal static InvalidDataException Limit() => new("Конфигурация OpenVPN превышает допустимые ограничения профиля.");

    // Walk the input once. Inline PEMs are slices until their size has been checked.
    internal static void Read(string raw, Dictionary<string, string> blocks,
        Dictionary<string, List<string[]>> directives, CancellationToken token)
    {
        ReadOnlySpan<char> rest = raw;
        int count = 0, arguments = 0;
        while (!rest.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            // Examine the short opening tag before searching for the end of the line.
            // Consecutive inline blocks on one long line are also consumed once.
            int leading = 0;
            while (leading < rest.Length && rest[leading] != '\n' && char.IsWhiteSpace(rest[leading]))
                leading++;
            rest = rest[leading..];
            if (rest.StartsWith("<"))
            {
                if (++count > 8192)
                    throw Limit();
                int close = rest[..Math.Min(rest.Length, 66)].IndexOf('>');
                if (close < 2)
                    throw new InvalidDataException("Некорректный тег OpenVPN.");
                string key = rest[1..close].ToString();
                if (!key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    throw new InvalidDataException("Некорректный тег OpenVPN.");
                string endTag = "</" + key + ">";
                var contents = rest[(close + 1)..];
                int end = contents.IndexOf(endTag, StringComparison.Ordinal);
                if (end < 0)
                    throw new InvalidDataException("Не найден закрывающий тег OpenVPN.");
                var material = contents[..end].Trim();
                if (material.Length >= MaxMaterialChars || blocks.Count >= 64)
                    throw Limit();
                blocks[key] = string.Concat(material, "\n");
                rest = contents[(end + endTag.Length)..];
                continue;
            }

            int next = rest.IndexOf('\n');
            var line = (next < 0 ? rest : rest[..next]).TrimEnd();
            if (!line.IsEmpty && line[0] is not ('#' or ';'))
            {
                if (++count > 8192)
                    throw Limit();
                if (line.Length > 16384)
                    throw Limit();
                var parts = Tokens(line);
                arguments += parts.Length;
                if (arguments > 32768)
                    throw Limit();
                string keyName = parts[0];
                if (keyName.StartsWith("--", StringComparison.Ordinal))
                    keyName = keyName[2..];
                if (!directives.TryGetValue(keyName, out var values))
                    directives.Add(keyName, values = []);
                if (keyName.Equals("remote", StringComparison.OrdinalIgnoreCase) &&
                    (values.Count >= MaxRemotes || parts.Length is < 2 or > 4 || parts[1].Length > 253))
                    throw Limit();
                values.Add(parts[1..]);
            }
            rest = next < 0 ? default : rest[(next + 1)..];
        }
    }
    // OpenVPN configuration escaping is not shell execution. Comments start between arguments.
    internal static string[] Tokens(ReadOnlySpan<char> line)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
            if (i == line.Length || line[i] is '#' or ';')
                break;
            if (tokens.Count >= 128)
                throw Limit();
            char quote = line[i] is '\'' or '"' ? line[i++] : '\0';
            var value = new StringBuilder();
            bool closed = quote == '\0';
            while (i < line.Length)
            {
                char c = line[i++];
                if (quote != '\0' && c == quote)
                {
                    closed = true;
                    break;
                }
                if (quote == '\0' && char.IsWhiteSpace(c))
                    break;
                if (c == '\\' && quote != '\'')
                {
                    if (i == line.Length || (line[i] != '\\' && line[i] != '"' && !char.IsWhiteSpace(line[i])))
                        throw new InvalidDataException("Некорректное экранирование в OpenVPN-профиле.");
                    c = line[i++];
                }
                value.Append(c);
            }
            if (!closed || (quote != '\0' && i < line.Length && !char.IsWhiteSpace(line[i])))
                throw new InvalidDataException("Некорректные кавычки в OpenVPN-профиле.");
            tokens.Add(value.ToString());
        }
        return [.. tokens];
    }
    internal static string Network(string value) => value switch
    {
        "udp" or "udp4" or "udp6" or "tcp" or "tcp4" or "tcp6" => value,
        "tcp-client" => "tcp",
        "tcp4-client" => "tcp4",
        "tcp6-client" => "tcp6",
        _ => throw new InvalidDataException("Не поддерживается клиентский протокол OpenVPN: " + value)
    };
    internal static int Port(string value) => int.TryParse(value, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535
        ? port : throw new InvalidDataException("Некорректный порт OpenVPN.");
}
