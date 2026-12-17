using System.Text;
using Mailgrove.Contracts;
using MimeKit;

namespace Mailgrove.Index.Tests;

public class RenderSafeHtmlTests
{
    private readonly MessageParser _parser = new();

    private string Render(string html, bool allowRemote = false, Action<BodyBuilder>? tweak = null)
    {
        var m = TestMail.Simple("S", "");
        var b = new BodyBuilder { HtmlBody = html };
        tweak?.Invoke(b);
        m.Body = b.ToMessageBody();
        return _parser.RenderSafeHtml(TestMail.ToStream(m), MessageFormat.Eml, allowRemote).Html;
    }

    private RenderedHtml Rendered(string html, bool allowRemote = false)
    {
        var m = TestMail.Simple("S", "");
        m.Body = new BodyBuilder { HtmlBody = html }.ToMessageBody();
        return _parser.RenderSafeHtml(TestMail.ToStream(m), MessageFormat.Eml, allowRemote);
    }

    [Fact]
    public void BlockedRemoteCount_CountsImagesAndCssUrls_NotLinks()
    {
        var r = Rendered("<p><a href=\"https://example.test/x\">Link</a><img src=\"https://cdn.example.test/a.png\">" +
                         "<img src=\"http://cdn.example.test/b.png\"><div style=\"background:url(https://cdn.example.test/c.png)\">x</div></p>" +
                         "<style>.k{background-image:url('https://cdn.example.test/d.png')}</style>");
        Assert.Equal(4, r.BlockedRemoteCount);
    }

    [Fact]
    public void BlockedRemoteCount_IsZero_WhenRemoteAllowed_OrNothingRemote()
    {
        const string html = "<p><img src=\"https://cdn.example.test/a.png\"></p>";
        Assert.Equal(0, Rendered(html, allowRemote: true).BlockedRemoteCount);
        Assert.Equal(0, Rendered("<p>nur Text <a href=\"https://example.test\">Link</a></p>").BlockedRemoteCount);
        Assert.Equal(1, Rendered(html).BlockedRemoteCount);
    }

    [Fact]
    public void BlockedRemoteCount_IgnoresInlineAndDataImages()
    {
        var m = TestMail.Simple("S", "");
        var b = new BodyBuilder { HtmlBody = "<p><img src=\"cid:logo1\"><img src=\"data:image/png;base64,AAAA\"></p>" };
        b.LinkedResources.Add("logo.png", MessageParserTests.TinyPng(), ContentType.Parse("image/png")).ContentId = "logo1";
        m.Body = b.ToMessageBody();
        Assert.Equal(0, _parser.RenderSafeHtml(TestMail.ToStream(m), MessageFormat.Eml).BlockedRemoteCount);
    }

    [Fact]
    public void Is_Full_Document_With_Csp()
    {
        var o = Render("<p>Hallo</p>");
        Assert.StartsWith("<!DOCTYPE html>", o);
        Assert.Contains("Content-Security-Policy", o);
        Assert.Contains("default-src 'none'", o);
        Assert.Contains("<p>Hallo</p>", o);
        Assert.Contains("charset=\"utf-8\"", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Csp_Allows_Remote_Images_Only_When_Permitted()
    {
        Assert.DoesNotContain("https:", CspOf(Render("<p>x</p>", allowRemote: false)));
        Assert.Contains("https:", CspOf(Render("<p>x</p>", allowRemote: true)));
    }

    private static string CspOf(string doc)
    {
        var i = doc.IndexOf("Content-Security-Policy", StringComparison.Ordinal);
        var end = doc.IndexOf('>', i);
        return doc[i..end];
    }

    [Fact]
    public void Scripts_And_Handlers_Are_Removed()
    {
        var o = Render("<p onclick=\"evil()\">a</p><script>alert(1)</script><img src=\"data:image/png;base64,AAAA\" onerror=\"evil()\">" +
                       "<a href=\"javascript:evil()\">x</a><svg onload=\"evil()\"><script>evil()</script></svg>");
        Assert.DoesNotContain("<script", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alert(1)", o);
        Assert.DoesNotContain("onclick", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Iframe_Object_Embed_Form_Are_Removed()
    {
        var o = Render("<iframe src=\"https://evil.test/\"></iframe><object data=\"x.swf\"></object><embed src=\"x.swf\">" +
                       "<form action=\"https://evil.test/post\"><input name=\"a\"><button>Go</button></form><p>Rest</p>");
        foreach (var tag in new[] { "<iframe", "<object", "<embed", "<form", "<input", "<button" })
            Assert.DoesNotContain(tag, o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.test", o);
        Assert.Contains("Rest", o);
    }

    [Fact]
    public void Remote_Image_Blocked_By_Default_Allowed_On_Request()
    {
        const string h = "<img src=\"https://tracker.test/pixel.gif\"><img src=\"http://tracker.test/p2.gif\">";
        var blocked = Render(h);
        Assert.DoesNotContain("tracker.test", blocked);

        var allowed = Render(h, allowRemote: true);
        Assert.Contains("https://tracker.test/pixel.gif", allowed);
    }

    // ---- FX1 / N1: a blocked image leaves no empty <img> (it rendered as a stray dot) -------------------------------

    [Fact]
    public void N1_BlockedRemoteImage_WithoutAlt_IsRemovedCompletely()
    {
        var o = Render("<p>Text<img src=\"https://tracker.test/banner.png\"></p>");
        Assert.DoesNotContain("<img", o, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<p>Text</p>", o);
    }

    [Fact]
    public void N1_BlockedRemoteImage_WithAlt_BecomesASmallPlaceholderWithTheAltText()
    {
        var o = Render("<p><img src=\"https://cdn.test/logo.png\" alt=\"Firmenlogo\"></p>");
        Assert.DoesNotContain("<img", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdn.test", o);
        Assert.Contains("class=\"blocked-img\"", o);
        Assert.Contains("[Firmenlogo]", o);
    }

    [Theory]
    [InlineData("<img src=\"https://t.test/p.gif\" width=\"1\" height=\"1\">")]
    [InlineData("<img src=\"https://t.test/p.gif\" width=\"1px\" height=\"1px\" alt=\"\">")]
    [InlineData("<img src=\"https://t.test/p.gif\" width=\"0\" height=\"0\" alt=\"ignored\">")]
    [InlineData("<img src=\"https://t.test/p.gif\" style=\"width:1px;height:1px\">")]
    public void N1_TrackingPixel_IsRemovedCompletely_NoPlaceholder_AlsoWhenRemoteIsAllowed(string pixel)
    {
        var html = "<p>vorher" + pixel + "nachher</p>";
        foreach (var allowRemote in new[] { false, true })
        {
            var o = Render(html, allowRemote);
            Assert.DoesNotContain("<img", o, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("blocked-img", o);
            Assert.DoesNotContain("t.test", o);
            Assert.Contains("vorhernachher", o);
        }
        Assert.Equal(1, Rendered(html).BlockedRemoteCount);        // still reported as blocked
    }

    [Fact]
    public void N1_AllowedAndInlineImages_AreKept()
    {
        var allowed = Render("<p><img src=\"https://cdn.test/a.png\" width=\"200\" height=\"100\"></p>", allowRemote: true);
        Assert.Contains("https://cdn.test/a.png", allowed);
        Assert.Contains("<img", allowed);
        Assert.Contains("data:image/png", Render("<img src=\"data:image/png;base64,AAAA\" width=\"1\" height=\"2\">"));
    }

    [Fact]
    public void Srcset_Background_And_Link_Are_Blocked()
    {
        var o = Render("<img srcset=\"https://t.test/a.png 1x, https://t.test/b.png 2x\" src=\"x\">" +
                       "<table background=\"https://t.test/bg.png\"><tr><td>z</td></tr></table>" +
                       "<link rel=\"stylesheet\" href=\"https://t.test/s.css\">");
        Assert.DoesNotContain("t.test", o);
        Assert.DoesNotContain("<link", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Css_Url_In_Style_Attribute_And_Style_Block_Blocked()
    {
        var o = Render("<style>@import url(https://t.test/i.css); .a{background:url('https://t.test/b.png')} .b{color:red}</style>" +
                       "<div class=\"a b\" style=\"background-image:url(http://t.test/c.png); color:blue\">x</div>" +
                       "<div style=\"background:URL( &quot;https://t.test/d.png&quot; )\">y</div>");
        Assert.DoesNotContain("t.test", o);
        Assert.Contains("x</div>", o);
    }

    [Fact]
    public void Css_Expression_And_Javascript_Url_Removed()
    {
        var o = Render("<div style=\"width:expression(alert(1)); color:red\">x</div><div style=\"background:url(javascript:evil())\">y</div>");
        Assert.DoesNotContain("expression", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cid_Images_Are_Embedded_As_Data_Uri()
    {
        var o = Render("<p><img src=\"cid:logo1\"></p>", tweak: b =>
        {
            var r = b.LinkedResources.Add("logo.png", MessageParserTests.TinyPng(), ContentType.Parse("image/png"));
            r.ContentId = "logo1";
        });
        Assert.Contains("src=\"data:image/png;base64,iVBOR", o);
        Assert.DoesNotContain("cid:", o);
    }

    [Fact]
    public void Unknown_Cid_Is_Dropped()
    {
        var o = Render("<p><img src=\"cid:nope\">T</p>");
        Assert.DoesNotContain("cid:", o);
    }

    [Fact]
    public void Data_Uri_Of_Non_Image_Is_Removed()
    {
        var o = Render("<a href=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\">x</a><img src=\"data:image/png;base64,AAAA\">");
        Assert.DoesNotContain("data:text/html", o);
        Assert.Contains("data:image/png", o);
    }

    [Fact]
    public void Links_Are_Kept_And_Open_Externally_Safely()
    {
        var o = Render("<a href=\"https://example.test/page\">Link</a><a href=\"mailto:a@example.test\">M</a>");
        Assert.Contains("https://example.test/page", o);
        Assert.Contains("mailto:a@example.test", o);
        Assert.Contains("noopener", o);
    }

    [Fact]
    public void Plaintext_Mail_Becomes_Wrapped_Pre_And_Is_Escaped()
    {
        var m = TestMail.Simple("S", "Zeile 1 <b>nicht fett</b>\r\nZeile 2 & Müller\r\n<script>alert(1)</script>");
        var o = _parser.RenderSafeHtml(TestMail.ToStream(m), MessageFormat.Eml).Html;
        Assert.Contains("<pre", o);
        Assert.Contains("pre-wrap", o);
        Assert.Contains("&lt;b&gt;nicht fett&lt;/b&gt;", o);
        Assert.Contains("&amp; Müller", o);
        Assert.DoesNotContain("<script", o, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Content-Security-Policy", o);
    }

    [Fact]
    public void Class_Style_Block_And_Presentation_Attributes_Survive()
    {
        var o = Render("<style>.b{color:red}</style><table bgcolor=\"#eeeeee\" align=\"center\" width=\"600\"><tr><td class=\"b\">z</td></tr></table>");
        Assert.Contains("class=\"b\"", o);
        Assert.Contains("<style>", o);
        Assert.Contains("bgcolor", o);
        Assert.Contains("width=\"600\"", o);
    }

    [Fact]
    public void Remote_Css_Url_Allowed_When_Remote_Content_Enabled()
    {
        var o = Render("<div style=\"background-image:url(https://t.test/c.png)\">x</div>", allowRemote: true);
        Assert.Contains("t.test/c.png", o);
    }

    [Fact]
    public void Svg_And_Math_Are_Removed()
    {
        var o = Render("<svg><a xlink:href=\"javascript:evil()\"><text>t</text></a></svg><math><mi xlink:href=\"javascript:x\">x</mi></math><p>ok</p>");
        Assert.DoesNotContain("<svg", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<math", o, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Protocol_Relative_Url_Is_Blocked_By_Default()
    {
        var o = Render("<img src=\"//t.test/q.gif\">");
        Assert.DoesNotContain("t.test", o);
    }

    [Fact]
    public void Meta_Refresh_And_Base_Are_Removed()
    {
        var o = Render("<meta http-equiv=\"refresh\" content=\"0;url=https://evil.test\"><base href=\"https://evil.test/\"><p>x</p>");
        Assert.DoesNotContain("evil.test", o);
        Assert.DoesNotContain("refresh", o, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Full_Html_Document_Input_Does_Not_Nest_Documents()
    {
        var o = Render("<!DOCTYPE html><html><head><title>T</title></head><body bgcolor=\"#eee\"><p>Inhalt</p></body></html>");
        Assert.Equal(1, Count(o, "<html"));
        Assert.Equal(1, Count(o, "<body"));
        Assert.Contains("Inhalt", o);
    }

    private static int Count(string s, string needle)
    {
        int n = 0, i = 0;
        while ((i = s.IndexOf(needle, i, StringComparison.OrdinalIgnoreCase)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
