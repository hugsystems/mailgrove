using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>U1: address field on every source, "Take over from Outlook", the IMAP-OST suggestion, source type names, removing an import.</summary>
public sealed class U1SettingsTests
{
    private const string Address = "alex.meyer@example.com";

    private static DiscoveredAccount DiscoveredImap(string address = Address) => new(
        address, "Alex Meyer", OutlookAccountType.Imap,
        new OutlookStoreDescriptor("store-ost", address, OutlookStoreType.OstImap, @"C:\Outlook\" + address + ".ost", new OutlookAccountInfo(address, "Alex Meyer", OutlookAccountType.Imap)),
        new ImapServerInfo("imap.example.com", 143, true, address),
        new SourceSuggestion(SourceKind.Imap, "", true, new AccountSettings { Id = "alex", DisplayName = address, Kind = SourceKind.Imap }, true));

    private static DiscoveredAccount DiscoveredPop() => new(
        "pop@example.com", "Pop", OutlookAccountType.Pop3, null, null, null);

    private static SettingsViewModel Create(AppSettings settings, params DiscoveredAccount[] discovered) =>
        new(new StubSettings(settings), new StubStorageService(), new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences(),
            discovery: new ScriptedDiscovery(discovered));

    private static AppSettings With(params AccountSettings[] accounts) =>
        new() { Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")], Accounts = accounts };

    [Fact]
    public async Task Take_over_from_Outlook_offers_only_IMAP_accounts_and_prefills_everything_but_the_password()
    {
        var vm = Create(With(), DiscoveredImap(), DiscoveredPop());

        var list = await vm.DiscoverImapAccountsAsync();

        var imap = Assert.Single(list);
        var form = SettingsViewModel.FormFromDiscovered(imap);
        Assert.Equal("imap.example.com", form.Host);
        Assert.Equal(143, form.PortNumber);
        Assert.Equal(ImapSecurity.StartTls, form.Security);
        Assert.Equal(Address, form.User);
        Assert.Equal(Address, form.EmailAddress);
        Assert.Equal(Address, form.DisplayName);
        Assert.Equal("", form.Password);                               // never taken from Outlook
        Assert.NotNull(form.Validate());                               // the missing password is the only thing left
        form.Password = "geheim";
        Assert.Null(form.Validate());
        Assert.Equal(Address, vm.AddImapAccount(form).EmailAddress);   // the address goes to the new account
    }

    [Fact]
    public async Task Without_discovery_or_Outlook_the_dropdown_is_empty()
    {
        var vm = new SettingsViewModel(new StubSettings(With()), new StubStorageService(), new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences());

        Assert.Empty(await vm.DiscoverImapAccountsAsync());
    }

    [Fact]
    public void A_source_has_an_editable_address_and_a_bad_one_is_not_saved()
    {
        var vm = Create(With(new AccountSettings { Id = "pst", DisplayName = "PST", Kind = SourceKind.PstFile, PstFilePath = @"D:\a.pst" }));
        var item = vm.Accounts.Single();
        Assert.Equal("", item.EmailAddress);

        item.EmailAddress = " Me@Example.test ";
        Assert.Equal("me@example.test", vm.BuildSettings().Accounts.Single().EmailAddress);        // a PST gets assigned to an address

        // a typo does not replace what is saved: the field names the problem
        var saved = Create(With(new AccountSettings { Id = "pst", DisplayName = "PST", Kind = SourceKind.PstFile, PstFilePath = @"D:\a.pst", EmailAddress = "orig@example.test" }));
        saved.Accounts.Single().EmailAddress = "kein adresse";
        Assert.Contains("is not an email address", saved.Accounts.Single().EmailProblem);
        Assert.Equal("orig@example.test", saved.BuildSettings().Accounts.Single().EmailAddress);

        item.EmailAddress = "";
        Assert.Null(vm.BuildSettings().Accounts.Single().EmailAddress);                           // empty = "Other sources"
    }

    [Fact]
    public void An_address_from_discovery_is_prefilled_for_a_mailbox_in_Outlook()
    {
        var vm = Create(With());

        var item = vm.AddOutlookStore(new OutlookStoreInfo("Outlook-Datei", @"C:\x\a.pst", "id1", OutlookStoreType.Pst, "mail@example.com"));

        Assert.Equal("mail@example.com", item.EmailAddress);
        Assert.Equal("Mailbox in Outlook", item.KindText);
    }

    [Fact]
    public void Source_types_have_names_that_explain_themselves()
    {
        var vm = Create(With());

        var pst = vm.AddPstFile(@"D:\a.pst");
        var outlook = vm.AddOutlookStore(new OutlookStoreInfo("x", @"C:\x\a.pst", "id1"));

        Assert.Equal("PST file", pst.KindText);
        Assert.Equal("Mailbox in Outlook", outlook.KindText);
        Assert.DoesNotContain("Outlook data file", outlook.KindText);
        Assert.DoesNotContain("ongoing", pst.KindText);
    }

    [Fact]
    public async Task An_IMAP_OST_gets_the_suggestion_and_the_button_opens_the_IMAP_form_for_the_same_address()
    {
        var ost = new AccountSettings { Id = "ost", DisplayName = "Outlook: " + Address, Kind = SourceKind.OutlookStore, OutlookStoreId = "store-ost",
            OutlookStoreFilePath = @"C:\Outlook\" + Address + ".ost", EmailAddress = Address };
        var pst = new AccountSettings { Id = "pst", DisplayName = "PST", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\x\a.pst" };
        var vm = Create(With(ost, pst), DiscoveredImap());

        Assert.True(vm.Accounts[0].IsImapOst);
        Assert.False(vm.Accounts[1].IsImapOst);                        // a PST gets no suggestion
        Assert.Contains("Outlook's offline copy of a server mailbox", AccountItem.OstHint);
        Assert.Equal("Add this account directly via IMAP", AccountItem.OstSuggestion);

        var form = await vm.ImapFormForOstAsync(vm.Accounts[0]);

        Assert.NotNull(form);
        Assert.Equal("imap.example.com", form!.Host);
        Assert.Equal(2, vm.Accounts.Count);                            // the OST source is not removed
    }

    [Fact]
    public async Task An_OST_without_a_matching_Outlook_account_gets_no_prefilled_form()
    {
        var ost = new AccountSettings { Id = "ost", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\x\a.ost", EmailAddress = "other@example.com" };
        var vm = Create(With(ost), DiscoveredImap());

        Assert.Null(await vm.ImapFormForOstAsync(vm.Accounts[0]));
    }

    [Fact]
    public void Removing_an_import_removes_only_the_entry_and_the_text_says_what_stays()
    {
        var settings = With(new AccountSettings { Id = "pst", DisplayName = "pst", Kind = SourceKind.PstFile, PstFilePath = @"D:\p.pst" }) with
        {
            Imports = [new ImportEntry { Id = "import-a", DisplayName = "a.pst", PstFilePath = @"D:\a.pst" }, new ImportEntry { Id = "import-b", DisplayName = "b.pst", PstFilePath = @"D:\b.pst" }],
        };
        var vm = Create(settings);
        Assert.True(vm.HasImports);

        Assert.Equal("Removes the import entry 'a.pst'. The archived emails stay. The PST file is not changed.", SettingsViewModel.RemoveImportText(vm.Imports[0]));
        vm.RemoveImport(vm.Imports[0]);

        var saved = vm.BuildSettings();
        Assert.Equal(["import-b"], saved.Imports.Select(i => i.Id).ToArray());
        Assert.Single(saved.Accounts);                                  // accounts untouched
        Assert.True(vm.HasImports);
        vm.RemoveImport(vm.Imports[0]);
        Assert.False(vm.HasImports);
    }

    [Fact]
    public void The_address_of_an_import_can_be_changed_and_the_chosen_tree_view_survives_the_save()
    {
        var settings = With() with
        {
            Imports = [new ImportEntry { Id = "import-a", DisplayName = "a.pst", PstFilePath = @"D:\a.pst" }],
            Ui = new UiSettings { ArchiveView = "addresses" },
        };
        var vm = Create(settings);

        vm.Imports[0].EmailAddress = "Me@Example.test";

        var saved = vm.BuildSettings();
        Assert.Equal("me@example.test", saved.Imports.Single().EmailAddress);
        Assert.Equal("addresses", saved.Ui.ArchiveView);                // the settings page must not reset the view
    }
}
