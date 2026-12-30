using System.Globalization;
using System.Text;

namespace Mailgrove.Contracts;

/// <summary>
/// U6: the operators of the search box, in one place. The index parser (<c>SearchQueryBuilder</c>), the advanced search panel
/// (<see cref="AdvancedSearchFields"/>) and the highlighter all read this list, so they cannot drift apart.
/// </summary>
public static class SearchOperators
{
    /// <summary>Operators that search one field of the email. Value = the FTS5 column of the index.</summary>
    public static readonly IReadOnlyDictionary<string, string> Columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["from"] = "from_addr", ["von"] = "from_addr",   // L10N-DATA: German search keyword
        // To and Cc are one field in the index, so "to:" and "cc:" both look at all recipients.
        ["to"] = "to_addr", ["an"] = "to_addr", ["cc"] = "to_addr",   // L10N-DATA: German search keyword
        ["subject"] = "subject", ["betreff"] = "subject",   // L10N-DATA: German search keyword
        ["body"] = "body", ["inhalt"] = "body",   // L10N-DATA: German search keyword
        ["attachment"] = "attachments", ["anlage"] = "attachments",   // L10N-DATA: German search keyword
    };

    public static readonly IReadOnlyCollection<string> Has = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "has", "hat" };   // L10N-DATA: German search keyword
    public static readonly IReadOnlyCollection<string> Folder = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "folder", "ordner" };   // L10N-DATA: German search keyword
    /// <summary>What may follow "has:" for "has an attachment".</summary>
    public static readonly IReadOnlyCollection<string> AttachmentValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "attachment", "attachments", "anhang", "anhänge", "anhaenge" };   // L10N-DATA: German search keywords

    public static readonly IReadOnlyCollection<string> After = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "after" };
    public static readonly IReadOnlyCollection<string> Before = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "before" };

    public static bool IsOperator(string name) =>
        Columns.ContainsKey(name) || Has.Contains(name) || Folder.Contains(name) || After.Contains(name) || Before.Contains(name);

    /// <summary>"2026-03-31" (ISO, day precision). Other formats are not dates here.</summary>
    public static bool TryParseDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>What may follow after: and before: is a day (2024-03-31), a month (2024-03) or a year (2024), given as its first and last day.</summary>
    public static bool TryParsePeriod(string? text, out DateOnly first, out DateOnly last)
    {
        last = default;
        var t = text?.Trim();
        if (TryParseDay(t, out first)) { last = first; return true; }
        if (DateOnly.TryParseExact(t, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out first))
        {
            last = new DateOnly(first.Year, first.Month, DateTime.DaysInMonth(first.Year, first.Month));
            return true;
        }
        if (!DateOnly.TryParseExact(t, "yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out first)) return false;
        last = new DateOnly(first.Year, 12, 31);
        return true;
    }

    /// <summary>The after: and before: terms whose value is no date, as typed. A term without a value is still being typed and is not in the list.</summary>
    public static IReadOnlyList<string> InvalidDates(string? text) =>
        AdvancedSearchFields.Tokenize(text ?? "")
            .Where(t => t.Op is { } op && (After.Contains(op) || Before.Contains(op)) && t.Value.Trim().Length > 0 && !TryParsePeriod(t.Value, out _, out _))
            .Select(t => t.Raw).ToList();

    /// <summary>The first instant of a day in local time. The very first day has none in most time zones: the earliest instant there is.</summary>
    public static DateTimeOffset DayStart(DateOnly day)
    {
        if (day <= DateOnly.MinValue.AddDays(1)) return DateTimeOffset.MinValue;
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>The last second of a day in local time (for limits that include it).</summary>
    public static DateTimeOffset DayEnd(DateOnly day)
    {
        if (day >= DateOnly.MaxValue.AddDays(-1)) return DateTimeOffset.MaxValue;
        var next = DayStart(day.AddDays(1));
        return next == DateTimeOffset.MinValue ? next : next.AddSeconds(-1);
    }

    public static string FormatDay(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// The fields of the advanced search panel (U6). All set fields are combined with AND. <see cref="ToQueryText"/> writes the equivalent
/// text for the search box (so the user learns the syntax), <see cref="Parse"/> reads the box back into the fields. Operators the panel has
/// no field for (<c>body:</c>, <c>cc:</c> ...) stay in <see cref="Other"/> and are written back unchanged.
/// </summary>
public sealed record AdvancedSearchFields
{
    public string From { get; init; } = "";
    /// <summary>To and Cc: the index keeps both in one field.</summary>
    public string ToCc { get; init; } = "";
    public string Subject { get; init; } = "";
    /// <summary>Free words: found in subject, sender, recipients, body and attachments.</summary>
    public string Words { get; init; } = "";
    /// <summary>The words must appear in exactly this order (written as a "phrase").</summary>
    public bool ExactPhrase { get; init; }
    public DateOnly? After { get; init; }
    public DateOnly? Before { get; init; }
    public bool HasAttachment { get; init; }
    public string AttachmentName { get; init; } = "";
    public string Folder { get; init; } = "";
    /// <summary>Operator terms the panel has no field for, kept as typed.</summary>
    public string Other { get; init; } = "";

    public bool IsEmpty => this == new AdvancedSearchFields();

    public string ToQueryText()
    {
        var parts = new List<string>();
        Add(parts, "from", From);
        Add(parts, "to", ToCc);
        Add(parts, "subject", Subject);
        Add(parts, "attachment", AttachmentName);
        Add(parts, "folder", Folder);
        if (After is { } a) parts.Add("after:" + SearchOperators.FormatDay(a));
        if (Before is { } b) parts.Add("before:" + SearchOperators.FormatDay(b));
        if (HasAttachment) parts.Add("has:attachment");
        if (Other.Trim().Length > 0) parts.Add(Other.Trim());
        var words = Words.Trim();
        if (words.Length > 0) parts.Add(ExactPhrase ? Quote(words, true) : words);
        return string.Join(' ', parts);
    }

    private static void Add(List<string> parts, string op, string value)
    {
        var v = value.Trim();
        if (v.Length > 0) parts.Add(op + ":" + Quote(v, false));
    }

    /// <summary>Quotes a value that has spaces or quote characters (inner quotes are dropped: the syntax has no escape).</summary>
    private static string Quote(string v, bool force)
    {
        v = v.Replace("\"", "");
        return force || v.Any(char.IsWhiteSpace) ? "\"" + v + "\"" : v;
    }

    /// <summary>Reads the text of the search box into the fields. Never throws; what is not understood stays in the words.</summary>
    public static AdvancedSearchFields Parse(string? text)
    {
        var f = new AdvancedSearchFields();
        var words = new List<string>();
        var rawWords = new List<string>();
        var other = new List<string>();
        bool exact = false;
        var from = new List<string>(); var to = new List<string>(); var subject = new List<string>();
        var att = new List<string>(); var folder = new List<string>();
        foreach (var (op, value, quoted, raw) in Tokenize(text ?? ""))
        {
            if (op is null)
            {
                if (value.Trim().Length == 0) continue;   // an empty or lone quote says nothing
                if (quoted) exact = true;
                words.Add(value);
                rawWords.Add(raw);
                continue;
            }
            var name = op;
            if (name.Equals("cc", StringComparison.OrdinalIgnoreCase)) other.Add(raw);   // searches the same field as to:, but stays as typed
            else if (SearchOperators.Columns.TryGetValue(name, out var column) && column is "from_addr" or "to_addr" or "subject" or "attachments")
            {
                switch (column)
                {
                    case "from_addr": from.Add(value); break;
                    case "to_addr": to.Add(value); break;
                    case "subject": subject.Add(value); break;
                    default: att.Add(value); break;
                }
            }
            else if (SearchOperators.Folder.Contains(name)) folder.Add(value);
            else if (SearchOperators.After.Contains(name) && SearchOperators.TryParsePeriod(value, out var a, out _)) f = f with { After = a };
            else if (SearchOperators.Before.Contains(name) && SearchOperators.TryParsePeriod(value, out _, out var b)) f = f with { Before = b };
            else if (SearchOperators.Has.Contains(name) && SearchOperators.AttachmentValues.Contains(value.Trim()))
                f = f with { HasAttachment = true };
            else other.Add(raw);
        }
        // a quoted phrase only counts as "exact" when it is the only free text; mixed text stays as typed
        var plain = words.Count == 1 && exact;
        return f with
        {
            From = string.Join(' ', from), ToCc = string.Join(' ', to), Subject = string.Join(' ', subject),
            AttachmentName = string.Join(' ', att), Folder = string.Join(' ', folder),
            Words = plain ? words[0] : string.Join(' ', rawWords),
            ExactPhrase = plain,
            Other = string.Join(' ', other),
        };
    }

    /// <summary>Splits the text into tokens: optional operator, value (without quotes), whether it was quoted, the token as typed.</summary>
    internal static IEnumerable<(string? Op, string Value, bool Quoted, string Raw)> Tokenize(string input)
    {
        int i = 0, n = input.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(input[i])) { i++; continue; }
            var start = i;
            string? op = null;
            if (input[i] != '"')
            {
                int j = i;
                while (j < n && !char.IsWhiteSpace(input[j]) && input[j] != ':' && input[j] != '"') j++;
                if (j < n && input[j] == ':' && j > i && SearchOperators.IsOperator(input[i..j])) { op = input[i..j]; i = j + 1; }
            }
            string value; var quoted = false;
            if (i < n && input[i] == '"')
            {
                quoted = true;
                var end = input.IndexOf('"', i + 1);
                if (end < 0) { value = input[(i + 1)..]; i = n; }
                else { value = input.Substring(i + 1, end - i - 1); i = end + 1; }
            }
            else
            {
                int j = i;
                while (j < n && !char.IsWhiteSpace(input[j])) j++;
                value = input[i..j];
                i = j;
            }
            yield return (op, value, quoted, input[start..i]);
        }
    }
}
