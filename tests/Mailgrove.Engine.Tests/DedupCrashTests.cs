using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>A deduplication, or undoing it, that stops anywhere: nothing is lost at that moment, and the next start finishes it.</summary>
public sealed class DedupCrashTests
{
    public static TheoryData<string> Steps => ["verified", "located", "indexed", "remembered", "repointed", "hidden", "removed"];
    public static TheoryData<string> UndoSteps => ["shown", "indexedAgain", "forgotten", "trimmed", "returned"];

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Stopped_after_a_step_and_started_again(string step)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(crashAt: step, batch: 4));

        await b.AssertNothingLostAsync(b.Visible());
        foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));

        await b.DedupAsync(batch: 4);
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>Not started again, but the archive runs go on: the same PST files are read again with other bytes.</summary>
    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Stopped_after_a_step_and_the_mails_are_read_again(string step)
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(crashAt: step, batch: 4));
        foreach (var account in new[] { "pst-a", "pst-b" })
        {
            b.ForgetCursor(account + ".pst-1");
            Assert.Equal(0, (await b.RunAsync(account)).Added);
        }
        await b.AssertNothingLostAsync(b.Visible());
        await b.AssertNothingLostAsync(await b.RebuiltAsync());
        await b.DedupAsync();
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>The storage location fails while a journal file is written, at the first, second, ... one.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_journal_file_that_cannot_be_written(int file)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        foreach (var target in new[] { 1, 0 })
        {
            var written = 0;
            var result = await b.DedupAsync(batch: 4, prepare: s => s.StoreAt(target).FaultHook = (stage, _) => { if (stage == StoreStage.BeforeJournalRename && ++written == file) throw new IOException("write failed"); });
            Assert.True(result.Outcome is DedupOutcome.Failed or DedupOutcome.Completed, result.Outcome.ToString());
            await b.AssertNothingLostAsync(b.Visible());
            foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));
        }
        await b.DedupAsync();
        await b.AssertDeduplicatedAsync();
    }

    [Fact]
    public async Task Cancelled_between_two_steps_and_continued()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        using var cts = new CancellationTokenSource();
        var result = await b.DedupAsync(batch: 2, ct: cts.Token, progress: new SyncProgress<DedupProgress>(p => { if (p.Phase == "apply") cts.Cancel(); }));
        Assert.Equal(DedupOutcome.Cancelled, result.Outcome);
        await b.AssertNothingLostAsync(b.Visible());
        Assert.Equal(DedupOutcome.Completed, (await b.DedupAsync(batch: 2)).Outcome);
        await b.AssertDeduplicatedAsync();
    }

    [Theory]
    [MemberData(nameof(UndoSteps))]
    public async Task Undoing_stopped_after_a_step_and_started_again(string step)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        var (visible, maps) = (b.Visible(), b.Maps());
        var run = (await b.DedupAsync()).Report!.RunId!;
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(undo: run, crashAt: step));

        foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));
        if (step != "shown") await b.AssertNothingLostAsync(b.Visible());

        await b.DedupAsync(undo: run);
        Assert.Equal(maps, b.Maps());
        foreach (var location in new[] { "one", "two" }) Assert.Equal(visible, await b.RebuiltAsync(location));
        Assert.Equal(visible, b.Visible());
    }

    /// <summary>Without a Message-ID two copies in one folder count as two emails. The folder that the unfinished run has just moved must not count for that.</summary>
    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Stopped_with_a_mail_without_a_message_id(string step)
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", new BenchMail("n") { MessageId = null }, 1);
        b.Put("pst-b", "1", new BenchMail("n") { MessageId = null }, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(crashAt: step));
        await b.DedupAsync();
        Assert.Equal(1, b.VisibleMails());
        Assert.Equal(2, b.Visible().Count);
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
    }
}
