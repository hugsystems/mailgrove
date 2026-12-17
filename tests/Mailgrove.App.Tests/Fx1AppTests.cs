using Mailgrove.App.Helpers;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

/// <summary>FX1: IMAP without SSL warning, notices in the run list.</summary>
public class Fx1AppTests
{
    private static AccountSettings Imap(bool ssl) => new()
    {
        Id = "x", DisplayName = "x", Kind = SourceKind.Imap, ImapHost = "mail.example.test", ImapPort = ssl ? 993 : 143, ImapSsl = ssl,
    };

    [Fact]
    public void ImapWithoutSsl_HasAWarning_AndTheAccountListSaysSo()
    {
        var warning = AccountTexts.SecurityWarning(Imap(ssl: false));
        Assert.Equal(AccountTexts.PlainTextWarning, warning);
        Assert.Contains("unencrypted", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("mail.example.test:143 (UNENCRYPTED)", AccountTexts.ImapDetail(Imap(ssl: false)));
    }

    [Fact]
    public void ImapWithSsl_AndOtherKinds_HaveNoWarning()
    {
        Assert.Null(AccountTexts.SecurityWarning(Imap(ssl: true)));
        Assert.Equal("mail.example.test:993 (SSL)", AccountTexts.ImapDetail(Imap(ssl: true)));
        Assert.Null(AccountTexts.SecurityWarning(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = "a.pst", ImapSsl = false }));
    }

    [Fact]
    public void RunDetails_ShowNoticesWithoutDoublePrefix_AndErrorsWithTheOldLeadIn()
    {
        Assert.Equal("konto: Notice: 2 Elemente ohne Datum", AccountTexts.RunDetailLine("konto: " + RunNotice.Make("2 Elemente ohne Datum")));   // L10N-DATA
        Assert.Equal("Note: kaputt", AccountTexts.RunDetailLine("kaputt"));
    }
}
