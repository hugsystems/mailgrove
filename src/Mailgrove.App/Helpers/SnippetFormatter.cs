using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.App.Helpers;

/// <summary>
/// Shapes an index snippet (plain text, hits between <see cref="SnippetMarkers.Start"/> and <see cref="SnippetMarkers.End"/>)
/// for the hit list: normalizes whitespace, shortens at word boundaries around the first hit and adds "…" where text
/// was cut. The result uses the same markers. Pure logic, no UI dependencies.
/// </summary>
public static class SnippetFormatter
{
    public const string Ellipsis = "…";

    public static string Shape(string? markup, int maxChars = 160)
    {
        if (string.IsNullOrEmpty(markup)) return "";
        var (chars, marks, leading, trailing) = Parse(markup);
        Normalize(chars, marks);
        if (chars.Count == 0) return "";

        var start = 0;
        var end = chars.Count;
        if (chars.Count > maxChars)
        {
            var firstMark = marks.IndexOf(true);
            var anchor = firstMark < 0 ? 0 : firstMark;
            start = Math.Max(0, anchor - maxChars / 4);
            end = Math.Min(chars.Count, start + maxChars);
            start = Math.Max(0, end - maxChars);

            // Move the start forward to the next word boundary (but never behind the first hit).
            if (start > 0 && chars[start - 1] != ' ')
            {
                var s = start;
                while (s < anchor && chars[s] != ' ') s++;
                if (s < anchor) start = s + 1;
            }
            // Move the end back to the previous word boundary (but keep the first hit inside).
            if (end < chars.Count && chars[end] != ' ')
            {
                var minEnd = firstMark < 0 ? start + 1 : MarkEnd(marks, firstMark);
                var e = end;
                while (e > minEnd && chars[e - 1] != ' ') e--;
                if (e > minEnd) end = e;
            }
            while (start < end && chars[start] == ' ') start++;
            while (end > start && chars[end - 1] == ' ') end--;
        }

        var sb = new StringBuilder();
        if (start > 0 || leading) sb.Append(Ellipsis);
        AppendMarkup(sb, chars, marks, start, end);
        if (end < chars.Count || trailing) sb.Append(Ellipsis);
        return sb.ToString();
    }

    private static int MarkEnd(List<bool> marks, int from)
    {
        var i = from;
        while (i < marks.Count && marks[i]) i++;
        return i;
    }

    private static (List<char> Chars, List<bool> Marks, bool Leading, bool Trailing) Parse(string markup)
    {
        var chars = new List<char>(markup.Length);
        var marks = new List<bool>(markup.Length);
        var marked = false;
        foreach (var c in markup)
        {
            if (c == SnippetMarkers.Start) { marked = true; continue; }
            if (c == SnippetMarkers.End) { marked = false; continue; }
            chars.Add(c);
            marks.Add(marked);
        }

        // An ellipsis already delivered by the index counts as "text was cut".
        var leading = false;
        var trailing = false;
        TrimEdges(chars, marks, ref leading, ref trailing);
        return (chars, marks, leading, trailing);
    }

    private static void TrimEdges(List<char> chars, List<bool> marks, ref bool leading, ref bool trailing)
    {
        while (chars.Count > 0 && (char.IsWhiteSpace(chars[0]) || chars[0] == '…' || chars[0] == '.' && IsDots(chars, 0, forward: true)))
        {
            if (chars[0] != ' ' && !char.IsWhiteSpace(chars[0])) leading = true;
            chars.RemoveAt(0); marks.RemoveAt(0);
        }
        while (chars.Count > 0 && (char.IsWhiteSpace(chars[^1]) || chars[^1] == '…' || chars[^1] == '.' && IsDots(chars, chars.Count - 1, forward: false)))
        {
            if (!char.IsWhiteSpace(chars[^1])) trailing = true;
            chars.RemoveAt(chars.Count - 1); marks.RemoveAt(marks.Count - 1);
        }
    }

    /// <summary>True when the '.' at <paramref name="i"/> belongs to a run of three dots ("..."), i.e. an ASCII ellipsis.</summary>
    private static bool IsDots(List<char> chars, int i, bool forward)
    {
        var run = 0;
        for (var k = i; k >= 0 && k < chars.Count && chars[k] == '.'; k += forward ? 1 : -1) run++;
        return run >= 3;
    }

    /// <summary>Collapses every whitespace run (incl. line breaks, tabs, nbsp) to one space and trims the ends.</summary>
    private static void Normalize(List<char> chars, List<bool> marks)
    {
        var outC = new List<char>(chars.Count);
        var outM = new List<bool>(chars.Count);
        var i = 0;
        while (i < chars.Count)
        {
            if (!char.IsWhiteSpace(chars[i])) { outC.Add(chars[i]); outM.Add(marks[i]); i++; continue; }
            var j = i;
            while (j < chars.Count && char.IsWhiteSpace(chars[j])) j++;
            // One space per run; it belongs to a hit only when the hit continues on both sides (multi-word phrase).
            if (outC.Count > 0 && j < chars.Count) { outC.Add(' '); outM.Add(marks[i - 1] && marks[j]); }
            i = j;
        }
        while (outC.Count > 0 && outC[^1] == ' ') { outC.RemoveAt(outC.Count - 1); outM.RemoveAt(outM.Count - 1); }
        chars.Clear(); chars.AddRange(outC);
        marks.Clear(); marks.AddRange(outM);
    }

    private static void AppendMarkup(StringBuilder sb, List<char> chars, List<bool> marks, int start, int end)
    {
        var i = start;
        while (i < end)
        {
            var m = marks[i];
            var j = i;
            while (j < end && marks[j] == m) j++;
            var text = new string(chars.GetRange(i, j - i).ToArray());
            if (m) sb.Append(SnippetMarkers.Start).Append(text).Append(SnippetMarkers.End); else sb.Append(text);
            i = j;
        }
    }
}
