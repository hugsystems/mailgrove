using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>U6: an address node holds all its sources (IMAP account, Outlook store, imports), each with its own folders; imports follow their address.</summary>
public sealed class U6AddressViewTests
{
    private const string Address = "alex.meyer@example.com";
    private const string Alias = "a.meyer@example.org";

    private static AppSettings Settings(string? importAddress = Address, params string[] extra) => new()
    {
        Accounts =
        [
            new AccountSettings { Id = FakeData.LimaId, DisplayName = "Example Mail", Kind = SourceKind.Imap, ImapHost = "h", EmailAddress = Address },
            new AccountSettings { Id = FakeData.OutlookId, DisplayName = "Outlook store", Kind = SourceKind.OutlookStore, EmailAddress = Address },
        ],
        Imports =
        [
            new ImportEntry
            {
                Id = FakeData.Pst2019Id, DisplayName = "archive-2019.pst", PstFilePath = @"D:\Old\archive-2019.pst",
                EmailAddress = importAddress, ExtraAddresses = extra,
            },
        ],
    };

    private static (ArchiveViewModel Vm, StubSettings Stub) Create(AppSettings settings, string view)
    {
        settings = settings with { Ui = settings.Ui with { ArchiveView = view } };
        var stub = new StubSettings(settings);
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        return (new ArchiveViewModel(new FakeSearchIndex(), reader, stub), stub);
    }

    private static FolderItem AddressNode(ArchiveViewModel vm, string address) => Assert.Single(vm.FolderRoots, f => f.IsAddress && f.Name == address);

    [Fact]
    public async Task An_address_holds_the_IMAP_account_the_Outlook_store_and_the_import_each_with_its_own_folders()
    {
        var (vm, _) = Create(Settings(), "addresses");

        await vm.InitializeAsync();

        var address = AddressNode(vm, Address);
        Assert.Equal(["Example Mail", "Outlook store", "PST import archive-2019"], address.Children.Select(c => c.Name));   // accounts first, then imports
        Assert.All(address.Children, c => { Assert.True(c.IsAccountRoot); Assert.NotEmpty(c.Children); });                      // every source has its folders
        // nothing is merged: the folders of the import stay under the import
        var import = address.Children.Single(c => c.AccountId == FakeData.Pst2019Id);
        Assert.All(import.Children, f => Assert.Equal(FakeData.Pst2019Id, f.AccountId));
        var imap = address.Children.Single(c => c.AccountId == FakeData.LimaId);
        Assert.All(imap.Children, f => Assert.Equal(FakeData.LimaId, f.AccountId));
        Assert.DoesNotContain(vm.FolderRoots, f => f.AccountId == FakeData.Pst2019Id);
    }

    [Fact]
    public async Task Selecting_the_import_below_an_address_searches_only_that_import_and_its_folder_only_that_folder()
    {
        var (vm, _) = Create(Settings(), "addresses");
        await vm.InitializeAsync();
        var import = AddressNode(vm, Address).Children.Single(c => c.AccountId == FakeData.Pst2019Id);

        vm.SelectedFolder = import;
        var q = vm.BuildQuery();
        Assert.Equal(FakeData.Pst2019Id, q.AccountId);
        Assert.Null(q.AccountGroupId);
        Assert.Null(q.FolderPath);
        Assert.True(q.CollapseDuplicates);

        var folder = import.Children[0];
        vm.SelectedFolder = folder;
        Assert.Equal(folder.FolderPath, vm.BuildQuery().FolderPath);
        Assert.Equal(FakeData.Pst2019Id, vm.BuildQuery().AccountId);
    }

    [Fact]
    public async Task The_address_node_counts_all_its_mails_and_searches_the_whole_address()
    {
        var (vm, _) = Create(Settings(), "addresses");
        await vm.InitializeAsync();
        var address = AddressNode(vm, Address);

        vm.SelectedFolder = address;

        Assert.Equal("addr:" + Address, vm.BuildQuery().AccountGroupId);
        Assert.Null(vm.BuildQuery().AccountId);
    }

    [Fact]
    public async Task An_import_with_two_addresses_appears_under_both_once_each()
    {
        var (vm, _) = Create(Settings(Address, Alias), "addresses");

        await vm.InitializeAsync();

        var main = AddressNode(vm, Address);
        var alias = AddressNode(vm, Alias);
        Assert.Single(main.Children, c => c.AccountId == FakeData.Pst2019Id);
        Assert.Equal([FakeData.Pst2019Id], alias.Children.Select(c => c.AccountId));
        Assert.Equal("PST import archive-2019", alias.Children[0].Name);
        Assert.DoesNotContain(vm.FolderRoots, f => f.IsGroup && f.GroupId == AddressGroups.OtherId);
    }

    [Fact]
    public async Task Changing_the_address_of_an_import_moves_it_in_the_view()
    {
        var (vm, stub) = Create(Settings(), "addresses");
        await vm.InitializeAsync();
        Assert.Contains(AddressNode(vm, Address).Children, c => c.AccountId == FakeData.Pst2019Id);

        // "import set <id> --address" and Settings › Imports do the same edit
        stub.Current = ConfigurationEdits.SetImportAddress(stub.Current, FakeData.Pst2019Id, Alias).Settings;
        await vm.InitializeAsync();

        Assert.DoesNotContain(AddressNode(vm, Address).Children, c => c.AccountId == FakeData.Pst2019Id);
        Assert.Contains(AddressNode(vm, Alias).Children, c => c.AccountId == FakeData.Pst2019Id);

        stub.Current = ConfigurationEdits.SetImportAddress(stub.Current, FakeData.Pst2019Id, null).Settings;
        await vm.InitializeAsync();

        var other = vm.FolderRoots[^1];
        Assert.Equal(AddressGroups.OtherId, other.GroupId);
        Assert.Equal([FakeData.Pst2019Id], other.Children.Select(c => c.AccountId));
    }

    [Fact]
    public async Task In_the_sources_view_every_import_is_its_own_entry_named_after_the_file_with_its_folders()
    {
        var (vm, _) = Create(Settings(), "sources");

        await vm.InitializeAsync();

        var imports = Assert.Single(vm.FolderRoots, f => f.IsContainer);
        var import = Assert.Single(imports.Children);
        Assert.Equal("PST import archive-2019", import.Name);
        Assert.Equal(FakeData.Pst2019Id, import.AccountId);
        Assert.NotEmpty(import.Children);
        Assert.All(import.Children, f => Assert.Equal(FakeData.Pst2019Id, f.AccountId));
    }

    [Fact]
    public async Task Hits_of_an_import_name_it_the_same_way()
    {
        var (vm, _) = Create(Settings(), "sources");
        await vm.InitializeAsync();
        vm.SelectedFolder = Assert.Single(vm.FolderRoots, f => f.IsContainer).Children[0];
        await vm.SearchNowAsync();

        Assert.NotEmpty(vm.Results!);
        Assert.All(vm.Results!, m => Assert.Contains("PST import archive-2019", m.LocationText));
    }
}

/// <summary>U6: the advanced search panel and the search box say the same thing.</summary>
public sealed class U6AdvancedSearchViewModelTests
{
    private static ArchiveViewModel Create()
    {
        var stub = new StubSettings(new AppSettings
        {
            Accounts = [new AccountSettings { Id = FakeData.LimaId, DisplayName = "Example Mail", Kind = SourceKind.Imap, ImapHost = "h" }],
        });
        return new ArchiveViewModel(new FakeSearchIndex(), new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher()), stub);
    }

    [Fact]
    public void The_panel_writes_its_fields_into_the_search_box_and_reads_them_back()
    {
        var vm = Create();
        var fields = new AdvancedSearchFields
        {
            From = "Jörg Müller", Subject = "Angebot", Words = "Rechnung", HasAttachment = true, After = new DateOnly(2026, 1, 1), Before = new DateOnly(2026, 3, 31),
            AttachmentName = "bericht.pdf", Folder = "Posteingang/Projekte",
        };

        vm.ApplyFields(fields, null);

        Assert.Equal("from:\"Jörg Müller\" subject:Angebot attachment:bericht.pdf folder:Posteingang/Projekte after:2026-01-01 before:2026-03-31 has:attachment Rechnung", vm.SearchText);
        Assert.Equal(fields, vm.ReadFields());
        Assert.Equal(vm.SearchText, vm.BuildQuery().Text);       // the box text is the query: nothing hides outside it
    }

    [Fact]
    public async Task The_account_of_the_panel_narrows_the_search_like_a_click_in_the_tree()
    {
        var vm = Create();
        await vm.InitializeAsync();
        var scope = vm.ScopeChoices().First(n => n.AccountId == FakeData.LimaId);

        vm.ApplyFields(new AdvancedSearchFields { Subject = "x" }, scope);

        Assert.Same(scope, vm.SelectedFolder);
        Assert.Equal(FakeData.LimaId, vm.BuildQuery().AccountId);
        Assert.Equal("subject:x", vm.SearchText);
    }

    [Fact]
    public async Task The_panel_offers_all_accounts_first_and_the_folders_below_a_node()
    {
        var vm = Create();
        await vm.InitializeAsync();

        var choices = vm.ScopeChoices();

        Assert.Same(vm.AllAccounts, choices[0]);
        Assert.Contains(choices, n => n.AccountId == FakeData.LimaId);
        var folders = vm.FolderSuggestions(choices.First(n => n.AccountId == FakeData.LimaId));
        Assert.NotEmpty(folders);
        Assert.All(folders, f => Assert.False(string.IsNullOrWhiteSpace(f)));
    }

    [Fact]
    public async Task The_operators_work_in_the_demo_index_too()
    {
        var vm = Create();
        await vm.InitializeAsync();

        vm.SearchText = "after:2999-01-01";
        await vm.SearchNowAsync();
        Assert.Equal(0, vm.Results!.TotalCount);

        vm.SearchText = "before:2999-01-01 has:attachment";
        await vm.SearchNowAsync();
        Assert.True(vm.Results!.TotalCount > 0);
        Assert.All(vm.Results!, m => Assert.True(m.HasAttachment));
    }
}
