using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Outlook together with the store and the index that the agent uses (<see cref="RealBackend.CreateStore"/>), not with the ones of the tests: what a wrapper in between does not pass on is missing here as well.
/// </summary>
public sealed class OutlookRealStoreTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly List<string> _wrong = [];
    private OutlookArchive _a = null!;
    private int _exports;
    private FakeOutlook Outlook => _a.Outlook;

    private Task<List<FakeOutlook.Item>> ArchivedAsync(int count, bool pstAccount = false, params string[] locations) => ArchivedAsync(count, pstAccount, realFiles: false, messageId: true, locations);

    private async Task<List<FakeOutlook.Item>> ArchivedAsync(int count, bool pstAccount, bool realFiles, bool messageId, string[] locations)
    {
        _a = new OutlookArchive { Compares = true, ReallyDelete = true, IncludeTrash = false, Locations = locations, AsPstAccount = pstAccount };
        foreach (var location in locations) Directory.CreateDirectory(_a.PathOf(location));
        (Outlook.TrashPath, Outlook.NewIdOnMove, Outlook.RealFiles) = ("Deleted Items", true, realFiles);
        Outlook.OnDelete = item => { if (_a.WhatIsWrong(item) is { } wrong) _wrong.Add(wrong); };
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _ => _exports++ };
        var items = Enumerable.Range(0, count).Select(i => Outlook.Add("Inbox", "E" + i, T0.AddHours(i))).ToList();
        foreach (var item in items) item.HasMessageId = messageId;
        Assert.Equal((count, 0), await RunAsync());
        _exports = 0;
        return items;
    }

    private async Task<(long Added, long Deleted)> RunAsync(bool fails = false)
    {
        var run = await _a.RunAsync();
        Assert.Equal(fails, run.Summary.Errors.Any(e => !RunNotice.IsNotice(e)));
        return (run.Summary.Added, run.Summary.Deleted);
    }

    public void Dispose()
    {
        _a.Dispose();
        Assert.Empty(_wrong);
    }

    private JournalEvent Note(string location) => Assert.Single(_a.JournalOf(location), e => e.Marks is not null);

    /// <summary>"folder flag categories" of every place with a note, in an index that is rebuilt from the journal of this location.</summary>
    private async Task<List<string>> RebuiltAsync(string location)
    {
        var settings = _a.Settings with { LocalDataDir = Path.Combine(_a.Dir, "again-" + location), Storages = _a.Settings.Storages.Where(s => s.Id == location).ToList() };
        Directory.CreateDirectory(settings.LocalDataDir);
        await using var store = RealBackend.CreateStore(settings);
        using var index = RealBackend.CreateIndex(settings);
        Assert.Empty((await new IndexRebuilder(store, index, Outlook.RealFiles ? RealBackend.CreateParser() : new ComparingParser()).RebuildAsync(null, default)).Errors);
        var list = new List<string>();
        foreach (var sha in _a.JournalOf(location).Select(e => e.Sha256).Distinct())
            foreach (var p in await ((IMarksIndex)index).GetMarksAsync(sha, default))
                if (p.Marks is { } marks) list.Add($"{p.FolderPath} {marks.Flag} {string.Join(',', marks.Categories)}");
        return list;
    }

    [Theory]
    [InlineData("one")]
    [InlineData("one", "two")]
    public async Task Marks_of_a_moved_email_are_in_the_journal_and_survive_a_rebuilt_index(params string[] locations)
    {
        var items = await ArchivedAsync(3, false, locations);
        items[0].Mark(2, "Follow up", new DateTime(2027, 1, 15));
        items[0].Categorize("Customer");
        Outlook.Move(items[0], "Project");

        Assert.Equal((0, 0), await RunAsync());

        foreach (var location in locations)
        {
            var note = Note(location);
            Assert.Equal((JournalEventType.Located, "Project", ComparingParser.MarksOf(items[0].Marks).Key), (note.Type, note.Envelope!.FolderPath, note.Marks!.Key));
            Assert.Equal(["Project flagged Customer"], await RebuiltAsync(location));
        }
    }

    /// <summary>More than one batch, with an email that was changed, one that was marked and one that was moved. A PST file that is an account of its own is read through Outlook as well.</summary>
    [Theory]
    [InlineData(false, "one")]
    [InlineData(false, "one", "two")]
    [InlineData(true, "one")]
    public async Task The_delete_pass_deletes_and_stores_and_notes_first_what_has_changed(bool pstAccount, params string[] locations)
    {
        var items = await ArchivedAsync(60, pstAccount, locations);
        items[0].Edit(" with a note of the user");
        items[30].Categorize("Customer");
        Outlook.Move(items[31], "Project");
        items[31].Mark(1, "Follow up");
        _a.DeleteFromSource = true;

        Assert.Equal((1, 60), await RunAsync());                                // the changed one is archived once more

        Assert.Empty(Outlook["Inbox"].Items);
        foreach (var location in locations)
        {
            Assert.Equal(61, _a.JournalOf(location).Count(e => e.Type == JournalEventType.Added));
            Assert.Equal(["Inbox none Customer", "Project complete "], (await RebuiltAsync(location)).Order(StringComparer.Ordinal));
        }
        Assert.Equal((0, 0), await RunAsync());
    }

    private async Task AssertOneFileAndLastNoteAsync(string last)
    {
        foreach (var location in _a.Settings.Storages.Select(s => s.Id))
        {
            Assert.Equal(1, _a.JournalOf(location).Count(e => e.Type == JournalEventType.Added));
            var marks = _a.JournalOf(location).Last(e => e.Marks is not null).Marks!;
            Assert.Equal(last, $"{marks.Flag} {string.Join(',', marks.Categories)}");
            var rebuilt = Path.Combine(_a.Dir, "again-" + location);
            if (Directory.Exists(rebuilt)) Directory.Delete(rebuilt, true);
            Assert.Contains(await RebuiltAsync(location), l => l.EndsWith(" " + last, StringComparison.Ordinal));
        }
    }

    /// <summary>Real .msg files, and the parser of the agent: flagged, completed and taken away again, each time with a move. It stays one email with one file, and the last note says that nothing is left.</summary>
    [Theory]
    [InlineData(true, "one")]
    [InlineData(false, "one")]
    [InlineData(true, "one", "two")]
    public async Task A_flag_that_was_taken_away_is_noted_and_makes_no_second_file(bool messageId, params string[] locations)
    {
        var item = (await ArchivedAsync(1, false, realFiles: true, messageId, locations))[0];
        async Task MoveAsync(string folder, string last)
        {
            Outlook.Move(item, folder);
            Assert.Equal((0, 0), await RunAsync());
            await AssertOneFileAndLastNoteAsync(last);
        }
        item.Mark(2, "Follow up", new DateTime(2027, 1, 15));
        item.Categorize("Customer");
        await MoveAsync("Project", "flagged Customer");
        item.Mark(1, "Follow up");
        await MoveAsync("Done", "complete Customer");
        item.Mark(0);
        item.Categorize();
        await MoveAsync("Old", "none ");
        item.Mark(2, "Call");
        await MoveAsync("Later", "flagged ");
        item.Mark(0);                                                           // without "complete" in between
        await MoveAsync("Last", "none ");

        _a.DeleteFromSource = true;
        Assert.Equal((0, 1), await RunAsync());
        await AssertOneFileAndLastNoteAsync("none ");
    }

    /// <summary>It was archived with its flag, or the flag was noted. Then it is taken away in the same folder, and only the delete pass meets that.</summary>
    [Theory]
    [InlineData(true, 1, true)]
    [InlineData(false, 1, true)]
    [InlineData(true, 2, true)]
    [InlineData(true, 1, false)]
    [InlineData(false, 2, false)]
    public async Task A_flag_that_was_taken_away_in_the_same_folder_is_noted_before_deleting(bool messageId, int flag, bool flaggedFirst)
    {
        var item = (await ArchivedAsync(flaggedFirst ? 0 : 1, false, realFiles: true, messageId, ["one"])).FirstOrDefault() ?? Outlook.Add("Inbox", "E0", T0);
        item.HasMessageId = messageId;
        item.Mark(flag, "Follow up");
        item.Categorize("Customer");
        if (!flaggedFirst) Outlook.Move(item, "Project");
        Assert.Equal((flaggedFirst ? 1 : 0, 0), await RunAsync());
        item.Mark(0);
        item.Categorize();
        _a.DeleteFromSource = true;
        Assert.Equal((0, 1), await RunAsync());
        await AssertOneFileAndLastNoteAsync("none ");
    }

    /// <summary>The account is read again, and the email is there from another delivery: at another place, a second time, or in the same place right before it is deleted. It makes no second file.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_differs_between_two_deliveries_makes_no_second_file(bool messageId)
    {
        var item = (await ArchivedAsync(0, false, realFiles: true, messageId, ["one"])).FirstOrDefault() ?? Outlook.Add("Inbox", "E0", T0);
        (item.HasMessageId, item.DeliveryNumber) = (messageId, 1);
        Assert.Equal((1, 0), await RunAsync());
        int Files() => _a.JournalOf("one").Count(e => e.Type == JournalEventType.Added);

        item.DeliveryNumber = 7;
        Outlook.Move(item, "Project");
        Assert.Equal((0, 0), await RunAsync());
        Outlook.Copy(item, "Old", "E0c");
        Assert.Equal((0, 0), await RunAsync());
        Assert.Equal(1, Files());

        item.DeliveryNumber = 9;                                                // only the delete pass meets that
        _a.DeleteFromSource = true;
        Assert.Equal((0, 2), await RunAsync());
        Assert.Equal(1, Files());
    }

    /// <summary>A copy that was delivered to another address is not stored. The address is noted before the copy is deleted, also when only the delete pass reads it, and only once.</summary>
    [Theory]
    [InlineData(true, "one")]
    [InlineData(false, "one")]
    [InlineData(true, "one", "two")]
    public async Task The_address_of_a_copy_that_is_not_stored_is_noted_before_it_is_deleted(bool messageId, params string[] locations)
    {
        var item = (await ArchivedAsync(0, false, realFiles: true, messageId, locations)).FirstOrDefault() ?? Outlook.Add("Inbox", "E0", T0);
        (item.HasMessageId, item.DeliveryNumber, item.DeliveredTo) = (messageId, 1, "info@example.com");
        Assert.Equal((1, 0), await RunAsync());
        var copy = Outlook.Copy(item, "Project", "E0c");
        copy.DeliveredTo = "sales@example.com";
        for (var i = 0; i < 3; i++) Assert.Equal((0, 0), await RunAsync());
        List<string> Noted(string location) => _a.JournalOf(location).Where(e => e.Envelope?.DeliveredTo is not null).Select(e => e.Envelope!.FolderPath + " " + string.Join(',', e.Envelope.DeliveredTo!)).ToList();
        foreach (var location in locations) Assert.Equal(["Project sales@example.com"], Noted(location));

        copy.DeliveredTo = "office@example.com";                                // only the delete pass meets that
        _a.DeleteFromSource = true;
        Assert.Equal((0, 2), await RunAsync());
        foreach (var location in locations)
        {
            Assert.Equal(["Project sales@example.com", "Project office@example.com"], Noted(location));
            Assert.Equal(1, _a.JournalOf(location).Count(e => e.Type == JournalEventType.Added));
        }
    }

    /// <summary>One of two required locations is away: no email is read for nothing and none is deleted. What was noted in the meantime is in both of them afterwards.</summary>
    [Fact]
    public async Task Nothing_is_deleted_while_one_of_two_required_locations_is_away()
    {
        var items = await ArchivedAsync(3, false, "one", "two");
        items[0].Categorize("Customer");
        Outlook.Move(items[0], "Project");                                      // is read and noted by the archive pass
        items[1].Mark(2, "Follow up");                                          // only the delete pass meets this one
        _a.DeleteFromSource = true;
        var (path, away) = (_a.PathOf("two"), _a.PathOf("away"));
        Directory.Move(path, away);
        for (var run = 0; run < 2; run++) Assert.Equal(0, (await RunAsync(fails: true)).Deleted);
        Assert.Equal((1, 0), (_exports, Outlook.Deleted.Count));
        Assert.Equal("Project", Note("one").Envelope!.FolderPath);
        Assert.False(Directory.Exists(path));

        Directory.Move(away, path);
        Assert.Equal((0, 3), await RunAsync());
        foreach (var location in new[] { "one", "two" })
            Assert.Equal(["Inbox flagged ", "Project none Customer"], (await RebuiltAsync(location)).Order(StringComparer.Ordinal));
    }

    /// <summary>Every required location is asked by itself: one can lack a note that another one has.</summary>
    [Fact]
    public async Task The_store_of_the_agent_reads_the_journal_of_every_required_location()
    {
        await ArchivedAsync(1, false, "one", "two");
        await using (var store = RealBackend.CreateStore(_a.Settings))
        {
            var confirms = Assert.IsAssignableFrom<IConfirmsEvents>(store);
            Assert.Equal(2, (await confirms.ReadRequiredJournalsAsync(default)).Count);
            Assert.True(await confirms.AreEventsConfirmedAsync(default));
            var mail = _a.JournalOf("one")[0];
            await store.LocateAsync(mail.Sha256, mail.Envelope!, new MailMarks { Flag = MailMarks.Flagged }, default);
            Assert.False(await confirms.AreEventsConfirmedAsync(default));      // it is only on this PC
            await store.FlushAsync(default);
            Assert.True(await confirms.AreEventsConfirmedAsync(default));
            Assert.Equal((MailMarks.Flagged, MailMarks.Flagged), (Note("one").Marks!.Flag, Note("two").Marks!.Flag));
        }
        Directory.Move(_a.PathOf("two"), _a.PathOf("away"));
        await using (var store = RealBackend.CreateStore(_a.Settings))
            await Assert.ThrowsAnyAsync<IOException>(() => ((IConfirmsEvents)store).ReadRequiredJournalsAsync(default));
    }
}
