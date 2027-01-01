using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Shared set-ups for the deduplication of an existing archive.</summary>
internal static class DedupSetups
{
    /// <summary>Archives a mailbox like version 1.3.0 did: a copy with other bytes from another source is stored again.</summary>
    public static async Task RunOldAsync(this DedupBench b, string account)
    {
        await using var store = b.OpenStore();
        using var index = b.OpenIndex();
        var parser = new OldParser();
        var runner = new ArchiveRunner(store, index, parser, new DelegateMailSourceFactory(_ => new BenchSource(account, b.Mailboxes[account])), b.Local, null, b.Clock);
        Assert.Empty((await runner.RunAccountAsync(Fixture.Account(account), new AccountRunOptions { CursorKey = account + ".pst-1", IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true }, null, default)).Errors);
    }

    /// <summary>
    /// Archives a mailbox and leaves the local data as version 1.3.0 does: an email with a known Message-ID, second and size class of the account is not stored, gets no line in the journal,
    /// and its entry in the source map is not marked in any way. (LegacyUpgradeTests use a folder that 1.3.0 has really made.)
    /// </summary>
    public static async Task RunAs130Async(this DedupBench b, string account)
    {
        var key = account + ".pst-1";
        await using (var store = b.OpenStore())
        using (var index = b.OpenIndex())
        {
            var runner = new ArchiveRunner(new NoLocate(store), index, new OldParser(), new DelegateMailSourceFactory(_ => new BenchSource(account, b.Mailboxes[account])), b.Local, null, b.Clock);
            var run = await runner.RunAccountAsync(Fixture.Account(account), new AccountRunOptions { CursorKey = key, IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true }, null, default);
            Assert.DoesNotContain(run.Errors, e => !RunNotice.IsNotice(e));
        }
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", key + ".db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        // 1.3.0 put the place of such an email into the search index only, as a place of the other one. It stays there until the index is rebuilt.
        var lines = new HashSet<string>();
        foreach (var (location, _) in b.Locations.Where(l => Directory.Exists(b.PathOf(l.Name))))
            foreach (var e in await b.JournalAsync(location)) if (e.Envelope is { } env) lines.Add($"{env.AccountId}/{env.FolderPath}/{env.SourceItemId}/{e.Sha256}");
        cmd.CommandText = "SELECT folder, item_id, sha FROM map";
        using (var r = cmd.ExecuteReader())
            while (r.Read()) if (!lines.Contains($"{account}/{r.GetString(0)}/{r.GetString(1)}/{r.GetString(2)}")) b.PlacesOnlyInTheIndex.Add($"{account}/{r.GetString(0)}");
        cmd.CommandText = "UPDATE map SET proof = NULL; DELETE FROM recheck; DELETE FROM meta WHERE key LIKE 'recheck%'";
        cmd.ExecuteNonQuery();
    }

    /// <summary>1.3.0 wrote no line for a place that was found by the Message-ID.</summary>
    internal sealed class NoLocate(ReplicatedArchiveStore inner) : IArchiveStore
    {
        public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => Task.CompletedTask;
        public Task<StorePutResult> PutAsync(MessageEnvelope e, Stream s, CancellationToken ct) => inner.PutAsync(e, s, ct);
        public Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public Task<bool> IsDurableAsync(string s, CancellationToken ct) => inner.IsDurableAsync(s, ct);
        public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> s, CancellationToken ct) => inner.VerifyDurableOnShareAsync(s, ct);
        public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> s, CancellationToken ct) => inner.MissingAsync(s, ct);
        public Task<string?> GetArchiveIdAsync(CancellationToken ct) => inner.GetArchiveIdAsync(ct);
        public Task<Stream> OpenAsync(string s, CancellationToken ct) => inner.OpenAsync(s, ct);
        public Task TombstoneAsync(string s, string r, CancellationToken ct) => inner.TombstoneAsync(s, r, ct);
        public IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct) => inner.ReadJournalAsync(ct);
        public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => inner.VerifyAsync(deep, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The parser without the comparison.</summary>
    internal sealed class OldParser : IMessageParser
    {
        private readonly Mailgrove.Index.MessageParser _inner = new();
        public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) => _inner.Parse(raw, format, knownEnvelope);
        public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => _inner.RenderSafeHtml(raw, format, allowRemoteContent);
        public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int i, Stream destination, CancellationToken ct) => _inner.ExtractAttachmentAsync(raw, format, i, destination, ct);
    }

    /// <summary>The case of the report: two PST files with the same emails. The second one has an email more, and one is in two folders.</summary>
    public static async Task<DedupBench> TwoPstFilesAsync(params (string, bool)[] locations)
    {
        var b = new DedupBench(locations);
        for (var i = 0; i < 6; i++)
        {
            var mail = new BenchMail("m" + i) { Attachments = i % 2 == 0 ? [("a.txt", "content " + i)] : [] };
            b.Put("pst-a", "a" + i, mail, 1, i < 4 ? "Inbox" : "Projects");
            b.Put("pst-b", "b" + i, mail, 2, i < 4 ? "Inbox" : "Old/Projects");
        }
        b.Put("pst-b", "only", new BenchMail("only"), 2);
        b.Put("pst-b", "b0-again", new BenchMail("m0") { Attachments = [("a.txt", "content 0")] }, 2, "Copies");
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        Assert.Equal(13, b.VisibleMails());
        return b;
    }

    /// <summary>Six pairs hidden, everything shown where it was, and a rebuilt index says the same.</summary>
    public static async Task AssertDeduplicatedAsync(this DedupBench b)
    {
        Assert.Equal(7, b.VisibleMails());
        await b.AssertNothingLostAsync(b.Visible());
        foreach (var (name, _) in b.Locations) Assert.Equal(b.Visible(), await b.RebuiltAsync(name));
        // The source maps name only copies that are shown.
        var visible = b.Visible().Select(v => v[..64]).ToHashSet();
        Assert.All(b.Maps(), m => Assert.Contains(m[^64..], visible));
    }
}

public sealed class DedupApplyTests
{
    [Fact]
    public async Task A_dry_run_counts_and_changes_nothing()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        var (archive, local) = (DedupBench.Files(b.PathOf("one")), b.Visible().Concat(b.Maps()).ToList());
        var dedupDb = File.ReadAllBytes(SecondaryDedup.PathFor(b.Local));

        var result = await b.DedupAsync(apply: false);

        Assert.Equal(DedupOutcome.Completed, result.Outcome);
        var r = result.Report!;
        Assert.Equal((13L, 6L, 0L, 0L, 0L), (r.Messages, r.Duplicates, r.Different, r.Unclear, r.Hidden));
        Assert.Equal(b.Mailboxes["pst-b"].Take(6).Sum(i => i.Mail.Bytes(2).Length), r.DuplicateBytes);
        Assert.Equal([new DedupSourceCount("pst-b", 6, r.DuplicateBytes)], r.Sources);
        Assert.Null(r.RunId);
        Assert.Equal(archive, DedupBench.Files(b.PathOf("one")));
        Assert.Equal(local, b.Visible().Concat(b.Maps()));
        Assert.Equal(dedupDb, File.ReadAllBytes(SecondaryDedup.PathFor(b.Local)));
        Assert.False(File.Exists(Path.Combine(b.Local, "runs.jsonl")) || File.Exists(Path.Combine(b.Local, "dedup-plan.db")));
    }

    [Fact]
    public async Task Apply_hides_the_copies_shows_every_place_and_changes_no_pack()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        var before = DedupBench.Files(b.PathOf("one"));

        var result = await b.DedupAsync(batch: 4);

        Assert.Equal((DedupOutcome.Completed, 6L, 0L), (result.Outcome, result.Report!.Hidden, result.Report.NotConfirmed));
        await b.AssertDeduplicatedAsync();
        var after = DedupBench.Files(b.PathOf("one"));
        Assert.All(before, f => Assert.Equal(f.Value, after[f.Key]));           // packs and older journal files are untouched
        Assert.All(after.Keys.Except(before.Keys), f => Assert.StartsWith("journal", f));

        // Every tombstone names the copy that stays, and comes after that copy got the places.
        var journal = await b.JournalAsync();
        foreach (var (t, at) in journal.Select((e, i) => (e, i)).Where(x => x.e.Type == JournalEventType.Tombstoned))
        {
            var mark = DuplicateMark.Parse(t.Reason)!;
            Assert.Equal(result.Report.RunId, mark.RunId);
            var places = journal.Take(at).Where(e => e.Sha256 == t.Sha256).Select(e => e.Envelope!.AccountId + "/" + e.Envelope.FolderPath);
            var moved = journal.Take(at).Where(e => e.Sha256 == mark.Sha256).Select(e => e.Envelope!.AccountId + "/" + e.Envelope.FolderPath).ToHashSet();
            Assert.All(places, p => Assert.Contains(p, moved));
        }
        Assert.Equal(0, (await b.DedupAsync()).Report!.Duplicates);             // nothing left to do
        await using var store = b.OpenStore();
        Assert.True((await store.VerifyAsync(true, default)).Ok);
    }

    [Theory]
    [MemberData(nameof(CrossSourceDedupTests.OtherVersions), MemberType = typeof(CrossSourceDedupTests))]
    public async Task Another_version_with_the_same_message_id_stays(string what)
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", CrossSourceDedupTests.Variant("original"), 1);
        b.Put("pst-b", "1", CrossSourceDedupTests.Variant(what), 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        var before = b.Visible();

        var r = (await b.DedupAsync()).Report!;

        Assert.Equal((0L, 0L), (r.Duplicates, r.Hidden));
        Assert.Equal(what == "unreadable" ? (0L, 1L) : (1L, 0L), (r.Different, r.Unclear));
        Assert.Equal(before, b.Visible());
        Assert.Equal([what switch
        {
            "attachment content" or "attachment name" or "attachment removed" => "attachments", "recipient" or "bcc" => "recipients", "sent copy" or "mailing list" => "delivery",
            "mailing list with footer" or "preamble" => "text", "unreadable" => "damaged", "importance" => "fields", "charset 1" or "charset 2" => "attachments+text", "sent copy with bcc" => "delivery+recipients", _ => what,
        }], [string.Join('+', r.Kinds.Select(k => k.Reason))]);
    }

    /// <summary>Two PST files with groups of emails that look alike: every one finds its partner, and each file shows as many as before.</summary>
    [Fact]
    public async Task Several_candidates_are_matched_one_by_one()
    {
        using var b = new DedupBench();
        foreach (var (account, export) in new[] { ("pst-a", 1), ("pst-b", 50) })
            for (var i = 0; i < 6; i++) b.Put(account, account + i, new BenchMail("notice") { MessageId = null, Text = "Text " + (account == "pst-a" ? i / 2 : (5 - i) / 2) }, export + i);
        b.Put("pst-b", "extra", new BenchMail("notice") { MessageId = null, Text = "Text 0" }, 90);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");

        var r = (await b.DedupAsync()).Report!;
        Assert.Equal((6L, 1L, 0L), (r.Hidden, r.Unclear, r.Different));         // the seventh of the second file has no partner and stays
        Assert.Equal([new DedupKind("unclear", "sameFolder", 1)], r.Kinds);
        Assert.Equal(7, b.VisibleMails());
        Assert.Equal((6, 7), (b.Visible().Count(v => v.Contains(" pst-a/")), b.Visible().Count(v => v.Contains(" pst-b/"))));
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
    }

    /// <summary>Without a Message-ID only the whole content counts, and two equal emails in one folder can be two emails.</summary>
    [Theory]
    [InlineData("same", "Inbox", 1, 0)]
    [InlineData("same folder", "Inbox", 0, 1)]
    [InlineData("other text", "Inbox", 0, 1)]
    public async Task Without_a_message_id(string what, string folder, int hidden, int unclear)
    {
        using var b = new DedupBench();
        var mail = new BenchMail("n") { MessageId = null };
        b.Put("pst-a", "1", mail, 1, folder);
        b.Put(what == "same folder" ? "pst-a" : "pst-b", "2", what == "other text" ? mail with { Text = "other" } : mail, 2, folder);
        await b.RunOldAsync("pst-a");
        if (what != "same folder") await b.RunOldAsync("pst-b");
        Assert.Equal(2, b.VisibleMails());

        var r = (await b.DedupAsync()).Report!;

        Assert.Equal((hidden, unclear), ((int)r.Hidden, (int)r.Unclear));
        Assert.Equal(2 - hidden, b.VisibleMails());
        await b.AssertNothingLostAsync(b.Visible());
    }

    [Fact]
    public async Task Only_the_chosen_sources_are_compared()
    {
        using var b = new DedupBench();
        foreach (var (account, export) in new[] { ("pst-a", 1), ("pst-b", 2), ("pst-c", 3) }) { b.Put(account, "1", new BenchMail("m"), export); await b.RunOldAsync(account); }

        Assert.Equal(0, (await b.DedupAsync(sources: ["pst-a"])).Report!.Duplicates);
        Assert.Equal(DedupOutcome.Refused, (await b.DedupAsync(sources: ["pst-a", "typo"])).Outcome);
        Assert.Equal(3, b.VisibleMails());
        Assert.Equal(1, (await b.DedupAsync(sources: ["pst-b", "pst-c"])).Report!.Hidden);
        Assert.Contains(DedupBench.ShaOf(new BenchMail("m"), 2) + " pst-c/Inbox", b.Visible());
        Assert.Contains(DedupBench.ShaOf(new BenchMail("m"), 1) + " pst-a/Inbox", b.Visible());

        // A later run may hide the copy that stayed: what stood for the first duplicate leads to the last copy.
        Assert.Equal(1, (await b.DedupAsync()).Report!.Hidden);
        Assert.Equal(1, b.VisibleMails());
        await b.AssertNothingLostAsync(b.Visible());
        using var db = new SecondaryDedup(b.Local);
        Assert.Equal(DedupBench.ShaOf(new BenchMail("m"), 1), db.SurvivorOf(DedupBench.ShaOf(new BenchMail("m"), 3)));
    }

    [Fact]
    public async Task The_report_file_names_every_pair_and_unclear_case_and_runs_no_formula()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", new BenchMail("m") { Subject = "=1+1; \"x\"" }, 1);
        b.Put("pst-b", "1", new BenchMail("m") { Subject = "=1+1; \"x\"" }, 2);
        b.Put("pst-a", "2", new BenchMail("v"), 1);
        b.Put("pst-b", "2", new BenchMail("v") { Text = "other" }, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        var file = b.Dir.Combine("out", "report.csv");
        await b.DedupAsync(apply: false, report: file);
        var lines = File.ReadAllLines(file);
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, l => l.StartsWith("\"duplicate\";\"\";") && l.Contains("\"'=1+1; \"\"x\"\"\"") && l.Contains("pst-b/Inbox") && l.Contains("pst-a/Inbox"));
        Assert.Contains(lines, l => l.StartsWith("\"different\";\"text\";"));
    }

    [Fact]
    public async Task Nothing_happens_while_something_else_works_with_the_archive()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await using var store = b.OpenStore();
        using var index = b.OpenIndex();
        var d = new ArchiveDeduplicator(new AppSettings { LocalDataDir = b.Local }, store, index, new Mailgrove.Index.MessageParser(), () => null);
        Assert.Equal(DedupOutcome.AlreadyRunning, (await d.RunAsync(new DedupRequest { Apply = true }, null, default)).Outcome);
        Assert.Equal(DedupOutcome.AlreadyRunning, (await d.UndoAsync("x", null, default)).Outcome);
        Assert.Null(await d.ListRunsAsync(default));
        Assert.Equal(13, b.VisibleMails());
    }

    /// <summary>GoBD mode keeps every email visible until its period ends; the lock is also known from the audit log when the settings were reset.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoBD_mode_refuses_and_changes_nothing(bool settingsKnow)
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        AuditLog.Append(b.PathOf("one"), AuditEvents.GobdOn, new { retentionYears = 10 });
        if (settingsKnow) b.Settings = new AppSettings { Gobd = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = b.Clock.GetUtcNow() } };
        var before = DedupBench.Files(b.PathOf("one"));

        foreach (var apply in new[] { false, true })
        {
            var result = await b.DedupAsync(apply);
            Assert.Equal(DedupOutcome.Refused, result.Outcome);
            Assert.Contains("6 ", result.Message);
            Assert.Equal((6L, 0L), (result.Report!.Duplicates, result.Report.Hidden));
        }
        Assert.Equal(before, DedupBench.Files(b.PathOf("one")));
        Assert.Equal(13, b.VisibleMails());

        // The store itself refuses as well, for whoever calls it.
        await using var store = b.OpenStore();
        store.JournalChain = new GobdJournalChain(() => b.Settings.GobdMode);
        await Assert.ThrowsAsync<Mailgrove.Store.ArchiveLockedException>(() => store.CommitEventsAsync([new JournalEvent
            { Type = JournalEventType.Tombstoned, Timestamp = DateTimeOffset.UtcNow, Sha256 = b.Visible()[0][..64], Reason = "x" }], default));
        Assert.Equal(before, DedupBench.Files(b.PathOf("one")));
    }

    [Fact]
    public async Task After_the_retention_period_it_works_and_is_in_the_audit_log()
    {
        using var b = new DedupBench();
        var old = new BenchMail("old") { Date = new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        b.Put("pst-a", "1", old, 1);
        b.Put("pst-b", "1", old, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        b.Settings = new AppSettings { Gobd = new GobdSettings { Enabled = true, RetentionYears = 6, EnabledAt = b.Clock.GetUtcNow() } };
        AuditLog.Append(b.PathOf("one"), AuditEvents.GobdOn, new { retentionYears = 6 });

        var run = await b.DedupAsync();
        Assert.Equal((DedupOutcome.Completed, 1L), (run.Outcome, run.Report!.Hidden));
        var undone = await b.DedupAsync(undo: run.Report.RunId);
        Assert.Equal(1, undone.Report!.Hidden);

        var audit = AuditLog.Read(b.PathOf("one")).Where(e => e.Event is AuditEvents.Dedup or AuditEvents.DedupUndo).ToList();
        Assert.Equal([AuditEvents.Dedup, AuditEvents.DedupUndo], audit.Select(e => e.Event));
        Assert.All(audit, e => Assert.Equal(run.Report.RunId, e.Details!["run"]!.GetValue<string>()));
        Assert.True(GobdChainCheck.Instance.Check(b.PathOf("one"), new IntegrityCheckOptions(false)).Ok);
    }
}
