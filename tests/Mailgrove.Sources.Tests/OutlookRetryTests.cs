using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// The list of unreadable Outlook items, end to end through the real session code (StepOnce/Next, GetItemById) on a late-bound fake.
/// Rule: a remembered item leaves the list only when it is archived, provably gone, of a class that is not archived, or dropped by the limit with a notice.
/// </summary>
public sealed class OutlookRetryTests(ITestOutputHelper log) : IDisposable
{
    private const string Retry = "\u0002retry\u0002";
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutlook _outlook = new();
    private readonly IDisposable _language = Loc.Scope("en");
    private TimeSpan? _timeout;

    public void Dispose()
    {
        _outlook.Dispose();
        _language.Dispose();
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    private sealed record Run(List<string> Items, SourceCursor Cursor, IReadOnlyList<string> Notes, Exception? Error)
    {
        public Dictionary<string, long> State => JsonSerializer.Deserialize<Dictionary<string, long>>(Cursor.State)!;
        public bool Remembers(string id) => State.Keys.Any(k => k.EndsWith(Retry + id, StringComparison.Ordinal));
    }

    /// <summary>One nightly run: new source, new session, every handed-out item is exported (as the engine does).</summary>
    private async Task<Run> RunAsync(SourceCursor? cursor = null, SourceFilter? filter = null, bool open = true)
    {
        var account = new AccountSettings { Id = "ol", DisplayName = "Outlook", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst" };
        using var source = new OutlookComMailSource(account, () => new OutlookComSession(_outlook.Namespace, _timeout), _tmp, () => false);
        var items = new List<string>();
        Exception? error = null;
        try
        {
            await foreach (var m in source.EnumerateAsync(cursor, filter ?? new SourceFilter(), CancellationToken.None))
            {
                items.Add(m.Envelope.FolderPath + ":" + m.Envelope.SourceItemId);
                if (!open) continue;
                try { await (await m.OpenContent(CancellationToken.None)).DisposeAsync(); }
                catch (Exception ex) when (ex is not SourceUnavailableException) { /* the engine quarantines it and goes on */ }
            }
        }
        catch (Exception ex) { error = ex; }
        return new Run(items, source.CurrentCursor, source.Notes, error);
    }

    private FakeOutlook.Item[] ThreeMails()
    {
        FakeOutlook.Item[] items = [_outlook.Add("F", "E1", T0), _outlook.Add("F", "E2", T0.AddDays(1)), _outlook.Add("F", "E3", T0.AddDays(2))];
        return items;
    }

    /// <summary>E1 and E3 are archived, E2 is unreadable and on the list.</summary>
    private async Task<(FakeOutlook.Item E2, Run First)> WithRememberedE2Async()
    {
        var e2 = ThreeMails()[1];
        e2.Fail["*"] = FakeOutlook.Failed;
        var first = await RunAsync();
        Assert.Null(first.Error);
        Assert.Equal(["F:E1", "F:E3"], first.Items);
        Assert.True(first.Remembers("E2"));
        return (e2, first);
    }

    // ---- B1: a failed date read is not "no date" ------------------------------------------------------------

    [Fact]
    public async Task ComErrorOnBothDateReads_IsRemembered_AndArchivedOnceItReads()
    {
        var e2 = ThreeMails()[1];
        e2.Fail["ReceivedTime"] = FakeOutlook.Failed;
        e2.Fail["delivery"] = FakeOutlook.Failed;

        var first = await RunAsync();
        Assert.Equal(["F:E1", "F:E3"], first.Items);
        Assert.True(first.Remembers("E2"));
        Assert.Contains(first.Notes, n => n.Contains("F (1)"));

        var second = await RunAsync(first.Cursor);                       // still the same error: the retry must not forget it
        Assert.Empty(second.Items);
        Assert.True(second.Remembers("E2"));

        e2.Fail.Clear();
        var third = await RunAsync(second.Cursor);
        Assert.Equal(["F:E2"], third.Items);
        Assert.False(third.Remembers("E2"));
        Assert.Empty((await RunAsync(third.Cursor)).Items);
    }

    [Theory]
    [InlineData(false)]    // a ReportItem: no ReceivedTime member at all
    [InlineData(true)]     // ReceivedTime says 4501
    public async Task ItemsThatReallyHaveNoDate_AreArchivedOnce_WithTheSentDate_AndAreNeverCalledUnreadable(bool hasReceivedTime)
    {
        _outlook.Add("F", "E1", T0);
        var receipt = _outlook.Add("F", "R1", null);
        receipt.Class = 46;
        receipt.HasReceivedTime = hasReceivedTime;

        var first = await RunAsync();
        Assert.Equal(["F:E1", "F:R1"], first.Items);
        Assert.False(first.Remembers("R1"));
        Assert.Empty(first.Notes);
        Assert.Empty((await RunAsync(first.Cursor)).Items);
    }

    [Fact]
    public async Task ADoubtfulItem_IsTakenOffTheList_WhenTheUndatedPassArchivesIt()
    {
        _outlook.Add("F", "E1", T0);
        var doubtful = _outlook.Add("F", "R1", null);
        doubtful.Fail["ReceivedTime"] = FakeOutlook.Failed;                // not proof that there is no date

        var first = await RunAsync();
        Assert.Equal(["F:E1", "F:R1"], first.Items);
        Assert.False(first.Remembers("R1"));
        Assert.Empty(first.Notes);
        Assert.Empty((await RunAsync(first.Cursor)).Items);
    }

    [Fact]
    public async Task AnItemTheUndatedPassHasNotedAsArchived_IsTakenOffTheList_AndNotHandedOutAgain()
    {
        _outlook.Add("F", "E1", T0);
        _outlook.Add("F", "R1", null);
        var first = await RunAsync();
        var state = first.State;
        state["F" + Retry + "R1"] = 1_000_000;

        var second = await RunAsync(new SourceCursor("ol", JsonSerializer.Serialize(state)));
        Assert.Empty(second.Items);
        Assert.False(second.Remembers("R1"));
    }

    // ---- B2: an item that hangs ----------------------------------------------------------------------------

    [Fact]
    public async Task AHangingRememberedItem_DoesNotHoldUpNewMail_AndIsGivenUpAfterTheLimit()
    {
        var (_, run) = await WithRememberedE2Async();
        _outlook.Hangs.Add("E2");
        _timeout = TimeSpan.FromSeconds(1);
        _outlook.Add("G", "NEW", T0.AddDays(3));                           // in a folder after the one with the hanging item

        for (var attempt = 1; attempt <= OutlookComMailSource.MaxRetryAttempts; attempt++)
        {
            run = await RunAsync(run.Cursor);
            Assert.Equal(attempt == 1 ? ["G:NEW"] : [], run.Items);
            var ex = Assert.IsType<SourceUnavailableException>(run.Error);
            Assert.IsType<TimeoutException>(ex.InnerException);
            Assert.Contains("retry item by id", ex.Message);
            Assert.True(run.Remembers("E2"));
        }

        run = await RunAsync(run.Cursor);                                  // given up: the account runs through again
        Assert.Null(run.Error);
        Assert.True(run.Remembers("E2"));
        Assert.Contains(run.Notes, n => n.Contains(OutlookComMailSource.MaxRetryAttempts + " attempts"));
    }

    [Fact]
    public async Task ATimeoutOfAnyOutlookCall_IsSourceUnavailable_WithTheStep()
    {
        ThreeMails();
        _outlook.HangingFolder = "F";
        _timeout = TimeSpan.FromSeconds(1);

        var run = await RunAsync();

        var ex = Assert.IsType<SourceUnavailableException>(run.Error);
        Assert.Contains("next item in \"F\"", ex.Message);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task TheNewestItemRetried_IsHandedOutOnce_AndNotAgainByTheNextRuns()
    {
        _outlook.Add("F", "E1", T0);
        var e2 = _outlook.Add("F", "E2", T0.AddDays(1));
        e2.Fail["*"] = FakeOutlook.Failed;
        var first = await RunAsync();
        e2.Fail.Clear();
        // The item is still broken for the pass over the folder and reads by id only: the mark of the folder stays before it.
        var passes = 0;
        e2.Fail["Class"] = () => FakeOutlook.Failed();
        var second = await RunAsync(first.Cursor);
        Assert.Empty(second.Items);
        e2.Fail["Class"] = () => passes++ == 0 ? FakeOutlook.Failed() : null!;

        var third = await RunAsync(second.Cursor);
        Assert.Equal(["F:E2"], third.Items);
        e2.Fail.Clear();
        Assert.Empty((await RunAsync(third.Cursor)).Items);
        Assert.Equal(T0.UtcTicks, third.State["F"]);                       // the retry does not move the mark, it notes the item
        Assert.Equal(T0.AddDays(1).UtcTicks, third.State["F\u0002done\u0002E2"]);
        _outlook.Add("F", "E4", T0.AddDays(5));
        var fourth = await RunAsync(third.Cursor);
        Assert.Equal(["F:E4"], fourth.Items);
        Assert.DoesNotContain(fourth.State.Keys, k => k.Contains("\u0002done\u0002"));   // the mark is past it
    }

    [Fact]
    public async Task ARememberedItemWhoseExportFails_StaysOnTheList()
    {
        var (e2, run) = await WithRememberedE2Async();
        e2.Fail.Clear();
        e2.Fail["SaveAs"] = FakeOutlook.Failed;

        run = await RunAsync(run.Cursor);
        Assert.Equal(["F:E2"], run.Items);
        Assert.True(run.Remembers("E2"));

        e2.Fail.Clear();
        run = await RunAsync(run.Cursor);
        Assert.Equal(["F:E2"], run.Items);
        Assert.False(run.Remembers("E2"));
    }

    // ---- H1: read by a normal pass ----------------------------------------------------------------------------

    [Fact]
    public async Task ReadByTheNormalPass_TheEntryIsRemoved_AndTheItemIsNotHandedOutAgain()
    {
        _outlook.Add("F", "E1", T0);
        var e2 = _outlook.Add("F", "E2", T0.AddDays(1));                    // newer than the mark: the normal pass meets it again
        e2.Fail["*"] = FakeOutlook.Failed;
        var first = await RunAsync();
        Assert.True(first.Remembers("E2"));

        e2.Fail.Clear();
        var opened = 0;
        _outlook.OpenFails = _ => opened++ == 0 ? FakeOutlook.Failed() : null;   // a read by id would fail, the pass over the folder works
        var second = await RunAsync(first.Cursor, open: false);
        Assert.Equal(["F:E2"], second.Items);
        Assert.False(second.Remembers("E2"));

        _outlook.OpenFails = null;
        Assert.Empty((await RunAsync(second.Cursor)).Items);
    }

    // ---- H2: size and time ----------------------------------------------------------------------------------------

    [Fact]
    public async Task ALongList_StaysFastAndSmall_AndEveryReasonIsStoredOnce()
    {
        var fake = new FakeOutlookSession();
        for (var f = 0; f < 10; f++)
        {
            var folder = "Inbox/Projects/Folder" + f;
            fake.Folders[folder] = [];
            for (var i = 0; i < OutlookComMailSource.MaxRetriesPerFolder; i++)
            {
                var id = $"{f:X4}{i:X8}".PadLeft(140, '0');
                fake.Folders[folder].Add(new(id, "S", "alex.meyer@example.com", [], [], T0.AddSeconds(i), false, 1, null));
                fake.Unreadable.Add(id);
            }
            fake.Folders[folder].Add(new("OK" + f, "S", "alex.meyer@example.com", [], [], T0.AddDays(1), false, 1, null));
        }
        var account = new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\a.pst" };
        using var first = new OutlookComMailSource(account, () => fake, _tmp);
        await first.EnvelopesAsync(null);
        var cursor = first.CurrentCursor;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cursor.State, "0x80004005"));
        Assert.True(JsonSerializer.Serialize(cursor).Length < 15_000_000, "cursor size " + cursor.State.Length);

        for (var i = 1; i <= 1000; i++) fake.Folders["Inbox/Projects/Folder0"].Add(new("N" + i, "S", "alex.meyer@example.com", [], [], T0.AddDays(2).AddMinutes(i), false, 1, null));
        // All entries are given up, so they are only carried along: the time is that of the new mails, not of 50,000 exceptions of the fake.
        var state = JsonSerializer.Deserialize<Dictionary<string, long>>(cursor.State)!;
        foreach (var key in state.Keys.Where(k => k.Contains("retry", StringComparison.Ordinal)).ToList()) state[key] += OutlookComMailSource.MaxRetryAttempts;
        cursor = cursor with { State = JsonSerializer.Serialize(state) };
        using var second = new OutlookComMailSource(account, () => fake, _tmp);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var items = await second.EnvelopesAsync(cursor);
        log.WriteLine($"{watch.ElapsedMilliseconds} ms, {JsonSerializer.Serialize(second.CurrentCursor).Length / 1048576.0:F1} MB");
        Assert.Equal(1000, items.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "took " + watch.Elapsed);
    }

    /// <summary>50,000 items the retry archived in folders without a mark: the next runs skip them by id, and dropping them stays cheap.</summary>
    [Fact]
    public async Task ManyDoneItems_StayFast_AndGoWhenTheMarkIsPastThem()
    {
        var fake = new FakeOutlookSession();
        for (var f = 0; f < 10; f++)
        {
            fake.Folders["Folder" + f] = [];
            for (var i = 0; i < OutlookComMailSource.MaxRetriesPerFolder; i++)
            {
                var id = $"{f:X4}{i:X8}".PadLeft(140, '0');
                fake.Folders["Folder" + f].Add(new(id, "S", "alex.meyer@example.com", [], [], T0.AddSeconds(i), false, 1, null));
                fake.Unreadable.Add(id);
            }
        }
        var ids = fake.Folders.SelectMany(f => f.Value.Select(i => (i.EntryId, Path: f.Key, Item: i))).ToDictionary(i => i.EntryId);
        fake.FindById = id => new OutlookRetriedItem(ids[id].Item, "FID:" + ids[id].Path, ids[id].Path);
        var account = new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\a.pst" };
        using var first = new OutlookComMailSource(account, () => fake, _tmp);
        Assert.Empty(await first.EnvelopesAsync(null));
        fake.StillUnreadableInThePass = true;
        using var second = new OutlookComMailSource(account, () => fake, _tmp);
        Assert.Equal(50_000, (await second.EnvelopesAsync(first.CurrentCursor)).Count);
        Assert.Equal(50_000, JsonSerializer.Deserialize<Dictionary<string, long>>(second.CurrentCursor.State)!.Keys.Count(k => k.Contains("\u0002done\u0002")));

        fake.Unreadable.Clear();
        for (var i = 1; i <= 1000; i++) fake.Folders["Folder0"].Add(new("N" + i, "S", "alex.meyer@example.com", [], [], T0.AddMinutes(i), false, 1, null));
        using var third = new OutlookComMailSource(account, () => fake, _tmp);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var items = await third.EnvelopesAsync(second.CurrentCursor);
        log.WriteLine($"{watch.ElapsedMilliseconds} ms, {JsonSerializer.Serialize(third.CurrentCursor).Length / 1048576.0:F1} MB");
        Assert.Equal(1000, items.Count);
        Assert.Equal(45_000, JsonSerializer.Deserialize<Dictionary<string, long>>(third.CurrentCursor.State)!.Keys.Count(k => k.Contains("\u0002done\u0002")));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "took " + watch.Elapsed);
    }

    /// <summary>1.2.5 keeps the keys it does not know and moves the mark: what the mark is past is dropped when the cursor is loaded again.</summary>
    [Fact]
    public async Task DoneItemsOfACursorThat125MovedOn_AreDropped()
    {
        _outlook.Add("F", "E1", T0);
        var state = new Dictionary<string, long>
        {
            ["F"] = T0.AddDays(1).UtcTicks,
            ["F\u0002done\u0002OLD"] = T0.UtcTicks,
            ["F\u0002done\u0002TIE"] = T0.AddDays(1).UtcTicks,
            ["F\u0002done\u0002AHEAD"] = T0.AddDays(2).UtcTicks,
        };
        var run = await RunAsync(new SourceCursor("ol", JsonSerializer.Serialize(state)));
        Assert.Null(run.Error);
        Assert.Equal(["F", "F\u0001TIE", "F\u0002done\u0002AHEAD"], run.State.Keys.Order(StringComparer.Ordinal));
    }

    // ---- M5: gone, moved, excluded ---------------------------------------------------------------------------------

    [Fact]
    public async Task ADeletedItem_IsReportedOnce_AndTakenOffTheList()
    {
        var (e2, run) = await WithRememberedE2Async();
        _outlook.Remove(e2);

        run = await RunAsync(run.Cursor);
        Assert.Null(run.Error);
        Assert.False(run.Remembers("E2"));
        var note = Assert.Single(run.Notes);
        Assert.Contains("F (1)", note);
        Assert.Contains("moved", note);                                     // a move that gave it a new id looks the same: said, not hidden

        Assert.Empty((await RunAsync(run.Cursor)).Notes);
    }

    [Theory]
    [InlineData(false)]    // a general COM error
    [InlineData(true)]     // "not found", but the store itself does not answer
    public async Task AGeneralErrorOrAnUnreachableStore_IsNoProofThatTheItemIsGone(bool storeUnreachable)
    {
        var (e2, run) = await WithRememberedE2Async();
        e2.Fail.Clear();
        _outlook.OpenFails = _ => storeUnreachable ? FakeOutlook.NotFound() : FakeOutlook.Failed();
        _outlook.StoreUnreachable = storeUnreachable;
        _outlook.Opened.Clear();

        run = await RunAsync(run.Cursor);
        Assert.True(run.Remembers("E2"));

        _outlook.OpenFails = null;
        _outlook.StoreUnreachable = false;
        Assert.Equal(["F:E2"], (await RunAsync(run.Cursor)).Items);
    }

    [Theory]
    [InlineData(-1)]    // older than the mark of the other folder: only the retry reads it
    [InlineData(1)]     // newer: the normal pass of the other folder reads it as well
    public async Task MovedWithTheSameId_IsArchivedOnce_UnderTheFolderItIsInNow(int daysAroundTheMarkOfG)
    {
        _outlook.Add("G", "G1", T0.AddDays(1 - daysAroundTheMarkOfG));
        var (e2, run) = await WithRememberedE2InFAsync();
        _outlook.Move(e2, "G");
        e2.Fail.Clear();

        run = await RunAsync(run.Cursor);
        Assert.Equal(["G:E2"], run.Items);
        Assert.False(run.Remembers("E2"));
        Assert.Empty((await RunAsync(run.Cursor)).Items);
    }

    private async Task<(FakeOutlook.Item E2, Run First)> WithRememberedE2InFAsync()
    {
        var e2 = ThreeMails()[1];
        e2.Fail["*"] = FakeOutlook.Failed;
        var first = await RunAsync();
        Assert.True(first.Remembers("E2"));
        return (e2, first);
    }

    [Theory]
    [InlineData("Private/Letters")]
    [InlineData("Deleted Items")]
    public async Task MovedToAnExcludedFolderOrToTheTrash_IsNotArchived_ButStaysOnTheList(string target)
    {
        _outlook.TrashPath = "Deleted Items";
        _ = _outlook["Deleted Items"];
        var (e2, run) = await WithRememberedE2InFAsync();
        _outlook.Move(e2, target);
        e2.Fail.Clear();
        var filter = new SourceFilter { ExcludedFolders = ["Private"] };

        run = await RunAsync(run.Cursor, filter);
        Assert.Null(run.Error);
        Assert.Empty(run.Items);
        Assert.True(run.Remembers("E2"));

        _outlook.Move(e2, "F");
        Assert.Equal(["F:E2"], (await RunAsync(run.Cursor, filter)).Items);
    }

    [Fact]
    public async Task ARememberedItemThatTurnsOutToBeAnAppointment_IsTakenOffTheList()
    {
        var (e2, run) = await WithRememberedE2Async();
        e2.Fail.Clear();
        e2.Class = 26;
        run = await RunAsync(run.Cursor);
        Assert.Empty(run.Items);
        Assert.False(run.Remembers("E2"));
    }

    [Fact]
    public async Task AbortedWhileTheItemIsHandedOut_TheCursorStillRemembersIt()
    {
        var (e2, run) = await WithRememberedE2Async();
        e2.Fail.Clear();
        var account = new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst" };
        using var source = new OutlookComMailSource(account, () => new OutlookComSession(_outlook.Namespace), _tmp);
        await foreach (var m in source.EnumerateAsync(run.Cursor, new SourceFilter(), CancellationToken.None))
        {
            Assert.Equal("E2", m.Envelope.SourceItemId);
            break;
        }
        Assert.Contains(JsonSerializer.Deserialize<Dictionary<string, long>>(source.CurrentCursor.State)!.Keys, k => k.EndsWith(Retry + "E2"));
    }

    /// <summary>1.2.5 reads the cursor as a flat map of numbers and only looks at "folder", "folder\u0001id" and "folder\u0002undated\u0002id".</summary>
    [Fact]
    public async Task TheCursorKeepsTheShapeThat125Reads()
    {
        var (_, run) = await WithRememberedE2Async();
        var state = run.State;                                              // a flat map { string: number }, or this throws
        Assert.Equal(T0.AddDays(2).UtcTicks, state["F"]);
        Assert.Equal(T0.AddDays(2).UtcTicks, state["F\u0001E3"]);
        Assert.Equal(["F", "F\u0001E3"], state.Keys.Where(k => !k.Contains('\u0002')).Order(StringComparer.Ordinal));
    }
}
