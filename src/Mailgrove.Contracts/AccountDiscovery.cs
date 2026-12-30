using Mailgrove.Localization;
namespace Mailgrove.Contracts;

// Additive contract for Sources v2 (package A2): Outlook stores, account discovery, account groups.
// Documented in docs/contract-requests.md.

/// <summary>Kind of a store in the classic Outlook profile.</summary>
public enum OutlookStoreType
{
    /// <summary>PST data file (POP3 delivery, archive files, imported PSTs).</summary>
    Pst,
    /// <summary>OST of a non-Exchange account (IMAP and similar): <c>ExchangeStoreType</c> = olNotExchange, file ends with .ost.</summary>
    OstImap,
    /// <summary>Primary Exchange mailbox.</summary>
    ExchangePrimary,
    /// <summary>Further Exchange mailbox (online archive, delegate/shared mailbox).</summary>
    ExchangeArchive,
    /// <summary>Exchange public folders.</summary>
    Public,
    Other,
}

/// <summary>Type of an Outlook account (<c>Account.AccountType</c>).</summary>
public enum OutlookAccountType { Pop3, Imap, Exchange, Other }

/// <summary>The Outlook account that delivers into a store (<c>Account.DeliveryStore</c>).</summary>
public sealed record OutlookAccountInfo(string EmailAddress, string DisplayName, OutlookAccountType Type);

/// <summary>
/// A store of the Outlook profile. <see cref="StoreId"/> identifies it (<c>Store.StoreID</c>); <see cref="FilePath"/> is
/// null for stores without a file (Exchange, some OST).
/// </summary>
public sealed record OutlookStoreDescriptor(
    string StoreId,
    string DisplayName,
    OutlookStoreType Type,
    string? FilePath,
    OutlookAccountInfo? Account)
{
    /// <summary>Deleting from the store is only allowed for PST files (OST/Exchange: not live-tested, blocked).</summary>
    public bool CanDeleteFromStore => Type == OutlookStoreType.Pst;
}

/// <summary>Shown by the app when deleting from an OST/Exchange store is requested.</summary>
public static class OutlookDeleteHint
{
    public static string Text => Loc.Get("Retention.OnlyPstOrImap");
}

/// <summary>IMAP server data from the Outlook profile (never a password).</summary>
public sealed record ImapServerInfo(string Host, int Port, bool Ssl, string? User);

/// <summary>
/// Proposal for one account. <see cref="Account"/> is a ready-to-save <see cref="AccountSettings"/> (no credential target):
/// for <see cref="NeedsPassword"/> the app asks for the password and stores it in the Credential Manager
/// (user = <see cref="DiscoveredAccount.Imap"/>.User).
/// </summary>
public sealed record SourceSuggestion(SourceKind Kind, string Text, bool NeedsPassword, AccountSettings Account, bool DeleteSupported);

/// <summary>
/// An account of the Outlook profile with its store and the proposed way to archive it. <paramref name="Suggestion"/> is null when
/// there is nothing to archive from (no store, no server data).
/// </summary>
public sealed record DiscoveredAccount(
    string EmailAddress,
    string DisplayName,
    OutlookAccountType Type,
    OutlookStoreDescriptor? Store,
    ImapServerInfo? Imap,
    SourceSuggestion? Suggestion);

/// <summary>Finds the accounts of the classic Outlook profile (read-only, no passwords). Used by the onboarding of the app.</summary>
public interface IOutlookAccountDiscovery
{
    /// <summary>Empty list without classic Outlook. May start Outlook in the background (COM), so call it off the UI thread.</summary>
    Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct);
}

/// <summary>Account group: mails of the same address from several sources appear as one account in the tree.</summary>
public sealed record AccountGroupSettings(string Id, string DisplayName);

/// <summary>Account → group assignment as stored in the index (name for the tree).</summary>
public sealed record AccountGroupMapping(string AccountId, string GroupId, string GroupName);

/// <summary>
/// Optional for <see cref="ISearchIndex"/> (implemented by SqliteSearchIndex): grouping layer on top of the accounts.
/// An account without a mapping is its own group (group id = account id).
/// </summary>
public interface IAccountGrouping
{
    /// <summary>Replaces the whole assignment table. Cheap; call it after every settings change and before reading the tree.</summary>
    Task SetAccountGroupsAsync(IReadOnlyList<AccountGroupMapping> mappings, CancellationToken ct);

    /// <summary>
    /// Folder tree per group. Roots: AccountId = group id, AccountName = group name, <see cref="FolderNode.MemberAccountIds"/>
    /// filled. Folders with the same name (case-insensitive) of the member accounts are united; each message counts once per node.
    /// Search groups with <see cref="SearchQuery.AccountGroupId"/>.
    /// </summary>
    Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(CancellationToken ct);

    /// <summary>
    /// Like <see cref="GetGroupedFolderTreeAsync(CancellationToken)"/>; with <paramref name="collapseDuplicates"/> a mail that two sources of
    /// one group deliver (same Message-ID and date) counts once. Indexes that cannot do this ignore the flag.
    /// </summary>
    Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(bool collapseDuplicates, CancellationToken ct) => GetGroupedFolderTreeAsync(ct);

    /// <summary>
    /// U6: only the roots of the groups (name, count, <see cref="FolderNode.MemberAccountIds"/>), without folders. The address view lists every
    /// source of an address as its own node with its own folders, so it needs the united folders of the group no more. An account may be in
    /// several groups (an import with two addresses).
    /// </summary>
    async Task<IReadOnlyList<FolderNode>> GetGroupTotalsAsync(bool collapseDuplicates, CancellationToken ct) =>
        (await GetGroupedFolderTreeAsync(collapseDuplicates, ct).ConfigureAwait(false)).Select(n => n with { Children = [] }).ToList();
}

public static class AccountIds
{
    /// <summary>Stable lower-case slug for an account id, e.g. "alex.meyer@example.com" → "alex-meyer-example-com".</summary>
    public static string Slug(string text)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in text.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length == 0 ? "account" : s;
    }
}

/// <summary>API for "Merge accounts…": pure functions on <see cref="AppSettings"/>, the app saves the result.</summary>
public static class AccountGroups
{
    /// <summary>Group id of an account (its own id when it is not grouped).</summary>
    public static string GroupIdOf(AccountSettings account) =>
        string.IsNullOrWhiteSpace(account.AccountGroupId) ? account.Id : account.AccountGroupId!;

    public static string GroupNameOf(AppSettings settings, AccountSettings account)
    {
        if (string.IsNullOrWhiteSpace(account.AccountGroupId)) return account.DisplayName;
        return settings.AccountGroups.FirstOrDefault(g => g.Id == account.AccountGroupId)?.DisplayName ?? account.AccountGroupId!;
    }

    /// <summary>Mappings for <see cref="IAccountGrouping.SetAccountGroupsAsync"/>: all accounts, grouped or not.</summary>
    public static IReadOnlyList<AccountGroupMapping> Mappings(AppSettings settings) =>
        settings.Accounts.Select(a => new AccountGroupMapping(a.Id, GroupIdOf(a), GroupNameOf(settings, a))).ToList();

    /// <summary>Accounts of a group (also for an ungrouped account: just itself).</summary>
    public static IReadOnlyList<AccountSettings> Members(AppSettings settings, string groupId) =>
        settings.Accounts.Where(a => GroupIdOf(a) == groupId).ToList();

    /// <summary>
    /// Puts the accounts into one group. If one of them is already grouped, that group is extended (and the other groups are
    /// merged into it); otherwise a new group is created. <paramref name="displayName"/> null = keep the name or take the first
    /// account's. Unknown ids are ignored; fewer than two distinct accounts change nothing.
    /// </summary>
    public static AppSettings Merge(AppSettings settings, IEnumerable<string> accountIds, string? displayName = null)
    {
        var chosen = settings.Accounts.Where(a => accountIds.Contains(a.Id)).ToList();
        if (chosen.Count < 2) return settings;

        var existing = chosen.Select(a => a.AccountGroupId).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().ToList();
        var groupId = existing.Count > 0 ? existing[0]! : UniqueGroupId(settings, chosen[0]);
        var members = settings.Accounts.Where(a => chosen.Any(c => c.Id == a.Id) || (a.AccountGroupId is { } g && existing.Contains(g))).Select(a => a.Id).ToHashSet();

        var oldName = settings.AccountGroups.FirstOrDefault(g => g.Id == groupId)?.DisplayName;
        var name = !string.IsNullOrWhiteSpace(displayName) ? displayName!.Trim()
            : oldName ?? (string.IsNullOrWhiteSpace(chosen[0].EmailAddress) ? chosen[0].DisplayName : chosen[0].EmailAddress!);

        var accounts = settings.Accounts.Select(a => members.Contains(a.Id) ? a with { AccountGroupId = groupId } : a).ToList();
        var groups = settings.AccountGroups.Where(g => g.Id != groupId).Append(new AccountGroupSettings(groupId, name)).ToList();
        return Cleanup(settings with { Accounts = accounts, AccountGroups = groups });
    }

    /// <summary>Takes an account out of its group. A group with one account left is dissolved.</summary>
    public static AppSettings Unmerge(AppSettings settings, string accountId)
    {
        var accounts = settings.Accounts.Select(a => a.Id == accountId ? a with { AccountGroupId = null } : a).ToList();
        return Cleanup(settings with { Accounts = accounts });
    }

    /// <summary>Renames a group.</summary>
    public static AppSettings Rename(AppSettings settings, string groupId, string displayName) =>
        settings with { AccountGroups = settings.AccountGroups.Select(g => g.Id == groupId ? g with { DisplayName = displayName.Trim() } : g).ToList() };

    /// <summary>
    /// Proposals: sets of accounts of different groups with the same e-mail address (case-insensitive). Each set can be
    /// passed to <see cref="Merge"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<AccountSettings>> SuggestMerges(AppSettings settings) =>
        settings.Accounts
            .Where(a => !string.IsNullOrWhiteSpace(a.EmailAddress))
            .GroupBy(a => a.EmailAddress!.Trim().ToLowerInvariant())
            .Select(g => (IReadOnlyList<AccountSettings>)g.ToList())
            .Where(list => list.Select(GroupIdOf).Distinct().Count() > 1)
            .ToList();

    /// <summary>Drops groups with fewer than two accounts (their accounts become ungrouped) and unused group entries.</summary>
    private static AppSettings Cleanup(AppSettings settings)
    {
        var sizes = settings.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.AccountGroupId)).GroupBy(a => a.AccountGroupId!).ToDictionary(g => g.Key, g => g.Count());
        var accounts = settings.Accounts.Select(a => a.AccountGroupId is { } g && sizes.GetValueOrDefault(g) < 2 ? a with { AccountGroupId = null } : a).ToList();
        var groups = settings.AccountGroups.Where(g => sizes.GetValueOrDefault(g.Id) >= 2).ToList();
        return settings with { Accounts = accounts, AccountGroups = groups };
    }

    private static string UniqueGroupId(AppSettings settings, AccountSettings first)
    {
        var baseId = "gruppe-" + AccountIds.Slug(string.IsNullOrWhiteSpace(first.EmailAddress) ? first.Id : first.EmailAddress!);
        var id = baseId;
        for (var i = 2; settings.AccountGroups.Any(g => g.Id == id) || settings.Accounts.Any(a => a.Id == id); i++) id = baseId + "-" + i;
        return id;
    }
}
