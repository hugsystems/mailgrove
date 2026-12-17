using System.Text.RegularExpressions;

namespace Mailgrove.Updates;

public enum NoteBlockKind { Heading, Paragraph, Bullet }

/// <summary>A piece of inline text. <see cref="Url"/> is set for links.</summary>
public sealed record NoteSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Url = null);

public sealed record NoteBlock(NoteBlockKind Kind, int Level, IReadOnlyList<NoteSpan> Spans);

/// <summary>
/// Turns the Markdown of a GitHub release (headings, bullets, bold, italic, code, links) into blocks the dialog can show as
/// formatted text. Only what GitHub's generated notes and our hand-written ones use; anything else stays plain text.
/// </summary>
public static partial class ReleaseNotes
{
    /// <summary>Marker line in the notes of a critical release (set by the release workflow for the label <c>release:critical</c>).</summary>
    public const string CriticalMarker = "mailgrove:critical";

    public static bool IsCritical(string? markdown) => markdown?.Contains(CriticalMarker, StringComparison.OrdinalIgnoreCase) == true;

    public static IReadOnlyList<NoteBlock> Parse(string? markdown)
    {
        var blocks = new List<NoteBlock>();
        if (string.IsNullOrWhiteSpace(markdown)) return blocks;
        var text = HtmlComment().Replace(markdown.Replace("\r\n", "\n"), "");
        var paragraph = new List<string>();

        void Flush()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, 0, Inline(string.Join(' ', paragraph))));
            paragraph.Clear();
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) { Flush(); continue; }
            var heading = HeadingLine().Match(line);
            if (heading.Success)
            {
                Flush();
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, heading.Groups[1].Length, Inline(heading.Groups[2].Value)));
                continue;
            }
            var bullet = BulletLine().Match(line);
            if (bullet.Success)
            {
                Flush();
                blocks.Add(new NoteBlock(NoteBlockKind.Bullet, 0, Inline(bullet.Groups[1].Value)));
                continue;
            }
            paragraph.Add(line.Trim());
        }
        Flush();
        return blocks;
    }

    /// <summary>The same text without any formatting, for places that cannot show it (CLI, tooltips).</summary>
    public static string ToPlainText(string? markdown) =>
        string.Join(Environment.NewLine, Parse(markdown).Select(b =>
            (b.Kind == NoteBlockKind.Bullet ? "- " : "") + string.Concat(b.Spans.Select(s => s.Text))));

    private static List<NoteSpan> Inline(string text)
    {
        var spans = new List<NoteSpan>();
        var position = 0;
        foreach (Match m in InlineToken().Matches(text))
        {
            if (m.Index > position) spans.Add(new NoteSpan(text[position..m.Index]));
            if (m.Groups["code"].Success) spans.Add(new NoteSpan(m.Groups["code"].Value, Code: true));
            else if (m.Groups["bold"].Success) spans.Add(new NoteSpan(m.Groups["bold"].Value, Bold: true));
            else if (m.Groups["italic"].Success) spans.Add(new NoteSpan(m.Groups["italic"].Value, Italic: true));
            else if (m.Groups["label"].Success) spans.Add(new NoteSpan(m.Groups["label"].Value, Url: SafeUrl(m.Groups["target"].Value)));
            else spans.Add(new NoteSpan(m.Groups["bare"].Value, Url: SafeUrl(m.Groups["bare"].Value)));
            position = m.Index + m.Length;
        }
        if (position < text.Length) spans.Add(new NoteSpan(text[position..]));
        return spans;
    }

    /// <summary>Only http(s) links become clickable; anything else is shown as text.</summary>
    private static string? SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.AbsoluteUri : null;

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)] private static partial Regex HtmlComment();
    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")] private static partial Regex HeadingLine();
    [GeneratedRegex(@"^\s*[-*]\s+(.*)$")] private static partial Regex BulletLine();
    [GeneratedRegex(@"`(?<code>[^`]+)`|\*\*(?<bold>.+?)\*\*|(?<![\w*])\*(?<italic>[^*\s][^*]*?)\*(?![\w*])|\[(?<label>[^\]]+)\]\((?<target>[^)\s]+)\)|(?<bare>https?://[^\s)<>]+)")]
    private static partial Regex InlineToken();
}
