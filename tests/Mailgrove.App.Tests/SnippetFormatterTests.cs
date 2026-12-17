using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

public class SnippetFormatterTests
{
    private static string M(string text) => SnippetMarkers.Start + text + SnippetMarkers.End;
    private static string Strip(string s) =>
        s.Replace(SnippetMarkers.Start.ToString(), "").Replace(SnippetMarkers.End.ToString(), "");

    [Fact]
    public void Collapses_whitespace_and_line_breaks()
    {
        var r = SnippetFormatter.Shape("Guten   Tag,\n\n  vielen\tDank   " + M("Rechnung") + "\r\n hier.");
        Assert.Equal("Guten Tag, vielen Dank " + M("Rechnung") + " hier.", r);
    }

    [Fact]
    public void Short_text_is_unchanged_without_ellipsis()
    {
        Assert.Equal("Kurz " + M("Text"), SnippetFormatter.Shape("Kurz " + M("Text")));
    }

    [Fact]
    public void Long_text_is_cut_at_word_boundaries_with_ellipsis_at_both_ends()
    {
        var left = string.Join(" ", Enumerable.Repeat("linkswort", 30));
        var right = string.Join(" ", Enumerable.Repeat("rechtswort", 30));
        var r = SnippetFormatter.Shape($"{left} {M("Rechnung")} {right}", 100);
        Assert.StartsWith("…", r);
        Assert.EndsWith("…", r);
        Assert.Contains(M("Rechnung"), r);
        var plain = Strip(r).Trim('…');
        Assert.True(plain.Length <= 100, $"length {plain.Length}");
        // No cut inside a word: every token is a complete word.
        foreach (var token in plain.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.Contains(token, new[] { "linkswort", "rechtswort", "Rechnung" });
    }

    [Fact]
    public void Text_cut_only_at_the_end_has_only_a_trailing_ellipsis()
    {
        var text = M("Rechnung") + " " + string.Join(" ", Enumerable.Repeat("wort", 80));
        var r = SnippetFormatter.Shape(text, 80);
        Assert.StartsWith(M("Rechnung"), r);
        Assert.EndsWith("…", r);
    }

    [Fact]
    public void Existing_ellipsis_from_the_index_is_kept_once()
    {
        var r = SnippetFormatter.Shape("… mitten im " + M("Satz") + " …");
        Assert.Equal("…mitten im " + M("Satz") + "…", r);
    }

    [Fact]
    public void Text_is_plain_special_characters_are_not_decoded_or_encoded()
    {
        // The index delivers plain text: "&amp;" in a mail is literally "&amp;", angle brackets stay as they are.
        var r = SnippetFormatter.Shape("Müller & Söhne <b> &amp; " + M("Angebot"));
        Assert.Equal("Müller & Söhne <b> &amp; " + M("Angebot"), r);
    }

    [Fact]
    public void Literal_mark_tags_in_mail_text_are_just_text()
    {
        var r = SnippetFormatter.Shape("im Text steht <mark>x</mark> und " + M("Treffer"));
        Assert.Equal("im Text steht <mark>x</mark> und " + M("Treffer"), r);
    }

    [Fact]
    public void Empty_input_gives_empty_string()
    {
        Assert.Equal("", SnippetFormatter.Shape(null));
        Assert.Equal("", SnippetFormatter.Shape("   \n "));
    }

    [Fact]
    public void Multi_word_hit_keeps_one_continuous_mark()
    {
        var r = SnippetFormatter.Shape("a " + M("Angebot") + "  " + M("Dachbau") + " b");
        Assert.Equal("a " + M("Angebot Dachbau") + " b", r);
    }
}
