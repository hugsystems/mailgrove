using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

public class StatusTests
{
    [Fact]
    public void Status_Roundtrip_AndNoTempFileLeft()
    {
        using var dir = new TempDir();
        var store = new RunStatusStore(dir.Path);
        var status = new RunStatus
        {
            State = RunState.Running,
            StartedAt = new DateTimeOffset(2026, 12, 16, 2, 0, 0, TimeSpan.Zero),
            ShareReachable = true,
            CurrentAccountId = "a",
            Phase = "Enumerate",
            Processed = 5,
            Total = 10,
            Errors = ["x"],
        };

        store.Write(status);
        store.Write(status with { Processed = 6 });
        var read = store.Read();

        Assert.Equal(RunState.Running, read!.State);
        Assert.Equal(6, read.Processed);
        Assert.Equal(["x"], read.Errors);
        Assert.Equal(["status.json"], Directory.GetFiles(dir.Path).Select(f => Path.GetFileName(f)!).ToArray());
        Assert.Contains("\"state\": \"Running\"", File.ReadAllText(dir.Combine("status.json")));
    }

    [Fact]
    public void Status_ReadMissingOrCorrupt_ReturnsNull()
    {
        using var dir = new TempDir();
        var store = new RunStatusStore(dir.Path);
        Assert.Null(store.Read());

        File.WriteAllText(dir.Combine("status.json"), "{ broken");
        Assert.Null(store.Read());
    }

    [Fact]
    public void Status_ReadWhileFileIsOpenForReading_StillWritable()
    {
        using var dir = new TempDir();
        var store = new RunStatusStore(dir.Path);
        store.Write(new RunStatus { State = RunState.Idle });

        using var reader = new FileStream(dir.Combine("status.json"), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        store.Write(new RunStatus { State = RunState.Succeeded });

        Assert.Equal(RunState.Succeeded, store.Read()!.State);
    }

    [Fact]
    public async Task History_AppendsAndReadsLastN()
    {
        using var dir = new TempDir();
        var history = new RunHistory(dir.Path);
        for (var i = 1; i <= 5; i++)
            await history.AppendAsync(new RunHistoryEntry(
                DateTimeOffset.UnixEpoch.AddHours(i), DateTimeOffset.UnixEpoch.AddHours(i).AddMinutes(1),
                RunState.Succeeded, i, 0, 0, 0, [], false));

        var last = await history.ReadLastAsync(3);

        Assert.Equal([3L, 4L, 5L], last.Select(e => e.Added).ToArray());
        Assert.Equal(5, File.ReadAllLines(dir.Combine("runs.jsonl")).Length);
    }

    /// <summary>
    /// The app reads the history synchronously on its UI thread (GetAwaiter().GetResult()). With a single-threaded
    /// SynchronizationContext that deadlocked when the library awaited without ConfigureAwait(false) (app froze at start with a non-empty runs.jsonl).
    /// </summary>
    [Fact]
    public async Task History_ReadLast_CanBeBlockedOnFromASingleThreadedContext()
    {
        using var dir = new TempDir();
        await new RunHistory(dir.Path).AppendAsync(new RunHistoryEntry(
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), RunState.Succeeded, 7, 0, 0, 0, [], false));

        var work = Task.Factory.StartNew(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new SingleThreadContext());
            try { return new RunHistory(dir.Path).ReadLastAsync(1).GetAwaiter().GetResult(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }, TaskCreationOptions.LongRunning);

        Assert.Same(work, await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(7L, (await work).Single().Added);
    }

    /// <summary>Posts continuations to a queue that nobody pumps (like a blocked UI thread).</summary>
    private sealed class SingleThreadContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { /* never runs: the owning thread is blocked */ }
    }

    private static (RunCoordinator Coordinator, Fixture Fix, RunStatusStore Status, RunHistory History) Build(
        Func<bool>? share = null, Func<IDisposable?>? gate = null, AppSettings? settings = null)
    {
        var f = new Fixture();
        var status = new RunStatusStore(f.Dir.Path);
        var history = new RunHistory(f.Dir.Path);
        var coordinator = new RunCoordinator(
            settings ?? new AppSettings
            {
                SharePath = "share", Accounts = [Account("a")],
                Schedule = new ScheduleSettings { Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(2, 0) },   // 20 h gap, next run the next night
            },
            f.Runner(), status, history, share ?? (() => true), gate ?? (() => new NoopLock()), f.Clock);
        return (coordinator, f, status, history);
    }

    private sealed class NoopLock : IDisposable { public void Dispose() { } }

    [Fact]
    public async Task Coordinator_Success_WritesStatusHistoryAndNextRun()
    {
        var (c, f, status, history) = Build();
        using var fx = f;
        f.Add("a", Item("1"), Item("2"));

        var result = await c.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        var s = status.Read()!;
        Assert.Equal(RunState.Succeeded, s.State);
        Assert.Equal(f.Clock.GetUtcNow(), s.LastSuccessAt);
        Assert.True(s.ShareReachable);
        Assert.Equal(2, s.Added);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.Zero), s.NextRunAt);
        Assert.Single(await history.ReadLastAsync(10));
    }

    [Fact]
    public async Task Coordinator_ShareUnreachable_FailsWithoutRunning()
    {
        var (c, f, status, history) = Build(share: () => false);
        using var fx = f;
        var src = f.Add("a", Item("1"));

        var result = await c.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.ShareUnreachable, result.Outcome);
        Assert.Null(src.ReceivedFilter);
        var s = status.Read()!;
        Assert.Equal(RunState.Failed, s.State);
        Assert.False(s.ShareReachable);
        Assert.Null(s.LastSuccessAt);
        Assert.Single(await history.ReadLastAsync(10));
    }

    [Fact]
    public async Task Coordinator_Errors_DoNotSetLastSuccess()
    {
        var (c, f, status, _) = Build();
        using var fx = f;
        f.Add("a", Item("1")).ThrowAfterYield = 0;

        var result = await c.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, result.Outcome);
        Assert.Equal(RunState.Failed, status.Read()!.State);
        Assert.Null(status.Read()!.LastSuccessAt);
    }

    [Fact]
    public async Task Coordinator_Scheduled_SkipsWhenLastSuccessIsRecent()
    {
        var (c, f, status, history) = Build();
        using var fx = f;
        var src = f.Add("a", Item("1"));
        status.Write(new RunStatus { State = RunState.Succeeded, LastSuccessAt = f.Clock.GetUtcNow().AddHours(-5) });

        var result = await c.RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Skipped, result.Outcome);
        Assert.Null(src.ReceivedFilter);
        Assert.Empty(await history.ReadLastAsync(10));
    }

    [Fact]
    public async Task Coordinator_Scheduled_RunsWhenLastSuccessIsOld_AndManualAlwaysRuns()
    {
        var (c, f, status, _) = Build();
        using var fx = f;
        f.Add("a", Item("1"));
        status.Write(new RunStatus { State = RunState.Succeeded, LastSuccessAt = f.Clock.GetUtcNow().AddHours(-21) });
        Assert.Equal(CoordinatorOutcome.Completed, (await c.RunAsync(new RunRequest { Scheduled = true }, default)).Outcome);

        // Last success is now "just now", but a manual run must not be skipped.
        Assert.Equal(CoordinatorOutcome.Completed, (await c.RunAsync(new RunRequest(), default)).Outcome);
    }

    [Fact]
    public async Task Coordinator_AlreadyRunning_ReturnsWithoutTouchingStatus()
    {
        var (c, f, status, _) = Build(gate: () => null);
        using var fx = f;
        var src = f.Add("a", Item("1"));

        var result = await c.RunAsync(new RunRequest(), default);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, result.Outcome);
        Assert.Null(src.ReceivedFilter);
        Assert.Null(status.Read());
    }

    [Fact]
    public async Task Coordinator_AccountFilter_RunsOnlyThatAccount()
    {
        var settings = new AppSettings { SharePath = "s", Accounts = [Account("a"), Account("b")] };
        var (c, f, _, _) = Build(settings: settings);
        using var fx = f;
        var a = f.Add("a", Item("1"));
        var b = f.Add("b", Item("2"));

        await c.RunAsync(new RunRequest { AccountId = "b" }, default);

        Assert.Null(a.ReceivedFilter);
        Assert.NotNull(b.ReceivedFilter);
    }

    [Fact]
    public async Task Coordinator_Cancelled_IsReportedAsCancelled()
    {
        var (c, f, status, _) = Build();
        using var fx = f;
        var src = f.Add("a", Item("1"), Item("2"));
        using var cts = new CancellationTokenSource();
        src.OnYield = _ => cts.Cancel();

        var result = await c.RunAsync(new RunRequest(), cts.Token);

        Assert.Equal(CoordinatorOutcome.Cancelled, result.Outcome);
        Assert.Equal(RunState.Cancelled, status.Read()!.State);
        Assert.Null(status.Read()!.LastSuccessAt);
    }
}
