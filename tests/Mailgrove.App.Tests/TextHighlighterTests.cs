using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

public class TextHighlighterTests
{
    private static string M(string text) => SnippetMarkers.Start + text + SnippetMarkers.End;

    [Fact]
    public void Marks_case_insensitive()
    {
        Assert.Equal(M("Rechnung") + " März", TextHighlighter.Mark("Rechnung März", ["rechnung"]));
    }

    [Fact]
    public void Marks_diacritic_tolerant_in_both_directions()
    {
        Assert.Equal(M("Mär") + "z", TextHighlighter.Mark("März", ["mar"]));
        Assert.Equal("Fahrkarte " + M("München"), TextHighlighter.Mark("Fahrkarte München", ["MUNCHEN"]));
        Assert.Equal(M("Ärger"), TextHighlighter.Mark("Ärger", ["ärger"]));
    }

    [Fact]
    public void Marks_all_occurrences_and_several_terms()
    {
        var r = TextHighlighter.Mark("Angebot Dachbau und Angebot", ["angebot", "dach"]);
        Assert.Equal(M("Angebot") + " " + M("Dach") + "bau und " + M("Angebot"), r);
    }

    [Fact]
    public void Overlapping_terms_merge_into_one_mark()
    {
        Assert.Equal(M("Rechnung"), TextHighlighter.Mark("Rechnung", ["rech", "chnung"]));
    }

    [Fact]
    public void Text_stays_plain_special_characters_are_not_encoded()
    {
        Assert.Equal("A & B " + M("amp"), TextHighlighter.Mark("A & B amp", ["amp"]));
        Assert.Equal("Tom & " + M("Jerry"), TextHighlighter.Mark("Tom & Jerry", ["jerry"]));
        Assert.Equal("<b>fett</b>", TextHighlighter.Mark("<b>fett</b>", ["xyz"]));
        Assert.Equal("<b>" + M("fett") + "</b>", TextHighlighter.Mark("<b>fett</b>", ["fett"]));
    }

    [Fact]
    public void No_terms_returns_text_unchanged()
    {
        Assert.Equal("Rechnung", TextHighlighter.Mark("Rechnung", []));
        Assert.Equal("", TextHighlighter.Mark(null, ["a"]));
    }

    [Theory]
    [InlineData("rechnung", new[] { "rechnung" })]
    [InlineData("Rechnung März", new[] { "Rechnung", "März" })]
    [InlineData("\"Angebot Dachbau\" strom", new[] { "Angebot Dachbau", "strom" })]
    [InlineData("from:max subject:mahnung offen", new[] { "mahnung", "offen" })]
    [InlineData("has:attachment to:info dach*", new[] { "dach" })]
    [InlineData("rechnung AND NOT mahnung", new[] { "rechnung", "mahnung" })]
    [InlineData("", new string[0])]
    public void Extracts_highlight_terms(string query, string[] expected)
    {
        Assert.Equal(expected, QueryTerms.Extract(query));
    }
}

public class MarkedTextTests
{
    private static string M(string text) => SnippetMarkers.Start + text + SnippetMarkers.End;

    [Fact]
    public void Splits_plain_text_and_ranges()
    {
        var (plain, ranges) = MarkedText.Parse("Hallo " + M("Welt") + " und " + M("Co"));
        Assert.Equal("Hallo Welt und Co", plain);
        Assert.Equal([(6, 4), (15, 2)], ranges.ToArray());
    }

    [Fact]
    public void Unterminated_mark_runs_to_the_end_and_empty_input_is_empty()
    {
        var (plain, ranges) = MarkedText.Parse("ab" + SnippetMarkers.Start + "cd");
        Assert.Equal("abcd", plain);
        Assert.Equal([(2, 2)], ranges.ToArray());
        Assert.Equal(("", 0), (MarkedText.Parse(null).Plain, MarkedText.Parse(null).Ranges.Count));
        Assert.Empty(MarkedText.Parse("ohne Treffer").Ranges);
    }

    [Fact]
    public void Strip_removes_markers_only()
    {
        Assert.Equal("a <b> c", MarkedText.Strip("a " + M("<b>") + " c"));
    }
}

public class MarkColorsTests
{
    public static IEnumerable<object[]> Accents() =>
    [
        [new MarkColors.Rgb(0x00, 0x78, 0xD4)],   // Windows default blue
        [new MarkColors.Rgb(0xFF, 0xB9, 0x00)],   // yellow
        [new MarkColors.Rgb(0xE8, 0x11, 0x23)],   // red
        [new MarkColors.Rgb(0x10, 0x7C, 0x10)],   // green
        [new MarkColors.Rgb(0x7A, 0x75, 0x74)],   // grey
        [new MarkColors.Rgb(0xFF, 0xFF, 0xFF)],   // extreme: white
        [new MarkColors.Rgb(0x00, 0x00, 0x00)],   // extreme: black
        [new MarkColors.Rgb(0xFF, 0x8C, 0x00)],   // orange
    ];

    [Theory]
    [MemberData(nameof(Accents))]
    public void Text_is_readable_on_the_highlight_in_light_and_dark(MarkColors.Rgb accent)
    {
        foreach (var dark in new[] { false, true })
        {
            var (bg, fg) = MarkColors.For(accent, dark);
            Assert.True(MarkColors.Contrast(fg, bg) >= MarkColors.MinContrast,
                $"accent {accent.ToCss()} dark={dark}: contrast {MarkColors.Contrast(fg, bg):F2}");
        }
    }

    [Fact]
    public void Highlight_follows_the_accent_and_differs_between_themes()
    {
        var accent = new MarkColors.Rgb(0x00, 0x78, 0xD4);
        var (lightBg, _) = MarkColors.For(accent, dark: false);
        var (darkBg, _) = MarkColors.For(accent, dark: true);
        Assert.NotEqual(lightBg, darkBg);
        Assert.True(MarkColors.Luminance(lightBg) > MarkColors.Luminance(darkBg));
        Assert.True(lightBg.B > lightBg.R, "light highlight keeps the blue hue");
        Assert.True(darkBg.B > darkBg.R, "dark highlight keeps the blue hue");
        Assert.Equal("#0078d4", accent.ToCss());
    }
}
