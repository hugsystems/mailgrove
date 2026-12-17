using Mailgrove.Contracts;

namespace Mailgrove.App.Helpers;

/// <summary>Splits text with <see cref="SnippetMarkers"/> into plain text and highlight ranges. Pure logic (testable).</summary>
public static class MarkedText
{
    public static (string Plain, IReadOnlyList<(int Start, int Length)> Ranges) Parse(string? marked)
    {
        if (string.IsNullOrEmpty(marked)) return ("", []);
        var plain = new System.Text.StringBuilder(marked.Length);
        var ranges = new List<(int, int)>();
        var start = -1;
        foreach (var c in marked)
        {
            if (c == SnippetMarkers.Start) { if (start < 0) start = plain.Length; continue; }
            if (c == SnippetMarkers.End)
            {
                if (start >= 0 && plain.Length > start) ranges.Add((start, plain.Length - start));
                start = -1;
                continue;
            }
            plain.Append(c);
        }
        // An unterminated hit (cut-off snippet) still counts up to the end.
        if (start >= 0 && plain.Length > start) ranges.Add((start, plain.Length - start));
        return (plain.ToString(), ranges);
    }

    /// <summary>The text without markers.</summary>
    public static string Strip(string? marked) => Parse(marked).Plain;
}
