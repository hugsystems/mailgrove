using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>What happens after a deduplication: nothing comes back by itself, deleting stays safe, and it can be undone.</summary>
public sealed class DedupAfterwardsTests
{
    /// <summary>Same PST file again: as a continued import, from the start, from the start with other bytes, and with the local state lost.</summary>
    [Theory]
    [InlineData("continued")]
    [InlineData("same bytes")]
    [InlineData("other bytes")]
    [InlineData("local state lost")]
    [InlineData("local state lost, other bytes")]
    public async Task Importing_the_same_file_again_brings_nothing_back(string how)
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await b.DedupAsync();
        var before = b.Visible();
        foreach (var account in new[] { "pst-a", "pst-b" })
        {
            if (how.Contains("other bytes")) b.Reexport(account);
            if (how != "continued") b.ForgetCursor(account + ".pst-1");
            if (how.Contains("lost"))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(Path.Combine(b.Local, "sourcemap", account + ".pst-1.db"));
                File.Delete(PrintCache.PathFor(b.Local));
            }
        }
        foreach (var account in new[] { "pst-a", "pst-b" }) Assert.Equal(0, (await b.RunAsync(account, import: true)).Added);

        Assert.Equal(before, b.Visible());
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>Emails without a Message-ID are recognised only by their bytes: the hidden copy is remembered with the one that stands for it.</summary>
    [Fact]
    public async Task A_hidden_mail_without_a_message_id_does_not_come_back()
    {
        using var b = new DedupBench();
        var mail = new BenchMail("n") { MessageId = null };
        b.Put("pst-a", "1", mail, 1);
        b.Put("pst-b", "1", mail, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        await b.DedupAsync();
        b.ForgetCursor("pst-b.pst-1");
        File.Delete(Path.Combine(b.Local, "sourcemap", "pst-b.pst-1.db"));
        Assert.Equal((0, 1), await b.RunAsync("pst-b", import: true) is var r ? (r.Added, r.Duplicates) : default);
        Assert.Equal(1, b.VisibleMails());
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
    }

    /// <summary>dedup.db is a cache: the next deduplication restores what it needs from the journal.</summary>
    [Fact]
    public async Task What_dedup_db_knew_is_restored_from_the_journal()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await b.DedupAsync();
        SecondaryDedup.Delete(b.Local);
        await b.DedupAsync();
        using var db = new SecondaryDedup(b.Local);
        Assert.Equal(b.Mailboxes["pst-a"][3] is var a ? DedupBench.ShaOf(a.Mail, 1) : "", db.SurvivorOf(DedupBench.ShaOf(b.Mailboxes["pst-b"][3].Mail, 2)));
    }

    [Fact]
    public async Task Deleting_in_the_source_needs_the_copy_that_stayed()
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        await b.DedupAsync();
        foreach (var f in Directory.GetFiles(Path.Combine(b.Local, "sourcemap"), "pst-b*")) File.Move(f, f.Replace("pst-b.pst-1", "pst-b"));   // the account is archived continuously

        Directory.Move(b.PathOf("two"), b.PathOf("away"));
        Assert.Equal(0, (await b.RunAsync("pst-b", deleteAfterDays: 30)).Deleted);
        Assert.Equal(8, b.Mailboxes["pst-b"].Count);
        Directory.Move(b.PathOf("away"), b.PathOf("two"));

        var run = await b.RunAsync("pst-b", deleteAfterDays: 30);
        Assert.Equal((8L, 0), (run.Deleted, b.Mailboxes["pst-b"].Count));
        await b.AssertDeduplicatedAsync();
    }

    [Fact]
    public async Task Undo_restores_what_was_shown_before()
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        var (visible, maps, packs) = (b.Visible(), b.Maps(), DedupBench.Files(Path.Combine(b.PathOf("one"), "packs")));
        var run = (await b.DedupAsync(batch: 2)).Report!.RunId!;

        Assert.Equal(DedupOutcome.Refused, (await b.DedupAsync(undo: "20200101T000000Z-abcdef")).Outcome);
        var undone = await b.DedupAsync(undo: run);

        Assert.Equal((DedupOutcome.Completed, 6L), (undone.Outcome, undone.Report!.Hidden));
        Assert.Equal(visible, b.Visible());
        Assert.Equal(maps, b.Maps());
        Assert.Equal(visible, await b.RebuiltAsync("one"));
        Assert.Equal(visible, await b.RebuiltAsync("two"));
        Assert.Equal(packs, DedupBench.Files(Path.Combine(b.PathOf("one"), "packs")));
        Assert.Equal(DedupOutcome.Refused, (await b.DedupAsync(undo: run)).Outcome);   // nothing left to undo
        Assert.Equal(13, (await ArchiveInspector.InspectAsync(b.PathOf("one"), null, default)).MessageCount);

        await b.DedupAsync();                                                   // and it can be done again
        await b.AssertDeduplicatedAsync();
        Assert.Equal(7, (await ArchiveInspector.InspectAsync(b.PathOf("one"), null, default)).MessageCount);
    }

    /// <summary>A hidden copy whose pack is damaged cannot be shown again. The other copy keeps its places.</summary>
    [Fact]
    public async Task Undo_leaves_a_copy_hidden_that_is_not_intact()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        var run = (await b.DedupAsync()).Report!.RunId!;
        var pack = Directory.GetFiles(b.PathOf("one"), "*.zip", SearchOption.AllDirectories).Order().Last();
        File.WriteAllBytes(pack, File.ReadAllBytes(pack)[..^400]);
        var result = await b.DedupAsync(undo: run);
        Assert.Equal((DedupOutcome.CompletedWithErrors, 0L, 6L), (result.Outcome, result.Report!.Hidden, result.Report.NotConfirmed));
        var shown = b.Visible().Where(v => v.Contains("pst-b/")).Select(v => v[65..]).ToHashSet();
        Assert.Superset(new HashSet<string> { "pst-b/Inbox", "pst-b/Old/Projects", "pst-b/Copies" }, shown);
        Assert.Equal(7, b.VisibleMails());
    }

    [Fact]
    public async Task The_runs_that_can_be_undone_are_listed()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        var run = (await b.DedupAsync()).Report!;
        await using var store = b.OpenStore();
        using var index = b.OpenIndex();
        var list = await new ArchiveDeduplicator(new AppSettings { LocalDataDir = b.Local }, store, index, new Mailgrove.Index.MessageParser(), () => new MemoryStream()).ListRunsAsync(default);
        Assert.Equal([new DedupRun(run.RunId!, 6, run.DuplicateBytes)], list);
    }
}
