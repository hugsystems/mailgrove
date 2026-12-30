using System.Collections.Concurrent;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.Gobd;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Regression tests for the review of 1.3.0: import queue, worker, coordinator and audit log.</summary>
public class Review130QueueTests
{
    private static readonly ImportWorkerOptions Fast = new()
    {
        Poll = TimeSpan.FromMilliseconds(20), LockRetry = TimeSpan.FromMilliseconds(30), ProgressInterval = TimeSpan.Zero,
    };

    /// <summary>A harmless program that ends at once: these tests only ask whether a worker is started.</summary>
    private static string SomeExe => Path.Combine(Environment.SystemDirectory, "where.exe");

    private static void Add(ImportQueueStore q, string id, DateOnly? from = null, DateOnly? to = null) =>
        q.Enqueue(id, $@"C:\Example\{id}.pst", id + ".pst", null, 100, 1000, from, to);

    private static CoordinatorResult Result(CoordinatorOutcome outcome) => new(outcome, null);

    // ---------------------------------------------------------------- B1: a crash leaves "running" behind

    [Fact]
    public void After_a_crash_the_launcher_starts_a_worker_for_the_entry_left_running()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Assert.False(ImportWorkerLauncher.EnsureRunning(dir.Path, null, SomeExe));   // nothing queued
        Add(q, "one");
        Assert.True(ImportWorkerLauncher.EnsureRunning(dir.Path, null, SomeExe));
        q.MarkRunning("one");                                                         // the worker is killed here
        Assert.False(ImportWorkerLock.IsHeld(dir.Path));

        Assert.True(ImportWorkerLauncher.EnsureRunning(dir.Path, null, SomeExe), "no worker started for an entry left in state Running");

        using (ImportWorkerLock.TryAcquire(dir.Path))
            Assert.False(ImportWorkerLauncher.EnsureRunning(dir.Path, null, SomeExe));   // a living worker has it
        q.Pause("one");
        Assert.False(ImportWorkerLauncher.EnsureRunning(dir.Path, null, SomeExe));       // paused by the user: stays paused
    }

    // ---------------------------------------------------------------- M1: the same file with another time range

    private static readonly DateOnly D2010 = new(2010, 1, 1), D2015 = new(2015, 12, 31);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queued_again_with_another_range_takes_the_new_range(bool paused)
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one", D2010, D2015);
        Add(q, "two");
        if (paused) q.Pause("one");

        Add(q, "one");
        var whole = q.Read().Find("one")!;
        Assert.Null(whole.RangeFrom);
        Assert.Null(whole.RangeTo);

        Add(q, "one", D2015, null);
        var other = q.Read().Find("one")!;
        Assert.Equal((D2015, null), (other.RangeFrom, other.RangeTo));
        Assert.Equal(paused ? ImportQueueState.Paused : ImportQueueState.Waiting, other.State);
        Assert.Equal(["one", "two"], q.Read().Entries.Select(e => e.ImportId));      // its place stays
    }

    [Fact]
    public void Another_range_for_a_partly_imported_entry_starts_its_progress_again()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one", D2010, D2015);
        q.MarkRunning("one");
        q.ReportProgress("one", 60, 100);
        q.Pause("one");

        Add(q, "one", D2010, D2015);
        Assert.Equal(60, q.Read().Find("one")!.Processed);                            // the same range changes nothing
        Add(q, "one");
        Assert.Equal(0, q.Read().Find("one")!.Processed);
    }

    // ---------------------------------------------------------------- M3: progress over several parts

    private sealed class ImportSetup : IDisposable
    {
        public Fixture F { get; } = new();
        public ImportQueueStore Queue { get; }
        public FakeMailSource Source { get; }
        public CancellationToken Part;
        private readonly RunCoordinator _coordinator;

        public ImportSetup(int mails, long total)
        {
            Source = F.Add("imp", Enumerable.Range(1, mails).Select(i => Item("i" + i, subject: "s" + i, body: "b" + i)).ToArray());
            Source.CountsWhenNextIsAsked = true;                                       // like the real sources
            Queue = new ImportQueueStore(F.Dir.Path);
            Queue.Enqueue("imp", @"C:\Example\imp.pst", "imp.pst", null, total, 1000);
            _coordinator = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [] }, F.Runner(), new RunStatusStore(F.Dir.Path),
                new RunHistory(F.Dir.Path), () => true, () => new MemoryStream(), F.Clock);
        }

        public Task<ImportWorkerResult> WorkAsync() => Task.Run(() => new ImportQueueWorker(Queue, new FileImportYield(F.Dir.Path), (e, p, ct) =>
        {
            Part = ct;
            return _coordinator.RunImportAsync(Account("imp"), new AccountRunOptions { CursorKey = "k", IgnoreRetention = true, AllowDelete = false }, ct, p);
        }, options: Fast).RunAsync(default));

        /// <summary>Pauses the import when the source hands out this mail (counted over all parts).</summary>
        public void PauseAt(int mail) => Source.OnYield = n =>
        {
            if (n != mail) return;
            Queue.Pause("imp");
            Assert.True(Part.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)));
        };

        public void Dispose() => F.Dispose();
    }

    [Fact]
    public async Task Progress_after_a_pause_goes_on_from_where_it_was_and_ends_at_the_total()
    {
        using var s = new ImportSetup(10, 10);
        s.PauseAt(6);
        await s.WorkAsync();
        var before = s.Queue.Read().Find("imp")!.Processed;
        Assert.Equal(5, before);

        s.Queue.Resume("imp");
        var seen = new List<long>();
        s.Source.OnYield = _ => { if (s.Queue.Read().Find("imp") is { State: ImportQueueState.Running } e) seen.Add(e.Processed); };
        await s.WorkAsync();

        Assert.Equal([5, 6, 7, 8, 9], seen);
        Assert.Empty(s.Queue.Read().Entries);
    }

    /// <summary>A mail that cannot be read holds the cursor back: the next part starts at the beginning and must not count the same mails twice.</summary>
    [Fact]
    public async Task Progress_never_goes_back_and_never_over_the_total_when_the_cursor_was_held_back()
    {
        using var s = new ImportSetup(10, 10);
        s.Source.Items[0] = s.Source.Items[0] with { FailOpen = true };
        s.PauseAt(8);
        await s.WorkAsync();
        var before = s.Queue.Read().Find("imp")!.Processed;

        s.Queue.Resume("imp");
        var seen = new List<ImportQueueEntry>();
        s.Source.OnYield = _ => { if (s.Queue.Read().Find("imp") is { State: ImportQueueState.Running } e) seen.Add(e); };
        await s.WorkAsync();

        Assert.True(before >= 6, "before " + before);
        Assert.All(seen, e => Assert.InRange(e.Processed, before, 10));
        Assert.Equal(seen.Select(e => e.Processed).Order(), seen.Select(e => e.Processed));
    }

    [Fact]
    public void Time_left_counts_only_the_mails_of_this_part()
    {
        using var dir = new TempDir();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var q = new ImportQueueStore(dir.Path, clock);
        Add(q, "one");
        q.MarkRunning("one");
        q.ReportProgress("one", 60, 100);
        q.Pause("one");
        q.Resume("one");
        q.MarkRunning("one");
        clock.Advance(TimeSpan.FromHours(5));
        q.ReportProgress("one", 0, 100);                                              // reads the first mails again
        clock.Advance(TimeSpan.FromSeconds(30));
        q.ReportProgress("one", 60, 100);                                             // here the new part of the work begins
        clock.Advance(TimeSpan.FromSeconds(10));
        q.ReportProgress("one", 70, 100);

        var e = q.Read().Running!;
        Assert.Equal(70, ImportQueueTexts.Percent(e));
        Assert.Contains("0:30", ImportQueueTexts.Remaining(e, clock.GetUtcNow()));    // 10 mails in 10 s, 30 left
        q.ReportProgress("one", 130, 100);
        Assert.Equal(100, q.Read().Running!.Processed);                               // more items than the analysis counted
    }

    // ---------------------------------------------------------------- M4: the queue file is locked for a moment

    private static FileStream LockFile(TempDir dir)
    {
        while (true)
        {
            try { return new FileStream(dir.Combine(ImportQueueStore.FileName), FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException) { Thread.Sleep(1); }   // the worker is reading it at this moment
        }
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("cancel")]
    public async Task A_locked_queue_file_neither_ends_the_worker_nor_swallows_a_pause_or_cancel(string action)
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        Add(q, "two");
        var stopped = false;
        var order = new List<string>();
        var w = new ImportQueueWorker(q, new FileImportYield(dir.Path), async (e, p, ct) =>
        {
            order.Add(e.ImportId);
            if (e.ImportId == "two") return Result(CoordinatorOutcome.Completed);
            using (LockFile(dir)) await Task.Delay(1500, CancellationToken.None);     // longer than one read waits
            if (action == "pause") q.Pause("one"); else q.Remove("one");
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { stopped = true; }
            return Result(stopped ? CoordinatorOutcome.Cancelled : CoordinatorOutcome.Completed);
        }, options: Fast);

        var result = await w.RunAsync(default);

        Assert.True(stopped, "the import never heard of the " + action);
        Assert.Equal(["one", "two"], order);
        Assert.Equal(1, result.Completed);
        Assert.Equal(action == "pause" ? ImportQueueState.Paused : null, q.Read().Find("one")?.State);
    }

    [Fact]
    public async Task A_queue_file_that_is_locked_when_an_import_ends_is_written_as_soon_as_it_is_free()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        FileStream? held = null;
        var w = new ImportQueueWorker(q, new FileImportYield(dir.Path), (e, p, ct) =>
        {
            held = LockFile(dir);
            _ = Task.Run(async () => { await Task.Delay(1500); held.Dispose(); });
            return Task.FromResult(Result(CoordinatorOutcome.Completed));
        }, options: Fast);

        Assert.Equal(1, (await w.RunAsync(default)).Completed);
        Assert.Empty(q.Read().Entries);
    }

    [Fact]
    public async Task A_pause_during_the_lock_waits_for_the_file_and_is_kept()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        var held = LockFile(dir);
        var pause = Task.Run(() => q.Pause("one"));
        await Task.Delay(1500);
        held.Dispose();

        Assert.True(await pause);
        Assert.Equal(ImportQueueState.Paused, q.Read().Find("one")!.State);
    }

    // ---------------------------------------------------------------- N3 and N6: damaged, locked and replaced files

    [Fact]
    public void A_damaged_queue_file_is_put_aside_and_not_overwritten()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        var path = dir.Combine(ImportQueueStore.FileName);
        var broken = File.ReadAllText(path)[..^20];
        File.WriteAllText(path, broken);

        Add(new ImportQueueStore(dir.Path), "two");

        Assert.Equal(["two"], q.Read().Entries.Select(e => e.ImportId));
        var kept = Assert.Single(Directory.GetFiles(dir.Path, "import-queue.damaged-*.json"));
        Assert.Equal(broken, File.ReadAllText(kept));
    }

    [Fact]
    public void A_locked_queue_file_is_not_taken_for_a_damaged_or_empty_one()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        using (LockFile(dir)) Assert.ThrowsAny<IOException>(() => q.Read());
        Assert.Empty(Directory.GetFiles(dir.Path, "*damaged*"));
        Assert.Equal(["one"], q.Read().Entries.Select(e => e.ImportId));
    }

    [Fact]
    public async Task Reading_while_the_file_is_replaced_never_shows_an_empty_queue()
    {
        using var dir = new TempDir();
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        q.MarkRunning("one");
        var errors = new ConcurrentDictionary<string, int>();
        long empty = 0, n = 0, busy = 0;
        var end = DateTime.UtcNow.AddSeconds(10);
        Task Loop(Action a, int pause) => Task.Run(() =>
        {
            while (DateTime.UtcNow < end)
            {
                // Held by somebody else for longer than the short wait: an answer that everybody can handle. An empty queue would be a wrong one.
                try { a(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref busy); }
                catch (Exception ex) { errors.AddOrUpdate(ex.GetType().Name + ": " + ex.Message, 1, (_, c) => c + 1); }
                Thread.Sleep(pause);
            }
        });
        void Look() { if (q.Read().Entries.Count == 0) Interlocked.Increment(ref empty); }

        await Task.WhenAll(Loop(() => q.ReportProgress("one", Interlocked.Increment(ref n), 100000), 3), Loop(Look, 1), Loop(Look, 1), Loop(Look, 2));

        Assert.True(n > 20, $"only {n} writes");
        Assert.True(errors.IsEmpty && empty == 0 && busy < n / 10, $"read empty {empty}, busy {busy} of {n}: " + string.Join(" | ", errors.Select(e => e.Value + "x " + e.Key)));
    }

    // ---------------------------------------------------------------- N4: "mailgrove cancel" and the Cancel button

    [Fact]
    public async Task A_cancel_request_pauses_the_import_that_runs_and_an_old_request_does_not()
    {
        using var dir = new TempDir();
        CancelRequest.Request(dir.Path);                                              // left over from before
        File.SetLastWriteTimeUtc(CancelRequest.PathFor(dir.Path), DateTime.UtcNow.AddMinutes(-5));
        var q = new ImportQueueStore(dir.Path);
        Add(q, "one");
        var stoppedEarly = false;
        var stopped = false;
        var w = new ImportQueueWorker(q, new FileImportYield(dir.Path), async (e, p, ct) =>
        {
            p.Report(new RunProgress("one", "Enumerate", 1, null, null));
            await Task.Delay(300, CancellationToken.None);
            stoppedEarly = ct.IsCancellationRequested;
            CancelRequest.Request(dir.Path);
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { stopped = true; }
            return Result(stopped ? CoordinatorOutcome.Cancelled : CoordinatorOutcome.Completed);
        }, options: Fast);

        await w.RunAsync(default);

        Assert.False(stoppedEarly, "an old request stopped a new import");
        Assert.True(stopped, "the cancel request did not reach the import");
        Assert.Equal(ImportQueueState.Paused, q.Read().Find("one")!.State);           // nothing is lost: it can be resumed or removed
        Assert.False(File.Exists(CancelRequest.PathFor(dir.Path)));
    }

    // ---------------------------------------------------------------- M2: a scheduled run and an import that is still saving

    private sealed class TryLock
    {
        private int _held;
        public IDisposable? Try() => Interlocked.CompareExchange(ref _held, 1, 0) == 0 ? new Releaser(this) : null;
        private sealed class Releaser(TryLock l) : IDisposable { public void Dispose() => Volatile.Write(ref l._held, 0); }
    }

    private static RunCoordinator Coordinator(Fixture f, TryLock gate, IImportYield y, TimeSpan wait) =>
        new(new AppSettings { SharePath = "share", Accounts = [Account("a")] }, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path),
            () => true, gate.Try, f.Clock, null, null, y, wait);

    /// <summary>An import that needs <paramref name="saving"/> to come to an end after it was asked to stop.</summary>
    private static Task<ImportWorkerResult> SlowImport(Fixture f, TryLock gate, IImportYield y, TimeSpan saving, bool reportsSaving, CancellationToken stop)
    {
        var q = new ImportQueueStore(f.Dir.Path);
        q.Enqueue("imp", @"C:\Example\i.pst", "i.pst", null);
        return Task.Run(() => new ImportQueueWorker(q, y, async (e, p, ct) =>
        {
            using var g = gate.Try();
            if (g is null) return Result(CoordinatorOutcome.AlreadyRunning);
            p.Report(new RunProgress("imp", "Enumerate", 1, null, null));
            try { await Task.Delay(-1, ct); } catch (OperationCanceledException) { }
            if (reportsSaving) p.Report(new RunProgress("imp", "Flush", 1, null, null));
            await Task.Delay(saving, CancellationToken.None);
            return Result(CoordinatorOutcome.Cancelled);
        }, options: Fast).RunAsync(stop));
    }

    [Fact]
    public async Task A_scheduled_run_waits_while_the_import_is_still_saving()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var gate = new TryLock();
        var y = new FileImportYield(f.Dir.Path);
        using var stop = new CancellationTokenSource();
        var import = SlowImport(f, gate, y, TimeSpan.FromSeconds(3), reportsSaving: true, stop.Token);
        await Task.Delay(500);

        var r = await Coordinator(f, gate, y, TimeSpan.FromMilliseconds(700)).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, r.Outcome);
        stop.Cancel();
        await import;
    }

    [Fact]
    public async Task A_scheduled_run_that_cannot_start_is_in_the_history_and_does_not_touch_the_status_of_the_other_run()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var gate = new TryLock();
        var y = new FileImportYield(f.Dir.Path);
        using var stop = new CancellationTokenSource();
        var import = SlowImport(f, gate, y, TimeSpan.FromSeconds(3), reportsSaving: false, stop.Token);   // hangs somewhere, saves nothing
        await Task.Delay(500);
        var status = new RunStatusStore(f.Dir.Path);
        status.Write(new RunStatus { State = RunState.Running, CurrentAccountId = "imp" });

        var c = Coordinator(f, gate, y, TimeSpan.FromMilliseconds(500));
        var r = await c.RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, r.Outcome);
        var entry = Assert.Single(await new RunHistory(f.Dir.Path).ReadLastAsync(10));
        Assert.True(entry.Scheduled);
        Assert.Equal(RunState.Failed, entry.State);
        Assert.NotEmpty(entry.Errors);
        Assert.Equal("imp", status.Read()!.CurrentAccountId);
        stop.Cancel();
        await import;
    }

    // ---------------------------------------------------------------- N7: the audit log waits for a busy file

    [Fact]
    public async Task An_audit_entry_waits_for_a_writer_that_holds_the_file_for_some_seconds()
    {
        using var dir = new TempDir();
        AuditLog.Append(dir.Path, "a");
        var held = new FileStream(AuditLog.PathIn(dir.Path), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var release = Task.Run(async () => { await Task.Delay(6000); held.Dispose(); });

        AuditLog.Append(dir.Path, "b");                                               // eight tries were over after 3.6 seconds

        await release;
        Assert.Equal(["a", "b"], AuditLog.Read(dir.Path).Select(e => e.Event));
    }

    /// <summary>The run goes on, but the gap in the audit log is in its notices and in the history.</summary>
    [Fact]
    public async Task An_audit_entry_that_cannot_be_written_is_a_notice_of_the_run()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var share = f.Dir.Combine("share");
        Directory.CreateDirectory(share);
        File.WriteAllText(Path.Combine(share, "format.json"), "{}");
        File.WriteAllText(AuditLog.PathIn(share), "this is not a log line\n");
        var settings = new AppSettings
        {
            LocalDataDir = f.Dir.Path, Accounts = [Account("a")], Gobd = new GobdSettings { Enabled = true, RetentionYears = 10 },
            Storages = [new StorageTarget { Id = "s", DisplayName = "s", Kind = StorageKind.LocalFolder, Path = share }],
        };
        var c = new RunCoordinator(settings, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path), () => true, () => new MemoryStream(), f.Clock);

        var r = await c.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.Completed, r.Outcome);
        Assert.Contains(r.Report!.Summary.Errors, e => RunNotice.IsNotice(e) && e.Contains(share));
        var entry = Assert.Single(await new RunHistory(f.Dir.Path).ReadLastAsync(5));
        Assert.Contains(entry.Errors, e => e.Contains(AuditEvents.ArchiveRun));
        Assert.Equal(RunState.Succeeded, entry.State);
    }

    private sealed class CountingYield : IImportYield
    {
        public int Requests;
        public bool Saving = true;
        public bool WorkerActive => true;
        public bool YieldRequested => true;
        public void RequestYield() => Interlocked.Increment(ref Requests);
        public void ClearYield() { }
        public bool ImportSaving => Saving;
    }

    /// <summary>The request is void after 10 minutes, so it is renewed; and an import that "saves" for ever does not hold the run for ever.</summary>
    [Fact]
    public async Task The_request_is_renewed_while_waiting_and_the_waiting_has_an_end()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var y = new CountingYield();
        var c = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [Account("a")] }, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path),
            () => true, () => null, f.Clock, null, null, y, yieldWait: TimeSpan.FromMilliseconds(500), yieldLimit: TimeSpan.FromSeconds(3), yieldRefresh: TimeSpan.FromMilliseconds(400));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var r = await c.RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, r.Outcome);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.9, 30);
        Assert.True(y.Requests >= 3, "requests " + y.Requests);
        Assert.Single(await new RunHistory(f.Dir.Path).ReadLastAsync(5));
    }
}
