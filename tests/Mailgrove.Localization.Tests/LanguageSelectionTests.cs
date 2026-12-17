using System.Globalization;
using Mailgrove.Localization;

namespace Mailgrove.Localization.Tests;

public class LanguageSelectionTests
{
    [Theory]
    [InlineData("de-AT", "de-AT")]
    [InlineData("de-CH", "de-CH")]
    [InlineData("de", "de-DE")]
    [InlineData("en-GB", "en-GB")]
    [InlineData("en", "en-US")]
    [InlineData("fr-FR", "en-US")]
    [InlineData("ja-JP", "en-US")]
    public void System_setting_follows_the_windows_language_German_stays_German_everything_else_is_English(string system, string expected)
    {
        var culture = UiLanguage.Resolve("system", CultureInfo.GetCultureInfo(system));
        Assert.Equal(expected, culture.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("klingon")]
    public void Unknown_or_empty_setting_means_system(string? setting)
    {
        Assert.Equal("system", UiLanguage.Normalize(setting));
        Assert.Equal("de-AT", UiLanguage.Resolve(setting, CultureInfo.GetCultureInfo("de-AT")).Name);
    }

    [Theory]
    [InlineData("en", "de-AT", "en-US")]
    [InlineData("EN", "de-DE", "en-US")]
    [InlineData("de", "fr-FR", "de-DE")]
    [InlineData(" de ", "en-US", "de-DE")]
    [InlineData("en-US", "de-DE", "en-US")]
    [InlineData("en-GB", "de-DE", "en-US")]
    [InlineData("de-AT", "en-US", "de-DE")]
    public void An_explicit_choice_wins_over_the_system_language(string setting, string system, string expected)
    {
        Assert.Equal(expected, UiLanguage.Resolve(setting, CultureInfo.GetCultureInfo(system)).Name);
    }

    [Fact]
    public void Texts_and_formats_follow_the_applied_language()
    {
        using (Loc.Scope("de", CultureInfo.GetCultureInfo("en-US")))
        {
            Assert.True(Loc.IsGerman);
            Assert.Equal("Löschen", Loc.Get("Test.Delete"));   // L10N-DATA: expected German UI text
            Assert.Equal("1,5", string.Format(Loc.Culture, "{0:0.0}", 1.5));
        }
        using (Loc.Scope("system", CultureInfo.GetCultureInfo("fr-FR")))
        {
            Assert.False(Loc.IsGerman);
            Assert.Equal("Delete", Loc.Get("Test.Delete"));
            Assert.Equal("1.5", string.Format(Loc.Culture, "{0:0.0}", 1.5));
        }
    }

    [Fact]
    public void Plural_picks_one_for_1_and_other_for_everything_else_in_both_languages()
    {
        using (Loc.Scope("en"))
        {
            Assert.Equal("1 email", Loc.Plural("Unit.Mail", 1));
            Assert.Equal("0 emails", Loc.Plural("Unit.Mail", 0));
            Assert.Equal("4,812 emails", Loc.Plural("Unit.Mail", 4812));
        }
        using (Loc.Scope("de"))
        {
            Assert.Equal("1 Mail", Loc.Plural("Unit.Mail", 1));   // L10N-DATA
            Assert.Equal("2 Mails", Loc.Plural("Unit.Mail", 2));  // L10N-DATA
        }
    }

    [Fact]
    public void An_unknown_key_shows_as_the_key_instead_of_throwing()
    {
        using (Loc.Scope("en"))
        {
            Assert.Equal("[No.Such.Key]", Loc.Get("No.Such.Key"));
            Assert.Equal("[No.Such.Key]", Loc.Addin("No.Such.Key"));
        }
    }
}
