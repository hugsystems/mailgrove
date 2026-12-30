using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>U1: the tree can show sources (one node per account) or addresses (one node per e-mail address).</summary>
public sealed class U1AddressViewTests
{
    private const string Address = "info@beispiel.example";

    private static AccountSettings Account(string id, string? address) =>
        new() { Id = id, DisplayName = id, Kind = SourceKind.Imap, ImapHost = "h", EmailAddress = address };

    private static (ArchiveViewModel Vm, StubSettings Settings) Create(AppSettings? settings = null, string view = "sources")
    {
        settings ??= new AppSettings
        {
            Accounts =
            [
                Account(FakeData.LimaId, Address),
                Account(FakeData.Pst2019Id, "INFO@Beispiel.example"),   // same address, other spelling and other source
                Account(FakeData.OutlookId, null),
            ],
        };
        settings = settings with { Ui = settings.Ui with { ArchiveView = view } };
        var stub = new StubSettings(settings);
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        return (new ArchiveViewModel(new FakeSearchIndex(), reader, stub), stub);
    }

    [Fact]
    public async Task Sources_view_is_the_default_and_shows_one_node_per_account()
    {
        var (vm, _) = Create();

        await vm.InitializeAsync();

        Assert.False(vm.IsAddressView);
        Assert.Contains(vm.FolderRoots, f => f.AccountId == FakeData.LimaId);
        Assert.Contains(vm.FolderRoots, f => f.AccountId == FakeData.Pst2019Id);
        Assert.False(vm.BuildQuery().CollapseDuplicates);
    }

    [Fact]
    public async Task Address_view_shows_one_node_per_address_and_puts_sources_without_address_last()
    {
        var (vm, _) = Create(view: "addresses");

        await vm.InitializeAsync();

        Assert.True(vm.IsAddressView);
        var address = Assert.Single(vm.FolderRoots, f => f.IsAddress && f.Name == Address);
        Assert.Equal([FakeData.LimaId, FakeData.Pst2019Id], address.MemberAccountIds);   // both sources, one node
        Assert.DoesNotContain(vm.FolderRoots, f => f.AccountId == FakeData.LimaId);
        var other = vm.FolderRoots[^1];
        Assert.Equal(AddressGroups.OtherId, other.GroupId);
        Assert.Equal(Mailgrove.Localization.Loc.Get("Addr.OtherSources"), other.Name);
        Assert.Equal([FakeData.OutlookId], other.MemberAccountIds);
    }

    [Fact]
    public async Task Address_nodes_have_the_mail_icon_and_a_badge_only_with_an_explaining_tooltip()
    {
        var (vm, _) = Create(view: "addresses");
        await vm.InitializeAsync();

        var address = vm.FolderRoots.Single(f => f.IsAddress && f.Name == Address);
        Assert.Equal(FolderItem.AddressGlyph, address.Glyph);
        Assert.True(address.HasMembersBadge);            // two sources: the tooltip names them
        Assert.NotEmpty(address.MembersText);
        var other = vm.FolderRoots[^1];
        Assert.Equal("No address", other.Name);
        Assert.False(other.HasMembersBadge);             // one source: nothing to explain, no badge
    }

    [Fact]
    public async Task Address_view_searches_all_sources_of_the_node_and_hides_duplicates()
    {
        var (vm, _) = Create(view: "addresses");
        await vm.InitializeAsync();
        var address = vm.FolderRoots.Single(f => f.IsAddress && f.Name == Address);

        vm.SelectedFolder = address;
        await vm.SearchNowAsync();

        var q = vm.BuildQuery();
        Assert.Null(q.AccountId);
        Assert.Equal("addr:" + Address, q.AccountGroupId);
        Assert.True(q.CollapseDuplicates);
        Assert.Equal(FakeData.All.LongCount(m => m.Message.Envelope.AccountId is FakeData.LimaId or FakeData.Pst2019Id), vm.Results!.TotalCount);
        Assert.DoesNotContain(vm.Results, m => m.Message.Envelope.AccountId == FakeData.OutlookId);
    }

    [Fact]
    public async Task Switching_the_view_saves_the_choice_and_a_new_view_model_starts_in_it()
    {
        var (vm, settings) = Create();
        await vm.InitializeAsync();

        await vm.SetAddressViewAsync(true);

        Assert.Equal("addresses", settings.Current.Ui.ArchiveView);
        Assert.Contains(vm.FolderRoots, f => f.IsAddress);
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var again = new ArchiveViewModel(new FakeSearchIndex(), reader, settings);
        await again.InitializeAsync();
        Assert.True(again.IsAddressView);
        Assert.Contains(again.FolderRoots, f => f.IsAddress);

        await vm.SetAddressViewAsync(false);
        Assert.Equal("sources", settings.Current.Ui.ArchiveView);
        Assert.DoesNotContain(vm.FolderRoots, f => f.IsAddress);
    }

    [Fact]
    public async Task A_manual_group_wins_over_the_address()
    {
        var (vm, settings) = Create();
        await vm.InitializeAsync();
        await vm.MergeAsync(vm.FolderRoots.Single(f => f.AccountId == FakeData.LimaId), vm.FolderRoots.Single(f => f.AccountId == FakeData.OutlookId), "Meine Gruppe");

        await vm.SetAddressViewAsync(true);

        var group = Assert.Single(vm.FolderRoots, f => f.Name == "Meine Gruppe");
        Assert.Equal([FakeData.LimaId, FakeData.OutlookId], group.MemberAccountIds);
        Assert.DoesNotContain(vm.FolderRoots, f => f.IsAddress && f.MemberAccountIds.Contains(FakeData.LimaId));
        Assert.Contains(vm.FolderRoots, f => f.IsAddress && f.MemberAccountIds.SequenceEqual([FakeData.Pst2019Id]));
    }

    [Fact]
    public async Task Imports_sit_under_Imports_in_the_sources_view_and_under_their_address_in_the_address_view()
    {
        var settings = new AppSettings
        {
            Accounts = [Account(FakeData.LimaId, Address)],
            Imports =
            [
                new ImportEntry { Id = FakeData.Pst2019Id, DisplayName = "alt-2019.pst", PstFilePath = @"D:\alt-2019.pst", EmailAddress = Address },
                new ImportEntry { Id = FakeData.OutlookId, DisplayName = "irgendwas.pst", PstFilePath = @"D:\x.pst" },
            ],
        };
        var (vm, _) = Create(settings);
        await vm.InitializeAsync();

        var container = Assert.Single(vm.FolderRoots, f => f.IsContainer);
        Assert.Equal(["PST import alt-2019", "PST import irgendwas"], container.Children.Select(c => c.Name).ToArray());   // "PST import <file name>"
        Assert.DoesNotContain(vm.FolderRoots, f => f.AccountId == FakeData.Pst2019Id);
        // "Imports" itself is no search scope
        vm.SelectedFolder = container;
        Assert.Same(vm.AllAccounts, vm.SelectedFolder);

        await vm.SetAddressViewAsync(true);

        Assert.DoesNotContain(vm.FolderRoots, f => f.IsContainer);
        var address = Assert.Single(vm.FolderRoots, f => f.IsAddress && f.Name == Address);
        Assert.Equal([FakeData.LimaId, FakeData.Pst2019Id], address.MemberAccountIds);
        var other = vm.FolderRoots[^1];
        Assert.Equal([FakeData.OutlookId], other.MemberAccountIds);                                       // an import without address
    }

    [Fact]
    public async Task A_link_to_an_import_finds_it_inside_the_Imports_node()
    {
        var settings = new AppSettings
        {
            Accounts = [Account(FakeData.LimaId, Address)],
            Imports = [new ImportEntry { Id = FakeData.Pst2019Id, DisplayName = "alt-2019.pst", PstFilePath = @"D:\alt-2019.pst" }],
        };
        var (vm, _) = Create(settings);
        await vm.InitializeAsync();

        await vm.ApplyLinkAsync(new Mailgrove.Links.SearchLink { Account = FakeData.Pst2019Id });

        Assert.Equal(FakeData.Pst2019Id, vm.SelectedFolder.AccountId);
        Assert.Null(vm.UnknownAccount);
    }
}
