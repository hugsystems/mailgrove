using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Package F: deletion of already archived mail, source lifecycle, quarantine.</summary>
public class DeletePassTests
{
    private static DateTimeOffset Ago(Fixture f, int days) => f.Clock.GetUtcNow().AddDays(-days);

    [Fact]
    public async Task ArchivedTwoRunsAgo_NowOlderThanLimit_IsDeleted_WithoutOpeningContent()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));

        await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);
        Assert.Empty(src.Deleted);
        var opensBefore = src.OpenedIds.Count;

        f.Clock.Advance(TimeSpan.FromDays(400));
        var report = await f.Runner().RunAsync([account]);

        Assert.Equal(1, report.Summary.Deleted);
        Assert.Equal(["m"], src.Deleted);
        Assert.Equal(opensBefore, src.OpenedIds.Count);   // OpenContent not called in the delete pass
        Assert.Equal(1, f.Store.BlobCount);
    }

    [Fact]
    public async Task ArchivedWithDeletionDisabled_IsDeletedAfterEnablingIt()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 300)));

        await f.Runner().RunAsync([Account("a")]);              // archive only, delete off
        f.Clock.Advance(TimeSpan.FromDays(100));
        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Equal(1, report.Summary.Deleted);
        Assert.Single(src.OpenedIds);                           // only opened during the first archive run
    }

    [Fact]
    public async Task DeletePass_EnumeratesWithOlderThanFilterAndNullCursor()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);                   // cursor now saved

        await f.Runner().RunAsync([account]);

        Assert.Null(src.ReceivedCursor);
        Assert.Equal(f.Clock.GetUtcNow().AddDays(-365), src.ReceivedFilter!.OlderThan);
    }

    [Fact]
    public async Task MappingMissing_ItemIsArchivedFirst_ThenDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 900)));
        // Cursor already at the end, but no mapping exists (e.g. archived by an older version).
        await new CursorStore(f.Dir.Path).SaveAsync("a", new SourceCursor("a", "1"), default);

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(1, report.Summary.Deleted);
        Assert.Equal(["m"], src.Deleted);
        Assert.Equal(["m"], src.OpenedIds);
        Assert.Equal(1, f.Store.BlobCount);
        Assert.Equal(1, f.Index.Count);
        Assert.Empty(report.Summary.Errors);
    }

    [Fact]
    public async Task ShareGoneInDeletePass_NothingDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);

        f.Clock.Advance(TimeSpan.FromDays(400));
        f.Store.ShareAvailable = false;
        var report = await f.Runner().RunAsync([account]);

        Assert.Empty(src.Deleted);
        Assert.Equal(0, src.DeleteCalls);
        Assert.NotEmpty(report.Summary.Errors);
    }

    [Fact]
    public async Task NotDurable_IsNotDeleted_AndStaysForNextRun()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);

        f.Clock.Advance(TimeSpan.FromDays(400));
        f.Store.NeverDurable = true;
        var first = await f.Runner().RunAsync([account]);
        Assert.Empty(src.Deleted);
        Assert.Equal(0, first.Summary.Deleted);

        f.Store.NeverDurable = false;
        var second = await f.Runner().RunAsync([account]);
        Assert.Equal(1, second.Summary.Deleted);
    }

    [Fact]
    public async Task DryRun_CountsOnly_ForAlreadyArchivedMail()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);

        f.Clock.Advance(TimeSpan.FromDays(400));
        var dry = await f.Runner().RunAsync([account], dryRunDelete: true);

        Assert.Equal(2, dry.WouldDelete);
        Assert.Equal(0, dry.Summary.Deleted);
        Assert.Equal(0, src.DeleteCalls);

        var real = await f.Runner().RunAsync([account]);
        Assert.Equal(2, real.Summary.Deleted);
    }

    [Fact]
    public async Task StoreIsFlushedBeforeEveryDeleteBatch()
    {
        using var f = new Fixture();
        f.AddDeletable("a", Item("1", date: Ago(f, 10)), Item("2", date: Ago(f, 10)), Item("3", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        f.Clock.Advance(TimeSpan.FromDays(400));
        var flushesBefore = f.Store.FlushCount;
        var src = (FakeDeletableSource)f.Sources["a"];
        var flushesAtDelete = new List<int>();
        var fused = new FlushRecordingSource(src, () => f.Store.FlushCount, flushesAtDelete);
        f.Sources["a"] = fused;

        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 2 }).RunAsync([account]);

        Assert.Equal(3, report.Summary.Deleted);
        Assert.Equal(2, fused.DeleteCalls);
        // The archive pass ends with its own checkpoint flush; every delete batch adds exactly one more before deleting.
        Assert.Equal(2, flushesAtDelete.Count);
        Assert.Equal(flushesAtDelete[0] + 1, flushesAtDelete[1]);
        Assert.Equal(flushesBefore + 1, flushesAtDelete[0] - 1);
        Assert.Equal(flushesAtDelete[1], f.Store.FlushCount);
    }

    private sealed class FlushRecordingSource(FakeDeletableSource inner, Func<int> flushCount, List<int> log)
        : FakeDeletableSource(inner.AccountId, inner.Items), IDeletableSource
    {
        Task IDeletableSource.DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
        {
            log.Add(flushCount());
            return DeleteAsync(items, permanent, ct);
        }
    }

    [Fact]
    public async Task DeleteFailure_IsIsolatedPerBatch()
    {
        using var f = new Fixture();
        var src = new FailingFirstBatchSource("a",
            [Item("1", date: Ago(f, 900)), Item("2", date: Ago(f, 900)), Item("3", date: Ago(f, 900))]);
        f.Sources["a"] = src;

        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 2 }).RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Equal(1, report.Summary.Deleted);                // second batch (item 3) still went through
        Assert.Equal(["3"], src.Deleted);
        Assert.Single(report.Summary.Errors);
    }

    private sealed class FailingFirstBatchSource(string id, IEnumerable<FakeItem> items) : FakeDeletableSource(id, items), IDeletableSource
    {
        private int _calls;
        Task IDeletableSource.DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct) =>
            ++_calls == 1 ? throw new IOException("batch failed") : DeleteAsync(items, permanent, ct);
    }

    [Fact]
    public async Task Source_IsDisposed_AfterRun_AndAfterFailure()
    {
        using var f = new Fixture();
        var ok = new DisposableDeletableSource("ok", [Item("1")]);
        var broken = new DisposableDeletableSource("bad", [Item("1"), Item("2")]) { ThrowAfterYield = 1 };
        var asyncSrc = new AsyncDisposableSource("as", [Item("1")]);
        f.Sources["ok"] = ok;
        f.Sources["bad"] = broken;
        f.Sources["as"] = asyncSrc;

        var report = await f.Runner().RunAsync([Account("ok"), Account("bad"), Account("as")]);

        Assert.Equal(1, ok.DisposeCalls);
        Assert.Equal(1, broken.DisposeCalls);
        Assert.Equal(1, asyncSrc.DisposeCalls);
        Assert.NotEmpty(report.Summary.Errors);
    }

    [Fact]
    public async Task SameSourceInstance_IsUsedForEnumeratingArchivingAndDeleting()
    {
        using var f = new Fixture();
        var created = new List<ImapLikeSource>();
        var factory = new DelegateMailSourceFactory(a =>
        {
            var s = new ImapLikeSource(a.Id, [Item("old", date: Ago(f, 900)), Item("older", date: Ago(f, 800))]);
            created.Add(s);
            return s;
        });

        var report = await f.RunnerFor(factory).RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Single(created);                                 // one instance per account run
        Assert.Empty(report.Summary.Errors);
        Assert.Equal(["old", "older"], created[0].Deleted.Order().ToArray());
        Assert.True(created[0].EnumerateCalls >= 2);            // archive pass + delete pass on the same instance
    }

    [Fact]
    public async Task Delete_PassesEnvelopesWithFolder_SameIdInTwoFoldersIsDistinguished()
    {
        using var f = new Fixture();
        // IMAP style: "1" exists in two folders with different content; the folder must reach the source.
        var src = new ImapLikeSource("a", [Item("1", "Inbox", Ago(f, 900), body: "eins"), Item("1", "Archiv", Ago(f, 900), body: "zwei")]);
        f.Sources["a"] = src;

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Empty(report.Summary.Errors);
        Assert.Equal(2, report.Summary.Deleted);
        Assert.Equal([("Archiv", "1"), ("Inbox", "1")], src.DeletedWithFolder.Order().ToArray());
    }

    [Fact]
    public async Task DryRun_ReportsWouldDeleteInRunSummary()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)), Item("2", date: Ago(f, 900)), Item("3", date: Ago(f, 5)));

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))], dryRunDelete: true);

        Assert.Equal(2, report.Summary.WouldDelete);
        Assert.Equal(2, report.WouldDelete);
        Assert.Equal(0, report.Summary.Deleted);
        Assert.Empty(src.Deleted);
    }

    [Fact]
    public async Task RealRun_HasZeroWouldDelete()
    {
        using var f = new Fixture();
        f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);
        Assert.Equal(0, report.Summary.WouldDelete);
        Assert.Equal(1, report.Summary.Deleted);
    }

    [Fact]
    public async Task DeleteTriggeredOnlyForOldEnoughMail_ArchivedYoungMailStays()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("old", date: Ago(f, 10)), Item("young", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));
        await f.Runner().RunAsync([account]);
        src.Items[0] = src.Items[0] with { Date = Ago(f, 500) };   // "old" crosses the limit, "young" does not

        var report = await f.Runner().RunAsync([account]);

        Assert.Equal(["old"], src.Deleted);
        Assert.Equal(1, report.Summary.Deleted);
    }

    [Fact]
    public async Task SourceMap_IsWritten_AlsoForDuplicates_AndPersistsAcrossInstances()
    {
        using var f = new Fixture();
        f.Add("a",
            Item("1", folder: "Inbox", subject: "S", body: "B"),
            Item("2", folder: "Sent", subject: "S", body: "B"));

        await f.Runner().RunAsync([Account("a")]);

        using var map = new SourceMap(f.Dir.Path, "a");
        var one = await map.TryGetAsync("Inbox", "1", default);
        var two = await map.TryGetAsync("Sent", "2", default);
        Assert.NotNull(one);
        Assert.Equal(one!.Sha256, two!.Sha256);
        Assert.True(File.Exists(f.Dir.Combine("sourcemap", "a.db")));
    }

    // ---- quarantine (package F, task 5) ----

    private static string[] QuarantineLines(Fixture f) =>
        File.Exists(f.Dir.Combine("quarantine.jsonl")) ? File.ReadAllLines(f.Dir.Combine("quarantine.jsonl")) : [];

    [Fact]
    public async Task UnreadableItem_IsQuarantinedAfterThreeFailedRuns_ThenSkippedAndCursorAdvances()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), new FakeItem("bad", "Inbox", null, "S", "B", FailOpen: true), Item("3"));
        var account = Account("a");

        var r1 = await f.Runner().RunAsync([account]);
        var r2 = await f.Runner().RunAsync([account]);
        Assert.Empty(QuarantineLines(f));
        Assert.Single(r1.Summary.Errors);
        Assert.Single(r2.Summary.Errors);

        var r3 = await f.Runner().RunAsync([account]);
        Assert.Single(QuarantineLines(f));
        Assert.Contains("bad", QuarantineLines(f)[0]);
        Assert.Contains(r3.Summary.Errors, e => e.Contains("skips it") && e.Contains("bad"));

        src.OpenedIds.Clear();
        File.Delete(f.CursorFile("a"));                         // force re-enumeration from the start
        var r4 = await f.Runner().RunAsync([account]);
        Assert.Equal(["1", "3"], src.OpenedIds.Order().ToArray());
        Assert.DoesNotContain("bad", src.OpenedIds);
        Assert.Empty(r4.Summary.Errors);
        var cursor = await new CursorStore(f.Dir.Path).LoadAsync("a", default);
        Assert.Equal("3", cursor!.State);
        Assert.Equal(2, f.Store.BlobCount);
    }

    [Fact]
    public async Task FailureCounter_IsResetBySuccess()
    {
        using var f = new Fixture();
        var src = f.Add("a", new FakeItem("x", "Inbox", null, "S", "B", FailOpen: true));
        var account = Account("a");

        await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);
        src.Items[0] = src.Items[0] with { FailOpen = false };
        var ok = await f.Runner().RunAsync([account]);
        Assert.Empty(ok.Summary.Errors);

        src.Items[0] = src.Items[0] with { FailOpen = true };
        await new CursorStore(f.Dir.Path).SaveAsync("a", new SourceCursor("a", "0"), default);
        await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);

        Assert.Empty(QuarantineLines(f));
    }

    [Fact]
    public async Task ArchivePass_OpensEachItemBeforeRequestingTheNext()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3"));

        await f.Runner().RunAsync([Account("a")]);

        Assert.Empty(src.UnopenedBeforeNext);
        Assert.Equal(["1", "2", "3"], src.OpenedIds);
    }

    [Fact]
    public async Task LongStreakOfUnreadableItems_AbortsRun_AndIsNotCountedTowardsQuarantine()
    {
        using var f = new Fixture();
        // Looks like a lost connection, not like 30 broken mails.
        f.Add("a", Enumerable.Range(0, 30).Select(i => new FakeItem("x" + i, "Inbox", null, "S", "B", FailOpen: true)).ToArray());

        for (var i = 0; i < 4; i++)
        {
            var report = await f.Runner().RunAsync([Account("a")]);
            Assert.Contains(report.Summary.Errors, e => e.Contains("in a row"));
        }

        Assert.Empty(QuarantineLines(f));
        Assert.False(File.Exists(f.CursorFile("a")));
    }

    [Fact]
    public async Task Quarantine_IsPerAccount()
    {
        using var f = new Fixture();
        f.Add("a", new FakeItem("same", "Inbox", null, "S", "B", FailOpen: true));
        var b = f.Add("b", Item("same"));
        for (var i = 0; i < 3; i++) await f.Runner().RunAsync([Account("a")]);

        var report = await f.Runner().RunAsync([Account("b")]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(["same"], b.OpenedIds);
    }

    [Fact]
    public async Task QuarantinedItem_IsSkippedInDeletePass_AndNeverDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", new FakeItem("bad", "Inbox", Ago(f, 900), "S", "B", FailOpen: true));
        var account = Account("a", DeleteAfter(365));
        for (var i = 0; i < 3; i++) await f.Runner().RunAsync([account]);
        src.OpenedIds.Clear();

        var report = await f.Runner().RunAsync([account]);

        Assert.Empty(src.OpenedIds);
        Assert.Empty(src.Deleted);
        Assert.Empty(report.Summary.Errors);
    }
}
