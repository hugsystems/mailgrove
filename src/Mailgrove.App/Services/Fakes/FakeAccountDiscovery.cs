using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.Services.Fakes;

/// <summary>
/// Stand-in for the Outlook account discovery of package A2 (demo mode, tests): one IMAP account with its OST in Outlook (proposal "directly via IMAP")
/// and one POP3 account that delivers into a PST file (proposal "through Outlook"). Only reserved example domains appear.
/// </summary>
public sealed class FakeOutlookAccountDiscovery : IOutlookAccountDiscovery
{
    public const string ImapAddress = "alex.meyer@example.com";
    public const string PstPath = @"C:\Users\Example\Documents\Outlook Files\private.pst";

    public Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct)
    {
        var imapStore = new OutlookStoreDescriptor("0000fake-ost", ImapAddress, OutlookStoreType.OstImap,
            @"C:\Users\Example\AppData\Local\Microsoft\Outlook\alex.meyer@example.com.ost", new OutlookAccountInfo(ImapAddress, "Alex Meyer", OutlookAccountType.Imap));
        var pstStore = new OutlookStoreDescriptor("0000fake-pst", L10n.Get("Demo.OutlookFile"), OutlookStoreType.Pst, PstPath,
            new OutlookAccountInfo("mail@example.example", "Mail", OutlookAccountType.Pop3));
        IReadOnlyList<DiscoveredAccount> list =
        [
            new(ImapAddress, "Alex Meyer", OutlookAccountType.Imap, imapStore, new ImapServerInfo("imap.example.com", 993, true, ImapAddress),
                new SourceSuggestion(SourceKind.Imap, L10n.Get("Demo.SuggestImap"), true,
                    new AccountSettings { Id = "alex-meyer-example-com", DisplayName = ImapAddress, Kind = SourceKind.Imap, ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = true, EmailAddress = ImapAddress },
                    true)),
            new("mail@example.example", "Mail", OutlookAccountType.Pop3, pstStore, null,
                new SourceSuggestion(SourceKind.OutlookStore, L10n.Get("Demo.SuggestPst"), false,
                    new AccountSettings { Id = "outlook-data-file", DisplayName = L10n.Get("Demo.OutlookFilePst"), Kind = SourceKind.OutlookStore, OutlookStoreId = "0000fake-pst", OutlookStoreFilePath = PstPath, OutlookStoreDisplayName = L10n.Get("Demo.OutlookFile"), EmailAddress = "mail@example.example" },
                    true)),
        ];
        return Task.FromResult(list);
    }
}
