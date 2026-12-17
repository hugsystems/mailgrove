using System.Text;

namespace Mailgrove.Index;

/// <summary>Result of translating user input into an FTS5 MATCH expression plus non-FTS filters.</summary>
internal sealed record ParsedSearchInput(string? Match, bool? HasAttachment);

/// <summary>
/// Translates user input ("phrase", from:, to:, subject:, has:attachment, plain words) into a safe FTS5 expression.
/// Every term is emitted as a quoted FTS5 string, so user input can never produce an FTS5 syntax error
/// (no operators, no NEAR, no column filters of the user's choosing).
/// </summary>
internal static class SearchQueryBuilder
{
    private static readonly Dictionary<string, string> FieldColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["from"] = "from_addr", ["von"] = "from_addr",
        ["to"] = "to_addr", ["an"] = "to_addr",
        ["subject"] = "subject", ["betreff"] = "subject",
    };

    private static readonly HashSet<string> HasKeys = new(StringComparer.OrdinalIgnoreCase) { "has", "hat" };   // L10N-DATA: German search keyword
    private static readonly HashSet<string> AttachmentValues = new(StringComparer.OrdinalIgnoreCase)
        { "attachment", "attachments", "anhang", "anhänge", "anhaenge" };   // L10N-DATA: German search keywords

    /// <summary>Hard limit on the number of terms, so pathological input cannot build huge queries.</summary>
    private const int MaxTerms = 32;
    private const int MaxTermLength = 200;

    private sealed record Term(string? Column, string Text, bool Quoted, bool Closed);

    public static ParsedSearchInput Parse(string? input)
    {
        input ??= "";
        var terms = new List<Term>();
        bool? hasAttachment = null;
        bool lastWasTerm = false;
        var endsWithSpace = input.Length > 0 && char.IsWhiteSpace(input[^1]);

        int i = 0, n = input.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(input[i])) { i++; continue; }

            lastWasTerm = false;
            string? column = null;
            bool isHas = false;

            if (input[i] != '"')
            {
                // Look for "name:" at the start of this whitespace-delimited token.
                int j = i;
                while (j < n && !char.IsWhiteSpace(input[j]) && input[j] != ':' && input[j] != '"') j++;
                if (j < n && input[j] == ':' && j > i)
                {
                    var name = input.Substring(i, j - i);
                    if (FieldColumns.TryGetValue(name, out var col)) { column = col; i = j + 1; }
                    else if (HasKeys.Contains(name)) { isHas = true; i = j + 1; }
                }
            }

            string text;
            bool quoted = false, closed = true;
            if (i < n && input[i] == '"')
            {
                quoted = true;
                int end = input.IndexOf('"', i + 1);
                if (end < 0) { text = input[(i + 1)..]; closed = false; i = n; }
                else { text = input.Substring(i + 1, end - i - 1); i = end + 1; }
            }
            else
            {
                int j = i;
                while (j < n && !char.IsWhiteSpace(input[j])) j++;
                text = input[i..j];
                i = j;
            }

            if (isHas)
            {
                if (AttachmentValues.Contains(text.Trim())) hasAttachment = true;
                continue; // unknown has: values are ignored
            }

            text = Clean(text);
            if (!HasLetterOrDigit(text)) continue;
            if (terms.Count >= MaxTerms) continue;
            terms.Add(new Term(column, text, quoted, closed));
            lastWasTerm = true;
        }

        if (terms.Count == 0) return new ParsedSearchInput(null, hasAttachment);

        var sb = new StringBuilder();
        for (int t = 0; t < terms.Count; t++)
        {
            var term = terms[t];
            if (t > 0) sb.Append(' ');
            if (term.Column != null) sb.Append(term.Column).Append(" : ");
            sb.Append('"').Append(term.Text.Replace("\"", "\"\"")).Append('"');
            bool isLast = t == terms.Count - 1;
            // Prefix search while typing: last bare word without trailing space, or an unclosed phrase.
            if (isLast && lastWasTerm && ((!term.Quoted && !endsWithSpace) || (term.Quoted && !term.Closed)))
                sb.Append('*');
        }
        return new ParsedSearchInput(sb.ToString(), hasAttachment);
    }

    private static string Clean(string s)
    {
        if (s.Length > MaxTermLength) s = s[..MaxTermLength];
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsControl(c)) sb.Append(c);
        return sb.ToString().Trim();
    }

    private static bool HasLetterOrDigit(string s)
    {
        foreach (var c in s) if (char.IsLetterOrDigit(c)) return true;
        return false;
    }
}
