using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>U6: the persisted import queue, the worker (FIFO, one at a time, pause, cancel, restart) and its peace with archive runs.</summary>
public class U6ImportQueueTests
{
    private static readonly ImportWorkerOptions Fast = new()
    {
        Poll = TimeSpan.FromMilliseconds(15), LockRetry = TimeSpan.FromMilliseconds(30), ProgressInterval = TimeSpan.Zero,
    };

    private static ImportQueueStore Queue(TempDir dir) => new(dir.Path);
    private static void Add(ImportQueueStore q, params string[] ids) { foreach (var id in ids) q.Enqueue(id, $@"C:\Example\{id}.pst", id + ".pst", "alex.meyer@example.com", 100, 1_000_000); }

    private sealed class NeverYield : IImportYield
    {
        public bool WorkerActive => false;
        public bool YieldRequested => false;
        public void RequestYield() { }
        public void ClearYield() { }
    }

    private static Task<CoordinatorResult> Done() => Task.FromResult(new CoordinatorResult(CoordinatorOutcome.Completed, null));

    // ---------------------------------------------------------------- the file

    [Fact]
    public void The_queue_keeps_the_order_and_a_file_is_queued_once()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");
        var again = q.Enqueue("two", @"C:\Example\two.pst", "two.pst", null);

        Assert.False(again.Added);
        Assert.Equal(["one", "two", "three"], q.Read().Entries.Select(e => e.ImportId));
        Assert.Equal("one", q.NextRunnable()!.ImportId);
    }

    [Fact]
    public void The_queue_survives_a_restart_and_a_damaged_file_reads_as_empty()
    {
        using var dir = new TempDir();
        Add(Queue(dir), "one", "two");
        Queue(dir).MarkRunning("one");

        var reopened = Queue(dir).Read();                                       // a new process: only the file is left
        Assert.Equal(["one", "two"], reopened.Entries.Select(e => e.ImportId));
        Assert.Equal(ImportQueueState.Running, reopened.Entries[0].State);

        File.WriteAllText(dir.Combine(ImportQueueStore.FileName), "{ broken");
        Assert.Empty(Queue(dir).Read().Entries);
    }

    [Fact]
    public void A_waiting_entry_can_be_taken_out_and_a_running_one_too()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");
        q.MarkRunning("one");

        Assert.Equal("two", q.Remove("two")!.ImportId);
        Assert.Equal(ImportQueueState.Running, q.Remove("one")!.State);
        Assert.Null(q.Remove("two"));
        Assert.Equal(["three"], q.Read().Entries.Select(e => e.ImportId));
    }

    [Fact]
    public void Pause_skips_an_entry_and_resume_puts_it_back_at_its_place()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");

        Assert.True(q.Pause("one"));
        Assert.Equal("two", q.NextRunnable()!.ImportId);
        Assert.False(q.Pause("one"));                                          // already paused
        Assert.True(q.Resume("one"));
        Assert.Equal("one", q.NextRunnable()!.ImportId);
        Assert.False(q.Resume("one"));                                         // not paused any more
    }

    [Fact]
    public void Progress_text_counts_the_batch_and_the_percent()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");
        Assert.Equal("Import 1 of 3 · waiting", ImportQueueTexts.StatusLine(q.Read()));

        q.MarkRunning("one");
        q.ReportProgress("one", 42, 100);
        Assert.Equal("Import 1 of 3 · 42 %", ImportQueueTexts.StatusLine(q.Read()));

        q.Complete("one");
        q.MarkRunning("two");
        q.ReportProgress("two", 5, 100);
        Assert.Equal("Import 2 of 3 · 5 %", ImportQueueTexts.StatusLine(q.Read()));

        q.Remove("three");                                                     // a removed one no longer counts
        Assert.Equal("Import 2 of 2 · 5 %", ImportQueueTexts.StatusLine(q.Read()));

        q.Complete("two");
        Assert.Null(ImportQueueTexts.StatusLine(q.Read()));
        Assert.Equal(0, q.Read().CompletedInBatch);                            // an empty queue starts the next batch at 1
    }

    [Fact]
    public void Only_paused_entries_say_so_and_the_detail_line_has_counts_size_and_time()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one");
        q.Pause("one");
        Assert.Equal("Imports paused: 1", ImportQueueTexts.StatusLine(q.Read()));

        q.Resume("one");
        q.MarkRunning("one");
        q.ReportProgress("one", 10, 100);
        var e = q.Read().Running!;
        // 10 mails in 5 seconds, 90 left: 45 seconds
        var detail = ImportQueueTexts.DetailLine(e, e.SegmentStartedAt!.Value.AddSeconds(5)).Replace("\u00a0", " ");
        Assert.Contains("10 of 100 emails", detail);
        
        Assert.Contains("working it out", ImportQueueTexts.Remaining(e, e.SegmentStartedAt!.Value.AddSeconds(5)));   // one report only: no speed yet

        q.ReportProgress("one", 20, 100);
        var later = q.Read().Running!;
        Assert.Contains("0:40", ImportQueueTexts.Remaining(later, later.SegmentStartedAt!.Value.AddSeconds(5)));   // 10 mails per 5 s, 80 left
    }

    // ---------------------------------------------------------------- the worker

    [Fact]
    public async Task Imports_run_in_the_order_of_the_queue_one_at_a_time()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");
        var order = new List<string>();
        int active = 0, maxActive = 0;

        var worker = new ImportQueueWorker(q, new NeverYield(), async (e, p, ct) =>
        {
            maxActive = Math.Max(maxActive, Interlocked.Increment(ref active));
            order.Add(e.ImportId);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref active);
            return new CoordinatorResult(CoordinatorOutcome.Completed, null);
        }, options: Fast);

        var result = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(["one", "two", "three"], order);
        Assert.Equal(1, maxActive);
        Assert.Equal(3, result.Completed);
        Assert.Empty(q.Read().Entries);
    }

    [Fact]
    public async Task A_second_worker_does_not_start_while_one_runs()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ImportQueueWorker(q, new NeverYield(), async (e, p, ct) => { started.SetResult(); await release.Task; return await Done(); }, options: Fast);
        var run = first.RunAsync(CancellationToken.None);
        await started.Task;

        var second = await new ImportQueueWorker(q, new NeverYield(), (e, p, ct) => throw new InvalidOperationException("must not run"), options: Fast).RunAsync(CancellationToken.None);
        Assert.True(second.AlreadyRunning);
        Assert.True(ImportWorkerLock.IsHeld(dir.Path));

        release.SetResult();
        Assert.False((await run).AlreadyRunning);
        Assert.False(ImportWorkerLock.IsHeld(dir.Path));
    }

    [Fact]
    public async Task After_a_restart_the_queue_continues_with_the_entry_that_was_running()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two");
        q.MarkRunning("one");                                                  // the PC was switched off here: nobody ran it to the end
        var order = new List<string>();

        await new ImportQueueWorker(Queue(dir), new NeverYield(), (e, p, ct) => { order.Add(e.ImportId); return Done(); }, options: Fast).RunAsync(CancellationToken.None);

        Assert.Equal(["one", "two"], order);
        Assert.Empty(Queue(dir).Read().Entries);
    }

    [Fact]
    public async Task A_waiting_entry_that_is_cancelled_never_runs()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two", "three");
        var order = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = new ImportQueueWorker(q, new NeverYield(), async (e, p, ct) =>
        {
            order.Add(e.ImportId);
            if (e.ImportId == "one") { first.SetResult(); await release.Task; }
            return await Done();
        }, options: Fast).RunAsync(CancellationToken.None);
        await first.Task;
        q.Remove("two");
        release.SetResult();
        await run;

        Assert.Equal(["one", "three"], order);
    }

    [Fact]
    public async Task Cancelling_the_running_import_stops_it_and_the_next_one_goes_on()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new List<string>();
        var order = new List<string>();

        var run = new ImportQueueWorker(q, new NeverYield(), async (e, p, ct) =>
        {
            order.Add(e.ImportId);
            if (e.ImportId != "one") return await Done();
            started.SetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { stopped.Add(e.ImportId); throw; }
            return await Done();
        }, options: Fast).RunAsync(CancellationToken.None);
        await started.Task;

        Assert.Equal(ImportQueueState.Running, q.Remove("one")!.State);        // "import cancel one"
        var result = await run;

        Assert.Equal(["one"], stopped);
        Assert.Equal(["one", "two"], order);
        Assert.Equal(1, result.Completed);
        Assert.Empty(q.Read().Entries);
    }

    [Fact]
    public async Task Pause_stops_the_running_import_and_resume_runs_it_again_after_the_others()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var runs = 0;

        var worker = new ImportQueueWorker(q, new NeverYield(), async (e, p, ct) =>
        {
            order.Add(e.ImportId);
            if (e.ImportId == "one" && Interlocked.Increment(ref runs) == 1)
            {
                started.SetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { throw; }
            }
            return await Done();
        }, options: Fast);
        var run = worker.RunAsync(CancellationToken.None);
        await started.Task;

        Assert.True(q.Pause("one"));
        await run;                                                             // "two" ran, "one" stays paused: the worker has nothing runnable left

        Assert.Equal(["one", "two"], order);
        Assert.Equal(ImportQueueState.Paused, q.Read().Find("one")!.State);

        Assert.True(q.Resume("one"));
        var again = await new ImportQueueWorker(q, new NeverYield(), (e, p, ct) => { order.Add(e.ImportId); return Done(); }, options: Fast).RunAsync(CancellationToken.None);
        Assert.Equal(["one", "two", "one"], order);
        Assert.Equal(1, again.Completed);
        Assert.Empty(q.Read().Entries);
    }

    [Fact]
    public async Task A_failed_import_is_parked_with_its_message_and_does_not_block_the_rest()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one", "two");

        var result = await new ImportQueueWorker(q, new NeverYield(), (e, p, ct) =>
            Task.FromResult(e.ImportId == "one" ? new CoordinatorResult(CoordinatorOutcome.ShareUnreachable, null, "No storage location is reachable.") : new CoordinatorResult(CoordinatorOutcome.Completed, null)),
            options: Fast).RunAsync(CancellationToken.None);

        Assert.Equal(1, result.Completed);
        Assert.Equal(1, result.Parked);
        var left = Assert.Single(q.Read().Entries);
        Assert.Equal(("one", ImportQueueState.Paused, "No storage location is reachable."), (left.ImportId, left.State, left.Message));
    }

    [Fact]
    public async Task Progress_reaches_the_queue_file()
    {
        using var dir = new TempDir();
        var q = Queue(dir);
        Add(q, "one");
        long seen = 0;

        await new ImportQueueWorker(q, new NeverYield(), (e, p, ct) =>
        {
            p.Report(new RunProgress("one", "Enumerate", 40, 100, null));
            seen = q.Read().Running!.Processed;                                // ProgressInterval is zero: written at once
            return Done();
        }, options: Fast).RunAsync(CancellationToken.None);

        Assert.Equal(40, seen);
    }

    // ---------------------------------------------------------------- archive run and import never overlap

    private sealed class TryLock
    {
        private int _held;
        public bool IsHeld => Volatile.Read(ref _held) != 0;
        /// <summary>Called by the holder just before the lock is free again.</summary>
        public Action? BeforeRelease { get; set; }
        public IDisposable? TryAcquire() => Interlocked.CompareExchange(ref _held, 1, 0) == 0 ? new Releaser(this) : null;
        private sealed class Releaser(TryLock owner) : IDisposable
        {
            public void Dispose() { owner.BeforeRelease?.Invoke(); Volatile.Write(ref owner._held, 0); }
        }
    }

    [Fact]
    public async Task An_archive_run_and_an_import_never_overlap_the_archive_run_goes_first_and_the_import_continues_after_it()
    {
        using var f = new Fixture();
        var gate = new TryLock();
        var violations = new List<string>();
        int archiveActive = 0, importActive = 0;
        // The marks end with the lock, not when this test gets to run again: with all xUnit threads busy that can take longer than the import
        // needs to go on (it may, the lock is free), and the test then reported an overlap that was none.
        gate.BeforeRelease = () => { Volatile.Write(ref archiveActive, 0); Volatile.Write(ref importActive, 0); };
        CancellationToken importToken = default;
        var importHalfway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var importSource = f.Add("imp", Enumerable.Range(1, 6).Select(i => Item("i" + i, subject: "import " + i, body: "b" + i)).ToArray());
        importSource.CountsWhenNextIsAsked = true;                             // the import is stopped with an item in its hands: that one must come again
        importSource.OnYield = n =>
        {
            Volatile.Write(ref importActive, 1);
            if (!gate.IsHeld) violations.Add("import item without the run lock");
            if (Volatile.Read(ref archiveActive) != 0) violations.Add("import item while an archive run is active");
            if (n == 3 && !importHalfway.Task.IsCompleted) { importHalfway.TrySetResult(); importToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)); }   // "a long import": stays here until it is asked to stop
        };
        var archiveSource = f.Add("a", Item("1"), Item("2"));
        archiveSource.OnYield = _ =>
        {
            Volatile.Write(ref archiveActive, 1);
            if (!gate.IsHeld) violations.Add("archive item without the run lock");
            if (Volatile.Read(ref importActive) != 0) violations.Add("archive item while an import is active");
        };

        var settings = new AppSettings { SharePath = "share", Accounts = [Account("a")] };
        var yield = new FileImportYield(f.Dir.Path);
        var coordinator = new RunCoordinator(settings, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path), () => true, gate.TryAcquire,
            f.Clock, null, null, yield, TimeSpan.FromSeconds(20));

        var queue = Queue(f.Dir);
        Add(queue, "imp");
        var worker = new ImportQueueWorker(queue, yield, (e, p, ct) =>
        {
            importToken = ct;
            return coordinator.RunImportAsync(Account("imp"), new AccountRunOptions { CursorKey = "imp.pst-1", IgnoreRetention = true, AllowDelete = false }, ct, p);
        }, options: Fast);
        var importRun = Task.Run(() => worker.RunAsync(CancellationToken.None));
        await importHalfway.Task;

        // the archive run finds the lock held by the import, asks it to step aside, and gets the lock
        var archive = await Task.Run(() => coordinator.RunAsync(new RunRequest(), CancellationToken.None));   // off the xUnit context: the import blocks a thread on purpose
        var imported = await importRun;

        Assert.Equal(CoordinatorOutcome.Completed, archive.Outcome);
        Assert.Empty(violations);
        Assert.Equal(1, imported.Completed);
        Assert.Empty(queue.Read().Entries);
        Assert.False(yield.YieldRequested);                                    // the request does not outlive the archive run
        Assert.Equal(8, f.Index.Count);                                        // 2 archive mails + all 6 import mails, nothing twice
        Assert.Equal(2, importSource.EnumerateCalls);                          // the import was run in two parts
    }

    [Fact]
    public async Task Without_an_import_worker_an_archive_run_that_finds_the_lock_taken_is_refused_at_once()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var held = new TryLock();
        using var other = held.TryAcquire();
        var coordinator = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [Account("a")] }, f.Runner(), new RunStatusStore(f.Dir.Path),
            new RunHistory(f.Dir.Path), () => true, held.TryAcquire, f.Clock, null, null, new FileImportYield(f.Dir.Path), TimeSpan.FromSeconds(30));

        var started = DateTime.UtcNow;
        var result = await coordinator.RunAsync(new RunRequest(), CancellationToken.None);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, result.Outcome);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));      // it did not wait for a worker that is not there
    }

    [Fact]
    public async Task A_time_range_imports_only_the_mails_inside_it()
    {
        using var f = new Fixture();
        f.Add("imp",
            Item("1", date: new DateTimeOffset(2011, 11, 1, 12, 0, 0, TimeSpan.Zero)),
            Item("2", date: new DateTimeOffset(2011, 11, 18, 12, 0, 0, TimeSpan.Zero)),
            Item("3", date: new DateTimeOffset(2011, 12, 31, 23, 0, 0, TimeSpan.Zero)),
            Item("4", date: new DateTimeOffset(2012, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Item("5", date: null));

        var r = await f.Runner().RunAccountAsync(Account("imp"), new AccountRunOptions
        {
            CursorKey = "range", IgnoreRetention = true, AllowDelete = false,
            OnlyFrom = new DateTimeOffset(2011, 11, 18, 0, 0, 0, TimeSpan.Zero), OnlyBefore = new DateTimeOffset(2012, 1, 1, 0, 0, 0, TimeSpan.Zero),
        }, null, CancellationToken.None);

        Assert.Equal(2, r.Added);                                              // "2" and "3"; "1" is before, "4" is not before 2012-01-01, "5" has no date
        Assert.Equal(2, f.Index.Count);
    }
}
