using Mailgrove.Localization;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Finds the accounts of the classic Outlook profile and proposes how to archive each one (read-only; passwords are never read):
/// IMAP → directly via IMAP with the server data of the profile (recommended; the user enters the password),
/// POP3 → the PST file through Outlook (running, incremental), Exchange → the Outlook store.
/// Server data comes from the registry (<see cref="OutlookProfileRegistry"/>), accounts and stores from Outlook COM.
/// </summary>
public sealed class OutlookAccountDiscovery : IOutlookAccountDiscovery
{
    private readonly Func<bool> _isInstalled;
    private readonly Func<IOutlookProfile> _openProfile;
    private readonly Func<IRegistryNode?> _openRegistry;

    public OutlookAccountDiscovery()
        : this(() => ClassicOutlook.IsInstalled, () => new OutlookComSession(), () => WindowsRegistryNode.OpenOutlookRoot())
    {
    }

    internal OutlookAccountDiscovery(Func<bool> isInstalled, Func<IOutlookProfile> openProfile, Func<IRegistryNode?> openRegistry)
    {
        _isInstalled = isInstalled;
        _openProfile = openProfile;
        _openRegistry = openRegistry;
    }

    public Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct) => Task.Run<IReadOnlyList<DiscoveredAccount>>(() =>
    {
        if (!_isInstalled()) return [];
        ct.ThrowIfCancellationRequested();
        using var profile = _openProfile();
        var accounts = profile.ListAccounts();
        var stores = profile.ListStoreDescriptors();
        var profileName = profile.ProfileName;
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<ProfileImapAccount> imap;
        using (var root = _openRegistry())
        {
            imap = OutlookProfileRegistry.ReadImapAccounts(root, profileName);
            if (imap.Count == 0 && profileName is not null) imap = OutlookProfileRegistry.ReadImapAccounts(root);   // profile name not found: any profile
        }
        return Combine(accounts, stores, imap);
    }, ct);

    /// <summary>The proposal logic without COM or registry (tested directly).</summary>
    internal static IReadOnlyList<DiscoveredAccount> Combine(
        IReadOnlyList<OutlookAccountRaw> accounts, IReadOnlyList<OutlookStoreDescriptor> stores, IReadOnlyList<ProfileImapAccount> imap)
    {
        var result = new List<DiscoveredAccount>();
        foreach (var a in accounts)
        {
            var email = a.EmailAddress.Trim();
            var store = a.DeliveryStoreId is null ? null : stores.FirstOrDefault(s => s.StoreId == a.DeliveryStoreId);
            ImapServerInfo? server = null;
            if (a.Type == OutlookAccountType.Imap)
                server = imap.FirstOrDefault(i => SameAddress(i.Email, email) || SameAddress(i.AccountName, email) || SameAddress(i.AccountName, a.UserName) || SameAddress(i.AccountName, a.DisplayName))?.Server;
            var shown = email.Length > 0 ? email : a.DisplayName;
            result.Add(new DiscoveredAccount(email, a.DisplayName, a.Type, store, server, Suggest(a.Type, shown, a.DisplayName, store, server)));
        }
        return result;
    }

    private static bool SameAddress(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static SourceSuggestion? Suggest(OutlookAccountType type, string email, string displayName, OutlookStoreDescriptor? store, ImapServerInfo? imap)
    {
        var id = AccountIds.Slug(email);
        switch (type)
        {
            case OutlookAccountType.Imap when imap is not null:
                return new SourceSuggestion(SourceKind.Imap, Loc.Format("Discovery.ImapDirect", email), NeedsPassword: true,
                    new AccountSettings
                    {
                        Id = id, DisplayName = email, Kind = SourceKind.Imap, EmailAddress = email,
                        ImapHost = imap.Host, ImapPort = imap.Port, ImapSsl = imap.Ssl,
                        CredentialTarget = "Mailgrove/" + id,
                    }, DeleteSupported: true);

            case OutlookAccountType.Imap when store is not null:
                // Server data not found in the profile: the OST of the account is the fallback.
                return new SourceSuggestion(SourceKind.OutlookStore, Loc.Format("Discovery.ImapStoreFallback", email), NeedsPassword: false,
                    StoreAccount(id, email, store), DeleteSupported: store.CanDeleteFromStore);

            case OutlookAccountType.Pop3 when store is { Type: OutlookStoreType.Pst }:
                var file = store.FilePath is null ? store.DisplayName : Path.GetFileName(store.FilePath);
                return new SourceSuggestion(SourceKind.OutlookStore, Loc.Format("Discovery.Pop3Pst", email, file), NeedsPassword: false,
                    StoreAccount(id, email, store), DeleteSupported: true);

            case OutlookAccountType.Exchange or OutlookAccountType.Pop3 or OutlookAccountType.Other when store is not null:
                var kind = type == OutlookAccountType.Exchange ? "Exchange" : type == OutlookAccountType.Pop3 ? "POP3" : Loc.Get("Discovery.KindAccount");
                return new SourceSuggestion(SourceKind.OutlookStore, Loc.Format("Discovery.OutlookStore", kind, email, store.DisplayName), NeedsPassword: false,
                    StoreAccount(id, email, store), DeleteSupported: store.CanDeleteFromStore);

            default:
                return null;   // no store, no server data: nothing to archive from
        }
    }

    private static AccountSettings StoreAccount(string id, string email, OutlookStoreDescriptor store) => new()
    {
        Id = id, DisplayName = email, Kind = SourceKind.OutlookStore, EmailAddress = email,
        OutlookStoreId = store.StoreId, OutlookStoreFilePath = store.FilePath, OutlookStoreDisplayName = store.DisplayName,
    };
}

/// <summary>Fake for tests of the app (onboarding): returns what it is given, touches neither Outlook nor the registry.</summary>
public sealed class FakeOutlookAccountDiscovery(IReadOnlyList<DiscoveredAccount>? accounts = null) : IOutlookAccountDiscovery
{
    public IReadOnlyList<DiscoveredAccount> Accounts { get; set; } = accounts ?? Sample();

    public Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct) => Task.FromResult(Accounts);

    /// <summary>One IMAP account (server data from the profile) and one POP3 account with a PST.</summary>
    public static IReadOnlyList<DiscoveredAccount> Sample()
    {
        var imapStore = new OutlookStoreDescriptor("00000001IMAP", "example@example.test", OutlookStoreType.OstImap, null,
            new OutlookAccountInfo("example@example.test", "example@example.test", OutlookAccountType.Imap));
        var imapServer = new ImapServerInfo("imap.example.test", 993, true, "example@example.test");
        var pstStore = new OutlookStoreDescriptor("00000002PST", "Old mailbox", OutlookStoreType.Pst, @"C:\Users\Example\Documents\Outlook Files\old.pst",
            new OutlookAccountInfo("alt@example.test", "alt@example.test", OutlookAccountType.Pop3));
        return
        [
            new DiscoveredAccount("example@example.test", "example@example.test", OutlookAccountType.Imap, imapStore, imapServer,
                OutlookAccountDiscovery.Suggest(OutlookAccountType.Imap, "example@example.test", "example@example.test", imapStore, imapServer)!),
            new DiscoveredAccount("alt@example.test", "alt@example.test", OutlookAccountType.Pop3, pstStore, null,
                OutlookAccountDiscovery.Suggest(OutlookAccountType.Pop3, "alt@example.test", "alt@example.test", pstStore, null)!),
        ];
    }
}
