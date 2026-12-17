using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Mailgrove.OutlookAddin.Pane
{
    internal struct TextSpan
    {
        public int Start;
        public int Length;
        public TextSpan(int start, int length) { Start = start; Length = length; }
        public int End { get { return Start + Length; } }
    }

    /// <summary>The one-line preview of a hit: text without the index's match markers, plus where the matches are.</summary>
    internal sealed class SnippetLine
    {
        public static readonly SnippetLine Empty = new SnippetLine("", new List<TextSpan>());
        public string Text { get; private set; }
        public List<TextSpan> Marks { get; private set; }
        public SnippetLine(string text, List<TextSpan> marks) { Text = text; Marks = marks; }
    }

    /// <summary>Text helpers of the hit list: snippet parsing (the index marks matches with private-use characters) and query words.</summary>
    internal static class HitText
    {
        /// <summary>The characters the index puts around a match in a snippet (Mailgrove.Contracts.SnippetMarkers, repeated here: the add-in has no reference to it).</summary>
        public const char MarkStart = '\uE000';
        public const char MarkEnd = '\uE001';
        public const int SnippetChars = 120;

        /// <summary>One line of at most <paramref name="maxChars"/> characters: whitespace collapsed, markers removed, match positions kept.</summary>
        public static SnippetLine ParseSnippet(string? raw, int maxChars = SnippetChars)
        {
            if (string.IsNullOrEmpty(raw)) return SnippetLine.Empty;
            var sb = new StringBuilder();
            var marks = new List<TextSpan>();
            var markFrom = -1;
            var cut = false;
            foreach (var c in raw!)
            {
                if (c == MarkStart) { markFrom = sb.Length; continue; }
                if (c == MarkEnd)
                {
                    if (markFrom >= 0 && sb.Length > markFrom) marks.Add(new TextSpan(markFrom, sb.Length - markFrom));
                    markFrom = -1;
                    continue;
                }
                if (sb.Length >= maxChars) { cut = true; break; }
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                {
                    if (sb.Length == 0 || sb[sb.Length - 1] == ' ') { if (markFrom == sb.Length) markFrom = sb.Length; continue; }
                    sb.Append(' ');
                }
                else sb.Append(c);
            }
            if (markFrom >= 0 && sb.Length > markFrom) marks.Add(new TextSpan(markFrom, sb.Length - markFrom));
            while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
            if (cut) sb.Append('…');
            var text = sb.ToString();
            marks.RemoveAll(m => m.Start >= text.Length);
            for (var i = 0; i < marks.Count; i++) if (marks[i].End > text.Length) marks[i] = new TextSpan(marks[i].Start, text.Length - marks[i].Start);
            return new SnippetLine(text, marks);
        }

        private static readonly Regex TokenPattern = new Regex("(?:(?<op>[A-Za-z]+):)?(?:\"(?<q>[^\"]+)\"|(?<w>[^\\s\"]+))", RegexOptions.Compiled);

        /// <summary>The words of a query that can be highlighted: quoted phrases and plain words, operators (<c>from:</c>, <c>has:</c> …) removed, no AND/OR/NOT.</summary>
        public static List<string> QueryTerms(string? query)
        {
            var terms = new List<string>();
            if (string.IsNullOrWhiteSpace(query)) return terms;
            foreach (Match m in TokenPattern.Matches(query!))
            {
                var op = m.Groups["op"].Value;
                if (string.Equals(op, "has", StringComparison.OrdinalIgnoreCase)) continue;
                var value = m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["w"].Value;
                value = value.Trim().TrimStart('-').TrimEnd('*');
                if (value.Length < 2) continue;
                if (op.Length == 0 && (value == "AND" || value == "OR" || value == "NOT")) continue;
                if (!terms.Exists(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase))) terms.Add(value);
            }
            return terms;
        }

        /// <summary>Spans of <paramref name="text"/> where one of the terms occurs (case-insensitive), overlapping spans merged, sorted.</summary>
        public static List<TextSpan> FindTerms(string? text, IList<string> terms)
        {
            var spans = new List<TextSpan>();
            if (string.IsNullOrEmpty(text) || terms == null) return spans;
            foreach (var term in terms)
            {
                var from = 0;
                while (from < text!.Length)
                {
                    var i = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
                    if (i < 0) break;
                    spans.Add(new TextSpan(i, term.Length));
                    from = i + term.Length;
                }
            }
            return Merge(spans);
        }

        public static List<TextSpan> Merge(List<TextSpan> spans)
        {
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));
            var merged = new List<TextSpan>();
            foreach (var s in spans)
            {
                if (merged.Count > 0 && s.Start <= merged[merged.Count - 1].End)
                {
                    var last = merged[merged.Count - 1];
                    merged[merged.Count - 1] = new TextSpan(last.Start, Math.Max(last.End, s.End) - last.Start);
                }
                else merged.Add(s);
            }
            return merged;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return Math.Max(1, (long)Math.Round(bytes / 1024.0)) + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.#", Loc.Culture) + " MB";
        }

        /// <summary>
        /// One date format for the whole pane: today the time, yesterday "Yesterday", within the last 7 days the weekday, otherwise the short date.
        /// All in the current UI language.
        /// </summary>
        public static string FormatListDate(DateTimeOffset date, DateTime now)
        {
            var culture = Loc.Culture;
            var local = date.ToLocalTime().DateTime;
            var days = (now.Date - local.Date).Days;
            if (days == 0) return local.ToString("t", culture);
            if (days == 1) return Loc.Addin("Pane.Yesterday");
            if (days > 1 && days < 7) return local.ToString("dddd", culture);
            return local.ToString("d", culture);
        }
    }

    /// <summary>Gives the native scroll bars of a control the dark look in the dark theme (and the normal one otherwise).</summary>
    internal static class NativeTheme
    {
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

        public static void Apply(Control control, bool dark)
        {
            try
            {
                if (control.IsHandleCreated) SetWindowTheme(control.Handle, dark ? "DarkMode_Explorer" : "Explorer", null);
                else control.HandleCreated += (s, e) => { try { SetWindowTheme(control.Handle, dark ? "DarkMode_Explorer" : "Explorer", null); } catch (Exception) { /* cosmetic only */ } };
            }
            catch (Exception) { /* cosmetic only */ }
        }
    }

    /// <summary>Single-line text with quiet highlights behind the matched words (GDI text rendering, same look as the other pane text).</summary>
    internal static class TextPaint
    {
        private const TextFormatFlags Measure = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.Left;

        public static int Width(Graphics g, string text, Font font)
        {
            if (text.Length == 0) return 0;
            // A trailing space is not measured by GDI: a probe character keeps it.
            var probe = TextRenderer.MeasureText(g, text + "x", font, new Size(int.MaxValue, int.MaxValue), Measure).Width;
            return probe - TextRenderer.MeasureText(g, "x", font, new Size(int.MaxValue, int.MaxValue), Measure).Width;
        }

        /// <summary>Draws <paramref name="text"/> left aligned and vertically centred, cut with an ellipsis where it does not fit.</summary>
        public static void DrawLine(Graphics g, string text, Font font, Rectangle bounds, Color color, Color tint, IList<TextSpan>? marks)
        {
            if (text.Length == 0 || bounds.Width <= 4) return;
            var shown = Fit(g, text, font, bounds.Width);
            if (marks != null && marks.Count > 0)
            {
                var lineH = font.Height;
                var top = bounds.Y + Math.Max(0, (bounds.Height - lineH) / 2);
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(tint))
                    foreach (var m in marks)
                    {
                        var end = Math.Min(m.End, shown.Length);
                        if (m.Start >= end) continue;
                        var x0 = bounds.X + Width(g, shown.Substring(0, m.Start), font);
                        var x1 = bounds.X + Width(g, shown.Substring(0, end), font);
                        var r = new Rectangle(x0 - 1, top, Math.Max(3, x1 - x0 + 2), lineH);
                        using (var path = Rounded(r, 3)) g.FillPath(brush, path);
                    }
                g.SmoothingMode = old;
            }
            TextRenderer.DrawText(g, shown, font, bounds, color, Measure | TextFormatFlags.VerticalCenter);
        }

        /// <summary>The longest start of <paramref name="text"/> that fits (with "…" when cut).</summary>
        public static string Fit(Graphics g, string text, Font font, int width)
        {
            if (Width(g, text, font) <= width) return text;
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (Width(g, text.Substring(0, mid).TrimEnd() + "…", font) <= width) lo = mid; else hi = mid - 1;
            }
            return lo <= 0 ? "…" : text.Substring(0, lo).TrimEnd() + "…";
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            var d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
