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

    /// <summary>The markers in runs.jsonl do not depend on the language: the one of today and the one of older versions.</summary>
    private static readonly string[] NoticeMarkers = [RunNotice.Prefix, "Hinweis: "];   // L10N-DATA

    /// <summary>A run notice keeps its text, with the marker in the language of the window; a real error gets the "Note: " lead-in the list always had.</summary>
    public static string RunDetailLine(string entry)
    {
        if (!RunNotice.IsNotice(entry)) return L10n.Format("Account.RunNoteLead", entry);
        // The first marker counts, at the start or after "<account>: "; a later one is part of the text.
        var (at, marker) = NoticeMarkers.Select(m => (At: entry.StartsWith(m, StringComparison.Ordinal) ? 0 : entry.IndexOf(": " + m, StringComparison.Ordinal) is >= 0 and var i ? i + 2 : int.MaxValue, m)).MinBy(x => x.At);
        return entry[..at] + L10n.Format("Account.RunNoticeLead", entry[(at + marker.Length)..]);
    }
}
