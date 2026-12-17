using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

public class RetentionDeleteTests
{
    private static DateTimeOffset Ago(Fixture f, int days) => f.Clock.GetUtcNow().AddDays(-days);

    [Fact]
    public async Task OldDurableMessages_AreDeletedInBatches_YoungOnesStay()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a",
            Item("old1", date: Ago(f, 400)), Item("old2", date: Ago(f, 500)), Item("old3", date: Ago(f, 900)),
            Item("young", date: Ago(f, 10)));

        var report = await f.Runner(new RunnerOptions { DeleteBatchSize = 2 })
            .RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Equal(3, report.Summary.Deleted);
        Assert.Equal(["old1", "old2", "old3"], src.Deleted.Order().ToArray());
        Assert.Equal(2, src.DeleteCalls);
        Assert.Equal(4, report.Summary.Added);
    }

    [Fact]
    public async Task YoungMessage_IsDeletedLaterOnceItCrossesTheLimit()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("m", date: Ago(f, 10)));
        var account = Account("a", DeleteAfter(365));

        await f.Runner().RunAsync([account]);
        Assert.Empty(src.Deleted);

        f.Clock.Advance(TimeSpan.FromDays(400));
        var report = await f.Runner().RunAsync([account]);

        Assert.Equal(1, report.Summary.Deleted);
        Assert.Equal(["m"], src.Deleted);
    }

    [Fact]
    public async Task ShareUnavailableDuringRun_NothingIsDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        f.Store.ShareAvailable = false;

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Empty(src.Deleted);
        Assert.Equal(0, src.DeleteCalls);
        Assert.Equal(0, report.Summary.Deleted);
        Assert.NotEmpty(report.Summary.Errors);
    }

    [Fact]
    public async Task ShareLostAfterFlush_NothingDeleted_ThenDeletedOnNextRunWhenShareIsBack()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        var account = Account("a", DeleteAfter(365));
        f.Store.AfterFlush = () => f.Store.ShareAvailable = false;

        var first = await f.Runner().RunAsync([account]);

        Assert.Empty(src.Deleted);
        Assert.Equal(0, first.Summary.Deleted);

        f.Store.AfterFlush = null;
        f.Store.ShareAvailable = true;
        var second = await f.Runner().RunAsync([account]);

        Assert.Equal(1, second.Summary.Deleted);
        Assert.Equal(["1"], src.Deleted);
    }

    [Fact]
    public async Task MessageNotDurable_IsNotDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        f.Store.NeverDurable = true;

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Empty(src.Deleted);
        Assert.Equal(0, report.Summary.Deleted);
    }

    [Fact]
    public async Task DeleteDisabled_NeverDeletes()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));

        await f.Runner().RunAsync([Account("a")]);

        Assert.Empty(src.Deleted);
    }

    [Fact]
    public async Task SourceNotDeletable_IsIgnoredWithoutError()
    {
        using var f = new Fixture();
        f.Add("a", Item("1", date: Ago(f, 900)));

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Empty(report.Summary.Errors);
        Assert.Equal(0, report.Summary.Deleted);
    }

    [Fact]
    public async Task MessageWithoutDate_IsNeverDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: null));

        await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Empty(src.Deleted);
    }

    [Fact]
    public async Task DryRun_OnlyCounts()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)), Item("2", date: Ago(f, 5)));
        var account = Account("a", DeleteAfter(365));

        var report = await f.Runner().RunAsync([account], dryRunDelete: true);

        Assert.Equal(1, report.WouldDelete);
        Assert.Equal(0, report.Summary.Deleted);
        Assert.Equal(0, src.DeleteCalls);

        // A real run afterwards still deletes the message.
        var real = await f.Runner().RunAsync([account]);
        Assert.Equal(1, real.Summary.Deleted);
    }

    [Fact]
    public async Task PermanentFlag_IsForwarded()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));

        await f.Runner().RunAsync([Account("a", DeleteAfter(365, permanent: true))]);

        Assert.True(src.LastPermanent);
    }

    [Fact]
    public async Task DeleteFailure_KeepsMessagePendingAndReportsError()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: Ago(f, 900)));
        src.FailDelete = true;
        var account = Account("a", DeleteAfter(365));

        var first = await f.Runner().RunAsync([account]);
        Assert.Equal(0, first.Summary.Deleted);
        Assert.NotEmpty(first.Summary.Errors);

        src.FailDelete = false;
        var second = await f.Runner().RunAsync([account]);
        Assert.Equal(1, second.Summary.Deleted);
    }

    [Fact]
    public async Task DuplicateAtSecondLocation_IsAlsoDeleted()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a",
            Item("1", folder: "Inbox", date: Ago(f, 900), subject: "S", body: "B"),
            Item("2", folder: "Archive", date: Ago(f, 900), subject: "S", body: "B"));

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(365))]);

        Assert.Equal(2, report.Summary.Deleted);
        Assert.Equal(["1", "2"], src.Deleted.Order().ToArray());
    }
}
