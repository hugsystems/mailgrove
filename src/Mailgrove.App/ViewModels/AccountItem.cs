using Mailgrove.App.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>Editable copy of one account incl. retention. Converts back to the immutable AccountSettings.</summary>
public sealed partial class AccountItem : ObservableObject
{
    private AccountSettings _source;

    /// <summary>Accessible name of the list row.</summary>
    public override string ToString() => DisplayName;

    public AccountItem(AccountSettings s)
    {
        _source = s;
        _displayName = s.DisplayName;
        _enabled = s.Enabled;
        _archiveOlderThanDays = s.Retention.ArchiveOlderThanDays;
        _deleteFromSource = s.Retention.DeleteFromSourceAfterArchive && DeleteBlockedReason is null;
        _deleteOlderThanDays = s.Retention.DeleteOlderThanDays;
        _permanentDelete = s.Retention.PermanentDelete;
        _emailAddress = s.EmailAddress ?? "";
        _includeTrash = s.IncludeTrash;
    }

    /// <summary>Shown next to the "SSL/TLS" switch and in the account list when SSL is off.</summary>
    public static string PlainTextWarning => Helpers.AccountTexts.PlainTextWarning;

    /// <summary>Warning text for an IMAP account without SSL/TLS, otherwise null.</summary>
    public string? SecurityWarning => Helpers.AccountTexts.SecurityWarning(_source);

    public string Id => _source.Id;
    public SourceKind Kind => _source.Kind;
    public bool IsImap => Kind == SourceKind.Imap;
    public bool OneTimeImport => _source.OneTimeImport;
    /// <summary>
    /// Address the source belongs to (U1). Prefilled from discovery, editable; a PST without one is listed under "Other sources" in the
    /// address view. Empty = no address.
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(EmailProblem))] private string _emailAddress;

    /// <summary>Text under the field when the address is not usable, otherwise null. An empty field is fine.</summary>
    public string? EmailProblem => string.IsNullOrWhiteSpace(EmailAddress) || AddressGroups.Normalize(EmailAddress) is not null ? null : L10n.Format("Account.BadAddress", EmailAddress.Trim());

    /// <summary>A mailbox in Outlook that is an IMAP account's offline copy (OST): adding the account directly via IMAP is more complete.</summary>
    public bool IsImapOst => Kind == SourceKind.OutlookStore && (_source.OutlookStoreFilePath?.EndsWith(".ost", StringComparison.OrdinalIgnoreCase) ?? false);
    public static string OstHint => L10n.Get("Account.OstHint");
    public static string OstSuggestion => L10n.Get("Account.OstSuggestion");
    public string? AccountGroupId => _source.AccountGroupId;

    public string KindText => Kind switch
    {
        SourceKind.Imap => "IMAP",
        SourceKind.OutlookStore => L10n.Get("Account.KindOutlookStore"),
        _ => OneTimeImport ? L10n.Get("Account.KindPstOnce") : L10n.Get("Account.KindPstOngoing"),
    };

    public string KindGlyph => Kind switch { SourceKind.Imap => "\uE715", SourceKind.OutlookStore => "\uE8A7", _ => "\uE8E5" };

    /// <summary>
    /// Deleting after the retention works for IMAP, Outlook stores and PST files that are archived continuously. A PST that is
    /// imported once is never changed (and read through Outlook only; without Outlook the rebuilt PST cannot delete either, see the run log).
    /// </summary>
    public bool CanDeleteFromSource => DeleteBlockedReason is null;

    /// <summary>Why deleting from this source is not offered or null. Outlook OST/Exchange stores are not live-tested (A2).</summary>
    public string? DeleteBlockedReason =>
        OneTimeImport ? L10n.Get("Account.OnceNoDelete")
        : Kind == SourceKind.OutlookStore && !(_source.OutlookStoreFilePath?.EndsWith(".pst", StringComparison.OrdinalIgnoreCase) ?? false) ? OutlookDeleteHint.Text
        : null;

    public string Detail => Kind switch
    {
        SourceKind.Imap => Helpers.AccountTexts.ImapDetail(_source),
        SourceKind.OutlookStore => _source.OutlookStoreFilePath ?? _source.OutlookStoreDisplayName ?? "",
        _ => _source.PstFilePath ?? "",
    };

    [ObservableProperty] private string _displayName;
    [ObservableProperty] private bool _enabled;
    /// <summary>"Include trash" (IMAP trash folder, Outlook "Deleted Items"): mail deleted before the next run is archived too. On by default.</summary>
    [ObservableProperty] private bool _includeTrash;
    /// <summary>A PST file read directly has no live trash; IMAP accounts and Outlook stores do.</summary>
    public bool CanIncludeTrash => Kind != SourceKind.PstFile;

    /// <summary>"990 emails (1,189 in the mailbox, 199 duplicates)", or empty while nothing has been archived for this account.</summary>
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RetentionSummary))] private double _archiveOlderThanDays;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RetentionSummary))] private bool _deleteFromSource;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RetentionSummary))] private double _deleteOlderThanDays;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RetentionSummary))] private bool _permanentDelete;

    /// <summary>False while required fields or the credential are missing: the account stays in the list, marked, but is not saved yet.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StatusText))] private bool _isComplete = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StatusText))] private string? _incompleteReason;

    /// <summary>"incomplete: password missing" or empty.</summary>
    public string StatusText => IsComplete ? "" : L10n.Get("Account.Incomplete") + (string.IsNullOrEmpty(IncompleteReason) ? "" : ": " + IncompleteReason);

    /// <summary>Second line of the retention list: what the retention does for this account.</summary>
    public string RetentionSummary
    {
        get
        {
            var parts = new List<string>();
            parts.Add(CanDeleteFromSource && DeleteFromSource
                ? L10n.Format("Account.DeletesAfter", DeleteOlderThanDays.ToString("0", Mailgrove.Localization.Loc.Culture)) + (PermanentDelete ? " " + L10n.Get("Account.Permanent") : " " + L10n.Get("Account.ToDeletedItems"))
                : OneTimeImport ? L10n.Get("Account.SourceUnchangedOnce") : L10n.Get("Account.DeletesNothing"));
            if (ArchiveOlderThanDays > 0) parts.Add(L10n.Format("Account.ArchivesOlder", ArchiveOlderThanDays.ToString("0", Mailgrove.Localization.Loc.Culture)));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Takes over edited account data (server, port, encryption, name, address); retention and the enabled switch stay as they are in the form.</summary>
    public void ReplaceSource(AccountSettings source)
    {
        _source = source;
        DisplayName = source.DisplayName;
        EmailAddress = source.EmailAddress ?? "";
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Takes over a changed group assignment (made in the archive tree) without touching the other edits.</summary>
    public void SetGroup(string? groupId)
    {
        if (_source.AccountGroupId == groupId) return;
        _source = _source with { AccountGroupId = groupId };
        OnPropertyChanged(nameof(AccountGroupId));
    }

    public AccountSettings ToSettings() => _source with
    {
        DisplayName = DisplayName,
        Enabled = Enabled,
        IncludeTrash = IncludeTrash,
        // an address that is not usable is not saved (the field shows why); an empty one clears it
        EmailAddress = AddressGroups.Normalize(EmailAddress) ?? (string.IsNullOrWhiteSpace(EmailAddress) ? null : _source.EmailAddress),
        Retention = new RetentionSettings
        {
            ArchiveOlderThanDays = (int)Math.Max(0, double.IsNaN(ArchiveOlderThanDays) ? 0 : ArchiveOlderThanDays),
            DeleteFromSourceAfterArchive = CanDeleteFromSource && DeleteFromSource,
            DeleteOlderThanDays = (int)Math.Max(0, double.IsNaN(DeleteOlderThanDays) ? 365 : DeleteOlderThanDays),
            PermanentDelete = PermanentDelete,
        },
    };

    /// <summary>
    /// An account counts as saved only when its required fields and the credential are complete (no half account in settings.json):
    /// IMAP needs server, port and a stored credential; an Outlook store a store; a PST file its path.
    /// </summary>
    public static string? MissingPart(AccountSettings s, Func<string, bool> credentialExists) => s.Kind switch
    {
        SourceKind.Imap when string.IsNullOrWhiteSpace(s.ImapHost) => L10n.Get("Account.MissingServer"),
        SourceKind.Imap when s.ImapPort is < 1 or > 65535 => L10n.Get("Account.BadPort"),
        SourceKind.Imap when string.IsNullOrWhiteSpace(s.CredentialTarget) || !credentialExists(s.CredentialTarget!) => L10n.Get("Account.MissingPassword"),
        SourceKind.OutlookStore when string.IsNullOrWhiteSpace(s.OutlookStoreId) && string.IsNullOrWhiteSpace(s.OutlookStoreFilePath)
                                      && string.IsNullOrWhiteSpace(s.OutlookStoreDisplayName) => L10n.Get("Account.MissingStore"),
        SourceKind.PstFile when string.IsNullOrWhiteSpace(s.PstFilePath) => L10n.Get("Account.MissingPst"),
        _ => null,
    };
}
