using System.Diagnostics;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Index;

namespace Mailgrove.Engine.Tests;

/// <summary>The copy that stays is damaged later, very large groups, and the audit entry of a run that never came to its end.</summary>
public sealed class DedupRobustnessTests : IDisposable
{
    private readonly IDisposable _language = Mailgrove.Localization.Loc.Scope("en");
    public void Dispose() => _language.Dispose();

    /// <summary>Two PST files, deduplicated; then the pack with all the copies that stayed is damaged.</summary>
    private static async Task<(DedupBench Bench, string Run)> WithDamagedSurvivorsAsync(string how)
    {
        var b = await DedupSetups.TwoPstFilesAsync();
        var run = (await b.DedupAsync()).Report!.RunId!;
        var pack = Directory.GetFiles(b.PathOf("one"), "*.zip", SearchOption.AllDirectories).Order().First();
        var bytes = File.ReadAllBytes(pack);
        if (how == "missing") File.Delete(pack);
        else
        {
            if (how == "content") for (var i = 60; i < bytes.Length / 2; i++) bytes[i] ^= 0x5A;
            File.WriteAllBytes(pack, how == "cut" ? bytes[..^300] : bytes);
        }
        return (b, run);
    }

    [Theory]
    [InlineData("content", true)]
    [InlineData("cut", true)]
    [InlineData("cut", false)]
    [InlineData("missing", false)]
    public async Task Verify_names_the_intact_duplicate_and_how_to_show_it(string how, bool deep)
    {
        var (b, run) = await WithDamagedSurvivorsAsync(how);
        using var bench = b;
        await using var store = b.OpenStore();
        var report = await store.VerifyAsync(deep, default);
        Assert.False(report.Ok);
        var named = report.Problems.Where(p => p.EndsWith("mailgrove dedup undo " + run)).ToList();
        Assert.True(named.Count >= (how == "content" ? 1 : 6), string.Join('\n', report.Problems));
        foreach (var i in Enumerable.Range(0, 6).Where(_ => how != "content"))
            Assert.Contains($"{DedupBench.ShaOf(b.Mailboxes["pst-a"][i].Mail, 1)} is damaged, but its hidden duplicate {DedupBench.ShaOf(b.Mailboxes["pst-b"][i].Mail, 2)} is intact.", string.Join('\n', named));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("cut")]
    [InlineData("missing")]
    public async Task A_rebuilt_index_shows_the_intact_duplicate_in_place_of_the_damaged_copy(string how)
    {
        var (b, _) = await WithDamagedSurvivorsAsync(how);
        using var bench = b;
        RebuildResult result;
        await using (var store = b.OpenStore())
        using (var index = b.OpenIndex("after.db")) result = await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default);
        Assert.Contains(result.Errors, e => e.Contains("The index shows the intact duplicate"));
        await b.AssertNothingLostAsync(b.Visible("after.db"));                  // every place, and every copy that is shown can be read
        Assert.Equal(7, b.Visible("after.db").Select(v => v[..64]).Distinct().Count());
    }

    /// <summary>Damaged and no other copy: still visible with sender, subject and folder.</summary>
    [Fact]
    public async Task A_damaged_email_without_a_duplicate_stays_visible()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", new BenchMail("m"), 1);
        await b.RunAsync("pst-a");
        var pack = Directory.GetFiles(b.PathOf("one"), "*.zip", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(pack, File.ReadAllBytes(pack)[..^300]);
        await using var store = b.OpenStore();
        using var index = b.OpenIndex("after.db");
        Assert.Single((await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default)).Errors);
        var hit = Assert.Single((await index.SearchAsync(new SearchQuery { Text = "Subject" }, default)).Hits);
        Assert.Equal("Subject m", hit.Message.Envelope.Subject);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("cut")]
    [InlineData("missing")]
    public async Task Undo_shows_the_duplicates_again_when_the_other_copies_are_damaged(string how)
    {
        var (b, run) = await WithDamagedSurvivorsAsync(how);
        using var bench = b;
        var result = await b.DedupAsync(undo: run);
        Assert.Equal((DedupOutcome.CompletedWithErrors, 6L, 0L), (result.Outcome, result.Report!.Hidden, result.Report.NotConfirmed));
        Assert.Contains("damaged by now", result.Message);
        var visible = b.Visible();
        foreach (var item in b.Mailboxes["pst-b"]) Assert.Contains(DedupBench.ShaOf(item.Mail, 2) + " pst-b/" + item.Folder, visible);
        foreach (var item in b.Mailboxes["pst-a"]) Assert.Contains(DedupBench.ShaOf(item.Mail, 1) + " pst-a/" + item.Folder, visible);   // with what the journal knows
        Assert.Equal(DedupOutcome.Refused, (await b.DedupAsync(undo: run)).Outcome);           // done
    }

    /// <summary>A program that gives every email the same Message-ID.</summary>
    private static async Task<DedupBench> OneMessageIdAsync(int mails)
    {
        var b = new DedupBench();
        for (var i = 0; i < mails; i++) b.Put("pst-a", "i" + i, new BenchMail("same") { Text = "Text " + i, Date = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(i) }, 1);
        b.Put("pst-b", "i", b.Mailboxes["pst-a"][mails / 2].Mail, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        return b;
    }

    [Fact]
    public async Task Many_emails_with_one_message_id_do_not_take_quadratic_time()
    {
        using var b = await OneMessageIdAsync(1500);
        await b.DedupAsync(apply: false);                                       // all fingerprints are known now
        var time = Stopwatch.StartNew();
        var r = (await b.DedupAsync(apply: false)).Report!;
        time.Stop();
        Assert.Equal((1L, 1498L, 0L), (r.Duplicates, r.Different, r.Unclear));
        Assert.InRange(b.LastDeduplicator!.Compared, 1, 1500 * 60);              // every one with every other: 2,250,000
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(15), time.Elapsed.ToString());
    }

    [Fact]
    public async Task Comparing_can_be_cancelled_after_everything_was_read()
    {
        using var b = await OneMessageIdAsync(60);
        using var cts = new CancellationTokenSource();
        var r = await b.DedupAsync(apply: false, ct: cts.Token, progress: new SyncProgress<DedupProgress>(p => { if (p.Phase == "compare" && p.Done == p.Total && p.Messages > 0) cts.Cancel(); }));
        Assert.Equal(DedupOutcome.Cancelled, r.Outcome);
    }

    /// <summary>Several copies without a Message-ID in several folders: the same result as looking at every copy.</summary>
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task Without_a_message_id_every_folder_shows_as_many_as_before(int seed)
    {
        var random = new Random(seed);
        using var b = new DedupBench();
        foreach (var account in new[] { "pst-a", "pst-b", "pst-c" })
        {
            for (var i = 0; i < 25; i++) b.Put(account, account + i, new BenchMail("n") { MessageId = null, Text = "Text " + random.Next(2) }, random.Next(100_000), "F" + random.Next(3));
            await b.RunOldAsync(account);
        }
        var before = b.Visible().GroupBy(v => v[65..]).ToDictionary(g => g.Key, g => g.Count());
        await b.DedupAsync();
        await b.AssertNothingLostAsync(b.Visible());
        Assert.Equal(before.OrderBy(x => x.Key), b.Visible().GroupBy(v => v[65..]).ToDictionary(g => g.Key, g => g.Count()).OrderBy(x => x.Key));
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
        Assert.Equal(0, (await b.DedupAsync()).Report!.Hidden);
    }

    private static async Task<DedupBench> OldMailsWithGobdAsync(int mails)
    {
        var b = new DedupBench();
        foreach (var (account, export) in new[] { ("pst-a", 1), ("pst-b", 2) })
        {
            for (var i = 0; i < mails; i++) b.Put(account, "i" + i, new BenchMail("old" + i) { Date = new DateTimeOffset(2010, 1, 1, 0, 0, i, TimeSpan.Zero) }, export);
            await b.RunOldAsync(account);
        }
        b.Settings = new AppSettings { Gobd = new GobdSettings { Enabled = true, RetentionYears = 6, EnabledAt = b.Clock.GetUtcNow() } };
        AuditLog.Append(b.PathOf("one"), AuditEvents.GobdOn, new { retentionYears = 6 });
        return b;
    }

    /// <summary>The process is ended in the middle: the log says that it had begun.</summary>
    [Theory]
    [InlineData("verified", false)]
    [InlineData("hidden", false)]
    [InlineData("shown", true)]
    public async Task The_audit_log_knows_a_run_that_never_ended(string step, bool undo)
    {
        using var b = await OldMailsWithGobdAsync(2);
        var run = undo ? (await b.DedupAsync()).Report!.RunId! : null;
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(undo: run, crashAt: step));
        var entry = AuditLog.Read(b.PathOf("one")).Last(e => e.Event.StartsWith("dedup"));
        Assert.Equal((AuditEvents.DedupStart, undo ? "undo" : "dedup", 2), (entry.Event, entry.Details!["action"]!.GetValue<string>(), entry.Details["messages"]!.GetValue<int>()));
        Assert.True(GobdChainCheck.Instance.Check(b.PathOf("one"), new IntegrityCheckOptions(false)).Ok);
    }

    /// <summary>Without that entry nothing is hidden in GoBD mode.</summary>
    [Fact]
    public async Task Nothing_is_hidden_when_the_audit_log_cannot_be_written()
    {
        using var b = await OldMailsWithGobdAsync(2);
        File.WriteAllText(AuditLog.PathIn(b.PathOf("one")), "not an entry\n");
        var r = await b.DedupAsync();
        Assert.Equal((DedupOutcome.Refused, 0L), (r.Outcome, r.Report!.Hidden));
        Assert.DoesNotContain(await b.JournalAsync(), e => e.Type == JournalEventType.Tombstoned);
    }

    /// <summary>The retention is asked before every step, but no journal file is read for it a second time.</summary>
    [Fact]
    public async Task The_retention_reads_every_journal_file_once()
    {
        using var b = await OldMailsWithGobdAsync(12);
        Assert.Equal(12, (await b.DedupAsync(batch: 1)).Report!.Hidden);
        var files = Directory.GetFiles(b.PathOf("one"), "*.jsonl", SearchOption.AllDirectories).Length;
        Assert.InRange(b.LastChain!.FilesRead, 2, files);
        await b.AssertNothingLostAsync(b.Visible());
    }
}
