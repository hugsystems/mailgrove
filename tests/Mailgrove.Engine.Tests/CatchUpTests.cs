using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Localization;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// The date filter of earlier versions could skip emails in Outlook, and the mark of the folder went past them. Nothing names them, so every Outlook account that is there already is looked through once
/// after the update, also when no entry of it is open.
/// </summary>
public sealed class CatchUpTests
{
    private static readonly string[] Order = ["First", "Inbox", "Trash", "Last"];
    private const string Id = "catchup";
    private readonly List<string> _opened = [];
    private readonly List<string> _said = [];

    private static FolderSource.Row Row(string id, string folder, int number, bool messageId = true) => new(id, folder, number, new BenchMail(id) { MessageId = messageId ? id + "@example.com" : null }) { NewIds = true };

    private static string MapFile(LegacyBench b) => Path.Combine(b.Local, "sourcemap", Id + ".db");

    private static void Sql(LegacyBench b, string sql)
    {
        using var c = new SqliteConnection($"Data Source={MapFile(b)};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>A run; the number of times the mailbox was listed (1: the archive pass only, with deleting one more).</summary>
    private async Task<int> RunAsync(LegacyBench b, List<FolderSource.Row> rows, RunnerOptions? options = null, Func<int, FolderSource>? source = null, SourceKind kind = SourceKind.OutlookStore,
        AccountRunOptions? run = null, CancellationToken ct = default)
    {
        FolderSource used = null!;
        _opened.Clear();
        _said.Clear();
        await using var store = b.OpenStore();
        using var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db"));
        var r = await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a =>
            used = source?.Invoke(b.NextExport()) ?? new FolderSource(a.Id, a.Kind, rows, Order) { Export = b.NextExport(), OnOpen = x => _opened.Add(x.Id) }), b.Local, options, b.Clock)
            .RunAccountAsync(b.Account(Id) with { Kind = kind }, run ?? new AccountRunOptions { AllowDelete = false }, null, ct);
        _said.AddRange(r.Errors.Where(RunNotice.IsNotice).Select(e => e[RunNotice.Prefix.Length..]));
        Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
        return used.Listings;
    }

    /// <summary>What a version before left behind: "1.3.0", or a build of 1.3.1 that has done its reading already, with nothing left to check.</summary>
    private static void AsLeftBy(LegacyBench b, string version) =>
        Sql(b, "UPDATE map SET proof = substr(sha, 1, 16); DELETE FROM recheck; DELETE FROM meta WHERE key LIKE 'recheck%';" + (version == "1.3.0" ? "" : "INSERT INTO meta (key, value) VALUES ('recheck', 'done'), ('recheckPass', '9')"));

    private async Task<List<FolderSource.Row>> SetUpAsync(LegacyBench b, string version = "1.3.1", int skipped = 1)
    {
        var rows = new List<FolderSource.Row> { Row("a", "Inbox", 1), Row("b", "Inbox", 2, messageId: false), Row("late", "Inbox", 1000), Row("top", "First", 1000) };
        await RunAsync(b, rows);
        AsLeftBy(b, version);
        for (var i = 0; i < skipped; i++) rows.Add(Row("skipped" + i, "Inbox", 10 + i, messageId: i % 2 == 0));
        return rows;
    }

    private static async Task AssertHoldsOnceAsync(LegacyBench b, List<FolderSource.Row> rows)
    {
        foreach (var row in rows) Assert.True(await b.HoldsAsync(row.Mail), "not in the archive: " + row.Id);
        foreach (var copies in (await b.StoredAsync()).GroupBy(p => p.Hash)) Assert.Single(copies);
    }

    [Theory]
    [InlineData("1.3.0", true)]
    [InlineData("1.3.0", false)]
    [InlineData("1.3.1", true)]
    [InlineData("1.3.1", false)]
    public async Task A_skipped_email_is_caught_up_once(string version, bool includeTrash)
    {
        using var b = new LegacyBench { IncludeTrash = includeTrash };
        var rows = await SetUpAsync(b, version);
        Assert.Equal(2, await RunAsync(b, rows));
        Assert.Equal(["skipped0"], _opened);
        Assert.Equal(["1 email that Mailgrove did not know in its folder yet was read and compared with the archive. An earlier version may have skipped it, or it was moved.",
            "1 email that was missing is in the archive now."], _said);
        await AssertHoldsOnceAsync(b, rows);
        for (var run = 0; run < 3; run++)
        {
            b.Clock.Advance(TimeSpan.FromDays(8));
            rows.Add(Row("skipped later" + run, "Inbox", 20 + run));             // no reason to look again
            Assert.Equal(1, await RunAsync(b, rows));
            Assert.Empty(_opened);
            Assert.Empty(_said);
        }
    }

    /// <summary>Known since long and moved by the user; in a PST file it has a new id. It is read once, and there is no second copy, also without a Message-ID.</summary>
    [Theory]
    [InlineData("First")]
    [InlineData("Trash")]
    public async Task Known_emails_that_were_moved_are_not_stored_twice(string target)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b, skipped: 0);
        rows.Add(Row("deleted", "Trash", 1000));
        await RunAsync(b, rows);
        AsLeftBy(b, "1.3.1");                                                   // the mark of the trash is past them too
        foreach (var row in rows.Where(r => r.Id is "a" or "b").ToList()) row.MoveTo(target, row.Mail);
        await RunAsync(b, rows);
        Assert.Equal(["a'", "b'"], _opened);
        Assert.StartsWith("2 emails that Mailgrove did not know in their folder yet were read and compared", Assert.Single(_said));
        await AssertHoldsOnceAsync(b, rows);
        Assert.Equal(1, await RunAsync(b, rows));
        Assert.Equal(5, (await b.StoredAsync()).Count(p => rows.Any(r => new MessageParser().Print(new MemoryStream(r.Mail.Bytes(1)), MessageFormat.Eml).IsSameAs(p))));
    }

    /// <summary>A part per run, with a stop by the user in between. It ends with a look at the whole mailbox in one run, because emails can be moved while the parts are read.</summary>
    [Fact]
    public async Task It_goes_on_over_several_runs()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b, skipped: 7);
        var all = new List<string>();
        var limit = new RunnerOptions { RecheckItemsPerRun = 2 };
        await RunAsync(b, rows, limit);
        all.AddRange(_opened);
        Assert.Equal(2, all.Count);
        Assert.Contains("The rest of the mailbox is checked in the next runs.", _said);

        using (var stop = new CancellationTokenSource())
            await RunAsync(b, rows, source: export => new FolderSource(Id, SourceKind.OutlookStore, rows, Order)
                { Export = export, OnOpen = r => { if (all.Count == 4) { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); } all.Add(r.Id); } }, ct: stop.Token);
        Assert.Equal(4, all.Count);
        // Moved to a folder that the pass has read already.
        rows.Single(r => r.Id == "skipped6").MoveTo("First", rows.Single(r => r.Id == "skipped6").Mail);
        var runs = 0;
        while (await RunAsync(b, rows, limit) > 1) { all.AddRange(_opened); Assert.True(++runs < 8, "does not end"); }
        Assert.Equal(["skipped0", "skipped1", "skipped2", "skipped3", "skipped4", "skipped5", "skipped6'"], all.Order());
        await AssertHoldsOnceAsync(b, rows);
    }

    /// <summary>A folder that never opens, an email that never can be read, or a mailbox that breaks off every time: it comes to an end. When it works again before, the emails are caught up.</summary>
    [Theory]
    [InlineData("folder", false)]
    [InlineData("folder", true)]
    [InlineData("email", false)]
    [InlineData("email", true)]
    [InlineData("breaks off", false)]
    [InlineData("breaks off", true)]
    [InlineData("on the list", false)]
    [InlineData("on the list", true)]
    public async Task It_comes_to_an_end_when_something_can_never_be_read(string what, bool worksAgain)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        var broken = true;
        var arrived = 0;
        FolderSource Source(int export) => new(Id, SourceKind.OutlookStore, rows, Order)
        {
            Export = export, Closed = broken && what == "folder" ? "Inbox" : null, Retry = broken && what == "on the list" ? "skipped0" : null,
            OnNext = r => { if (broken && what == "breaks off" && r.Id == "skipped0") throw new SourceUnavailableException("gone", new IOException()); },
            OnOpen = r => { if (broken && r.Id == "skipped0" && what == "on the list") throw new SourceExportException("no", new IOException()); if (broken && r.Id == "skipped0") throw new IOException("cannot be read"); },
        };
        async Task<int> Next()
        {
            // New mail in front of it in every run looks like progress.
            rows.Add(Row("new" + arrived, "First", 2000 + arrived++, true));
            FolderSource used = null!;
            await using var store = b.OpenStore();
            using var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db"));
            var r = await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(_ => used = Source(b.NextExport())), b.Local, null, b.Clock)
                .RunAccountAsync(b.Account(Id) with { Kind = SourceKind.OutlookStore }, new AccountRunOptions { AllowDelete = false }, null, default);
            Assert.False(r.Aborted);
            b.Clock.Advance(TimeSpan.FromDays(1));
            return used.Listings;
        }
        for (var run = 0; run < 3; run++) await Next();
        if (worksAgain)
        {
            broken = false;
            for (var run = 0; run < 16; run++) await Next();
            await AssertHoldsOnceAsync(b, rows);
        }
        else for (var run = 0; run < 50; run++) await Next();
        using (var map = new SourceMap(b.Local, Id)) Assert.True(map.CaughtUp);
        // What cannot be read is tried once a week, as before; nothing else goes on.
        var looks = 0;
        for (var run = 0; run < 14; run++) if (await Next() > 1) looks++;
        Assert.InRange(looks, 0, !worksAgain && what == "email" ? 2 : 0);
    }

    /// <summary>An account that this version has begun itself has nothing to catch up. Without its source map, but with a cursor, it is not a new one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_account_is_not_looked_through(bool mapLost)
    {
        using var b = new LegacyBench();
        var rows = new List<FolderSource.Row> { Row("a", "Inbox", 1), Row("b", "Inbox", 2, messageId: false) };
        Assert.Equal(1, await RunAsync(b, rows));
        if (mapLost) File.Delete(MapFile(b));
        rows.Add(Row("skipped", "Inbox", 0));
        Assert.Equal(mapLost ? 2 : 1, await RunAsync(b, rows));
        Assert.Equal(mapLost, _opened.Contains("skipped"));
        Assert.Equal(1, await RunAsync(b, rows));
        foreach (var copies in (await b.StoredAsync()).GroupBy(p => p.Hash)) Assert.Single(copies);
    }

    /// <summary>
    /// 1.3.0 was started once more after the look was over, and has skipped an email again. What it archived is entered without a proof, which this version never does: so the mailbox is looked through again.
    /// Once, and not for entries of this version, also when the deduplication has changed them.
    /// </summary>
    [Fact]
    public async Task An_older_version_in_between_starts_it_again()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        await RunAsync(b, rows);
        Assert.Equal(1, await RunAsync(b, rows));

        rows.Add(Row("by 1.3.0", "Inbox", 2000));
        await RunAsync(b, rows);
        Sql(b, "UPDATE map SET proof = NULL WHERE item_id = 'by 1.3.0'");
        rows.Add(Row("skipped again", "Inbox", 1500));
        await RunAsync(b, rows);
        Assert.Contains("skipped again", _opened);
        await AssertHoldsOnceAsync(b, rows);

        using (var map = new SourceMap(b.Local, Id))
        {
            var sha = (await map.TryGetAsync("Inbox", "a", default))!.Sha256;
            SourceMap.RepointItems(b.Local, [("Inbox", "a", sha, (await map.TryGetAsync("Inbox", "b", default))!.Sha256)], null, default);
        }
        for (var run = 0; run < 3; run++)
        {
            rows.Add(Row("new" + run, "Inbox", 3000 + run));
            Assert.Equal(1, await RunAsync(b, rows));
        }
    }

    /// <summary>An email that is in the quarantine is left alone here as well, until the user takes it out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_quarantine_is_respected(bool quarantined)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        if (quarantined)
            File.WriteAllText(new QuarantineStore(b.Local).QuarantinePath, System.Text.Json.JsonSerializer.Serialize(new QuarantineEntry(Id, "Inbox", "skipped0", b.Clock.GetUtcNow(), 3, "no"), SettingsService.CompactJsonOptions) + "\n");
        await RunAsync(b, rows);
        Assert.Equal(quarantined ? [] : ["skipped0"], _opened);
        Assert.Equal(1, await RunAsync(b, rows));
    }

    /// <summary>A pass that a build before had begun did not look for these emails in its first part, so it does not count.</summary>
    [Fact]
    public async Task A_pass_that_was_on_its_way_at_the_update_does_not_count()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        Sql(b, "UPDATE meta SET value = 'retrying' WHERE key = 'recheck'");
        File.WriteAllText(Path.Combine(b.Local, "cursors", Id + ".recheck.json"), """{"accountId":"catchup","state":"{\"First\":1000,\"Inbox\":500}","processed":9}""");
        for (var run = 0; run < 3; run++) await RunAsync(b, rows);
        await AssertHoldsOnceAsync(b, rows);
    }

    [Theory]
    [InlineData("imap")]
    [InlineData("import")]
    public async Task Other_sources_are_not_looked_through(string what)
    {
        using var b = new LegacyBench();
        var (kind, run) = what == "imap" ? (SourceKind.Imap, null) : (SourceKind.OutlookStore, new AccountRunOptions { CursorKey = Id, IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true });
        var rows = new List<FolderSource.Row> { Row("a", "Inbox", 1), Row("late", "Inbox", 1000) };
        await RunAsync(b, rows, kind: kind, run: run);
        AsLeftBy(b, "1.3.1");
        rows.Add(Row("skipped", "Inbox", 5));
        Assert.Equal(1, await RunAsync(b, rows, kind: kind, run: run));
        Assert.Empty(_opened);
    }

    /// <summary>What could not be read has no entry of an earlier version, and the notices do not say so. In both languages.</summary>
    [Theory]
    [InlineData("en", "1 email that an earlier version may have skipped could not be read.", "1 email that could not be read is no longer in its old place")]
    [InlineData("de", "1 Mail, die eine frühere Version vielleicht übersprungen hat, war nicht lesbar.", "1 Mail, die nicht lesbar war, liegt nicht mehr an ihrem alten Platz")]
    public async Task The_notices_are_about_skipped_emails(string language, string unreadable, string gone)
    {
        using var b = new LegacyBench();
        using var scope = Loc.Scope(language);
        var rows = await SetUpAsync(b);
        var said = new List<string>();
        async Task Run(bool fails) { await RunAsync(b, rows, source: export => new FolderSource(Id, SourceKind.OutlookStore, rows, Order) { Export = export, OnOpen = _ => { if (fails) throw new IOException("no"); } }); said.AddRange(_said); }
        for (var run = 0; run < 4; run++) await Run(fails: true);
        Assert.Contains(said, t => t.StartsWith(unreadable));
        rows.RemoveAll(r => r.Id == "skipped0");
        b.Clock.Advance(TimeSpan.FromDays(8));
        for (var run = 0; run < 3; run++) await Run(fails: false);
        Assert.Contains(said, t => t.StartsWith(gone));
        Assert.DoesNotContain(said, t => t.Contains("compared") || t.Contains("verglichen"));
    }
}
