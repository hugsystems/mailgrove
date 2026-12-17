using System.Text.Json;
using Mailgrove.App.Helpers;

namespace Mailgrove.App.Tests;

public class MailThemingTests
{
    // Same base style that the real HTML renderer wraps around every mail.
    private const string Base = "<style>html{background:#fff;color:#1b1b1b}body{font-family:sans-serif}blockquote{color:#555}</style>";
    private static string Mail(string body) => $"<!DOCTYPE html><html><head><meta charset=\"utf-8\">{Base}</head><body>{body}</body></html>";

    [Fact]
    public void Light_app_leaves_html_untouched()
    {
        var html = Mail("<p>Hallo</p>");
        var (r, dark) = MailTheming.Apply(html, appIsDark: false);
        Assert.Equal(html, r);
        Assert.False(dark);
    }

    [Fact]
    public void Dark_app_darkens_plain_mail_and_keeps_content()
    {
        var (r, dark) = MailTheming.Apply(Mail("<p>Hallo</p>"), appIsDark: true);
        Assert.True(dark);
        Assert.Contains("color-scheme:dark", r);
        Assert.Contains("<p>Hallo</p>", r);
        Assert.True(r.IndexOf("mt-dark", StringComparison.Ordinal) < r.IndexOf("</head>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<table bgcolor=\"#ffffff\"><tr><td>x</td></tr></table>")]
    [InlineData("<div style=\"background-color:#eee\">x</div>")]
    [InlineData("<p style=\"color: #000\">x</p>")]
    [InlineData("<font color=\"red\">x</font>")]
    [InlineData("<body text=\"#000000\">x")]
    public void Mails_with_own_colors_stay_light(string body)
    {
        var html = Mail(body);
        Assert.True(MailTheming.HasOwnColors(html));
        var (r, dark) = MailTheming.Apply(html, appIsDark: true);
        Assert.False(dark);
        Assert.Equal(html, r);
    }

    [Fact]
    public void Own_style_block_counts_as_own_colors()
    {
        var html = $"<html><head>{Base}<style>.a{{background:#fafafa}}</style></head><body><p class=a>x</p></body></html>";
        Assert.True(MailTheming.HasOwnColors(html));
    }

    [Fact]
    public void Renderer_base_style_alone_is_not_own_colors()
    {
        Assert.False(MailTheming.HasOwnColors(Mail("<p>Hallo, die Farbe ist egal.</p>")));
    }

    [Fact]
    public void Html_without_head_still_gets_dark_style()
    {
        var (r, dark) = MailTheming.Apply("<p>nackt</p>", appIsDark: true);
        Assert.True(dark);
        Assert.Contains("mt-dark", r);
        Assert.EndsWith("<p>nackt</p>", r);
    }

    [Fact]
    public void Highlight_script_embeds_terms_as_json_and_cannot_be_broken_out_of()
    {
        var evil = "x\"); alert(1); (\"</script>";
        var script = MailTheming.BuildHighlightScript(["Rechnung", evil, "  ", "März"], "#ffd54f", "#1b1b1b");
        var json = JsonSerializer.Serialize(new[] { "Rechnung", evil, "März" });
        Assert.Contains("(" + json + ",", script);
        Assert.DoesNotContain("alert(1); (\"", script);
        Assert.Contains("SHOW_TEXT", script);
        Assert.DoesNotContain("innerHTML", script);
    }

    [Fact]
    public void Highlight_script_uses_the_given_colors_as_json_strings()
    {
        var script = MailTheming.BuildHighlightScript(["x"], "#336699", "#ffffff");
        Assert.EndsWith(",\"#336699\",\"#ffffff\");", script);
        Assert.Contains("background:'+bg+'", script);
        Assert.DoesNotContain("#ffd54f", script);   // no hard-coded yellow any more
        // a hostile color value cannot leave its JSON string either
        var evil = MailTheming.BuildHighlightScript(["x"], "red;}</style><script>", "#000");
        Assert.Contains("\"red;}<", evil.Replace("\\u003C", "<"));
    }
}
