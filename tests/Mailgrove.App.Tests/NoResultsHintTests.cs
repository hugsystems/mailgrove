using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.App.Tests;

/// <summary>The hint in the results list when a search finds nothing: when it shows, what it says and what its button does.</summary>
public class NoResultsHintTests
{
    private const string Nonsense = "qqxxnothing";

    private static ArchiveViewModel Create(ISearchIndex index) =>
        new(index, new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher()), new StubSettings(new AppSettings()));

    private static async Task<ArchiveViewModel> Search(string text, ISearchIndex? index = null)
    {
        var vm = Create(index ?? new FakeSearchIndex());
        await vm.InitializeAsync();
        vm.SearchText = text;
        await vm.SearchNowAsync();
        return vm;
    }

    private static FolderItem Account(ArchiveViewModel vm) => vm.FolderRoots.First(f => f.IsAccountRoot);

    [Fact]
    public async Task A_search_without_results_shows_the_hint_and_suggests_other_words()
    {
        var vm = await Search(Nonsense);

        Assert.True(vm.ShowNoResults);
        Assert.Equal("Check the spelling or try other words.", vm.NoResultsText);
        Assert.Equal("", vm.NoResultsAction);   // nothing narrows the search, so there is nothing to reset
        Assert.Equal("No emails found. Check the spelling or try other words.", vm.NoResultsAnnouncement);
    }

    [Fact]
    public async Task The_hint_is_german_in_the_german_ui()
    {
        using var _ = Loc.Scope("de");
        var vm = await Search(Nonsense + " has:attachment");

        Assert.Equal("Keine Mails gefunden. Filter im Suchfeld schränken die Suche ein.", vm.NoResultsAnnouncement);
        Assert.Equal("Filter zurücksetzen", vm.NoResultsAction);
    }

    [Fact]
    public async Task A_search_with_results_shows_no_hint()
    {
        var vm = await Search(Nonsense);
        Assert.True(vm.ShowNoResults);

        vm.SearchText = "";
        await vm.SearchNowAsync();

        Assert.NotEmpty(vm.Results!);
        Assert.False(vm.ShowNoResults);
    }

    [Theory]
    [InlineData("from:nobody@example.org")]
    [InlineData("has:attachment " + Nonsense)]
    [InlineData("after:2026-01-01 " + Nonsense)]
    [InlineData("folder:Nowhere")]
    public async Task Filters_in_the_search_box_offer_a_reset(string text)
    {
        var vm = await Search(text);

        Assert.True(vm.ShowNoResults);
        Assert.Equal("Filters in the search box narrow the search.", vm.NoResultsText);
        Assert.Equal("Reset filters", vm.NoResultsAction);
    }

    [Fact]
    public async Task The_reset_drops_filters_and_account_but_keeps_the_words()
    {
        var vm = await Search("");
        var word = vm.Results![0].Message.Envelope.Subject!.Split(' ')[0];
        vm.SelectedFolder = Account(vm);
        vm.SearchText = "from:nobody@example.org " + word;
        await vm.SearchNowAsync();
        Assert.True(vm.ShowNoResults);
        Assert.Contains("only in account", vm.NoResultsText);
        Assert.Contains("filters", vm.NoResultsText);

        await vm.WidenSearchAsync();

        Assert.Equal(word, vm.SearchText);
        Assert.Same(vm.AllAccounts, vm.SelectedFolder);
        Assert.NotEmpty(vm.Results!);
        Assert.False(vm.ShowNoResults);
    }

    [Fact]
    public async Task A_quoted_phrase_stays_quoted_after_the_reset()
    {
        var vm = await Search("has:attachment \"" + Nonsense + " two\"");
        await vm.WidenSearchAsync();
        Assert.Equal("\"" + Nonsense + " two\"", vm.SearchText);
        Assert.Equal("", vm.NoResultsAction);
    }

    [Fact]
    public async Task A_selected_account_or_folder_offers_the_search_in_all_accounts()
    {
        var vm = await Search(Nonsense);
        vm.SelectedFolder = Account(vm).Children[0];
        await vm.SearchNowAsync();

        Assert.True(vm.ShowNoResults);
        Assert.Equal("Searched only in folder \"" + vm.SelectedFolder.FolderPath + "\".", vm.NoResultsText);
        Assert.Equal("Search all accounts", vm.NoResultsAction);

        await vm.WidenSearchAsync();

        Assert.Same(vm.AllAccounts, vm.SelectedFolder);
        Assert.Equal(Nonsense, vm.SearchText);
        Assert.Equal("", vm.NoResultsAction);
    }

    [Fact]
    public async Task A_link_to_an_unknown_account_says_so_and_keeps_its_filters_for_all_accounts()
    {
        var vm = await Search("");
        await vm.ApplyLinkAsync(new Mailgrove.Links.SearchLink { From = "nobody", Account = "gone@example.org" });

        Assert.True(vm.ShowNoResults);
        Assert.Equal("Account \"gone@example.org\" is not in the archive.", vm.NoResultsText);
        Assert.Equal("Search all accounts", vm.NoResultsAction);
        var text = vm.SearchText;

        await vm.WidenSearchAsync();

        Assert.Null(vm.UnknownAccount);
        Assert.Equal(text, vm.SearchText);
        Assert.Equal("Reset filters", vm.NoResultsAction);
    }

    [Fact]
    public async Task No_hint_while_the_search_runs_and_the_old_one_goes_at_once()
    {
        var index = new StubIndex([]);
        var vm = await Search(Nonsense, index);
        Assert.True(vm.ShowNoResults);

        index.Latency = TimeSpan.FromMilliseconds(300);
        var shownWhileSearching = false;
        vm.PropertyChanged += (_, _) => shownWhileSearching |= vm.IsSearching && vm.ShowNoResults;
        vm.SearchText = Nonsense + "2";
        Assert.False(vm.ShowNoResults);   // the old hint is not about the new text
        var running = vm.SearchNowAsync();
        Assert.True(vm.IsSearching);
        Assert.False(vm.ShowNoResults);
        await running;

        Assert.False(shownWhileSearching);
        Assert.True(vm.ShowNoResults);
    }

    [Fact]
    public async Task The_page_is_told_when_the_hint_comes_and_goes()
    {
        var vm = await Search("");
        var seen = new List<bool>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.ShowNoResults) && (seen.Count == 0 || seen[^1] != vm.ShowNoResults)) seen.Add(vm.ShowNoResults); };
        vm.SearchText = Nonsense;
        await vm.SearchNowAsync();
        Assert.True(seen[^1]);
        vm.SearchText = "";
        await vm.SearchNowAsync();
        Assert.False(seen[^1]);
    }

    [Fact]
    public async Task No_hint_when_the_search_failed()
    {
        var index = new StubIndex([]);
        var vm = await Search(Nonsense, index);
        Assert.True(vm.ShowNoResults);

        index.Fail = _ => new IOException("index locked");
        await vm.SearchNowAsync();

        Assert.NotNull(vm.ErrorText);
        Assert.False(vm.ShowNoResults);
    }

    [Fact]
    public async Task No_hint_for_a_date_that_is_no_date_because_the_error_bar_says_so()
    {
        var vm = await Search(Nonsense);
        Assert.True(vm.ShowNoResults);

        vm.SearchText = "after:2026-99-99";
        await vm.SearchNowAsync();

        Assert.NotNull(vm.ErrorText);
        Assert.False(vm.ShowNoResults);
    }

    [Fact]
    public async Task An_empty_archive_shows_the_hint_only_after_a_search()
    {
        var vm = await Search("", new StubIndex([]));
        Assert.Equal(0, vm.Results!.TotalCount);
        Assert.False(vm.ShowNoResults);

        vm.SearchText = Nonsense;
        await vm.SearchNowAsync();
        Assert.True(vm.ShowNoResults);
    }
}
