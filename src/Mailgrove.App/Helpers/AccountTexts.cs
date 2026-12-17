using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Helpers;

/// <summary>UI texts derived from account settings and run results (no UI types, unit-testable).</summary>
public static class AccountTexts
{
    /// <summary>Shown next to the "SSL/TLS" switch and in the account list when SSL is off.</summary>
    public static string PlainTextWarning => L10n.Get("Account.PlainWarning");

    /// <summary>Warning for an IMAP account without SSL/TLS, otherwise null.</summary>
    public static string? SecurityWarning(AccountSettings account) =>
        account.Kind == SourceKind.Imap && !account.ImapSsl ? PlainTextWarning : null;

    /// <summary>"host:port (SSL)" or "host:port (UNENCRYPTED)".</summary>
    public static string ImapDetail(AccountSettings account) =>
        $"{account.ImapHost}:{account.ImapPort}{(account.ImapSsl ? " (SSL)" : " (" + L10n.Get("Account.Unencrypted") + ")")}";

    /// <summary>A run notice is shown as it is; a real error gets the "Note: " lead-in the list always had.</summary>
    public static string RunDetailLine(string entry) => RunNotice.IsNotice(entry) ? entry : L10n.Format("Account.RunNoteLead", entry);
}
