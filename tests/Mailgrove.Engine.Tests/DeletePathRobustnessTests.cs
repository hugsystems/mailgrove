using System.Runtime.CompilerServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Localization;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>RV2-D, package P1: D-02, D-04, D-06, D-07, D-10 and the temp-file cleanup, plus the hydrated envelope for the source's content check.</summary>
public class DeletePathRobustnessTests
{
    private static DateTimeOffset Ago(Fixture f, int days) => f.Clock.GetUtcNow().AddDays(-days);

    private sealed class Unlocked : IDisposable { public void Dispose() { } }

    private static StorageTarget Local(string id, bool required) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = @"C:\x\" + id, Required = required };

    private static RunCoordinator Coordinator(Fixture f, AppSettings settings, RunStatusStore status) =>
        new(settings, f.Runner(), status, new RunHistory(f.Dir.Path), () => true, () => new Unlocked(), f.Clock);

    // ---- D-06 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void RetentionSettings_ClampDeleteOlderThanDaysToOne_AlsoWhenLoadedFromJson()
    {
        Assert.Equal(1, new RetentionSettings { DeleteOlderThanDays = 0 }.DeleteOlderThanDays);
        Assert.Equal(1, new RetentionSettings { DeleteOlderThanDays = -30 }.DeleteOlderThanDays);
        Assert.Equal(90, new RetentionSettings { DeleteOlderThanDays = 90 }.DeleteOlderThanDays);

        var loaded = SettingsService.Parse("""{"accounts":[{"id":"a","displayName":"a","kind":"imap","retention":{"deleteFromSourceAfterArchive":true,"deleteOlderThanDays":0}}]}""", "test");
        Assert.Equal(1, loaded.Accounts[0].Retention.DeleteOlderThanDays);
    }

    [Fact]
    public async Task DeleteOlderThanZero_NeverDeletesYesterdaysMail()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("new", date: f.Clock.GetUtcNow().AddHours(-12)), Item("old", date: Ago(f, 3)));
        var account = Account("a", new RetentionSettings { DeleteFromSourceAfterArchive = true, DeleteOlderThanDays = 0 });

        await f.Runner().RunAsync([account]);       // archives both and runs the delete pass in the same run

        Assert.Equal(["old"], src.Deleted);
    }

    // ---- D-04 ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task PermanentDelete_NeedsTwoRequiredLocations_OtherwiseItMovesToTheTrash(int required, bool permanentExpected)
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365, permanent: true));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        var report = await f.Runner().RunAsync([account], requiredLocations: required);

        Assert.Equal(["m"], src.Deleted);
        Assert.Equal(permanentExpected, src.LastPermanent);
        Assert.Equal(!permanentExpected, report.Summary.Errors.Any(e => RunNotice.IsNotice(e) && e.Contains(required.ToString())));
        Assert.False(RunNotice.HasFailures(report.Summary.Errors));                    // a notice, not a failure
    }

    [Fact]
    public async Task PermanentDelete_WithUnknownLocationCount_KeepsTheSetting()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365, permanent: true));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        await f.Runner().RunAsync([account]);

        Assert.True(src.LastPermanent);
    }

    [Fact]
    public async Task Coordinator_PassesTheNumberOfRequiredStorages_ToTheRunner()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365, permanent: true));
        var status = new RunStatusStore(f.Dir.Path);

        var oneLocation = new AppSettings { Storages = [Local("main", required: true), Local("spare", required: false)], Accounts = [account] };
        await Coordinator(f, oneLocation, status).RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromDays(400));
        await Coordinator(f, oneLocation, status).RunAsync(new RunRequest(), default);
        Assert.False(src.LastPermanent);

        src.Deleted.Clear();
        src.Items.Add(Item("m2", date: Ago(f, 10)));
        var twoLocations = oneLocation with { Storages = [Local("main", true), Local("nas", true)] };
        await Coordinator(f, twoLocations, status).RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromDays(400));
        await Coordinator(f, twoLocations, status).RunAsync(new RunRequest(), default);
        Assert.True(src.LastPermanent);
    }

    // ---- D-07 ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task FailedDeletePass_DoesNotStartTheOncePerDayClock_AndTheNextRunTriesAgain()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var settings = new AppSettings { SharePath = "share", Accounts = [Account("a", DeleteAfter(365))] };
        var status = new RunStatusStore(f.Dir.Path);
        await Coordinator(f, settings, status).RunAsync(new RunRequest(), default);          // archive (the pass finds nothing old enough yet)
        var firstPass = status.Read()!.LastDeletePassAt;
        f.Clock.Advance(TimeSpan.FromDays(400));

        src.FailDelete = true;
        var failed = await Coordinator(f, settings, status).RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, failed.Outcome);
        Assert.Equal(firstPass, status.Read()!.LastDeletePassAt);                            // the failed pass did not move the clock

        src.FailDelete = false;
        f.Clock.Advance(TimeSpan.FromHours(1));
        var retried = await Coordinator(f, settings, status).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(1, retried.Report!.Summary.Deleted);                                    // not held back for 24 hours
        Assert.True(status.Read()!.LastDeletePassAt > firstPass);
    }

    [Fact]
    public async Task CompletedDeletePass_StartsTheClock_SoTheNextHourlyRunDoesNotDelete()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)), Item("n", date: Ago(f, 10)));
        var settings = new AppSettings { SharePath = "share", Accounts = [Account("a", DeleteAfter(365))] };
        var status = new RunStatusStore(f.Dir.Path);
        await Coordinator(f, settings, status).RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromDays(400));

        await Coordinator(f, settings, status).RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.NotNull(status.Read()!.LastDeletePassAt);
        var callsAfterFirst = src.DeleteCalls;

        f.Clock.Advance(TimeSpan.FromHours(1));
        await Coordinator(f, settings, status).RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(callsAfterFirst, src.DeleteCalls);
    }

    [Fact]
    public async Task ShareOutageDuringTheDeletePass_AlsoCountsAsAnIncompletePass()
    {
        using var f = new Fixture();
        f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));
        f.Store.NeverDurable = true;

        var report = await f.Runner().RunAsync([account]);

        Assert.False(report.DeletePassCompleted);
    }

    // ---- D-10 ---------------------------------------------------------------------------------------------------

    /// <summary>Reads the candidate list from tmp while the delete is running, like a crash at that moment would leave it behind.</summary>
    private sealed class SpillReadingSource(string accountId, IEnumerable<FakeItem> items, string tmpDir) : FakeMailSource(accountId, items), IDeletableSource
    {
        public string? SpillText { get; private set; }
        public List<MessageEnvelope> Envelopes { get; } = [];

        public Task DeleteAsync(IReadOnlyList<MessageEnvelope> envelopes, bool permanent, CancellationToken ct)
        {
            foreach (var file in Directory.GetFiles(tmpDir, "delete-*.jsonl")) SpillText += File.ReadAllText(file);
            Envelopes.AddRange(envelopes);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DeleteCandidateFile_HoldsNoSubjectOrSender_ButTheSourceStillGetsAFullEnvelope()
    {
        using var f = new Fixture();
        var src = new SpillReadingSource("a", [Item("m1", folder: "Rechnungen", date: Ago(f, 10), subject: "Secret salary talk")], f.Dir.Combine("tmp"));
        f.Sources["a"] = src;
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));

        await f.Runner().RunAsync([account]);

        Assert.NotNull(src.SpillText);
        Assert.Contains("m1", src.SpillText);
        Assert.Contains("Rechnungen", src.SpillText);
        Assert.DoesNotContain("Secret salary talk", src.SpillText);
        Assert.DoesNotContain("sender@example.test", src.SpillText);
        Assert.Empty(Directory.GetFiles(f.Dir.Combine("tmp"), "delete-*.jsonl"));      // removed after the run

        var envelope = Assert.Single(src.Envelopes);                                   // the source can still compare content
        Assert.Equal("Secret salary talk", envelope.Subject);
        Assert.Equal("m1", envelope.SourceItemId);
        Assert.Equal("Rechnungen", envelope.FolderPath);
        Assert.NotNull(envelope.Date);
    }

    [Fact]
    public async Task MailMissingFromTheIndex_IsNotDeleted_AndThePassIsIncomplete()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));
        await f.Index.ClearAsync(default);                                             // the content check has nothing to compare with

        var report = await f.Runner().RunAsync([account]);

        Assert.Empty(src.Deleted);
        Assert.False(report.DeletePassCompleted);
    }

    [Fact]
    public void StaleTempFiles_AreRemovedAtStart_FreshOnesStay()
    {
        using var dir = new TempDir();
        var tmp = dir.Combine("tmp");
        Directory.CreateDirectory(tmp);
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        string Make(string name, TimeSpan age)
        {
            var path = Path.Combine(tmp, name);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, (now - age).UtcDateTime);
            return path;
        }
        var oldList = Make("delete-aaaa.jsonl", TimeSpan.FromDays(3));
        var oldSpool = Make("bbbb.tmp", TimeSpan.FromDays(2));
        var freshList = Make("delete-cccc.jsonl", TimeSpan.FromHours(2));
        var other = Make("keep.txt", TimeSpan.FromDays(30));

        ArchiveRunner.CleanupStaleTempFiles(dir.Path, now);

        Assert.False(File.Exists(oldList));
        Assert.False(File.Exists(oldSpool));
        Assert.True(File.Exists(freshList));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void StaleTempCleanup_WithoutTmpFolder_DoesNothing() =>
        ArchiveRunner.CleanupStaleTempFiles(Path.Combine(Path.GetTempPath(), "mg-not-there-" + Guid.NewGuid().ToString("N")), DateTimeOffset.UtcNow);

    [Fact]
    public async Task RunStart_CleansUpTheLeftoversOfACrashedRun()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        Directory.CreateDirectory(f.Dir.Combine("tmp"));
        var leftover = f.Dir.Combine("tmp", "delete-dead.jsonl");
        File.WriteAllText(leftover, """{"Folder":"x","ItemId":"y"}""");
        File.SetLastWriteTimeUtc(leftover, f.Clock.GetUtcNow().UtcDateTime.AddDays(-5));

        await f.Runner().RunAsync([Account("a")]);

        Assert.False(File.Exists(leftover));
    }

    // ---- D-02 ---------------------------------------------------------------------------------------------------

    /// <summary>An index that reports the same thing as <c>SqliteSearchIndex</c> after it replaced a damaged file.</summary>
    private sealed class RecoveredIndex(ISearchIndex inner) : ISearchIndex, IIndexRecovery
    {
        public bool RecoveredFromCorruption { get; private set; } = true;
        public string? CorruptCopyPath => @"C:\data\index.db.corrupt-20261216-120000";
        public void AcknowledgeRecovery() => RecoveredFromCorruption = false;

        public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct) => inner.AddAsync(docs, ct);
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
    public async Task DamagedIndex_IsRebuiltFromTheJournal_BeforeArchiving_AndTheRunIsReportedAsFailed()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"));
        await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(2, f.Index.Count);

        var fresh = new InMemorySearchIndex();                                          // what the recovery leaves: an empty index
        var recovered = new RecoveredIndex(fresh);
        var runner = new ArchiveRunner(f.Store, recovered, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path, null, f.Clock);
        var status = new RunStatusStore(f.Dir.Path);
        var coordinator = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [Account("a")] }, runner, status,
            new RunHistory(f.Dir.Path), () => true, () => new Unlocked(), f.Clock);

        var result = await coordinator.RunAsync(new RunRequest(), default);

        Assert.Equal(2, fresh.Count);                                                   // rebuilt from the journal
        Assert.False(recovered.RecoveredFromCorruption);
        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, result.Outcome);
        Assert.Equal(RunState.Failed, status.Read()!.State);
        Assert.Contains(status.Read()!.Errors, e => e == Loc.Get("Run.IndexDamaged"));
    }

    [Fact]
    public async Task HealthyIndex_AddsNoRecoveryNotice()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.DoesNotContain(report.Summary.Errors, e => e == Loc.Get("Run.IndexDamaged"));
    }
}
