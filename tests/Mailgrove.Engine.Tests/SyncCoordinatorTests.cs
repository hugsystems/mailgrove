using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Package S2: the sync as an own run (lock, status.json, runs.jsonl kind "sync", progress file, cancel, resume).</summary>
public sealed class SyncCoordinatorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string A => _dir.Combine("a");
    private string B => _dir.Combine("b");
    private string C => _dir.Combine("c");
    private string Local => _dir.Combine("local");
    private readonly string _lockName = @"Local\Mailgrove.Test.Sync." + Guid.NewGuid().ToString("N");

    public SyncCoordinatorTests()
    {
        foreach (var d in new[] { A, B, C, Local }) Directory.CreateDirectory(d);
    }

    public void Dispose() => _dir.Dispose();

    private static StoreTarget T(string id, string path) => new(id, id, path, true);

    private AppSettings Settings() => new() { LocalDataDir = Local };

    private ReplicatedArchiveStore Store(params StoreTarget[] targets) => new(targets, Local, 20_000, "HOSTA");

    private static byte[] Mail(int i)
    {
        var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
        var body = new byte[6000 - head.Length];
        new Random(i).NextBytes(body);
        return head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray();
    }

    private async Task<int> ArchiveOnAAndB(int count = 24)
    {
        await using var s = Store(T("a", A), T("b", B));
        for (var i = 1; i <= count; i++)
        {
            using var ms = new MemoryStream(Mail(i));
            await s.PutAsync(new MessageEnvelope
            {
                AccountId = "acc", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
            }, ms, default);
        }
        await s.FlushAsync(default);
        return count;
    }

    private SyncCoordinator Coordinator(IReplicaStore store, Func<IDisposable?>? acquire = null, TimeProvider? clock = null) =>
        new(Settings(), store, new RunStatusStore(Local), new RunHistory(Local), acquire ?? (() => SingleInstance.TryAcquire(_lockName)), clock);

    private static int Packs(string share) =>
        Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories).Length;

    [Fact]
    public async Task Sync_CopiesWhatIsMissing_AndWritesStatusHistoryAndProgress()
    {
        var count = await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));

        var result = await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Equal(Packs(A), Packs(C));

        var status = new RunStatusStore(Local).Read()!;
        Assert.Equal(RunState.Succeeded, status.State);

        var entry = Assert.Single(new RunHistory(Local).ReadLast(10));
        Assert.Equal("sync", entry.Kind);
        Assert.Equal(RunState.Succeeded, entry.State);
        Assert.Equal(count, entry.Added);
        Assert.Equal(Packs(C), entry.Packs);
        Assert.True(entry.Bytes > 0);
        Assert.Equal("c", entry.Target);
        Assert.Empty(entry.Errors);

        var progress = SyncProgressFile.Read(Local)!;
        Assert.Equal(SyncProgressFile.StateDone, progress.State);
        Assert.Equal("c", progress.TargetId);
        Assert.Equal(progress.PacksTotal, progress.PacksDone);
        Assert.Equal(progress.BytesTotal, progress.BytesDone);
    }

    [Fact]
    public async Task SyncDoesNotMoveLastSuccess_OfTheArchiveRun()
    {
        await ArchiveOnAAndB();
        var lastSuccess = new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero);
        new RunStatusStore(Local).Write(new RunStatus { State = RunState.Succeeded, LastSuccessAt = lastSuccess });
        await using var store = Store(T("a", A), T("b", B), T("c", C));

        await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(lastSuccess, new RunStatusStore(Local).Read()!.LastSuccessAt);
    }

    [Fact]
    public async Task DryRun_WritesNoStatusNoHistory_AndCopiesNothing()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));

        var result = await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c", DryRun = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.True(result.Report!.DryRun);
        Assert.True(result.Report.Targets.Single().PacksMissing > 0);
        Assert.False(Directory.Exists(Path.Combine(C, "packs")));
        Assert.Empty(new RunHistory(Local).ReadLast(10));
        Assert.Null(new RunStatusStore(Local).Read());
        Assert.Null(SyncProgressFile.Read(Local));
    }

    [Fact]
    public async Task Cancel_EndsAsCancelled_KeepsFinishedPacks_AndTheNextRunCopiesOnlyTheRest()
    {
        await ArchiveOnAAndB(36);
        using var cts = new CancellationTokenSource();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        var progress = new SyncProgressSink(p => { if (p.PacksDone >= 2) cts.Cancel(); });

        var first = await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, cts.Token, progress);

        Assert.Equal(CoordinatorOutcome.Cancelled, first.Outcome);
        var done = first.Report!.Targets.Single().PacksCopied;
        Assert.InRange(done, 2, Packs(A) - 1);
        Assert.Equal(done, Packs(C));
        Assert.Equal(RunState.Cancelled, new RunStatusStore(Local).Read()!.State);
        Assert.Equal(RunState.Cancelled, new RunHistory(Local).ReadLast(1).Single().State);
        Assert.Equal(SyncProgressFile.StateCancelled, SyncProgressFile.Read(Local)!.State);

        await using var again = Store(T("a", A), T("b", B), T("c", C));
        var second = await Coordinator(again).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(CoordinatorOutcome.Completed, second.Outcome);
        Assert.Equal(Packs(A) - done, second.Report!.Targets.Single().PacksCopied);      // only the rest
        Assert.Equal(Packs(A), Packs(C));
        Assert.Equal(2, new RunHistory(Local).ReadLast(10).Count);
    }

    [Fact]
    public async Task Lock_HeldByAnotherRun_RefusesTheSync_AndWritesNothing()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        using var other = SingleInstance.TryAcquire(_lockName);   // an archive run or an index rebuild is running

        var result = await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, result.Outcome);
        Assert.False(Directory.Exists(Path.Combine(C, "packs")));
        Assert.Empty(new RunHistory(Local).ReadLast(10));
    }

    [Fact]
    public async Task WhileSyncing_NoArchiveRunOrRebuildCanTakeTheLock_AndItIsFreeAfterwards()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        var competitorGotLock = new List<bool>();
        var sink = new SyncProgressSink(_ =>
        {
            using var competitor = SingleInstance.TryAcquire(_lockName);
            competitorGotLock.Add(competitor is not null);
        });

        await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default, sink);

        Assert.NotEmpty(competitorGotLock);
        Assert.All(competitorGotLock, got => Assert.False(got));
        using var after = SingleInstance.TryAcquire(_lockName);
        Assert.NotNull(after);
    }

    [Fact]
    public async Task ArchiveRunCoordinator_IsRefused_WhileTheSyncHoldsTheLock()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        CoordinatorResult? runResult = null;
        var sink = new SyncProgressSink(_ =>
        {
            if (runResult is not null) return;
            var runner = new ArchiveRunner(new InMemoryArchiveStore(), new InMemorySearchIndex(),
                new PlainTextMessageParser(), new DelegateMailSourceFactory(_ => throw new NotSupportedException()), Local);
            var run = new RunCoordinator(Settings(), runner, new RunStatusStore(Local), new RunHistory(Local), () => true,
                () => SingleInstance.TryAcquire(_lockName));
            runResult = run.RunAsync(new RunRequest(), default).GetAwaiter().GetResult();
        });

        await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default, sink);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, runResult?.Outcome);
    }

    [Fact]
    public async Task PackThatCannotBeCopied_EndsWithErrors_AndStaysMissing()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        var failing = new FailingReplica(store);

        var result = await Coordinator(failing).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, result.Outcome);
        var entry = new RunHistory(Local).ReadLast(1).Single();
        Assert.Equal(RunState.Failed, entry.State);
        Assert.Equal("sync", entry.Kind);
        Assert.NotEmpty(entry.Errors);
        Assert.Equal(RunState.Failed, new RunStatusStore(Local).Read()!.State);
        Assert.Equal(SyncProgressFile.StateFailed, SyncProgressFile.Read(Local)!.State);
    }

    [Fact]
    public async Task UnreachableTarget_IsShareUnreachable()
    {
        await ArchiveOnAAndB();
        Directory.Delete(C, true);
        await using var store = Store(T("a", A), T("b", B), T("c", C));

        var result = await Coordinator(store).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.Equal(CoordinatorOutcome.ShareUnreachable, result.Outcome);
        Assert.Contains("not reachable", result.Message);
        Assert.Equal("sync", new RunHistory(Local).ReadLast(1).Single().Kind);
    }

    [Fact]
    public async Task NothingMissing_IsCompletedWithoutCopying()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B));

        var result = await Coordinator(store).RunAsync(new SyncRequest(), default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Equal(0, result.Report!.PacksCopied);
        Assert.Equal(0, new RunHistory(Local).ReadLast(1).Single().Packs);
    }

    [Fact]
    public async Task ProgressFile_IsThrottledToOnceASecond_AndCarriesRateAndEta()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("a", A), T("b", B), T("c", C));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
        var fake = new ScriptedReplica(clock, T("c", C), Local);

        await Coordinator(fake, clock: clock).RunAsync(new SyncRequest { TargetId = "c" }, default);

        Assert.True(fake.WritesSeen >= 3);
        // 10 reports within the same second end up in one write: the file was never rewritten more often than the clock moved.
        Assert.True(fake.DistinctFileContents <= fake.SecondsSimulated + 2, $"{fake.DistinctFileContents} Schreibvorgänge für {fake.SecondsSimulated} s");
        var last = SyncProgressFile.Read(Local)!;
        Assert.Equal(SyncProgressFile.StateDone, last.State);
        Assert.True(last.BytesPerSecond > 0);
    }

    [Fact]
    public void RateMeter_UsesTheLastSeconds_AndGivesTheRemainingTime()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
        var meter = new SyncRateMeter(clock, TimeSpan.FromSeconds(10));

        Assert.Equal(0, meter.BytesPerSecond);
        Assert.Null(meter.SecondsRemaining(1000));

        meter.Add(0);
        clock.Advance(TimeSpan.FromSeconds(10));
        meter.Add(10_000_000);                       // 1 MB/s
        Assert.Equal(1_000_000, meter.BytesPerSecond, 3);
        Assert.Equal(90, meter.SecondsRemaining(100_000_000)!.Value, 1);

        clock.Advance(TimeSpan.FromSeconds(10));
        meter.Add(30_000_000);                       // the next 10 s ran at 2 MB/s; the first window is out
        Assert.Equal(2_000_000, meter.BytesPerSecond, 3);
    }

    [Fact]
    public void HistoryEntryWrittenBeforeS2_StillReads()
    {
        var path = Path.Combine(Local, "runs.jsonl");
        File.WriteAllText(path, """{"started":"2026-12-01T02:00:00+00:00","finished":"2026-12-01T02:05:00+00:00","state":"Succeeded","added":5,"duplicates":1,"deleted":0,"wouldDelete":0,"errors":[],"scheduled":true,"kind":"run"}""" + "\n");

        var entry = new RunHistory(Local).ReadLast(5).Single();

        Assert.Equal(5, entry.Added);
        Assert.Equal(0, entry.Packs);
        Assert.Null(entry.Target);
    }

    // ------------------------------------------------------------------ helpers

    private sealed class SyncProgressSink(Action<SyncProgress> onReport) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => onReport(value);
    }

    /// <summary>Real plan and copy, but every copy attempt fails: the pack stays missing.</summary>
    private sealed class FailingReplica(ReplicatedArchiveStore inner) : IReplicaStore
    {
        public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct) => inner.GetCopyStatesAsync(ct);
        public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => inner.VerifyPerTargetAsync(deep, ct);
        public async Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
        {
            var plan = await inner.SyncAsync(options with { DryRun = true }, null, ct);
            var t = plan.Targets.Single();
            return new SyncReport([t with { Failed = ["pack-20261216-HOSTA-0001: simulated"], PacksCopied = 0 }], false, false);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Reports 10 progress steps per simulated second and reads the progress file after each one.</summary>
    private sealed class ScriptedReplica(TestClock clock, StoreTarget target, string dataDir) : IReplicaStore
    {
        public int WritesSeen { get; private set; }
        public int DistinctFileContents { get; private set; }
        public int SecondsSimulated { get; private set; }

        public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => throw new NotSupportedException();

        public Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
        {
            const long total = 100_000_000;
            string? lastText = null;
            for (var step = 1; step <= 50; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(100));
                progress!.Report(new SyncProgress(target.Id, target.DisplayName, step / 10, 5, total * step / 50, total, step, "pack"));
                var path = SyncProgressFile.PathFor(dataDir);
                if (!File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                if (text != lastText) { DistinctFileContents++; lastText = text; }
                WritesSeen++;
            }
            SecondsSimulated = 5;
            return Task.FromResult(new SyncReport([new TargetSyncResult(target, 5, 50, total, 5, 50, total, [], null, false, [])], false, false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
