using System.Globalization;

namespace Mailgrove.Localization.Tests;

/// <summary>"990 emails (1,189 in the mailbox, 199 duplicates)": the archive count with the duplicates, in both languages.</summary>
public sealed class U3CountTextsTests
{
    private static string In(string language, string culture, Func<string> text)
    {
        using (Loc.Scope(language, CultureInfo.GetCultureInfo(culture))) return text();
    }

    [Fact]
    public void English_shows_the_mailbox_count_and_the_duplicates()
    {
        Assert.Equal("990 emails (1,189 in the mailbox, 199 duplicates)", In("en", "en-US", () => CountTexts.Archive(990, 1189, 199)));
        Assert.Equal("2 emails (3 in the mailbox, 1 duplicate)", In("en", "en-US", () => CountTexts.Archive(2, 3, 1)));
    }

    [Fact]
    public void German_uses_the_german_words_and_separators()
    {
        Assert.Equal("990 Mails (1.189 im Postfach, 199 doppelt)", In("de", "de-DE", () => CountTexts.Archive(990, 1189, 199)));
        Assert.Equal("2 Mails (3 im Postfach, 1 doppelt)", In("de", "de-DE", () => CountTexts.Archive(2, 3, 1)));
    }

    [Fact]
    public void Without_duplicates_only_the_count_is_shown()
    {
        Assert.Equal("990 emails", In("en", "en-US", () => CountTexts.Archive(990, 990, 0)));
        Assert.Equal("1 email", In("en", "en-US", () => CountTexts.Archive(1, 1, 0)));
        Assert.Equal("990 Mails", In("de", "de-DE", () => CountTexts.Archive(990, 990, 0)));
        Assert.Equal("0 emails", In("en", "en-US", () => CountTexts.Archive(0, 0, 0)));
    }
}
