using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine.InMemory;
using Mailgrove.Links;

namespace Mailgrove.App.Tests;

public class ArchiveLinkTests
{
    private static ArchiveViewModel Create(ISearchIndex index)
    {
        var settings = new StubSettings(new AppSettings
        {
            Accounts = FakeData.German.Accounts.Select(a => new AccountSettings { Id = a.Id, DisplayName = a.Name, Kind = a.Kind }).ToList(),
        });
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(FakeData.German), new FakeMessageParser(FakeData.German), new RecordingLauncher());
        return new ArchiveViewModel(index, reader, settings);
    }

    private static async Task<ArchiveViewModel> Ready(ISearchIndex? index = null)
    {
        var vm = Create(index ?? new FakeSearchIndex(FakeData.German));
        await vm.InitializeAsync();
        return vm;
    }

    [Fact]
    public async Task Link_fills_search_box_with_sender_subject_and_free_text_and_searches_at_once()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { From = "max.mustermann@beispiel.example", Subject = "Rechnung", Query = "Dachziegel" });

        Assert.Equal("from:\"max.mustermann@beispiel.example\" subject:\"Rechnung\" Dachziegel", vm.SearchText);
        Assert.Equal(vm.SearchText, vm.BuildQuery().Text);
        Assert.NotNull(vm.Results);

        await vm.ApplyLinkAsync(new SearchLink { From = "max.mustermann@beispiel.example" });
        Assert.NotEmpty(vm.Results!);
        Assert.All(vm.Results!, m => Assert.Contains("max.mustermann@beispiel.example", m.Message.Envelope.From));
    }

    [Fact]
    public async Task Link_account_becomes_the_account_filter_and_selects_the_account_in_the_tree()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung", Account = FakeData.OutlookId });

        Assert.Equal(FakeData.OutlookId, vm.BuildQuery().AccountId);
        Assert.Equal(FakeData.OutlookId, vm.SelectedFolder.AccountId);
        Assert.True(vm.SelectedFolder.IsAccountRoot);
        Assert.NotEmpty(vm.Results!);
        Assert.All(vm.Results!, m => Assert.Equal(FakeData.OutlookId, m.Message.Envelope.AccountId));
        Assert.Contains("Outlook (PST ongoing)", vm.SearchPlaceholder);
    }

    [Fact]
    public async Task Link_account_is_found_by_display_name_and_ignoring_case()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { Account = "EXAMPLE MAIL" });
        Assert.Equal(FakeData.LimaId, vm.BuildQuery().AccountId);
        await vm.ApplyLinkAsync(new SearchLink { Account = "Lima-INFO" });
        Assert.Equal(FakeData.LimaId, vm.BuildQuery().AccountId);
    }

    [Fact]
    public async Task Unknown_account_gives_zero_hits_and_is_named_in_the_summary_not_ignored()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung", Account = "gibt-es-nicht" });

        Assert.Equal("gibt-es-nicht", vm.BuildQuery().AccountId);
        Assert.Empty(vm.Results!);
        Assert.Contains("Account \"gibt-es-nicht\" is not in the archive", vm.ResultSummary);
        Assert.StartsWith("0 results", vm.ResultSummary);
    }

    [Fact]
    public async Task Selecting_a_folder_clears_an_unknown_account_from_a_link()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { Account = "gibt-es-nicht" });
        vm.SelectedFolder = vm.FolderRoots.First(f => f.AccountId == FakeData.LimaId);
        Assert.Equal(FakeData.LimaId, vm.BuildQuery().AccountId);
        Assert.Null(vm.UnknownAccount);
    }

    [Fact]
    public async Task A_second_link_without_account_does_not_keep_the_old_unknown_account()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { Account = "gibt-es-nicht" });
        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung" });
        Assert.Null(vm.BuildQuery().AccountId);
        Assert.NotEmpty(vm.Results!);
        Assert.DoesNotContain("is not in the archive", vm.ResultSummary);
    }

    [Fact]
    public async Task A_link_resets_old_filters_and_the_folder()
    {
        var vm = await Ready();
        vm.SelectedFolder = vm.FolderRoots.First(f => f.AccountId == FakeData.Pst2019Id);
        vm.SearchText = "from:irgendwer has:attachment after:2020-01-01";   // the filters are operators in the search box

        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung" });

        var q = vm.BuildQuery();
        Assert.Null(q.AccountId);
        Assert.Null(q.FolderPath);
        Assert.Null(q.HasAttachments);
        Assert.Null(q.From);
        Assert.Equal("Rechnung", q.Text);                          // the old operators are gone with the old text
    }

    [Fact]
    public async Task Link_values_never_become_operators()
    {
        var vm = await Ready();
        await vm.ApplyLinkAsync(new SearchLink { From = "x\" OR from:\"y", Subject = "a\" has:attachment \"b" });
        Assert.Equal("from:\"x OR from:y\" subject:\"a has:attachment b\"", vm.SearchText);
    }

    [Fact]
    public async Task MessageId_selects_the_hit_with_that_message_id()
    {
        var msgs = new[]
        {
            TestMessages.Make("sha-a", messageId: "<aaa@x.example>"),
            TestMessages.Make("sha-b", messageId: "<bbb@x.example>"),
            TestMessages.Make("sha-c", messageId: null),
        };
        var vm = await Ready(new StubIndex(msgs));

        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung", MessageId = "BBB@x.example" });   // without <>, other case

        Assert.Equal("sha-b", vm.SelectedMessage?.Sha256);
    }

    [Fact]
    public async Task MessageId_without_a_match_selects_nothing()
    {
        var vm = await Ready(new StubIndex([TestMessages.Make("sha-a", messageId: "<aaa@x.example>")]));
        await vm.ApplyLinkAsync(new SearchLink { Query = "Rechnung", MessageId = "<nope@x.example>" });
        Assert.Null(vm.SelectedMessage);
        Assert.Single(vm.Results!);
    }

    [Fact]
    public async Task ShowMessage_searches_the_text_and_selects_the_hit_by_hash()
    {
        var msgs = Enumerable.Range(0, 5).Select(i => TestMessages.Make("sha-" + i)).ToArray();
        var vm = await Ready(new StubIndex(msgs));
        await vm.ShowMessageAsync("Rechnung", "sha-3");
        Assert.Equal("Rechnung", vm.SearchText);
        Assert.Equal("sha-3", vm.SelectedMessage?.Sha256);
    }

    [Fact]
    public async Task Normal_search_without_a_link_is_unchanged()
    {
        var vm = await Ready();
        vm.SearchText = "Rechnung";
        await vm.SearchNowAsync();
        Assert.Null(vm.BuildQuery().AccountId);
        Assert.Null(vm.SelectedMessage);
        Assert.DoesNotContain("is not in the archive", vm.ResultSummary);
    }
}

public class QuickSearchViewModelTests
{
    private static QuickSearchViewModel Create(ISearchIndex index, TimeProvider? time = null, RecordingLauncher? launcher = null) =>
        new(index, launcher ?? new RecordingLauncher(), time);

    private static IReadOnlyList<ArchivedMessage> Mails(int n) =>
        Enumerable.Range(0, n).Select(i => TestMessages.Make("sha-" + i, subject: "Rechnung " + i, date: new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero).AddDays(-i))).ToList();

    [Fact]
    public async Task Shows_at_most_eight_hits_and_names_the_rest()
    {
        var index = new StubIndex(Mails(30));
        var vm = Create(index);
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();

        Assert.Equal(8, vm.Hits.Count);
        Assert.Equal(8, index.Queries.Last().Take);
        Assert.Equal(SearchSort.DateDesc, index.Queries.Last().Sort);
        Assert.Equal("22 more results in the main app", vm.StatusText);
        Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal("Rechnung", vm.ShownQuery);
    }

    [Fact]
    public async Task Hits_carry_sender_subject_date_and_snippet_marks()
    {
        var vm = Create(new StubIndex(Mails(1)));
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();
        var hit = vm.Hits.Single();
        Assert.Equal("Max", hit.Sender);
        Assert.Equal("Rechnung 0", hit.Subject);
        Assert.NotEmpty(hit.DateText);
        Assert.Contains(SnippetMarkers.Start, hit.Snippet);
    }

    [Fact]
    public async Task No_hits_says_so_and_an_empty_query_clears_everything()
    {
        var vm = Create(new StubIndex([]));
        vm.Query = "nichts";
        await vm.SearchNowAsync();
        Assert.Equal("No results", vm.StatusText);
        Assert.False(vm.HasHits);

        var vm2 = Create(new StubIndex(Mails(3)));
        vm2.Query = "Rechnung";
        await vm2.SearchNowAsync();
        Assert.True(vm2.HasHits);
        vm2.Query = "   ";
        await vm2.SearchNowAsync();
        Assert.Empty(vm2.Hits);
        Assert.Equal("", vm2.StatusText);
        Assert.Equal(-1, vm2.SelectedIndex);
        Assert.Null(vm2.Selected);
    }

    [Fact]
    public async Task Typing_searches_live_after_the_debounce_and_only_the_last_text_counts()
    {
        var index = new StubIndex(Mails(3));
        var clock = new ManualTimeProvider();
        var vm = Create(index, clock);
        vm.Query = "R";
        vm.Query = "Re";
        vm.Query = "Rech";
        clock.Advance(QuickSearchViewModel.Debounce - TimeSpan.FromMilliseconds(1));
        Assert.Empty(index.Queries);                                    // still inside the debounce window
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitFor.UntilAsync(() => vm.Hits.Count == 3, "the debounced search to show its hits");
        Assert.Equal(["Rech"], index.Queries.Select(q => q.Text));
        Assert.Equal(3, vm.Hits.Count);
    }

    [Fact]
    public async Task Selection_moves_with_the_arrow_keys_and_stops_at_the_ends()
    {
        var vm = Create(new StubIndex(Mails(3)));
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();
        vm.MoveSelection(1); Assert.Equal(1, vm.SelectedIndex);
        vm.MoveSelection(1); vm.MoveSelection(1); Assert.Equal(2, vm.SelectedIndex);
        vm.MoveSelection(-1); Assert.Equal(1, vm.SelectedIndex);
        vm.MoveSelection(-5); Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal("sha-0", vm.Selected!.Sha256);
    }

    [Fact]
    public async Task Moving_with_no_hits_does_nothing()
    {
        var vm = Create(new StubIndex([]));
        vm.MoveSelection(1);
        Assert.Equal(-1, vm.SelectedIndex);
        Assert.False(await vm.OpenSelectedInOutlookAsync());
    }

    [Fact]
    public async Task Ctrl_Enter_opens_the_selected_mail_in_outlook()
    {
        var launcher = new RecordingLauncher();
        var vm = Create(new StubIndex(Mails(3)), launcher: launcher);
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();
        vm.MoveSelection(1);

        Assert.True(await vm.OpenSelectedInOutlookAsync());
        Assert.Equal(["sha-1"], launcher.Opened);
    }

    [Fact]
    public async Task Outlook_failure_is_shown_in_the_status_line()
    {
        var launcher = new RecordingLauncher { Fail = new IOException("Datei gesperrt") };
        var vm = Create(new StubIndex(Mails(1)), launcher: launcher);
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();

        Assert.False(await vm.OpenSelectedInOutlookAsync());
        Assert.True(vm.StatusIsError);
        Assert.Equal("Opening failed: Datei gesperrt", vm.StatusText);
    }

    [Fact]
    public async Task Search_errors_are_shown_and_leave_no_old_hits()
    {
        var index = new StubIndex(Mails(3));
        var vm = Create(index);
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();
        index.Fail = _ => new InvalidOperationException("Index defekt");
        vm.Query = "Rechnung 2";
        await vm.SearchNowAsync();
        Assert.True(vm.StatusIsError);
        Assert.Equal("Search failed: Index defekt", vm.StatusText);
        Assert.Empty(vm.Hits);
    }

    [Fact]
    public async Task Reset_empties_the_window_for_the_next_use()
    {
        var vm = Create(new StubIndex(Mails(3)));
        vm.Query = "Rechnung";
        await vm.SearchNowAsync();
        vm.Reset();
        Assert.Equal("", vm.Query);
        Assert.Empty(vm.Hits);
        Assert.Equal("", vm.StatusText);
        Assert.Equal(-1, vm.SelectedIndex);
    }

    [Fact]
    public async Task Works_with_the_demo_index()
    {
        var vm = Create(new FakeSearchIndex(FakeData.German));
        vm.Query = "rechnung";
        await vm.SearchNowAsync();
        Assert.Equal(8, vm.Hits.Count);
        Assert.NotEmpty(vm.StatusText);
    }
}
