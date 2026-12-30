using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Follow-up of the 1.3.0 review: small windows in which a lock, a crash or a replaced archive did the wrong thing.</summary>
public class Review130FollowUpTests
{
    /// <summary>The program ends between putting a damaged verify-state.json aside and writing the new one: a missing file would lift the pause of deleting.</summary>
    [Fact]
    public void A_crash_while_a_damaged_check_state_is_replaced_does_not_lift_the_pause()
    {
        using var dir = new TempDir();
        var path = dir.Combine("verify-state.json");
        const string damaged = "{ \"a\": { \"lastOk\": false";
        File.WriteAllText(path, damaged);
        var settings = new AppSettings
        {
            LocalDataDir = dir.Path,
            Storages = [new StorageTarget { Id = "a", DisplayName = "a", Kind = StorageKind.LocalFolder, Path = dir.Combine("a") }],
        };
        var good = new VerificationState(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "full", true);

        Assert.Throws<OperationCanceledException>(() =>
            new VerificationStateStore(dir.Path) { BeforeSwap = () => throw new OperationCanceledException("crash") }.Write("b", good));

        Assert.True(File.Exists(path), "verify-state.json is gone");
        Assert.NotNull(VerificationGate.DeleteBlockedReason(settings));

        new VerificationStateStore(dir.Path).Write("b", good);
        Assert.NotNull(VerificationGate.DeleteBlockedReason(settings));                  // "a" is still unknown
        Assert.All(Directory.GetFiles(dir.Path, "verify-state.json.defekt-*"), f => Assert.Equal(damaged, File.ReadAllText(f)));
        new VerificationStateStore(dir.Path).Write("a", good);
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));
    }

    /// <summary>The request file is held by something else at first. The import steps aside only once it was asked.</summary>
    private sealed class BusyRequest(int failures) : IImportYield
    {
        public int Calls;
        public volatile bool Asked;
        public bool WorkerActive => true;
        public bool YieldRequested => Asked;
        public void RequestYield()
        {
            if (++Calls <= failures) throw Calls % 2 == 0 ? new UnauthorizedAccessException("busy") : new IOException("busy");
            Asked = true;
        }
        public void ClearYield() { }
    }

    [Fact]
    public async Task A_run_asks_the_import_again_when_the_request_file_is_locked()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var y = new BusyRequest(failures: 3);
        var c = new RunCoordinator(new AppSettings { SharePath = "share", Accounts = [Account("a")] }, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path),
            () => true, () => y.Asked ? new MemoryStream() : null, f.Clock, null, null, y, yieldWait: TimeSpan.FromSeconds(20));

        var r = await c.RunAsync(new RunRequest { Scheduled = true }, default);

        Assert.Equal(CoordinatorOutcome.Completed, r.Outcome);
        Assert.Equal(4, y.Calls);
        Assert.Equal(1, r.Report!.Summary.Added);
    }

    /// <summary>
    /// The archive is replaced while the delete pass collects its candidates. A mail that was archived again in this very pass is safe in the new
    /// archive, so the check of the store would let it go: only the pause of deleting for this run keeps it in the mailbox.
    /// </summary>
    [Fact]
    public async Task An_archive_that_is_replaced_during_the_delete_pass_stops_deleting()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-10)));
        await f.Runner().RunAsync([Account("a")]);
        using (var map = new SourceMap(f.Dir.Path, "a")) await map.RemoveAsync("Inbox", "1", default);   // the delete pass has to archive it again
        f.Clock.Advance(TimeSpan.FromDays(400));
        var flushes = 0;
        f.Store.BeforeFlush = () => { if (++flushes == 2) f.Store.ReplaceShare(); };                     // 1: end of the archive pass, 2: candidates collected

        var run = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.True(flushes >= 2);
        Assert.Empty(src.Deleted);
        Assert.Equal(0, run.Summary.Deleted);

        f.Store.BeforeFlush = null;
        var next = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);
        Assert.Equal(0, next.Summary.Deleted);                                                         // it notices the other archive at its start
        Assert.Equal(1, (await f.Runner().RunAsync([Account("a", DeleteAfter(365))])).Summary.Deleted);
    }
}
