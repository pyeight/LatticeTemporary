using System.Globalization;
using System.Text;

namespace Lattice.Joining;

internal static class Json
{
    internal static object? Read(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        var at = 0;

        try
        {
            return ReadValue(text, ref at);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static object? Member(object? node, string key)
        => node is Dictionary<string, object?> map && map.TryGetValue(key, out var value) ? value : null;

    internal static string Text(object? node, string key) => Member(node, key) as string ?? string.Empty;

    internal static long Number(object? node, string key, long fallback = 0)
        => Member(node, key) is double number ? (long)number : fallback;

    internal static IReadOnlyList<object?> List(object? node, string key)
        => Member(node, key) as List<object?> ?? (IReadOnlyList<object?>)[];

    internal static bool Ok(object? node) => Member(node, "ok") is true;

    internal static string Quote(string text)
    {
        var builder = new StringBuilder(text.Length + 2);

        builder.Append('"');

        foreach (var character in text)
        {
            switch (character)
            {
                case '"':  builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b");  break;
                case '\f': builder.Append("\\f");  break;
                case '\n': builder.Append("\\n");  break;
                case '\r': builder.Append("\\r");  break;
                case '\t': builder.Append("\\t");  break;

                default:
                    if (character < ' ')
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);

                    break;
            }
        }

        return builder.Append('"').ToString();
    }

    private static object? ReadValue(string text, ref int at)
    {
        SkipSpace(text, ref at);

        if (at >= text.Length) throw new FormatException("The document ended early.");

        switch (text[at])
        {
            case '{': return ReadObject(text, ref at);
            case '[': return ReadArray(text, ref at);
            case '"': return ReadString(text, ref at);

            case 't' when Ahead(text, at, "true"):   at += 4; return true;
            case 'f' when Ahead(text, at, "false"):  at += 5; return false;
            case 'n' when Ahead(text, at, "null"):   at += 4; return null;

            default: return ReadNumber(text, ref at);
        }
    }

    private static Dictionary<string, object?> ReadObject(string text, ref int at)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);

        at++;

        SkipSpace(text, ref at);

        if (at < text.Length && text[at] == '}')
        {
            at++;
            return map;
        }

        while (true)
        {
            SkipSpace(text, ref at);

            var key = ReadString(text, ref at);

            SkipSpace(text, ref at);

            if (at >= text.Length || text[at] != ':') throw new FormatException("A member had no value.");

            at++;

            map[key] = ReadValue(text, ref at);

            SkipSpace(text, ref at);

            if (at >= text.Length) throw new FormatException("The object did not end.");

            if (text[at] == ',')
            {
                at++;
                continue;
            }

            if (text[at] == '}')
            {
                at++;
                return map;
            }

            throw new FormatException("The object did not end.");
        }
    }

    private static List<object?> ReadArray(string text, ref int at)
    {
        var list = new List<object?>();

        at++;

        SkipSpace(text, ref at);

        if (at < text.Length && text[at] == ']')
        {
            at++;
            return list;
        }

        while (true)
        {
            list.Add(ReadValue(text, ref at));

            SkipSpace(text, ref at);

            if (at >= text.Length) throw new FormatException("The array did not end.");

            if (text[at] == ',')
            {
                at++;
                continue;
            }

            if (text[at] == ']')
            {
                at++;
                return list;
            }

            throw new FormatException("The array did not end.");
        }
    }

    private static string ReadString(string text, ref int at)
    {
        if (at >= text.Length || text[at] != '"') throw new FormatException("A string did not start with a quote.");

        at++;

        var builder = new StringBuilder();

        while (at < text.Length)
        {
            var character = text[at++];

            if (character == '"') return builder.ToString();

            if (character != '\\')
            {
                builder.Append(character);
                continue;
            }

            if (at >= text.Length) break;

            var escaped = text[at++];

            switch (escaped)
            {
                case '"':  builder.Append('"');  break;
                case '\\': builder.Append('\\'); break;
                case '/':  builder.Append('/');  break;
                case 'b':  builder.Append('\b'); break;
                case 'f':  builder.Append('\f'); break;
                case 'n':  builder.Append('\n'); break;
                case 'r':  builder.Append('\r'); break;
                case 't':  builder.Append('\t'); break;

                case 'u' when at + 4 <= text.Length:
                    builder.Append((char)ushort.Parse(text.Substring(at, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture));

                    at += 4;
                    break;

                default: throw new FormatException("A string had an escape that means nothing.");
            }
        }

        throw new FormatException("A string did not end.");
    }

    private static double ReadNumber(string text, ref int at)
    {
        var start = at;

        while (at < text.Length && (char.IsDigit(text[at]) || text[at] is '-' or '+' or '.' or 'e' or 'E'))
            at++;

        if (at == start) throw new FormatException("There was no value where one was expected.");

        return double.Parse(text.Substring(start, at - start), CultureInfo.InvariantCulture);
    }

    private static void SkipSpace(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
            at++;
    }

    private static bool Ahead(string text, int at, string word)
        => at + word.Length <= text.Length && string.CompareOrdinal(text, at, word, 0, word.Length) == 0;
}