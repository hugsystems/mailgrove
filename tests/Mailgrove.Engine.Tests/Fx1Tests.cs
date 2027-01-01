using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Package FX1: review findings H1, M1, M3, M5 on the engine level.</summary>
public class Fx1EngineTests
{
    private static DateTimeOffset Ago(Fixture f, int days) => f.Clock.GetUtcNow().AddDays(-days);

    // ------------------------------------------------------------------ H1 (fake store)

    [Fact]
    public async Task H1_ShareLostDuringDeletePass_NothingMoreIsDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)), Item("3", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        // The share answers the first batch and is gone for the second one (the flush in between is a no-op).
        f.Store.OnVerifyDurable = call => { if (call == 2) f.Store.ShareUnreachableForVerify = true; };
        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 1 }).RunAsync([account]);

        Assert.Equal(["1"], src.Deleted);
        Assert.Equal(1, report.Summary.Deleted);
        Assert.Equal(3, f.Store.VerifyCalls);                    // the third one is asked for as well: it could be only the second one that is not confirmed
        Assert.Contains(report.Summary.Errors, e => e.Contains("storage locations", StringComparison.Ordinal));
    }

    /// <summary>Nothing at all is confirmed for minutes: the pass stops, and does not wait for every batch. One that is confirmed in between starts the time again.</summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 5)]
    public async Task H1_AShareThatConfirmsNothingForMinutes_EndsTheDeletePass(bool secondIsConfirmed, int calls)
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Enumerable.Range(1, 20).Select(i => Item(i.ToString("00"), date: Ago(f, 10))).ToArray());
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        f.Store.OnVerifyDurable = call =>
        {
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            f.Store.ShareUnreachableForVerify = !(secondIsConfirmed && call == 2);
        };
        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 1 }).RunAsync([account]);

        Assert.Equal(calls, f.Store.VerifyCalls);
        Assert.Equal(secondIsConfirmed ? 1 : 0, src.Deleted.Count);
        Assert.True(report.Accounts.Single().DeletePassFailed);
    }

    /// <summary>Without reading again (IMAP): the emails that a location does not confirm stay, and the batches behind them are deleted.</summary>
    [Fact]
    public async Task H1_MailsThatAreNotConfirmed_DoNotStopTheBatchesBehindThem()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Enumerable.Range(1, 9).Select(i => Item(i.ToString("00"), date: Ago(f, 10))).ToArray());
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));
        string[] held = ["01", "02", "05"];
        f.Store.NeverConfirms.UnionWith(f.Store.Journal.Where(e => held.Contains(e.Envelope?.SourceItemId)).Select(e => e.Sha256));

        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 2 }).RunAsync([account]);

        Assert.Equal(["03", "04", "06", "07", "08", "09"], src.Deleted.Order().ToArray());
        Assert.Contains(report.Summary.Errors, e => e.Contains("not confirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task H1_VerifyDurable_IsCalledBeforeEveryDeleteBatch()
    {
        using var f = new Fixture();
        f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)), Item("3", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        await f.Runner(new RunnerOptions { DeleteBatchSize = 2 }).RunAsync([account]);

        Assert.Equal(2, f.Store.VerifyCalls);
    }

    [Fact]
    public async Task H1_PackLostOnShare_MailsAreNotDeleted_WarningIsReported_AndTheyAreArchivedAgainNextRun()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        var opensAfterArchive = src.OpenedIds.Count;
        f.Clock.Advance(TimeSpan.FromDays(400));
        foreach (var e in f.Store.Journal) f.Store.LoseOnShare(e.Sha256);

        var second = await f.Runner().RunAsync([account]);

        Assert.Empty(src.Deleted);
        Assert.Equal(0, second.Summary.Deleted);
        Assert.Contains(second.Summary.Errors, e => e.Contains("not confirmed in the storage locations", StringComparison.Ordinal));
        Assert.Equal(opensAfterArchive, src.OpenedIds.Count);    // not re-read in the same pass

        var third = await f.Runner().RunAsync([account]);

        Assert.Equal(2, third.Summary.Added);                    // stored again from the source
        Assert.Equal(2, third.Summary.Deleted);                  // and only now deleted
        Assert.Equal(["1", "2"], src.Deleted.Order().ToArray());
    }

    // ------------------------------------------------------------------ H1 / M1 (real store)

    private sealed class RealStoreRig : IDisposable
    {
        public TempDir Dir { get; } = new();
        public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        public string Share => Dir.Combine("share");
        public string Local => Dir.Combine("local");
        public InMemorySearchIndex Index { get; } = new();
        public Dictionary<string, FakeMailSource> Sources { get; } = new();

        public RealStoreRig() => Directory.CreateDirectory(Share);

        public async Task<RunReport> RunAsync(AccountSettings account, RunnerOptions? options = null)
        {
            // A new store per run, like a new agent process.
            await using var store = RealBackend.CreateStore(new AppSettings { SharePath = Share, LocalDataDir = Local });
            var runner = new ArchiveRunner(store, Index, new PlainTextMessageParser(),
                new DelegateMailSourceFactory(a => Sources[a.Id]), Local, options, Clock);
            return await runner.RunAsync([account]);
        }

        public void Dispose() => Dir.Dispose();
    }

    [Fact]
    public async Task H1_RealStore_ShareReplacedByEmptyFolder_NothingIsDeleted_ThenArchivedAgainAndDeleted()
    {
        using var rig = new RealStoreRig();
        var src = new FakeDeletableSource("a", [Item("1", date: rig.Clock.GetUtcNow().AddDays(-10)), Item("2", date: rig.Clock.GetUtcNow().AddDays(-10))]);
        rig.Sources["a"] = src;
        var account = Account("a", DeleteAfter(365));
        var archived = await rig.RunAsync(account);
        Assert.Equal(2, archived.Summary.Added);

        Directory.Delete(rig.Share, true);                       // same path, empty folder
        Directory.CreateDirectory(rig.Share);
        rig.Clock.Advance(TimeSpan.FromDays(400));

        var afterReset = await rig.RunAsync(account);
        Assert.Empty(src.Deleted);
        Assert.Equal(0, afterReset.Summary.Deleted);
        Assert.Contains(afterReset.Summary.Errors, e => e.Contains("not confirmed in the storage locations", StringComparison.Ordinal));
        Assert.Equal(2, afterReset.Summary.Added);              // the run that notices the loss archives the mails again from the source at once

        var healed = await rig.RunAsync(account);               // and only a later one deletes them
        Assert.Equal(0, healed.Summary.Added);
        Assert.Equal(2, healed.Summary.Deleted);
        Assert.True(File.Exists(Path.Combine(rig.Share, "format.json")));
    }

    [Fact]
    public async Task H1_RealStore_PackDeletedOnShare_NothingIsDeleted()
    {
        using var rig = new RealStoreRig();
        var src = new FakeDeletableSource("a", [Item("1", date: rig.Clock.GetUtcNow().AddDays(-10))]);
        rig.Sources["a"] = src;
        var account = Account("a", DeleteAfter(365));
        await rig.RunAsync(account);
        foreach (var pack in Directory.GetFiles(Path.Combine(rig.Share, "packs"), "*.zip", SearchOption.AllDirectories)) File.Delete(pack);
        rig.Clock.Advance(TimeSpan.FromDays(400));

        var report = await rig.RunAsync(account);

        Assert.Empty(src.Deleted);
        Assert.Contains(report.Summary.Errors, e => e.Contains("not confirmed in the storage locations", StringComparison.Ordinal));
    }

    [Fact]
    public async Task H1_RealStore_JournalDeletedOnShare_NothingIsDeleted()
    {
        using var rig = new RealStoreRig();
        var src = new FakeDeletableSource("a", [Item("1", date: rig.Clock.GetUtcNow().AddDays(-10))]);
        rig.Sources["a"] = src;
        var account = Account("a", DeleteAfter(365));
        await rig.RunAsync(account);
        foreach (var j in Directory.GetFiles(Path.Combine(rig.Share, "journal"), "*.jsonl", SearchOption.AllDirectories)) File.Delete(j);
        rig.Clock.Advance(TimeSpan.FromDays(400));

        await rig.RunAsync(account);

        Assert.Empty(src.Deleted);
    }

    // ------------------------------------------------------------------ M1

    [Fact]
    public async Task M1_SourceMap_IsBoundToTheArchive_ForeignArchiveMeansReArchive_AndNoDeleteInThatRun()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)));
        var plain = Account("a");
        await f.Runner().RunAsync([plain]);
        Assert.Equal(2, f.Store.BlobCount);

        f.Store.ReplaceShare();                                   // new archive id, nothing durable any more
        var again = await f.Runner().RunAsync([plain]);

        Assert.Equal(2, again.Summary.Added);                     // known to the old map, archived again
        Assert.Equal(4, src.OpenedIds.Count);
        using (var map = new SourceMap(f.Dir.Path, "a"))
            Assert.Equal(f.Store.ArchiveId, map.ArchiveId);

        // Deleting is switched on and the archive is replaced once more: that run re-archives but deletes nothing yet.
        f.Clock.Advance(TimeSpan.FromDays(400));
        f.Store.ReplaceShare();
        var del = Account("a", DeleteAfter(365));
        var guarded = await f.Runner().RunAsync([del]);
        Assert.Equal(2, guarded.Summary.Added);
        Assert.Equal(0, guarded.Summary.Deleted);
        Assert.Empty(src.Deleted);

        var next = await f.Runner().RunAsync([del]);
        Assert.Equal(2, next.Summary.Deleted);
    }

    [Fact]
    public async Task M1_SameArchive_MapIsKept_NothingIsArchivedTwice()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 10)));
        await f.Runner().RunAsync([Account("a")]);
        var again = await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(0, again.Summary.Added);
        Assert.Single(src.OpenedIds);
    }

    [Fact]
    public async Task M1_LegacyMapWithoutArchiveId_IsAdoptedNotDiscarded()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        await new CursorStore(f.Dir.Path).SaveAsync("a", new SourceCursor("a", "1"), default);
        using (var map = new SourceMap(f.Dir.Path, "a"))
            await map.SetBatchAsync([new SourceMapRecord("Inbox", "1", new string('a', 64), Ago(f, 900))], default);

        await f.Runner().RunAsync([Account("a")]);

        using var after = new SourceMap(f.Dir.Path, "a");
        Assert.Equal(f.Store.ArchiveId, after.ArchiveId);
        Assert.NotNull(await after.TryGetAsync("Inbox", "1", default));
        Assert.Empty(src.OpenedIds);
    }

    [Fact]
    public async Task M1_SourceMap_ArchiveIdRemoveAndForget()
    {
        using var dir = new TempDir();
        using (var map = new SourceMap(dir.Path, "acc"))
        {
            Assert.Null(map.ArchiveId);
            await map.SetArchiveIdAsync("arch-1", default);
            await map.SetBatchAsync([new SourceMapRecord("Inbox", "1", "x", null), new SourceMapRecord("Inbox", "2", "y", null)], default);
            await map.RemoveAsync("Inbox", "1", default);
            Assert.Null(await map.TryGetAsync("Inbox", "1", default));
            Assert.NotNull(await map.TryGetAsync("Inbox", "2", default));
        }
        using (var map = new SourceMap(dir.Path, "acc"))
        {
            Assert.Equal("arch-1", map.ArchiveId);
            await map.ForgetAsync(["y"], null, default);
            Assert.Null(await map.TryGetAsync("Inbox", "2", default));
            Assert.Null(map.ArchiveId);
        }
    }

    // ------------------------------------------------------------------ N3

    [Fact]
    public async Task N3_OneTimePstImport_IsNeverDeletedFrom_EvenWithDeletionSwitchedOn()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        var account = Account("a", DeleteAfter(365)) with { Kind = SourceKind.PstFile, OneTimeImport = true };   // B1: a PST archived continuously is deleted from like any account

        var report = await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(10));
        await f.Runner().RunAsync([account]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Empty(src.Deleted);
        Assert.Equal(0, src.DeleteCalls);
        Assert.Empty(report.Summary.Errors);
    }

    // ------------------------------------------------------------------ N5

    private static RunHistoryEntry Entry(int i) => new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i),
        new DateTimeOffset(2026, 1, 1, 0, 1, 0, TimeSpan.Zero).AddMinutes(i), RunState.Succeeded, i, 0, 0, 0, [], false);

    [Fact]
    public async Task N5_ReadLast_OfABigHistory_ReadsOnlyTheEndOfTheFile()
    {
        using var dir = new TempDir();
        var path = dir.Combine("runs.jsonl");
        var history = new RunHistory(dir.Path);
        // ~60 MB of history: the padding makes every line long
        var pad = new string('x', 800);
        await using (var w = new StreamWriter(path))
            for (var i = 0; i < 75_000; i++)
                await w.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(Entry(i) with { Errors = [pad] }, SettingsService.CompactJsonOptions));

        var last = history.ReadLast(3);

        Assert.Equal([74_997, 74_998, 74_999], last.Select(e => e.Added).ToArray());
        Assert.True(history.LastReadBytes < 1_000_000, $"read {history.LastReadBytes} bytes of {new FileInfo(path).Length}");
        Assert.Equal(74_999, (await history.ReadLastAsync(1))[0].Added);
    }

    [Fact]
    public async Task N5_ReadLast_SmallAndOddFiles()
    {
        using var dir = new TempDir();
        var history = new RunHistory(dir.Path);
        Assert.Empty(history.ReadLast(5));                                   // no file

        for (var i = 0; i < 4; i++) await history.AppendAsync(Entry(i));
        Assert.Equal([0, 1, 2, 3], history.ReadLast(10).Select(e => e.Added).ToArray());   // fewer lines than asked
        Assert.Equal([2, 3], history.ReadLast(2).Select(e => e.Added).ToArray());
        Assert.Empty(history.ReadLast(0));

        // torn last line (crash while appending) is skipped, the lines before it still count
        await File.AppendAllTextAsync(dir.Combine("runs.jsonl"), "{\"started\":\"2026-");
        Assert.Equal([2, 3], history.ReadLast(2).Select(e => e.Added).ToArray());
    }

    // ------------------------------------------------------------------ N4 / N6

    private sealed class NotingSource(string id, IEnumerable<FakeItem> items, params string[] notes) : FakeMailSource(id, items), ISourceNotes
    {
        public IReadOnlyList<string> Notes => notes;
    }

    private sealed class ListLog : ILog
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) { }
    }

    [Fact]
    public async Task N4_SourceNotes_AreReportedAsNotices_AndDoNotMakeTheRunFail()
    {
        using var f = new Fixture();
        f.Sources["a"] = new NotingSource("a", [Item("1")], "3 Outlook-Element(e) ohne gültiges Empfangsdatum wurden nicht archiviert");   // L10N-DATA
        var status = new RunStatusStore(f.Dir.Path);
        var coordinator = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [Account("a")] },
            f.Runner(), status, new RunHistory(f.Dir.Path), () => true, () => new NoLock(), f.Clock);

        var result = await coordinator.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Equal(RunState.Succeeded, status.Read()!.State);
        var notice = Assert.Single(status.Read()!.Errors);
        Assert.Contains("Notice: 3 Outlook-Element(e) ohne gültiges Empfangsdatum", notice);   // L10N-DATA
        Assert.True(RunNotice.IsNotice(notice));
    }

    private sealed class NoLock : IDisposable { public void Dispose() { } }

    [Fact]
    public async Task N6_ImapWithoutSsl_IsWarnedAboutInTheRunLog()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var log = new ListLog();
        var runner = new ArchiveRunner(f.Store, f.Index, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path, null, f.Clock, log);

        await runner.RunAsync([Account("a") with { ImapSsl = false }]);
        Assert.Contains(log.Warnings, w => w.Contains("unencrypted", StringComparison.Ordinal) && w.Contains("'a'", StringComparison.Ordinal));

        log.Warnings.Clear();
        await runner.RunAsync([Account("a") with { ImapSsl = true }]);
        Assert.DoesNotContain(log.Warnings, w => w.Contains("unencrypted", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ M3

    private sealed class RecordingIndex(ISearchIndex inner, Func<int> flushCount) : ISearchIndex
    {
        public List<(int Size, int StoreFlushes)> Batches { get; } = [];
        public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct)
        {
            Batches.Add((docs.Count, flushCount()));
            return inner.AddAsync(docs, ct);
        }
        public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => inner.AddLocationAsync(sha256, envelope, ct);
        public Task RemoveAsync(string sha256, CancellationToken ct) => inner.RemoveAsync(sha256, ct);
        public Task<bool> ContainsAsync(string sha256, CancellationToken ct) => inner.ContainsAsync(sha256, ct);
        public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct) => inner.SearchAsync(query, ct);
        public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct) => inner.GetFolderTreeAsync(ct);
        public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct) => inner.GetAsync(sha256, ct);
        public Task ClearAsync(CancellationToken ct) => inner.ClearAsync(ct);
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task M3_IndexDocuments_AreWrittenInBatchesBeforeTheStoreFlush()
    {
        using var f = new Fixture();
        f.Add("a", Enumerable.Range(1, 10).Select(i => Item(i.ToString())).ToArray());
        var index = new RecordingIndex(f.Index, () => f.Store.FlushCount);
        var runner = new ArchiveRunner(f.Store, index, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path,
            new RunnerOptions { MaxPendingIndexDocuments = 3, FlushEveryBytes = long.MaxValue, FlushEveryInterval = TimeSpan.FromDays(30) }, f.Clock);

        var report = await runner.RunAsync([Account("a")]);

        Assert.Equal(10, report.Summary.Added);
        Assert.Equal(10, f.Index.Count);
        Assert.Equal([3, 3, 3, 1], index.Batches.Select(b => b.Size).ToArray());
        Assert.Equal(0, index.Batches[0].StoreFlushes);           // the first batches left memory before any store flush
        Assert.Equal(0, index.Batches[2].StoreFlushes);
    }

    [Fact]
    public async Task M3_IndexDocuments_AreAlsoWrittenWhenTheTextBudgetIsReached()
    {
        using var f = new Fixture();
        f.Add("a", Enumerable.Range(1, 6).Select(i => Item(i.ToString(), body: new string('x', 100))).ToArray());
        var index = new RecordingIndex(f.Index, () => f.Store.FlushCount);
        var runner = new ArchiveRunner(f.Store, index, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path,
            new RunnerOptions { MaxPendingIndexTextChars = 150, FlushEveryBytes = long.MaxValue, FlushEveryInterval = TimeSpan.FromDays(30) }, f.Clock);

        await runner.RunAsync([Account("a")]);

        Assert.Equal(6, f.Index.Count);
        Assert.Equal([2, 2, 2], index.Batches.Select(b => b.Size).ToArray());
    }

    [Fact]
    public async Task M3_DefaultLimits_AreSmallerThanAPack()
    {
        var o = new RunnerOptions();
        Assert.Equal(2000, o.MaxPendingIndexDocuments);
        Assert.True(o.MaxPendingIndexTextChars <= 32_000_000);
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------ M5

    private static MessageEnvelope Env(string folder, string id) => new()
    {
        AccountId = "a", FolderPath = folder, Source = SourceKind.Imap, SourceItemId = id, Format = MessageFormat.Eml,
        Subject = "revived", From = "x@example.test",
    };

    [Fact]
    public async Task M5_TombstoneThenSeenAgain_LiveIndexAndRebuiltIndexAreIdentical()
    {
        using var f = new Fixture();
        var src = f.Add("a");
        src.Items.Add(new FakeItem("1", "Inbox", Ago(f, 10), "revived", "same bytes"));
        var account = Account("a");
        await f.Runner().RunAsync([account]);
        var sha = Assert.Single(f.Index.AllHashes);

        // The user removes the message from the archive: tombstone in the journal, removed from the index.
        await f.Store.TombstoneAsync(sha, "user", default);
        await f.Index.RemoveAsync(sha, default);
        Assert.Empty(f.Index.AllHashes);

        // The same bytes show up again in another folder (live run).
        src.Items.Add(new FakeItem("2", "Archive", Ago(f, 10), "revived", "same bytes"));
        await f.Runner().RunAsync([account]);

        var liveHashes = f.Index.AllHashes.Order().ToArray();
        var liveLocations = f.Index.LocationsOf(sha).Select(l => l.FolderPath).Order().ToArray();
        Assert.Equal([sha], liveHashes);                           // revived
        Assert.Equal(["Archive"], liveLocations);                  // only the location seen after the tombstone

        var rebuilt = new InMemorySearchIndex();
        await new IndexRebuilder(f.Store, rebuilt, f.Parser).RebuildAsync(null, default);

        Assert.Equal(liveHashes, rebuilt.AllHashes.Order().ToArray());
        Assert.Equal(liveLocations, rebuilt.LocationsOf(sha).Select(l => l.FolderPath).Order().ToArray());
    }

    [Fact]
    public async Task M5_TombstoneWithoutLaterEvent_StaysRemoved_InLiveAndRebuild()
    {
        using var f = new Fixture();
        f.Add("a", Item("1", date: Ago(f, 10)));
        await f.Runner().RunAsync([Account("a")]);
        var sha = Assert.Single(f.Index.AllHashes);
        await f.Store.TombstoneAsync(sha, "user", default);

        var rebuilt = new InMemorySearchIndex();
        await new IndexRebuilder(f.Store, rebuilt, f.Parser).RebuildAsync(null, default);

        Assert.Empty(rebuilt.AllHashes);
    }

    [Fact]
    public async Task M5_AddedAfterTombstone_RevivesInRebuild()
    {
        using var f = new Fixture();
        var m = await f.Store.PutAsync(Env("Inbox", "1"), new MemoryStream(Encoding.UTF8.GetBytes("Subject: revived\r\n\r\nb")), default);
        await f.Store.FlushAsync(default);
        await f.Store.TombstoneAsync(m.Sha256, "user", default);
        await f.Store.PutAsync(Env("Other", "9"), new MemoryStream(Encoding.UTF8.GetBytes("Subject: revived\r\n\r\nb")), default); // Located
        await f.Store.FlushAsync(default);

        var rebuilt = new InMemorySearchIndex();
        await new IndexRebuilder(f.Store, rebuilt, f.Parser).RebuildAsync(null, default);

        Assert.Equal([m.Sha256], rebuilt.AllHashes.ToArray());
        Assert.Equal(["Other"], rebuilt.LocationsOf(m.Sha256).Select(l => l.FolderPath).ToArray());
    }
}
