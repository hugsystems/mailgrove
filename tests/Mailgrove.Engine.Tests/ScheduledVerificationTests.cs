using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>W4 P3: the hash check really runs (planner wired into the scheduled run), is recorded, and blocks deleting when it fails.</summary>
public sealed class ScheduledVerificationTests
{
    private sealed class NoLock : IDisposable { public void Dispose() { } }

    /// <summary>Pack target with scripted packs and results; nothing is read from disk.</summary>
    private sealed class FakeReplica(params string[] packIds) : IReplicaStore
    {
        public readonly List<PackVerifyOptions> Calls = [];
        public Func<PackVerifyOptions, (IReadOnlyList<string> Problems, bool Completed, string? Last)>? Script { get; set; }
        public bool Reachable { get; set; } = true;
        public string TargetPath { get; set; } = @"C:\fake";
        public IReadOnlyList<StoreTarget> PackTargets => [new StoreTarget("t1", "Lokal", TargetPath, true)];

        public Task<IReadOnlyList<PackFileInfo>?> ListPacksAsync(string targetId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PackFileInfo>?>(Reachable ? packIds.Select(id => new PackFileInfo(id, DateTimeOffset.UtcNow, 1000)).ToList() : null);

        public Task<TargetPackVerify> VerifyTargetPacksAsync(string targetId, PackVerifyOptions options, CancellationToken ct)
        {
            Calls.Add(options);
            var (problems, completed, last) = Script?.Invoke(options) ?? ([], true, packIds.LastOrDefault());
            var report = new VerifyReport(packIds.Length, 10, problems);
            return Task.FromResult(new TargetPackVerify(new TargetVerifyResult(PackTargets[0], true, packIds.Length, 10, 10, problems),
                new PackVerifyResult(report, 4_000_000, TimeSpan.FromSeconds(1), packIds.Length, 4_000_000, last, completed)));
        }

        public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AppSettings Settings(Fixture f, params AccountSettings[] accounts) => new()
    {
        LocalDataDir = f.Dir.Path,
        Storages = [new StorageTarget { Id = "t1", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = @"C:\fake" }],
        Accounts = accounts,
    };

    private static RunCoordinator Coordinator(Fixture f, AppSettings s, IReplicaStore? view) =>
        new(s, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path), () => true, () => new NoLock(), f.Clock, null, view);

    private static VerificationState State(Fixture f) => new VerificationStateStore(f.Dir.Path).Read("t1");

    // ------------------------------------------------------------ the scheduled run calls the planner

    [Fact]
    public async Task ScheduledRun_NeverChecked_RunsAFullDeepCheck_AndRecordsIt()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001", "pack-20261216-HOSTA-0002");

        var result = await Coordinator(f, Settings(f, Account("a")), replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        var call = Assert.Single(replica.Calls);
        Assert.True(call.Deep);
        Assert.Null(call.OnlyPackIds);                                   // full: everything
        Assert.Equal(40L * 1_048_576, call.BytesPerSecond);              // throttled
        var s = State(f);
        Assert.True(s.LastOk);
        Assert.Equal(f.Clock.GetUtcNow(), s.LastFullAt);
        Assert.Equal("full", s.LastKind);
    }

    [Fact]
    public async Task ScheduledRun_RecentCheck_DoesNotCheckAgain_ButASampleIsDueAfterAWeek()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001", "pack-20261201-HOSTA-0001");
        var settings = Settings(f, Account("a"));
        var coordinator = Coordinator(f, settings, replica);
        await coordinator.RunAsync(new RunRequest { Scheduled = true }, default);
        replica.Calls.Clear();

        f.Clock.Advance(TimeSpan.FromDays(2));
        await Coordinator(f, settings with { Schedule = settings.Schedule with { MinHoursBetweenRuns = 0 } }, replica).RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Empty(replica.Calls);

        f.Clock.Advance(TimeSpan.FromDays(6));
        await Coordinator(f, settings with { Schedule = settings.Schedule with { MinHoursBetweenRuns = 0 } }, replica).RunAsync(new RunRequest { Scheduled = true }, default);
        var call = Assert.Single(replica.Calls);
        Assert.NotNull(call.OnlyPackIds);                                // sample: only some packs
        Assert.Contains("pack-20261216-HOSTA-0001", call.OnlyPackIds!);  // the recent one is always in
        Assert.Equal("sample", State(f).LastKind);
    }

    [Fact]
    public async Task ManualRun_DoesNotRunTheCheck()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001");

        await Coordinator(f, Settings(f, Account("a")), replica).RunAsync(new RunRequest(), default);

        Assert.Empty(replica.Calls);
    }

    [Fact]
    public async Task UnreachableTarget_PostponesTheCheck_WithoutMarkingItFailed()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001") { Reachable = false };

        var result = await Coordinator(f, Settings(f, Account("a")), replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Null(State(f).LastOk);
        Assert.Empty(replica.Calls);
    }

    // ------------------------------------------------------------ failed check

    [Fact]
    public async Task FailedCheck_ShowsAnError_AndMarksTheTargetFailed()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001") { Script = _ => (["Hash stimmt nicht: abc.eml"], true, "pack-20261216-HOSTA-0001") };
        var settings = Settings(f, Account("a"));

        var result = await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, result.Outcome);
        Assert.Contains(result.Report!.Summary.Errors, e => e.Contains("Archive check failed") && e.Contains("Lokal"));
        Assert.Equal(RunState.Failed, new RunStatusStore(f.Dir.Path).Read()!.State);
        var s = State(f);
        Assert.False(s.LastOk);
        Assert.Null(s.LastFullAt);                                       // a failed check is not a completed full check
        Assert.NotNull(VerificationGate.DeleteBlockedReason(settings));
        Assert.True(VerificationStatus.AnyFailed(settings, f.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task AfterAFailedCheck_NothingIsDeletedFromTheSource_UntilACheckPasses()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-10)), Item("2", date: f.Clock.GetUtcNow().AddDays(-10)));
        var account = Account("a", DeleteAfter(365));
        var settings = Settings(f, account);
        await Coordinator(f, settings, null).RunAsync(new RunRequest(), default);            // archive both
        f.Clock.Advance(TimeSpan.FromDays(400));                                              // now old enough to be deleted

        new VerificationStateStore(f.Dir.Path).Write("t1", new VerificationState(null, null, f.Clock.GetUtcNow(), "full", false, 1, "Hash stimmt nicht"));
        var blocked = await Coordinator(f, settings, null).RunAsync(new RunRequest(), default);
        Assert.Empty(src.Deleted);
        Assert.Contains(blocked.Report!.Summary.Errors, e => RunNotice.IsNotice(e) && e.Contains("Lokal"));
        Assert.Equal(CoordinatorOutcome.Completed, blocked.Outcome);                          // a notice, not a failure of this run

        // A check that passes lifts the block (here: the manual check records its result).
        new VerificationStateStore(f.Dir.Path).Write("t1", new VerificationState(f.Clock.GetUtcNow(), f.Clock.GetUtcNow(), f.Clock.GetUtcNow(), "manual", true));
        await Coordinator(f, settings, null).RunAsync(new RunRequest(), default);
        Assert.Equal(2, src.Deleted.Count);
    }

    [Fact]
    public async Task FailedTarget_IsCheckedCompletelyAgainInTheNextRun_AndPassingLiftsTheBlock()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var fail = true;
        var replica = new FakeReplica("pack-20261216-HOSTA-0001")
        {
            Script = _ => (fail ? ["kaputt"] : [], true, "pack-20261216-HOSTA-0001"),
        };
        var settings = Settings(f, Account("a")) with { Schedule = new ScheduleSettings { MinHoursBetweenRuns = 0 } };
        await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.False(State(f).LastOk);

        fail = false;
        f.Clock.Advance(TimeSpan.FromHours(1));
        replica.Calls.Clear();
        await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Null(Assert.Single(replica.Calls).OnlyPackIds);           // full again, not just a sample
        Assert.True(State(f).LastOk);
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));
    }

    [Fact]
    public async Task AChainFinding_IsReported_ButDoesNotPauseDeleting()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var location = Path.Combine(f.Dir.Path, "location");
        Directory.CreateDirectory(location);
        File.WriteAllText(Path.Combine(location, "audit.jsonl"), "garbage\n");           // a broken audit log, sound archive files
        var replica = new FakeReplica("pack-20261216-HOSTA-0001") { TargetPath = location };
        var settings = Settings(f, Account("a"));

        var result = await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Contains(result.Report!.Summary.Errors, e => e.Contains("Archive check failed"));   // reported
        Assert.True(State(f).LastOk);                                                           // but the state is "passed": the archive files are fine
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));
    }

    [Fact]
    public async Task AnUnreadableStateFile_PausesDeleting_AndTheRunSaysWhy()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-10)));
        var settings = Settings(f, Account("a", DeleteAfter(365)));
        await Coordinator(f, settings, null).RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromDays(400));

        File.WriteAllText(Path.Combine(f.Dir.Path, "verify-state.json"), "{ damaged");
        var blocked = await Coordinator(f, settings, null).RunAsync(new RunRequest(), default);

        Assert.Empty(src.Deleted);
        Assert.Contains(blocked.Report!.Summary.Errors, e => RunNotice.IsNotice(e) && e.Contains("verify-state.json"));
    }

    [Fact]
    public async Task AnythingGoingWrongInsideTheCheck_NeverFailsTheArchiveRun()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var replica = new FakeReplica("pack-20261216-HOSTA-0001") { Script = _ => throw new InvalidDataException("kaputtes Archivformat") };

        var result = await Coordinator(f, Settings(f, Account("a")), replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Contains(result.Report!.Summary.Errors, e => RunNotice.IsNotice(e) && e.Contains("kaputtes Archivformat"));
    }

    [Fact]
    public async Task ATargetThatIsNoLongerConfigured_DoesNotBlock()
    {
        using var f = new Fixture();
        new VerificationStateStore(f.Dir.Path).Write("gone", new VerificationState(null, null, null, "full", false, 3));
        Assert.Null(VerificationGate.DeleteBlockedReason(Settings(f)));
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------ resumable full check

    [Fact]
    public async Task FullCheck_StoppedByTheBudget_ContinuesAfterTheCursorInTheNextRun()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var ids = new[] { "pack-20261216-HOSTA-0001", "pack-20261216-HOSTA-0002", "pack-20261216-HOSTA-0003" };
        var replica = new FakeReplica(ids)
        {
            Script = o => o.AfterPackId is null ? ([], false, ids[1]) : ([], true, ids[2]),   // run 1 gets two packs done, run 2 the rest
        };
        var settings = Settings(f, Account("a")) with { Schedule = new ScheduleSettings { MinHoursBetweenRuns = 0 } };

        var first = await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, first.Outcome);       // "goes on in the next run" is a notice, not an error
        Assert.Contains(first.Report!.Summary.Errors, RunNotice.IsNotice);
        Assert.Equal(TimeSpan.FromMinutes(20), replica.Calls[0].Budget);
        Assert.Equal(ids[1], State(f).Cursor);
        Assert.Null(State(f).LastFullAt);                                // not complete yet

        f.Clock.Advance(TimeSpan.FromHours(1));
        await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(ids[1], replica.Calls[1].AfterPackId);
        var s = State(f);
        Assert.Null(s.Cursor);
        Assert.True(s.LastOk);
        Assert.NotNull(s.LastFullAt);
    }

    [Fact]
    public async Task ProblemsFoundInAnEarlierSlice_StillFailTheWholeCycle()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var ids = new[] { "pack-20261216-HOSTA-0001", "pack-20261216-HOSTA-0002" };
        var replica = new FakeReplica(ids)
        {
            Script = o => o.AfterPackId is null ? (["kaputt in Pack 1"], false, ids[0]) : ([], true, ids[1]),
        };
        var settings = Settings(f, Account("a")) with { Schedule = new ScheduleSettings { MinHoursBetweenRuns = 0 } };
        await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.False(State(f).LastOk);                                   // blocked at once, not only at the end of the cycle

        f.Clock.Advance(TimeSpan.FromHours(1));
        await Coordinator(f, settings, replica).RunAsync(new RunRequest { Scheduled = true }, default);

        var s = State(f);
        Assert.False(s.LastOk);
        Assert.Null(s.LastFullAt);
        Assert.Null(s.Cursor);                                           // the next run starts a new full pass
    }

    // ------------------------------------------------------------ planner details

    [Fact]
    public void Planner_CursorOrFailure_MeansFull_AndNextDueIsComputed()
    {
        var v = new VerificationSettings();
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var done = new VerificationState(now.AddDays(-1), now.AddDays(-1), now.AddDays(-1), "full", true);

        Assert.Equal(VerificationKind.None, VerificationPlanner.Due(v, done, now));
        Assert.Equal(VerificationKind.Full, VerificationPlanner.Due(v, done with { Cursor = "pack-x" }, now));
        Assert.Equal(VerificationKind.Full, VerificationPlanner.Due(v, done with { LastOk = false }, now));
        var next = VerificationPlanner.NextDue(v, done, now)!.Value;
        Assert.Equal(VerificationKind.Sample, next.Kind);
        Assert.Equal(now.AddDays(6), next.At);
        Assert.Null(VerificationPlanner.NextDue(v with { Enabled = false }, done, now));
    }

    [Fact]
    public void OldStateFile_WithoutTheNewFields_StillReads()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Dir.Path, "verify-state.json"), """{"t1":{"lastSampleAt":"2026-12-10T00:00:00+00:00","lastFullAt":"2026-12-01T00:00:00+00:00"}}""");
        var s = State(f);
        Assert.NotNull(s.LastFullAt);
        Assert.Null(s.LastOk);
        Assert.Null(s.Cursor);
    }

    // ------------------------------------------------------------ status text and estimate

    [Fact]
    public void Status_ShowsLastCheckResultAndNextDueDate()
    {
        using var f = new Fixture();
        var settings = Settings(f);
        var now = f.Clock.GetUtcNow();
        var never = string.Join("\n", VerificationStatus.Lines(settings, now));
        Assert.Contains("Lokal: not checked yet", never);
        Assert.Contains("next check at the next run (full check)", never);
        Assert.Single(VerificationStatus.Lines(settings, now));          // one line per storage location
        Assert.True(VerificationStatus.NoResultYet(settings, now));

        new VerificationStateStore(f.Dir.Path).Write("t1", new VerificationState(now, now, now, "full", true));
        var ok = string.Join("\n", VerificationStatus.Lines(settings, now));
        Assert.Contains("last check", ok);
        Assert.False(VerificationStatus.NoResultYet(settings, now));
        Assert.Contains("full check", ok);
        Assert.Contains("ok", ok);
        Assert.Contains("next check", ok);
        Assert.Contains("(sample)", ok);
        Assert.Single(VerificationStatus.Lines(settings, now));

        new VerificationStateStore(f.Dir.Path).Write("t1", new VerificationState(null, null, now, "sample", false, 2, "Hash stimmt nicht: x.eml"));
        var bad = string.Join("\n", VerificationStatus.Lines(settings, now));
        Assert.Contains("2 problems", bad);
        Assert.Contains("Hash stimmt nicht: x.eml", bad);
    }

    [Fact]
    public void Estimate_Extrapolates_FromTheSampledShare()
    {
        // 1 % of 10 GB = 100 MB read in 4 s -> 10 GB takes 400 s
        var d = VerifyEstimate.Extrapolate(10_000_000_000, 100_000_000, TimeSpan.FromSeconds(4));
        Assert.Equal(400, d.TotalSeconds, 3);
        Assert.Equal(TimeSpan.Zero, VerifyEstimate.Extrapolate(10, 0, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Estimate_ReadsAboutOnePercent_AndWritesNothing()
    {
        // 100 packs of 1 MB: 1 % = 1 MB = one pack
        var ids = Enumerable.Range(1, 100).Select(i => $"pack-20261216-HOSTA-{i:0000}").ToArray();
        var replica = new FakeReplica(ids);
        var e = Assert.Single(await VerificationTools.EstimateFullAsync(replica, 0.01, new Random(1), default));
        Assert.Equal(100, e.Packs);
        var call = Assert.Single(replica.Calls);
        Assert.Single(call.OnlyPackIds!);
        Assert.False(call.WriteStatusFile);
        Assert.True(e.MegabytesPerSecond > 0);
    }
}
