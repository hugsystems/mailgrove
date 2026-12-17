using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Mailgrove.Index;

/// <summary>Plain-text extraction from HTML mail bodies (for the FTS body column).</summary>
internal static class HtmlText
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "script", "style", "head", "title", "template", "noscript" };

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "tr", "li", "ul", "ol", "table", "h1", "h2", "h3", "h4", "h5", "h6",
        "blockquote", "pre", "hr", "section", "article", "header", "footer", "td", "th",
    };

    public static string Extract(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = new HtmlParser().ParseDocument(html);
        var sb = new StringBuilder(Math.Min(html.Length, 1 << 20));
        Walk(doc.Body ?? (INode)doc.DocumentElement, sb);
        return Normalize(sb.ToString());
    }

    private static void Walk(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText t:
                    sb.Append(t.Data);
                    break;
                case IElement e:
                    if (Skipped.Contains(e.LocalName)) break;
                    var block = Blocks.Contains(e.LocalName);
                    if (block) sb.Append(e.LocalName is "td" or "th" ? '\t' : '\n');
                    Walk(e, sb);
                    if (block && e.LocalName is not ("td" or "th")) sb.Append('\n');
                    break;
            }
        }
    }

    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        int newlines = 0;
        bool lastSpace = false;
        foreach (var ch in s)
        {
            var c = ch == '\u00A0' ? ' ' : ch;
            if (c == '\n' || c == '\r')
            {
                if (newlines < 2) sb.Append('\n');
                newlines++;
                lastSpace = false;
            }
            else if (c == ' ' || c == '\t')
            {
                if (!lastSpace && newlines == 0 || !lastSpace && sb.Length > 0 && sb[^1] != '\n') sb.Append(' ');
                lastSpace = true;
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
                newlines = 0;
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}
