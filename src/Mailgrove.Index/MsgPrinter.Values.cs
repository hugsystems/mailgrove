using System.Buffers.Binary;
using System.Text;

namespace Mailgrove.Index;

/// <summary>
/// Two values that count, but not byte by byte: two deliveries of one email write them in another way. Each one is taken apart completely, and what says something is compared. A value that is not built
/// as it should be stays as it is.
/// </summary>
internal static partial class MsgPrinter
{
    private const int ReplyEntries = 0x004F;
    private const string ContentTypeHeader = "{00020386-0000-0000-c000-000000000046}/content-type type ";

    private static void Normalize(Dictionary<int, Value> values)
    {
        foreach (var v in values.Values.ToList())
        {
            var isHeader = v.Id >= 0x8000 && v.Name.StartsWith(ContentTypeHeader, StringComparison.OrdinalIgnoreCase);
            if (v.Id != ReplyEntries && !isHeader) continue;
            var said = isHeader ? ContentTypeOf(v.AsText()) : EntriesOf(v);
            // A value can hold any bytes, also those of what is said about another one. So both get a hash of their own kind, with another word in front.
            values[v.Id] = v with { Hash = ContentPrinter.Hash(said is null ? "as it is\n" + v.Hash : "taken apart\n" + said) };
        }
    }

    /// <summary>
    /// The addresses for replies ([MS-OXCDATA], FlatEntryList): how many, how long, and every entry with its length, filled up to a multiple of four with whatever was in the memory. Null when number and
    /// lengths do not fit, or when there is more behind the last entry than what fills it up.
    /// </summary>
    private static string? EntriesOf(Value v)
    {
        if (v is not { Type: 0x0102, Small: { Length: >= 8 } bytes }) return null;
        var (count, size) = (BinaryPrimitives.ReadUInt32LittleEndian(bytes), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        var sb = new StringBuilder();
        ContentPrinter.Append(sb, count.ToString());
        long at = 8, end = 8;                                                   // where the next entry begins, and where the last one ends without what fills it up
        for (var i = 0u; i < count; i++)
        {
            if (at + 4 > bytes.Length) return null;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)at));
            end = at + 4 + length;
            if (end > bytes.Length) return null;
            ContentPrinter.Append(sb, Convert.ToHexString(bytes, (int)at + 4, (int)length));
            at = end + (4 - length % 4) % 4;
        }
        // What fills up the last entry can be missing, and the size can be given with it or without it.
        return bytes.Length >= end && bytes.Length <= at && size + 8L >= end && size + 8L <= at ? sb.ToString() : null;
    }

    /// <summary>
    /// The header Content-Type (RFC 2045): the type and the names of the parameters in lower case, without blanks between them, the charset in lower case and without quotation marks, and without the
    /// boundary. Every other parameter as it is written, in its order. Null when it is anything else than a type and a clean list of parameters, each of them once.
    /// </summary>
    private static string? ContentTypeOf(string? text)
    {
        // Only characters that a header can have: nothing is changed by comparing it without regard to case.
        if (text is null || text.Any(c => c is not (>= ' ' and <= '~' or '\t' or '\r' or '\n'))) return null;
        var at = 0;
        bool More() => at < text.Length;
        void Blanks() { while (More() && text[at] is ' ' or '\t' or '\r' or '\n') at++; }
        string Token()
        {
            var from = at;
            while (More() && text[at] > ' ' && !"()<>@,;:\\\"/[]?=".Contains(text[at])) at++;
            return text[from..at];
        }
        bool Skip(char c) { if (!More() || text[at] != c) return false; at++; return true; }

        Blanks();
        var type = Token();
        if (type.Length == 0 || !Skip('/')) return null;
        var subtype = Token();
        if (subtype.Length == 0) return null;
        var sb = new StringBuilder();
        ContentPrinter.Append(sb, type.ToLowerInvariant() + "/" + subtype.ToLowerInvariant());
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (Blanks(); More(); Blanks())
        {
            if (!Skip(';')) return null;
            Blanks();
            var name = Token().ToLowerInvariant();
            Blanks();
            if (name.Length == 0 || !names.Add(name) || !Skip('=')) return null;
            Blanks();
            var from = at;
            var quoted = Skip('"');
            if (quoted)
            {
                while (More() && text[at] != '"') at += text[at] == '\\' ? 2 : 1;
                if (!Skip('"')) return null;
            }
            else if (Token().Length == 0) return null;
            var value = text[from..at];
            if (name == "boundary") continue;
            if (name == "charset")
            {
                if (value.Contains('\\')) return null;
                value = (quoted ? value[1..^1] : value).ToLowerInvariant();
            }
            ContentPrinter.Append(sb, name);
            ContentPrinter.Append(sb, value);
        }
        return sb.ToString();
    }
}
