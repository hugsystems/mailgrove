namespace Mailgrove.Localization;

/// <summary>
/// The line that says how many emails the archive holds and how that relates to the mailbox: "990 emails (1,189 in the mailbox, 199 duplicates)".
/// Without duplicates only the count is shown. Used by the settings, the status bar and "mailgrove status".
/// </summary>
public static class CountTexts
{
    /// <param name="archived">Different emails in the archive.</param>
    /// <param name="inMailbox">Items Mailgrove read from the mailbox (and that are still there).</param>
    /// <param name="duplicates">Items beyond the first of the same email (the same email in two folders, imported twice).</param>
    public static string Archive(long archived, long inMailbox, long duplicates) =>
        duplicates > 0
            ? Loc.Format("Archive.CountDetail", Loc.Plural("Unit.Mail", archived), inMailbox, Loc.Plural("Archive.Duplicates", duplicates))
            : Loc.Plural("Unit.Mail", archived);
}
