using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Index;

/// <summary>Result of translating user input into an FTS5 MATCH expression plus non-FTS filters.</summary>
internal sealed record ParsedSearchInput(string? Match, bool? HasAttachment, string? Folder = null, DateOnly? After = null, DateOnly? Before = null, bool InvalidDate = false);

/// <summary>
/// Translates user input ("phrase", from:, to:, cc:, subject:, body:, attachment:, has:attachment, folder:, after:, before:, plain words) into a safe FTS5 expression.
/// Every term is emitted as a quoted FTS5 string, so user input can never produce an FTS5 syntax error
/// (no operators, no NEAR, no column filters of the user's choosing).
/// </summary>
internal static class SearchQueryBuilder
{
    /// <summary>Hard limit on the number of terms, so pathological input cannot build huge queries.</summary>
    private const int MaxTerms = 32;
    private const int MaxTermLength = 200;

    private sealed record Term(string? Column, string Text, bool Quoted, bool Closed);

    public static ParsedSearchInput Parse(string? input)
    {
        input ??= "";
        var terms = new List<Term>();
        bool? hasAttachment = null;
        string? folder = null;
        DateOnly? after = null, before = null;
        var invalidDate = SearchOperators.InvalidDates(input).Count > 0;
        bool lastWasTerm = false;
        var endsWithSpace = input.Length > 0 && char.IsWhiteSpace(input[^1]);

        int i = 0, n = input.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(input[i])) { i++; continue; }

            lastWasTerm = false;
            string? column = null;
            bool isHas = false, isFolder = false, isAfter = false, isBefore = false;

            if (input[i] != '"')
            {
                // Look for "name:" at the start of this whitespace-delimited token.
                int j = i;
                while (j < n && !char.IsWhiteSpace(input[j]) && input[j] != ':' && input[j] != '"') j++;
                if (j < n && input[j] == ':' && j > i)
                {
                    var name = input.Substring(i, j - i);
                    if (SearchOperators.Columns.TryGetValue(name, out var col)) { column = col; i = j + 1; }
                    else if (SearchOperators.Has.Contains(name)) { isHas = true; i = j + 1; }
                    else if (SearchOperators.Folder.Contains(name)) { isFolder = true; i = j + 1; }
                    else if (SearchOperators.After.Contains(name)) { isAfter = true; i = j + 1; }
                    else if (SearchOperators.Before.Contains(name)) { isBefore = true; i = j + 1; }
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
                if (SearchOperators.AttachmentValues.Contains(text.Trim())) hasAttachment = true;
                continue; // unknown has: values are ignored
            }

            if (isFolder)
            {
                var f = Clean(text).Trim('/', '\\');
                if (f.Length > 0) folder = f;   // the last folder: wins
                continue;
            }
            if (isAfter || isBefore)
            {
                if (SearchOperators.TryParsePeriod(text, out var first, out var last)) { if (isAfter) after = first; else before = last; }
                continue;   // no date: the search finds nothing (see InvalidDate) and the caller says why
            }

            text = Clean(text);
            if (!HasLetterOrDigit(text)) continue;
            if (terms.Count >= MaxTerms) continue;
            terms.Add(new Term(column, text, quoted, closed));
            lastWasTerm = true;
        }

        if (terms.Count == 0) return new ParsedSearchInput(null, hasAttachment, folder, after, before, invalidDate);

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
        return new ParsedSearchInput(sb.ToString(), hasAttachment, folder, after, before, invalidDate);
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
