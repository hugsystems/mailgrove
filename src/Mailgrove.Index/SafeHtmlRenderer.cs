using System.Text;
using System.Text.RegularExpressions;
using Ganss.Xss;
using Mailgrove.Contracts;

namespace Mailgrove.Index;

/// <summary>
/// Turns a mail body into a complete HTML document for WebView2: sanitized (HtmlSanitizer/AngleSharp allow-list),
/// remote URLs blocked unless allowed, cid: images inlined as data: URIs, strict CSP meta tag.
/// The CSP is a second line of defence; the host additionally blocks network access via WebResourceRequested.
/// </summary>
internal static partial class SafeHtmlRenderer
{
    private static readonly HashSet<string> ImageMimes = new(StringComparer.OrdinalIgnoreCase)
        { "image/png", "image/jpeg", "image/jpg", "image/gif", "image/bmp", "image/webp", "image/x-icon", "image/vnd.microsoft.icon" };

    public static RenderedHtml Render(string? html, string text, IReadOnlyDictionary<string, (string ContentType, byte[] Data)> inline, bool allowRemote)
    {
        var blocked = new BlockCounter();
        string body = html != null
            ? SanitizeHtml(html, inline, allowRemote, blocked)
            : PlainTextToHtml(text);
        return new RenderedHtml(Wrap(body, allowRemote), blocked.Count);
    }

    /// <summary>Counts remote resources (images, CSS urls) that were removed.</summary>
    private sealed class BlockCounter { public int Count; }

    // ------------------------------------------------------------------ plain text

    private static string PlainTextToHtml(string text)
    {
        var sb = new StringBuilder(text.Length + 128);
        sb.Append("<pre class=\"plain\">");
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\0': break;
                default: sb.Append(c); break;
            }
        }
        sb.Append("</pre>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ html

    private static string SanitizeHtml(string html, IReadOnlyDictionary<string, (string ContentType, byte[] Data)> inline, bool allowRemote, BlockCounter blocked)
    {
        var s = new HtmlSanitizer();

        // Tags: default allow-list plus <style> (CSS is filtered below). Everything dangerous stays out.
        s.AllowedTags.Add("style");
        foreach (var t in new[] { "script", "iframe", "frame", "frameset", "object", "embed", "form", "input", "button", "select",
                                  "textarea", "link", "meta", "base", "applet", "audio", "video", "source", "track", "svg", "math" })
            s.AllowedTags.Remove(t);

        s.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "cid", "data" }) s.AllowedSchemes.Add(scheme);

        // Mails rely on class + <style> blocks and legacy presentation attributes.
        foreach (var a in new[] { "class", "bgcolor", "align", "valign", "width", "height", "cellpadding", "cellspacing", "border", "color", "face", "size", "dir", "lang" })
            s.AllowedAttributes.Add(a);
        s.AllowedAttributes.Remove("srcset");
        s.AllowedAttributes.Remove("ping");
        s.AllowedAttributes.Remove("formaction");
        s.AllowDataAttributes = false;

        s.FilterUrl += (_, e) =>
        {
            var url = e.OriginalUrl?.Trim() ?? "";
            var tag = e.Tag?.LocalName?.ToLowerInvariant();
            bool isLink = tag == "a" || tag == "area";

            if (url.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            {
                var cid = url[4..].Trim().Trim('<', '>');
                if (!inline.TryGetValue(cid, out var img)) cid = Uri.UnescapeDataString(cid);
                if (inline.TryGetValue(cid, out img) && ImageMimes.Contains(img.ContentType) && !isLink)
                    e.SanitizedUrl = "data:" + img.ContentType + ";base64," + Convert.ToBase64String(img.Data);
                else e.SanitizedUrl = null;
                return;
            }
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                e.SanitizedUrl = !isLink && IsImageDataUri(url) ? url : null;
                return;
            }
            if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("//", StringComparison.Ordinal))
            {
                // Links stay (they open externally on click); anything that would be fetched automatically is blocked.
                e.SanitizedUrl = isLink || allowRemote ? e.SanitizedUrl ?? url : null;
                if (e.SanitizedUrl is null && !isLink) blocked.Count++;
                if (e.SanitizedUrl != null && url.StartsWith("//", StringComparison.Ordinal) && !isLink) e.SanitizedUrl = "https:" + url;
                return;
            }
            if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) { e.SanitizedUrl = isLink ? url : null; return; }
            // Relative URLs and everything else: nothing to resolve against, drop.
            e.SanitizedUrl = null;
        };

        s.PostProcessNode += (_, e) =>
        {
            if (e.Node is AngleSharp.Dom.IElement el)
            {
                if (el.LocalName == "img" && ReplaceDeadImage(el, e))
                    return;
                if (el.LocalName == "a")
                {
                    el.SetAttribute("rel", "noopener noreferrer");
                    el.SetAttribute("target", "_blank");
                }
                // Defence in depth: <style> content is not URL-filtered by the sanitizer.
                if (el.LocalName == "style") el.TextContent = FilterCss(el.TextContent, allowRemote, blocked);
                var style = el.GetAttribute("style");
                if (style != null) el.SetAttribute("style", FilterCss(style, allowRemote, blocked));
            }
        };

        var cleaned = s.Sanitize(html);
        return cleaned;
    }

    /// <summary>
    /// An &lt;img&gt; whose source was blocked has no src left and draws as a stray dot. Such an image is removed; with an alt text it
    /// becomes a small placeholder showing that text. A remote 1x1 pixel (tracking) is removed in any case. Returns true if the node
    /// was replaced.
    /// </summary>
    private static bool ReplaceDeadImage(AngleSharp.Dom.IElement img, Ganss.Xss.PostProcessNodeEventArgs e)
    {
        var src = img.GetAttribute("src")?.Trim() ?? "";
        var remoteOrMissing = src.Length == 0 || src.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                              || src.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || src.StartsWith("//", StringComparison.Ordinal);
        // The sanitizer keeps the node when the replacement list is empty, so "remove" is a replacement by an empty text node.
        if (remoteOrMissing && IsTinyImage(img))
        {
            e.ReplacementNodes.Clear();
            e.ReplacementNodes.Add(e.Document.CreateTextNode(""));
            return true;
        }
        if (src.Length > 0) return false;

        e.ReplacementNodes.Clear();
        var alt = img.GetAttribute("alt")?.Trim();
        if (!string.IsNullOrEmpty(alt))
        {
            var span = e.Document.CreateElement("span");
            span.SetAttribute("class", "blocked-img");
            span.SetAttribute("title", "Externes Bild blockiert");
            span.TextContent = "[" + alt + "]";
            e.ReplacementNodes.Add(span);
        }
        else
        {
            e.ReplacementNodes.Add(e.Document.CreateTextNode(""));
        }
        return true;
    }

    /// <summary>width and height (attributes or inline style) are both 0 or 1 pixel.</summary>
    private static bool IsTinyImage(AngleSharp.Dom.IElement img)
    {
        static int? Px(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var m = PixelRegex().Match(value);
            return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
        }

        var style = img.GetAttribute("style") ?? "";
        var w = Px(img.GetAttribute("width")) ?? Px(StyleSizeRegex("width").Match(style).Groups[1].Value);
        var h = Px(img.GetAttribute("height")) ?? Px(StyleSizeRegex("height").Match(style).Groups[1].Value);
        return w is <= 1 && h is <= 1;
    }

    private static Regex StyleSizeRegex(string property) =>
        new($@"(?<![\w-]){property}\s*:\s*(\d+\s*(?:px)?)\s*(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"^\s*(\d+)\s*(?:px)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PixelRegex();

    private static bool IsImageDataUri(string url)
    {
        var comma = url.IndexOf(',');
        if (comma < 0) return false;
        var header = url[5..comma];
        var mime = header.Split(';')[0].Trim();
        return ImageMimes.Contains(mime);
    }

    /// <summary>Removes @import, expression(), javascript:, behavior and (unless allowed) any non-data url().</summary>
    internal static string FilterCss(string css, bool allowRemote) => FilterCss(css, allowRemote, null);

    private static string FilterCss(string css, bool allowRemote, BlockCounter? blocked)
    {
        if (string.IsNullOrEmpty(css)) return css;
        css = ImportRegex().Replace(css, "");
        css = DangerousCssRegex().Replace(css, "x-blocked");
        css = UrlRegex().Replace(css, m =>
        {
            var url = m.Groups["u"].Value.Trim().Trim('"', '\'').Trim();
            if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && IsImageDataUri(url)) return m.Value;
            if (allowRemote && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                return m.Value;
            if (blocked != null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                    || url.StartsWith("//", StringComparison.Ordinal)))
                blocked.Count++;
            return "none";
        });
        return css;
    }

    [GeneratedRegex(@"@import\b[^;{}]*(;|(?=\}))", RegexOptions.IgnoreCase)]
    private static partial Regex ImportRegex();

    [GeneratedRegex(@"expression\s*\(|javascript\s*:|vbscript\s*:|behaviou?r\s*:|-moz-binding", RegexOptions.IgnoreCase)]
    private static partial Regex DangerousCssRegex();

    [GeneratedRegex(@"url\s*\(\s*(?<u>""[^""]*""|'[^']*'|[^)]*)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    // ------------------------------------------------------------------ document

    private static string Wrap(string body, bool allowRemote)
    {
        var remote = allowRemote ? " https: http:" : "";
        var csp = $"default-src 'none'; img-src data:{remote}; style-src 'unsafe-inline'; font-src data:{remote}; " +
                  "base-uri 'none'; form-action 'none'";
        return "<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n" +
               $"<meta http-equiv=\"Content-Security-Policy\" content=\"{csp}\">\n" +
               "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n" +
               "<style>html{background:#fff;color:#1b1b1b}body{font-family:'Segoe UI',Arial,sans-serif;font-size:14px;margin:12px;overflow-wrap:anywhere}" +
               "img{max-width:100%;height:auto}table{max-width:100%}" +
               "pre.plain{white-space:pre-wrap;word-wrap:break-word;font-family:Consolas,'Cascadia Mono',monospace;font-size:13px;margin:0}" +
               "blockquote{border-left:3px solid #ccc;margin:8px 0;padding-left:10px;color:#555}</style>\n" +
               "</head>\n<body>\n" + body + "\n</body>\n</html>\n";
    }
}
