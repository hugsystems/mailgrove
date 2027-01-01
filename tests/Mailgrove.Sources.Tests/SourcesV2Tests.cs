using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

public class StoreClassificationTests
{
    [Theory]
    [InlineData(0, null, OutlookStoreType.ExchangePrimary)]
    [InlineData(0, @"C:\x\postfach.ost", OutlookStoreType.ExchangePrimary)]
    [InlineData(1, null, OutlookStoreType.ExchangeArchive)]
    [InlineData(4, null, OutlookStoreType.ExchangeArchive)]
    [InlineData(2, null, OutlookStoreType.Public)]
    [InlineData(3, @"C:\x\alt.pst", OutlookStoreType.Pst)]
    [InlineData(3, @"C:\x\ALT.PST", OutlookStoreType.Pst)]
    [InlineData(3, @"C:\x\imap.ost", OutlookStoreType.OstImap)]
    [InlineData(3, null, OutlookStoreType.OstImap)]        // measured: the IMAP OST reports type 3 and no FilePath
    [InlineData(3, @"C:\x\daten.dat", OutlookStoreType.Other)]
    public void ClassifyStore(int exchangeStoreType, string? path, OutlookStoreType expected) =>
        Assert.Equal(expected, OutlookComSession.ClassifyStore(exchangeStoreType, path));

    [Theory]
    [InlineData(0, OutlookAccountType.Exchange)]
    [InlineData(1, OutlookAccountType.Imap)]
    [InlineData(2, OutlookAccountType.Pop3)]
    [InlineData(3, OutlookAccountType.Other)]
    [InlineData(4, OutlookAccountType.Other)]
    [InlineData(5, OutlookAccountType.Other)]
    public void MapAccountType(int ol, OutlookAccountType expected) => Assert.Equal(expected, OutlookComSession.MapAccountType(ol));

    [Fact]
    public void OnlyPstStores_AllowDeleting()
    {
        foreach (var type in Enum.GetValues<OutlookStoreType>())
            Assert.Equal(type == OutlookStoreType.Pst, new OutlookStoreDescriptor("id", "n", type, null, null).CanDeleteFromStore);
    }
}

internal sealed class FakeRegistryNode(Dictionary<string, object?>? values = null, Dictionary<string, FakeRegistryNode>? children = null) : IRegistryNode
{
    public List<string> RequestedValues { get; } = [];
    public IReadOnlyList<string> SubKeyNames => (children ?? []).Keys.ToList();
    public IRegistryNode? OpenSubKey(string name) => children is not null && children.TryGetValue(name, out var c) ? c : null;
    public object? GetValue(string name) { RequestedValues.Add(name); return values is not null && values.TryGetValue(name, out var v) ? v : null; }
    public void Dispose() { }

    public static byte[] Utf16(string s) => Encoding.Unicode.GetBytes(s + "\0");
}

public class OutlookProfileRegistryTests
{
    private static FakeRegistryNode Root(string profile, params (string Key, Dictionary<string, object?> Values)[] accounts) =>
        new(children: new() { ["Profiles"] = new(children: new()
        {
            [profile] = new(children: new() { [OutlookProfileRegistry.AccountsKey] = new(children: accounts.ToDictionary(a => a.Key, a => new FakeRegistryNode(a.Values))) }),
        }) });

    [Fact]
    public void ReadsImapServerData_FromBinaryUtf16AndDwords()
    {
        var root = Root("Outlook", ("00000001", new()
        {
            ["Email"] = FakeRegistryNode.Utf16("alex.meyer@example.com"),
            ["Account Name"] = FakeRegistryNode.Utf16("alex.meyer@example.com"),
            ["IMAP Server"] = FakeRegistryNode.Utf16("imap.example.com"),
            ["IMAP Port"] = 993,
            ["IMAP User"] = FakeRegistryNode.Utf16("alex.meyer@example.com"),
            ["IMAP Use SSL"] = BitConverter.GetBytes(1),
        }));

        var a = Assert.Single(OutlookProfileRegistry.ReadImapAccounts(root));

        Assert.Equal("alex.meyer@example.com", a.Email);
        Assert.Equal(new ImapServerInfo("imap.example.com", 993, true, "alex.meyer@example.com"), a.Server);
    }

    [Fact]
    public void ReadsPlainStrings_AndAppliesDefaults_AndSkipsOtherAccounts()
    {
        var root = Root("Outlook",
            ("00000001", new() { ["Email"] = "a@x.test", ["IMAP Server"] = "imap.x.test" }),                                   // port/ssl absent: defaults
            ("00000002", new() { ["Email"] = "b@x.test", ["IMAP Server"] = "imap.x.test", ["IMAP Port"] = 143, ["IMAP Use SSL"] = 0 }),
            ("00000003", new() { ["Email"] = "pop@x.test", ["POP3 Server"] = "pop.x.test" }));                                  // not IMAP

        var list = OutlookProfileRegistry.ReadImapAccounts(root);

        Assert.Equal(2, list.Count);
        Assert.Equal((993, true), (list[0].Server!.Port, list[0].Server!.Ssl));
        Assert.Equal((143, false), (list[1].Server!.Port, list[1].Server!.Ssl));
    }

    [Fact]
    public void NeverReadsPasswords()
    {
        var node = new FakeRegistryNode(new()
        {
            ["Email"] = "a@x.test", ["IMAP Server"] = "imap.x.test", ["IMAP Password"] = new byte[] { 1, 2, 3 }, ["POP3 Password"] = new byte[] { 4 },
        });
        var root = new FakeRegistryNode(children: new() { ["Profiles"] = new(children: new() { ["P"] = new(children: new() { [OutlookProfileRegistry.AccountsKey] = new(children: new() { ["1"] = node }) }) }) });

        OutlookProfileRegistry.ReadImapAccounts(root);

        Assert.DoesNotContain(node.RequestedValues, v => v.Contains("Password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProfileFilter_AndMissingKeys()
    {
        var root = Root("Outlook", ("1", new() { ["IMAP Server"] = "imap.x.test" }));
        Assert.Single(OutlookProfileRegistry.ReadImapAccounts(root, "outlook"));
        Assert.Empty(OutlookProfileRegistry.ReadImapAccounts(root, "AndereProfil"));
        Assert.Empty(OutlookProfileRegistry.ReadImapAccounts(null));
        Assert.Empty(OutlookProfileRegistry.ReadImapAccounts(new FakeRegistryNode()));
    }
}

public class OutlookAccountDiscoveryTests
{
    private static readonly OutlookStoreDescriptor ImapStore = new("S-IMAP", "alex.meyer@example.com", OutlookStoreType.OstImap, null,
        new OutlookAccountInfo("alex.meyer@example.com", "alex.meyer@example.com", OutlookAccountType.Imap));
    private static readonly OutlookStoreDescriptor PopStore = new("S-POP", "Privat", OutlookStoreType.Pst, @"C:\Mail\privat.pst",
        new OutlookAccountInfo("pop@example.test", "Privat", OutlookAccountType.Pop3));
    private static readonly OutlookStoreDescriptor ExchStore = new("S-EX", "chef@example.test", OutlookStoreType.ExchangePrimary, null, null);
    private static readonly ProfileImapAccount ImapReg = new("Outlook", "alex.meyer@example.com", null, new ImapServerInfo("imap.example.com", 993, true, "alex.meyer@example.com"));

    private static IReadOnlyList<DiscoveredAccount> Run(OutlookAccountRaw[] accounts, OutlookStoreDescriptor[] stores, params ProfileImapAccount[] reg) =>
        OutlookAccountDiscovery.Combine(accounts, stores, reg);

    [Fact]
    public void Imap_IsProposedDirectly_WithServerData_AndNoPassword()
    {
        var d = Assert.Single(Run([new("alex.meyer@example.com", "alex.meyer@example.com", "alex.meyer@example.com", OutlookAccountType.Imap, "S-IMAP")], [ImapStore], ImapReg));

        Assert.Equal(OutlookAccountType.Imap, d.Type);
        Assert.Equal("imap.example.com", d.Imap!.Host);
        Assert.Equal(OutlookStoreType.OstImap, d.Store!.Type);
        var s = d.Suggestion!;
        Assert.Equal("IMAP alex.meyer@example.com → directly via IMAP (recommended)", s.Text);
        Assert.Equal(SourceKind.Imap, s.Kind);
        Assert.True(s.NeedsPassword);
        Assert.Equal(("alex-meyer-example-com", "imap.example.com", 993, true), (s.Account.Id, s.Account.ImapHost, s.Account.ImapPort, s.Account.ImapSsl));
        Assert.Equal("Mailgrove/alex-meyer-example-com", s.Account.CredentialTarget);
        Assert.Equal("alex.meyer@example.com", s.Account.EmailAddress);
        Assert.True(s.DeleteSupported);
    }

    [Fact]
    public void Imap_WithoutServerData_FallsBackToTheStore_WithoutDeleting()
    {
        var d = Assert.Single(Run([new("alex.meyer@example.com", "x", "x", OutlookAccountType.Imap, "S-IMAP")], [ImapStore]));
        var s = d.Suggestion!;
        Assert.Equal(SourceKind.OutlookStore, s.Kind);
        Assert.Contains("fallback", s.Text);
        Assert.Equal("S-IMAP", s.Account.OutlookStoreId);
        Assert.False(s.NeedsPassword);
        Assert.False(s.DeleteSupported);       // OST: deleting stays locked
    }

    [Fact]
    public void Pop3_IsProposedAsRunningPstThroughOutlook()
    {
        var d = Assert.Single(Run([new("pop@example.test", "Privat", "pop", OutlookAccountType.Pop3, "S-POP")], [PopStore]));
        var s = d.Suggestion!;
        Assert.Equal("POP3 pop@example.test → PST file through Outlook · ongoing (privat.pst)", s.Text);
        Assert.Equal(SourceKind.OutlookStore, s.Kind);
        Assert.Equal(("S-POP", @"C:\Mail\privat.pst"), (s.Account.OutlookStoreId, s.Account.OutlookStoreFilePath));
        Assert.True(s.DeleteSupported);
    }

    [Fact]
    public void Exchange_UsesTheStore_DeleteLocked_AndAccountWithoutStoreHasNoSuggestion()
    {
        var all = Run([new("chef@example.test", "Chef", "chef", OutlookAccountType.Exchange, "S-EX"), new("x@example.test", "X", "x", OutlookAccountType.Other, null)], [ExchStore]);
        Assert.False(all[0].Suggestion!.DeleteSupported);
        Assert.Contains("Exchange chef@example.test", all[0].Suggestion!.Text);
        Assert.Null(all[1].Suggestion);
    }

    [Fact]
    public async Task Discover_WithoutOutlook_ReturnsNothing_AndDoesNotOpenAnything()
    {
        var opened = false;
        var discovery = new OutlookAccountDiscovery(() => false, () => { opened = true; throw new InvalidOperationException(); }, () => null);
        Assert.Empty(await discovery.DiscoverAsync(CancellationToken.None));
        Assert.False(opened);
    }

    [Fact]
    public async Task Discover_CombinesProfileAndRegistry()
    {
        var profile = new FakeProfile("Outlook",
            [new("alex.meyer@example.com", "alex.meyer@example.com", "alex.meyer@example.com", OutlookAccountType.Imap, "S-IMAP")], [ImapStore, PopStore]);
        var root = new FakeRegistryNode(children: new() { ["Profiles"] = new(children: new() { ["Outlook"] = new(children: new() { [OutlookProfileRegistry.AccountsKey] = new(children: new()
        {
            ["1"] = new(new() { ["Email"] = FakeRegistryNode.Utf16("Alex.Meyer@Example.com"), ["IMAP Server"] = FakeRegistryNode.Utf16("imap.example.com") }),
        }) }) }) });

        var result = await new OutlookAccountDiscovery(() => true, () => profile, () => root).DiscoverAsync(CancellationToken.None);

        var d = Assert.Single(result);
        Assert.Equal("imap.example.com", d.Imap!.Host);
        Assert.Equal(993, d.Imap.Port);
        Assert.True(profile.Disposed);
    }

    [Fact]
    public async Task FakeDiscovery_ReturnsSampleAccountsForTheApp()
    {
        var list = await new FakeOutlookAccountDiscovery().DiscoverAsync(CancellationToken.None);
        Assert.Contains(list, a => a.Suggestion!.Kind == SourceKind.Imap && a.Suggestion.NeedsPassword);
        Assert.Contains(list, a => a.Suggestion!.Text.Contains("PST file through Outlook · ongoing"));
    }

    private sealed class FakeProfile(string name, OutlookAccountRaw[] accounts, OutlookStoreDescriptor[] stores) : IOutlookProfile
    {
        public bool Disposed { get; private set; }
        public string? ProfileName => name;
        public IReadOnlyList<OutlookAccountRaw> ListAccounts() => accounts;
        public IReadOnlyList<OutlookStoreDescriptor> ListStoreDescriptors() => stores;
        public void Dispose() => Disposed = true;
    }
}

public class AccountGroupApiTests
{
    private static AppSettings Settings() => new()
    {
        Accounts =
        [
            new AccountSettings { Id = "imap", DisplayName = "IMAP", Kind = SourceKind.Imap, EmailAddress = "Alex.Meyer@example.com" },
            new AccountSettings { Id = "pst", DisplayName = "Alte PST", Kind = SourceKind.OutlookStore, EmailAddress = "alex.meyer@example.com" },
            new AccountSettings { Id = "other", DisplayName = "Anderes", Kind = SourceKind.Imap, EmailAddress = "z@x.test" },
        ],
    };

    [Fact]
    public void SuggestMerges_FindsSameAddress_CaseInsensitive()
    {
        var s = AccountGroups.SuggestMerges(Settings());
        Assert.Equal(["imap", "pst"], Assert.Single(s).Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Merge_CreatesGroup_Mappings_AndMembers()
    {
        var merged = AccountGroups.Merge(Settings(), ["imap", "pst"]);

        var g = Assert.Single(merged.AccountGroups);
        Assert.Equal("Alex.Meyer@example.com", g.DisplayName);
        Assert.All(merged.Accounts.Where(a => a.Id != "other"), a => Assert.Equal(g.Id, a.AccountGroupId));
        Assert.Null(merged.Accounts.Single(a => a.Id == "other").AccountGroupId);
        Assert.Equal(2, AccountGroups.Members(merged, g.Id).Count);
        var maps = AccountGroups.Mappings(merged);
        Assert.Equal(g.Id, maps.Single(m => m.AccountId == "pst").GroupId);
        Assert.Equal("other", maps.Single(m => m.AccountId == "other").GroupId);       // ungrouped = own group
        Assert.Empty(AccountGroups.SuggestMerges(merged));                              // nothing left to propose
    }

    [Fact]
    public void Merge_ExtendsAnExistingGroup_AndUnmergeDissolvesSmallGroups()
    {
        var merged = AccountGroups.Merge(Settings(), ["imap", "pst"], "Alex Meyer mailbox");
        var three = AccountGroups.Merge(merged, ["pst", "other"]);
        Assert.Single(three.AccountGroups);
        Assert.Equal("Alex Meyer mailbox", three.AccountGroups[0].DisplayName);
        Assert.Equal(3, three.Accounts.Count(a => a.AccountGroupId == three.AccountGroups[0].Id));

        var two = AccountGroups.Unmerge(three, "other");
        Assert.Equal(2, two.Accounts.Count(a => a.AccountGroupId is not null));
        var none = AccountGroups.Unmerge(two, "pst");
        Assert.Empty(none.AccountGroups);
        Assert.All(none.Accounts, a => Assert.Null(a.AccountGroupId));
    }

    [Fact]
    public void Merge_WithFewerThanTwoAccounts_ChangesNothing()
    {
        var s = Settings();
        Assert.Same(s, AccountGroups.Merge(s, ["imap"]));
        Assert.Same(s, AccountGroups.Merge(s, ["imap", "gibt-es-nicht"]));
    }

    [Fact]
    public void Settings_RoundTripAsJson_WithNewFieldsAdditive()
    {
        var merged = AccountGroups.Merge(Settings(), ["imap", "pst"]) ;
        var opts = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(merged, opts), opts)!;
        Assert.Equal(merged.AccountGroups[0], back.AccountGroups[0]);
        // an old settings.json without the new keys still loads
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"accounts\":[{\"id\":\"a\",\"displayName\":\"A\",\"kind\":0}]}", opts)!;
        Assert.Null(old.Accounts[0].OutlookStoreId);
        Assert.Empty(old.AccountGroups);
    }
}

/// <summary>Store identification by StoreID and the delete lock for stores that are not PST files.</summary>
public sealed class OutlookStoreIdTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    public OutlookStoreIdTests() => Directory.CreateDirectory(_tmp);
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    private static MessageEnvelope Env(string id) => new() { AccountId = "o", FolderPath = "F", Source = SourceKind.OutlookStore, SourceItemId = id, Format = MessageFormat.Msg };

    private static AccountSettings Account(string? storeId, string? path = null) => new()
    {
        Id = "o", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreId = storeId, OutlookStoreFilePath = path,
    };

    [Fact]
    public async Task StoreId_IsPassedToTheSession()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [];
        using var source = new OutlookComMailSource(Account("STORE1"), () => fake, _tmp);
        await source.EnvelopesAsync(null);
        Assert.Equal("STORE1", fake.OpenedStoreId);
    }

    [Fact]
    public async Task Delete_InPst_ByStoreId_Works()
    {
        var fake = new FakeOutlookSession { Store = new("STORE1", "Archiv", @"C:\a.pst", OutlookStoreType.Pst) };
        using var source = new OutlookComMailSource(Account("STORE1"), () => fake, _tmp);
        fake.Holds("E1");
        await source.ReadForDeletingAsync();
        await source.DeleteAsync([Env("E1")], false, CancellationToken.None);
        Assert.Single(fake.Deleted);
    }

    [Theory]
    [InlineData(OutlookStoreType.OstImap)]
    [InlineData(OutlookStoreType.ExchangePrimary)]
    [InlineData(OutlookStoreType.ExchangeArchive)]
    [InlineData(OutlookStoreType.Public)]
    [InlineData(OutlookStoreType.Other)]
    public async Task Delete_InOstOrExchange_IsLocked_WithHint(OutlookStoreType type)
    {
        var fake = new FakeOutlookSession { Store = new("STORE1", "Postfach", null, type) };
        using var source = new OutlookComMailSource(Account("STORE1"), () => fake, _tmp);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteAsync([Env("E1")], true, CancellationToken.None));
        Assert.Contains("Deleting works only for PST files and direct IMAP accounts", ex.Message);
        Assert.Empty(fake.Deleted);
    }

    [Fact]
    public async Task Delete_IsRefused_WhenTheOpenedStoreIsNotTheOneOfTheAccount()
    {
        // The session handed back another store than the account names (by id and by path): nothing may be deleted.
        var fake = new FakeOutlookSession { Store = new("FREMD", "Fremd", @"C:\fremd.pst", OutlookStoreType.Pst) };
        using var source = new OutlookComMailSource(Account("STORE1", @"C:\a.pst"), () => fake, _tmp);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteAsync([Env("E1")], false, CancellationToken.None));
        Assert.Empty(fake.Deleted);
    }

    [Fact]
    public async Task RunningPst_NewMailsAppearOnTheNextRun_WithoutDuplicates_AlsoWithANewSessionPerRun()
    {
        // A PST that is attached for each run (OutlookMountTemporarily): every run gets a fresh session, the cursor carries over.
        var t = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var items = new List<OutlookItemInfo>
        {
            new("E1", "a", "A <a@x.test>", [], [], t, false, 10, "<1@x>"),
            new("E2", "b", "A <a@x.test>", [], [], t.AddMinutes(5), false, 10, "<2@x>"),
        };
        FakeOutlookSession NewSession() { var f = new FakeOutlookSession(); f.Folders["Posteingang"] = items; return f; }
        var account = Account(null, @"C:\mail\pop.pst") with { OutlookMountTemporarily = true };

        SourceCursor cursor;
        using (var run1 = new OutlookComMailSource(account, NewSession, _tmp))
        {
            Assert.Equal(["E1", "E2"], (await run1.EnvelopesAsync(null)).Select(e => e.SourceItemId).ToArray());
            cursor = run1.CurrentCursor;
        }
        using (var run2 = new OutlookComMailSource(account, NewSession, _tmp))
            Assert.Empty(await run2.EnvelopesAsync(cursor));                      // second run right away: nothing again

        items.Add(new("E3", "c", "A <a@x.test>", [], [], t.AddMinutes(9), false, 10, "<3@x>"));   // Outlook delivered a new POP3 mail
        using (var run3 = new OutlookComMailSource(account, NewSession, _tmp))
            Assert.Equal(["E3"], (await run3.EnvelopesAsync(cursor)).Select(e => e.SourceItemId).ToArray());
    }
}
