using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.App.Helpers;

/// <summary>
/// Client-side highlighting: finds search terms in plain text (case- and diacritic-insensitive) and returns
/// the text in the same convention as the index snippets (plain text, hits between <see cref="SnippetMarkers"/>).
/// </summary>
public static class TextHighlighter
{
    /// <summary>Length-preserving fold: lower case, base letter without diacritics ("Ä" -> "a")  L10N-DATA: example. Every char maps to exactly one char.</summary>
    public static char Fold(char c)
    {
        if (c < 128) return char.ToLowerInvariant(c);
        var d = c.ToString().Normalize(System.Text.NormalizationForm.FormD);
        return char.ToLowerInvariant(d.Length > 0 ? d[0] : c);
    }

    public static string FoldString(string s)
    {
        var a = new char[s.Length];
        for (var i = 0; i < s.Length; i++) a[i] = Fold(s[i]);
        return new string(a);
    }

    /// <summary>Wraps every hit of <paramref name="terms"/> in <paramref name="plain"/> in the snippet markers (U+E000/U+E001).</summary>
    public static string Mark(string? plain, IEnumerable<string> terms)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var folded = FoldString(plain);
        var hit = new bool[plain.Length];
        var any = false;
        foreach (var term in terms)
        {
            var t = FoldString(term.Trim());
            if (t.Length == 0) continue;
            var from = 0;
            while ((from = folded.IndexOf(t, from, StringComparison.Ordinal)) >= 0)
            {
                for (var k = from; k < from + t.Length; k++) hit[k] = true;
                from += t.Length;
                any = true;
            }
        }
        if (!any) return plain;

        var sb = new StringBuilder();
        var i = 0;
        while (i < plain.Length)
        {
            var j = i;
            while (j < plain.Length && hit[j] == hit[i]) j++;
            var text = plain[i..j];
            if (hit[i]) sb.Append(SnippetMarkers.Start).Append(text).Append(SnippetMarkers.End); else sb.Append(text);
            i = j;
        }
        return sb.ToString();
    }
}

/// <summary>Extracts the words to highlight from the query text of the search box.</summary>
public static class QueryTerms
{
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase) { "AND", "OR", "NOT", "NEAR" };

    /// <summary>Free-text words, phrases and subject: values. from:, to:, has: and other filters are not highlighted.</summary>
    public static IReadOnlyList<string> Extract(string? query)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(query)) return result;
        var i = 0;
        while (i < query.Length)
        {
            if (char.IsWhiteSpace(query[i])) { i++; continue; }
            string? prefix = null;
            var colon = query.IndexOf(':', i);
            var space = query.IndexOf(' ', i);
            if (colon > i && (space < 0 || colon < space)) { prefix = query[i..colon].ToLowerInvariant(); i = colon + 1; }
            string token;
            var phrase = false;
            if (i < query.Length && query[i] == '"')
            {
                var end = query.IndexOf('"', i + 1);
                if (end < 0) end = query.Length;
                token = query[(i + 1)..end];
                i = Math.Min(end + 1, query.Length);
                phrase = true;
            }
            else
            {
                var end = query.IndexOf(' ', i);
                if (end < 0) end = query.Length;
                token = query[i..end];
                i = end;
            }
            token = phrase ? token.Trim() : token.Trim().TrimStart('-').TrimEnd('*').Trim('(', ')');
            if (token.Length == 0 || (!phrase && prefix is null && Operators.Contains(token))) continue;
            if (prefix is null || prefix is "subject" or "betreff" or "body" or "inhalt") result.Add(token);   // L10N-DATA: German search keywords
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
