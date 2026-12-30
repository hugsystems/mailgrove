using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// An import from the queue that reads the PST through Outlook, in several parts (paused, stopped by an archive run, Outlook closed), with the
/// real worker, coordinator, runner and source. Exports are never byte-identical and the mails have no Message-ID, so only the cursor and the
/// source map know that a mail is archived: nothing may be lost, nothing archived twice.
/// </summary>
public sealed class OutlookImportQueueTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private const string ImportId = "imp";

    private readonly IDisposable _language = Loc.Scope("en");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutlook _outlook = new() { UniqueExports = true };
    private readonly InMemoryArchiveStore _store = new();
    private readonly InMemorySearchIndex _index = new();
    private readonly ImportQueueStore _queue;
    private readonly List<string> _exported = [];
    private AccountRunOptions _options = new() { CursorKey = "imp.pst-1-outlook", IgnoreRetention = true, AllowDelete = false };
    private Action<string>? _beforeExport, _beforeNext;
    private CancellationToken _part;

    public OutlookImportQueueTests()
    {
        _queue = new ImportQueueStore(_dir);
        _queue.Enqueue(ImportId, @"C:\mail\archive.pst", "archive.pst", null);
    }

    public void Dispose()
    {
        _outlook.Dispose();
        _language.Dispose();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class NoLock : IDisposable { public void Dispose() { } }

    /// <summary>One run of the worker, until nothing in the queue can run any more.</summary>
    private Task<ImportWorkerResult> WorkAsync()
    {
        var runner = new ArchiveRunner(_store, _index, new PlainTextMessageParser(), new DelegateMailSourceFactory(a =>
            new OutlookComMailSource(a, () => new HookedSession(new OutlookComSession(_outlook.Namespace))
            {
                BeforeExport = id => { _beforeExport?.Invoke(id); _exported.Add(id); },
                BeforeNext = folder => _beforeNext?.Invoke(folder),
            }, Path.Combine(_dir, "export"), () => false)), _dir);
        var coordinator = new RunCoordinator(new AppSettings { SharePath = "share" }, runner, new RunStatusStore(_dir), new RunHistory(_dir), () => true, () => new NoLock());
        var account = new AccountSettings { Id = ImportId, DisplayName = "archive.pst", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst" };
        var worker = new ImportQueueWorker(_queue, new FileImportYield(_dir), (_, progress, ct) =>
        {
            _part = ct;
            return coordinator.RunImportAsync(account, _options, ct, progress);
        }, options: new ImportWorkerOptions { Poll = TimeSpan.FromMilliseconds(10), LockRetry = TimeSpan.FromMilliseconds(10), ProgressInterval = TimeSpan.Zero });
        return worker.RunAsync(CancellationToken.None);
    }

    /// <summary>Pauses the import while this mail is exported, and lets the export go on only when the import was told to stop.</summary>
    private void PauseAt(string id) => _beforeExport = current =>
    {
        if (current != id) return;
        _beforeExport = null;
        Assert.True(_queue.Pause(ImportId));
        Assert.True(_part.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)));
    };

    private FakeOutlook.Item Add(string id, int day)
    {
        var item = _outlook.Add("F", id, T0.AddDays(day));
        item.HasMessageId = false;
        return item;
    }

    private int Copies(string id) => _store.Journal.Count(e => e.Type == JournalEventType.Added && e.Envelope?.SourceItemId == id);

    private void AssertEachOnce(params string[] ids) => Assert.Equal(ids.Select(id => (id, 1)), ids.Select(id => (id, Copies(id))));

    [Fact]
    public async Task A_paused_import_goes_on_where_it_stopped_and_archives_nothing_twice()
    {
        for (var i = 1; i <= 5; i++) Add("E" + i, i);
        PauseAt("E3");
        await WorkAsync();
        Assert.Equal(ImportQueueState.Paused, _queue.Read().Find(ImportId)!.State);

        _exported.Clear();
        Assert.True(_queue.Resume(ImportId));
        Assert.Equal(1, (await WorkAsync()).Completed);

        AssertEachOnce("E1", "E2", "E3", "E4", "E5");
        Assert.DoesNotContain("E1", _exported);                                // the first part is not read again
        Assert.DoesNotContain("E2", _exported);
        Assert.Equal(5, _index.Count);
    }

    /// <summary>Archive runs that come often leave the import only short parts. Every part must bring it forward, or it never ends.</summary>
    [Fact]
    public async Task Many_short_parts_bring_the_import_to_its_end()
    {
        for (var i = 1; i <= 6; i++) Add("E" + i, i);
        for (var part = 2; part <= 6; part++)
        {
            PauseAt("E" + part);
            await WorkAsync();
            Assert.Null(_beforeExport);                                        // this part came as far as the mail it was paused at
            Assert.True(_queue.Resume(ImportId));
        }
        await WorkAsync();

        AssertEachOnce("E1", "E2", "E3", "E4", "E5", "E6");
        Assert.Empty(_queue.Read().Entries);
    }

    /// <summary>A mail that cannot be exported keeps the cursor back for the whole run. The mails behind it are archived all the same.</summary>
    [Fact]
    public async Task A_mail_that_cannot_be_exported_does_not_double_the_mails_behind_it_after_a_pause()
    {
        Add("E1", 1);
        var bad = Add("BAD", 2);
        bad.Fail["SaveAs"] = FakeOutlook.Failed;
        for (var i = 3; i <= 5; i++) Add("E" + i, i);
        PauseAt("E5");
        await WorkAsync();

        bad.Fail.Clear();
        _queue.Resume(ImportId);
        await WorkAsync();

        AssertEachOnce("E1", "BAD", "E3", "E4", "E5");
    }

    [Fact]
    public async Task An_item_that_was_unreadable_in_the_first_part_is_archived_once_by_the_next_part()
    {
        Add("E1", 1);
        var x = Add("X", 2);
        x.Fail["*"] = FakeOutlook.Failed;
        Add("E3", 3);
        Add("E4", 4);
        PauseAt("E4");
        await WorkAsync();
        Assert.Equal(0, Copies("X"));

        x.Fail.Clear();
        _queue.Resume(ImportId);
        await WorkAsync();

        AssertEachOnce("E1", "X", "E3", "E4");
        var cursor = await new CursorStore(_dir).LoadAsync(_options.CursorKey!, default);
        Assert.DoesNotContain(OutlookArchive.Parse(cursor!).Keys, k => k.Contains(OutlookArchive.RetryKey));
    }

    [Fact]
    public async Task The_time_range_of_an_import_also_holds_for_items_that_are_read_again()
    {
        _options = _options with { CursorKey = "range", OnlyFrom = T0.AddDays(2), OnlyBefore = T0.AddDays(5) };
        var (outside, inside) = (Add("OUT", 1), Add("IN", 3));
        outside.Fail["*"] = inside.Fail["*"] = FakeOutlook.Failed;
        Add("E4", 4);
        PauseAt("E4");
        await WorkAsync();

        outside.Fail.Clear();
        inside.Fail.Clear();
        _queue.Resume(ImportId);
        await WorkAsync();

        AssertEachOnce("IN", "E4");
        Assert.Equal(0, Copies("OUT"));
    }

    /// <summary>The import did not reach the end of the file: it must stay in the queue with the reason, or the rest of the file is never imported.</summary>
    [Fact]
    public async Task An_import_that_Outlook_broke_off_stays_in_the_queue_and_a_resume_brings_the_rest()
    {
        for (var i = 1; i <= 4; i++) Add("E" + i, i);
        _beforeNext = _ => { if (_exported.Contains("E2")) throw new COMException("The RPC server is unavailable.", unchecked((int)0x800706BA)); };

        var broken = await WorkAsync();

        Assert.Equal((0, 1), (broken.Completed, broken.Parked));
        var left = Assert.Single(_queue.Read().Entries);
        Assert.Equal(ImportQueueState.Paused, left.State);
        Assert.False(string.IsNullOrWhiteSpace(left.Message));

        _beforeNext = null;
        _queue.Resume(ImportId);
        Assert.Equal(1, (await WorkAsync()).Completed);
        AssertEachOnce("E1", "E2", "E3", "E4");
    }

    /// <summary>
    /// Everything is read and the import is saving when it is told to stop (slow storage, and an archive run wants to go first). The part must
    /// still finish what it saves: the next one would not know the mails and archive them again.
    /// </summary>
    [Fact]
    public async Task An_import_that_is_stopped_while_it_saves_the_rest_archives_nothing_twice()
    {
        for (var i = 1; i <= 3; i++) Add("E" + i, i);
        _store.BeforeFlush = () =>
        {
            _store.BeforeFlush = null;
            Assert.True(_queue.Pause(ImportId));
            Assert.True(_part.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)));
        };
        await WorkAsync();
        Assert.True(_queue.Resume(ImportId));
        await WorkAsync();

        AssertEachOnce("E1", "E2", "E3");
        Assert.Empty(_queue.Read().Entries);
    }

    // ---- review of 1.3.0: the same file with and without a time range. Each range has a cursor and a source map of its own.

    private const string WholeKey = "imp.pst-1-outlook";

    /// <summary>Import options for the mails from day <paramref name="from"/> to day <paramref name="to"/> (as in <see cref="Add"/>).</summary>
    private void Range(int from, int to) => _options = _options with
    {
        CursorKey = $"{WholeKey}.r202301{from + 1:00}-202301{to + 1:00}", OnlyFrom = T0.AddDays(from).AddHours(-1), OnlyBefore = T0.AddDays(to).AddHours(1),
    };

    private void Whole() => _options = _options with { CursorKey = WholeKey, OnlyFrom = null, OnlyBefore = null };

    private async Task ImportAsync()
    {
        _queue.Enqueue(ImportId, @"C:\mail\archive.pst", "archive.pst", null);
        await WorkAsync();
        Assert.Empty(_queue.Read().Entries);
    }

    [Fact]
    public async Task Range_first_then_the_whole_file_archives_nothing_twice()
    {
        for (var i = 1; i <= 5; i++) Add("E" + i, i);
        Range(2, 4);
        await ImportAsync();
        Assert.Equal(["E2", "E3", "E4"], _exported.Order());
        _exported.Clear();

        Whole();
        await ImportAsync();

        AssertEachOnce("E1", "E2", "E3", "E4", "E5");
        Assert.Equal(["E1", "E5"], _exported.Order());                         // what is archived is not even exported
    }

    [Fact]
    public async Task Overlapping_ranges_and_the_whole_file_first_archive_nothing_twice()
    {
        for (var i = 1; i <= 6; i++) Add("E" + i, i);
        Range(1, 3);
        await ImportAsync();
        Range(2, 5);
        await ImportAsync();
        AssertEachOnce("E1", "E2", "E3", "E4", "E5");
        Assert.Equal(0, Copies("E6"));

        Whole();
        await ImportAsync();
        _exported.Clear();
        Range(3, 6);
        await ImportAsync();

        AssertEachOnce("E1", "E2", "E3", "E4", "E5", "E6");
        Assert.Empty(_exported);
    }

    /// <summary>The entry in the map of the other range is only a claim: when the archive does not hold the mail, it is imported.</summary>
    [Fact]
    public async Task A_mail_that_the_archive_lost_is_imported_again_although_another_range_knows_it()
    {
        for (var i = 1; i <= 3; i++) Add("E" + i, i);
        Range(1, 3);
        await ImportAsync();
        _store.LoseOnShare(_store.Journal.First(e => e.Envelope?.SourceItemId == "E2").Sha256);

        Whole();
        await ImportAsync();

        Assert.Equal((1, 2, 1), (Copies("E1"), Copies("E2"), Copies("E3")));
    }

    /// <summary>The review's M1: a paused import that is partly done gets another range. Nothing is missing, nothing is there twice.</summary>
    [Fact]
    public async Task A_partly_imported_entry_with_a_new_range_loses_and_doubles_nothing()
    {
        for (var i = 1; i <= 5; i++) Add("E" + i, i);
        Range(1, 4);
        PauseAt("E3");
        await WorkAsync();
        Assert.Equal(ImportQueueState.Paused, _queue.Read().Find(ImportId)!.State);

        Whole();
        _queue.Enqueue(ImportId, @"C:\mail\archive.pst", "archive.pst", null);
        Assert.True(_queue.Resume(ImportId));
        await WorkAsync();

        AssertEachOnce("E1", "E2", "E3", "E4", "E5");
    }

    /// <summary>A large file: the archive is asked for many mails at once, not once per mail.</summary>
    [Fact]
    public async Task The_archive_is_asked_in_batches_not_once_per_mail()
    {
        for (var i = 1; i <= 150; i++) _outlook.Add("F", $"E{i:0000}", T0.AddMinutes(i)).HasMessageId = false;
        _options = _options with { CursorKey = WholeKey + ".r20230101-20230102", OnlyFrom = T0, OnlyBefore = T0.AddDays(1) };
        await ImportAsync();
        var before = _store.VerifyCalls;
        _exported.Clear();

        Whole();
        await ImportAsync();

        Assert.Empty(_exported);
        Assert.InRange(_store.VerifyCalls - before, 1, 5);
        Assert.Equal(150, _store.Journal.Count(e => e.Type == JournalEventType.Added));
    }
}
