using System.Runtime.CompilerServices;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// A mailbox with folders that are read in a fixed order, each with a mark of its own like the real sources: an item is only handed out when its number is above the mark of its folder. An Outlook item
/// keeps its number when it is moved, so a folder whose mark is past it does not hand it out any more. Its id stays too, or it is a new one, as in a PST file (<see cref="Row.NewIds"/>).
/// </summary>
internal sealed class FolderSource(string accountId, SourceKind kind, List<FolderSource.Row> rows, string[] order) : IMailSource, IDeletableSource, IChangingSource, ISourceCoverage
{
    public sealed class Row(string id, string folder, int number, BenchMail mail)
    {
        public string Id { get; private set; } = id;
        public bool NewIds { get; init; }
        /// <summary>The content is a .msg file: made for the number of the export.</summary>
        public Func<int, byte[]>? Msg { get; set; }
        public int Number => number;
        public string Folder { get; set; } = folder;
        public BenchMail Mail { get; set; } = mail;
        /// <summary>The content Mailgrove has met last.</summary>
        public BenchMail? Seen { get; set; }
        public string? SeenIn { get; set; }
        public HashSet<string> Places { get; } = [folder];
        public void MoveTo(string to, BenchMail mail) { (Folder, Mail) = (to, mail); Places.Add(to); if (NewIds) Id += "'"; }
    }

    private Dictionary<string, int> _marks = [];
    public SourceKind Kind => kind;
    public SourceCursor CurrentCursor => new(accountId, JsonSerializer.Serialize(_marks));
    /// <summary>Raises the number of every export, like Outlook: never the same bytes twice.</summary>
    public int Export { get; set; }
    /// <summary>This folder cannot be opened, and that ends the listing (like IMAP).</summary>
    public string? Broken { get; init; }
    /// <summary>This folder cannot be opened and is left out (like Outlook).</summary>
    public string? Closed { get; init; }
    public bool SawEverything => Closed is null;
    /// <summary>Handed out once more at the end, as an item of the list of the source. The delete pass (without a cursor) meets it in its folder, marked as such.</summary>
    public string? Retry { get; init; }
    public Action<Row>? OnNext { get; init; }
    public Action<Row>? OnOpen { get; init; }
    public Func<Row, Task>? OnDelete { get; init; }
    public int Listings { get; private set; }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        Listings++;
        _marks = cursor is null ? [] : JsonSerializer.Deserialize<Dictionary<string, int>>(cursor.State)!;
        foreach (var folder in order.Where(f => (f != "Trash" || filter.IncludeTrash) && !filter.ExcludedFolders.Contains(f)))
        {
            if (folder == Broken) throw new IOException("NO cannot open the folder");
            if (folder == Closed) continue;
            while (rows.Where(r => r.Folder == folder && r.Number > _marks.GetValueOrDefault(folder, -1)).MinBy(r => r.Number) is { } row)
            {
                ct.ThrowIfCancellationRequested();
                OnNext?.Invoke(row);
                yield return MessageOf(row, isRetry: cursor is null && row.Id == Retry);
                _marks[folder] = row.Number;
            }
        }
        if (cursor is not null && rows.FirstOrDefault(r => r.Id == Retry) is { } listed) yield return MessageOf(listed, isRetry: true);
    }

    private SourceMessage MessageOf(Row row, bool isRetry)
    {
        var mail = row.Mail;
        var envelope = new MessageEnvelope
        {
            AccountId = accountId, FolderPath = row.Folder, SourceFolderId = row.Folder, Source = kind, SourceItemId = row.Id, Format = row.Msg is null ? MessageFormat.Eml : MessageFormat.Msg, Date = mail.Date,
            Subject = mail.Subject, From = mail.From, To = [mail.To], MessageIdHeader = mail.MessageId is { } id ? "<" + id + ">" : null,
        };
        return new SourceMessage(envelope, _ =>
        {
            OnOpen?.Invoke(row);
            (row.Seen, row.SeenIn) = (mail, row.Folder);
            var export = kind == SourceKind.OutlookStore ? ++Export : 1;
            return Task.FromResult<Stream>(new MemoryStream(row.Msg?.Invoke(export) ?? mail.Bytes(export)));
        }, FromTrash: row.Folder == "Trash", isRetry);
    }

    public Task EnsureDeletableAsync(CancellationToken ct) => Task.CompletedTask;
    public IReadOnlySet<string> LeftAlone => new HashSet<string>();
    public Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct) =>
        Task.FromResult(rows.FirstOrDefault(r => r.Id == item.SourceItemId && r.Folder == item.FolderPath) is { } row ? MessageOf(row, isRetry: false) : null);
    public Task<bool?> ExistsAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(rows.Any(r => r.Id == id));

    public async Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        foreach (var item in items)
        {
            var row = rows.Single(r => r.Id == item.SourceItemId && r.Folder == item.FolderPath);
            if (OnDelete is not null) await OnDelete(row);
            rows.Remove(row);
        }
    }
}

/// <summary>
/// Version 1.3.0 has archived an Outlook item in one folder, and has met it once more in another folder, with a changed text: it took that for a duplicate and did not store it. What is known about the
/// item in the first folder says nothing about its content now. Only when it is read, an entry of it is settled.
/// </summary>
public sealed class LegacyMovedTests
{
    private static readonly string[] Order = ["First", "Inbox", "Trash", "Project", "Old", "Last"];
    private const string Account = "moved";

    private static BenchMail Changed(string key, string text) => LegacyMails.Other(key, text);

    private static void Sql(LegacyBench b, string sql)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", Account + ".db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static AccountSettings Settings(LegacyBench b, int? deleteAfterDays, SourceKind kind) => b.Account(Account, deleteAfterDays) with { Kind = kind };

    /// <summary>A run that leaves the archive and the local data as 1.3.0 does.</summary>
    private static async Task RunAs130Async(LegacyBench b, List<FolderSource.Row> rows, SourceKind kind = SourceKind.OutlookStore)
    {
        if (File.Exists(Path.Combine(b.Local, "sourcemap", Account + ".db")))
            Sql(b, "UPDATE map SET proof = substr(sha, 1, 16); DELETE FROM recheck; INSERT OR REPLACE INTO meta (key, value) VALUES ('recheck', 'done')");
        await using (var store = b.OpenStore())
        using (var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db")))
            Assert.DoesNotContain((await new ArchiveRunner(new DedupSetups.NoLocate(store), index, new DedupSetups.OldParser(),
                    new DelegateMailSourceFactory(a => new FolderSource(a.Id, a.Kind, rows, Order) { Export = b.NextExport() }), b.Local, null, b.Clock)
                .RunAccountAsync(Settings(b, null, kind), new AccountRunOptions { AllowDelete = false }, null, default)).Errors, e => !RunNotice.IsNotice(e));
        Sql(b, "UPDATE map SET proof = NULL; DELETE FROM recheck; DELETE FROM meta WHERE key LIKE 'recheck%'");
    }

    private static async Task<(AccountRunResult Result, FolderSource Source)> RunAsync(LegacyBench b, List<FolderSource.Row> rows, bool delete, RunnerOptions? options = null, Func<int, FolderSource>? source = null,
        SourceKind kind = SourceKind.OutlookStore, int archiveOlderThanDays = 0)
    {
        FolderSource used = null!;
        await using var store = b.OpenStore();
        using var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db"));
        var result = await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a =>
        {
            var export = b.NextExport();
            used = source?.Invoke(export) ?? new FolderSource(a.Id, a.Kind, rows, Order) { Export = export };
            return used;
        }), b.Local, options, b.Clock).RunAccountAsync(Limited(Settings(b, delete ? 1 : null, kind)), new AccountRunOptions { AllowDelete = delete }, null, default);
        return (result, used);
        AccountSettings Limited(AccountSettings a) => archiveOlderThanDays == 0 ? a : a with { Retention = a.Retention with { ArchiveOlderThanDays = archiveOlderThanDays } };
    }

    /// <summary>n0 to n3 in "Inbox", and in "Old" four others with the same Message-IDs. Both folders are read by 1.3.0.</summary>
    private static async Task<List<FolderSource.Row>> SetUpAsync(LegacyBench b, SourceKind kind = SourceKind.OutlookStore)
    {
        var rows = Enumerable.Range(0, 4).Select(i => new FolderSource.Row("o" + i, "Inbox", i, new BenchMail("n" + i)))
            .Concat(Enumerable.Range(0, 4).Select(i => new FolderSource.Row("x" + i, "Old", 4 + i, Changed("n" + i, "Other " + i)))).ToList();
        await RunAs130Async(b, rows, kind);
        return rows;
    }

    private static SourceMap Map(LegacyBench b) => new(b.Local, Account);

    /// <summary>"no limit": the first run reads it. "limit": the first run does not get that far. "unreadable once": the first run meets it, but cannot read it.</summary>
    [Theory]
    [InlineData("no limit", true)]
    [InlineData("no limit", false)]
    [InlineData("limit", true)]
    [InlineData("limit", false)]
    [InlineData("unreadable once", true)]
    [InlineData("unreadable once", false)]
    public async Task A_changed_and_moved_item_is_archived_before_it_is_deleted(string how, bool delete)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        var changed = Changed("n1", "Changed 1");
        rows.Single(r => r.Id == "o1").MoveTo("Last", changed);
        await RunAs130Async(b, rows);
        using (var map = Map(b)) Assert.NotNull(await map.TryGetAsync("Last", "o1", default));
        Assert.False(await b.HoldsAsync(changed));

        await RunAsync(b, rows, delete: false, how == "limit" ? new RunnerOptions { RecheckItemsPerRun = 1 } : null, how != "unreadable once" ? null
            : export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order) { Export = export, OnOpen = r => { if (r.Id == "o1") throw new IOException("not now"); } });
        using (var map = Map(b)) Assert.Equal(how == "no limit", (await map.TryGetAsync("Last", "o1", default))!.IsProven);
        for (var run = 0; run < 3; run++) await RunAsync(b, rows, delete);

        Assert.True(await b.HoldsAsync(changed), "the changed text is not in the archive");
        Assert.Equal(!delete, rows.Any(r => r.Id == "o1"));
        using (var map = Map(b)) Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>Changed once more and moved back to the folder where its first text was archived. That entry is proven, but it is not about this content.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task An_item_that_came_back_changed_is_read_before_it_is_deleted(bool delete, bool givenUp)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        var item = rows.Single(r => r.Id == "o1");
        item.MoveTo("Last", Changed("n1", "Changed 1"));
        await RunAs130Async(b, rows);
        var last = Changed("n1", "Changed 2");
        item.MoveTo("Inbox", last);
        if (givenUp)
        {
            using (var map = Map(b)) map.Test((f, i, _) => (f, i) != ("Last", "o1"), default);
            Sql(b, "UPDATE recheck SET state = 'unreadable', attempts = 3; INSERT OR REPLACE INTO meta (key, value) VALUES ('recheck', 'done'), ('recheckNextAt', '" + b.Clock.GetUtcNow().AddDays(5).ToUnixTimeSeconds() + "')");
            await RunAsync(b, rows, delete);
            Assert.Contains(item, rows);                                         // it waits until it can be read again
            b.Clock.Advance(TimeSpan.FromDays(8));
        }
        for (var run = 0; run < 3; run++) await RunAsync(b, rows, delete);
        Assert.True(await b.HoldsAsync(last), "the last text is not in the archive");
        Assert.Equal(!delete, rows.Contains(item));
        using (var map = Map(b)) Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>
    /// An item of the list of the source that is archived already, in another folder, is entered without a look at its content. That settles nothing: with an entry that is still open it is read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retried_item_with_an_open_entry_is_read(bool delete)
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        var item = rows.Single(r => r.Id == "o1");
        item.MoveTo("Project", Changed("n1", "Changed 1"));
        await RunAs130Async(b, rows);
        item.MoveTo("Last", item.Mail);
        rows.Add(new FolderSource.Row("top", "Last", 100, new BenchMail("top")));
        Sql(b, "INSERT OR REPLACE INTO meta (key, value) VALUES ('recheck', 'done')");
        File.WriteAllText(new CursorStore(b.Local).PathFor(Account), JsonSerializer.Serialize(new { accountId = Account, state = """{"Inbox":100,"Old":100,"Project":100,"Last":99}""" }));
        // Only the archive pass runs to its end; the later looks at the mailbox are stopped.
        await RunAsync(b, rows, delete, new RunnerOptions { RecheckItemsPerRun = 1 }, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order) { Export = export, Retry = "o1" });
        for (var run = 0; run < 3; run++) await RunAsync(b, rows, delete);
        Assert.True(await b.HoldsAsync(item.Mail), "the changed text is not in the archive");
        Assert.Equal(!delete, rows.Contains(item));
    }

    /// <summary>Archived under two folders, and the entry of a third one is open: the item is where its content is proven. It is read once more, and not reported as gone.</summary>
    [Fact]
    public async Task An_item_that_is_proven_where_it_is_now_is_read_and_not_reported_as_gone()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        Sql(b, "INSERT INTO map (folder, item_id, sha, date, proof) SELECT f.column1, item_id, sha, date, NULL FROM map, (VALUES ('Project'), ('Last')) f WHERE item_id = 'o1'");
        var opened = new List<string>();
        var said = new List<string>();
        for (var run = 0; run < 3; run++)
            said.AddRange((await RunAsync(b, rows, delete: false, null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order) { Export = export, OnOpen = r => opened.Add(r.Id) })).Result.Errors);
        Assert.Equal(1, opened.Count(id => id == "o1"));
        Assert.DoesNotContain(said, e => e.Contains("not found"));
        using var map = Map(b);
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
        Assert.Null(await map.TryGetAsync("Project", "o1", default));            // nothing is claimed about a folder it is not in
        Assert.Equal(4, (await b.StoredAsync()).Count(p => Enumerable.Range(0, 4).Any(i => new MessageParser().Print(new MemoryStream(new BenchMail("n" + i).Bytes(1)), MessageFormat.Eml).IsSameAs(p))));
    }

    /// <summary>The same file was imported with another time range, and that import knows the item. It is entered here without a look at its content, so an entry that is open is not settled by that.</summary>
    [Fact]
    public async Task What_another_import_knows_settles_nothing()
    {
        using var b = new LegacyBench();
        await b.ImportAsync();
        var maps = Path.Combine(b.Local, "sourcemap");
        SqliteConnection.ClearAllPools();
        var file = new SourceMap(b.Local, LegacyMails.PstKey);
        file.Dispose();
        var range = SourceMap.RangeKey(LegacyMails.PstKey, new DateOnly(2020, 1, 1), null);
        new SourceMap(b.Local, range).Dispose();
        var other = Directory.GetFiles(maps, "*.db").Single(f => Path.GetFileNameWithoutExtension(f) == range);
        File.Copy(file.FilePath, other, overwrite: true);
        using (var c = new SqliteConnection($"Data Source={file.FilePath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE map SET folder = 'Side', proof = NULL WHERE item_id = 'P3'";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        File.Delete(new CursorStore(b.Local).PathFor(LegacyMails.PstKey));
        await b.ImportAsync();
        Assert.Contains("P3", b.Source.Opened);
        Assert.DoesNotContain("P1", b.Source.Opened);
        using var map = new SourceMap(b.Local, LegacyMails.PstKey);
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>What was read is stored for good at the next checkpoint. Until then its entry under the old folder stays, or nobody would know about the item when that fails.</summary>
    [Fact]
    public async Task An_entry_is_only_settled_when_the_email_is_stored()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        rows.Add(new FolderSource.Row("top", "Project", 100, new BenchMail("top")));                           // the archive pass is past the moved item
        await RunAs130Async(b, rows);
        rows.Single(r => r.Id == "x1").MoveTo("Project", rows.Single(r => r.Id == "x1").Mail);
        var open = new List<bool>();
        await RunAsync(b, rows, delete: false, null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order)
        {
            Export = export,
            OnOpen = r => { if (r.Id != "x2") return; using var map = Map(b); open.Add(map.IsOpen("Old", "x1")); },
        });
        Assert.Equal([true], open);
        using (var map = Map(b)) Assert.False(map.IsOpen("Old", "x1"));
    }

    /// <summary>
    /// "x1" was not stored by 1.3.0, and in a PST file it gets a new id when the user moves it. Emails that are archived already and were moved the same way are read once, and not stored again.
    /// </summary>
    [Theory]
    [InlineData("First", true, false)]
    [InlineData("First", false, false)]
    [InlineData("Trash", true, false)]
    [InlineData("Trash", false, false)]
    [InlineData("First", true, true)]
    [InlineData("First", false, true)]
    public async Task An_item_with_a_new_id_is_archived_and_known_ones_are_not_stored_twice(string target, bool delete, bool limit)
    {
        using var b = new LegacyBench();
        var rows = new List<FolderSource.Row>
        {
            new("o0", "Inbox", 0, new BenchMail("n0")) { NewIds = true }, new("o1", "Inbox", 1, new BenchMail("n1")) { NewIds = true }, new("without", "Inbox", 2, new BenchMail("w") { MessageId = null }) { NewIds = true },
            new("x1", "Old", 5, Changed("n1", "Other 1")) { NewIds = true }, new("x2", "Old", 6, Changed("n0", "Other 0")),
            new("top1", "First", 100, new BenchMail("top1")), new("top2", "Trash", 100, new BenchMail("top2")),
        };
        await RunAs130Async(b, rows);
        var moved = rows.Where(r => r.Id is "o0" or "without" or "x1").ToList();
        foreach (var row in moved) row.MoveTo(target, row.Mail);
        var stored = (await b.StoredAsync()).Count;
        var opened = new List<string>();
        for (var run = 0; run < 10; run++)
            await RunAsync(b, rows, delete, limit ? new RunnerOptions { RecheckItemsPerRun = 1 } : null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order)
                { Export = export, OnOpen = r => opened.Add(r.Id), OnDelete = async r => Assert.True(await b.HoldsAsync(r.Mail), "deleted, and not in the archive: " + r.Id) });

        Assert.True(await b.HoldsAsync(Changed("n1", "Other 1")), "the moved email is not in the archive");
        Assert.Equal(stored + 2, (await b.StoredAsync()).Count);                 // x1 and x2
        foreach (var row in moved) Assert.Equal(1, opened.Count(id => id == row.Id));
        using var map = Map(b);
        Assert.Equal((0, 0), (map.Rechecks.Open, map.Rechecks.Unreadable));
    }

    /// <summary>What the user does not want is not read on the way: a folder that is left out, the trash, emails that are not old enough yet, and nothing at all when no entry is open and the mailbox was looked through once.</summary>
    [Theory]
    [InlineData("excluded folder")]
    [InlineData("trash left out")]
    [InlineData("too young")]
    [InlineData("nothing open")]
    public async Task Moved_items_that_are_not_wanted_are_not_read(string why)
    {
        using var b = new LegacyBench { IncludeTrash = why != "trash left out", Excluded = why == "excluded folder" ? ["Project"] : [] };
        var target = why == "trash left out" ? "Trash" : "Project";
        var date = why == "too young" ? b.Clock.GetUtcNow().AddDays(-3) : new BenchMail("").Date;
        var rows = new List<FolderSource.Row>
        {
            new("o1", "Inbox", 1, new BenchMail("n1")), new("x1", "Old", 5, Changed("n1", "Other 1")), new("m", "Inbox", 2, new BenchMail("m") { Date = date }) { NewIds = true }, new("top", target, 100, new BenchMail("top")),
        };
        await RunAs130Async(b, rows);
        if (why == "nothing open") Sql(b, "UPDATE map SET proof = substr(sha, 1, 16); INSERT INTO meta (key, value) VALUES ('recheckCatchUp', 'done')");
        rows[2].MoveTo(target, rows[2].Mail);
        var opened = new List<string>();
        for (var run = 0; run < 4; run++)
            await RunAsync(b, rows, delete: false, null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order) { Export = export, OnOpen = r => opened.Add(r.Id) }, archiveOlderThanDays: why == "too young" ? 30 : 0);
        Assert.DoesNotContain("m'", opened);
        Assert.Equal(why != "nothing open", opened.Contains("x1"));
    }

    /// <summary>Known by nothing but this look at the mailbox, and it cannot be read: three attempts, then once a week, and it never keeps the reading going.</summary>
    [Fact]
    public async Task An_item_with_a_new_id_that_cannot_be_read_comes_to_an_end()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b);
        rows.Add(new FolderSource.Row("top", "First", 100, new BenchMail("top")));
        await RunAs130Async(b, rows);
        rows.Add(new FolderSource.Row("new id", "First", 5, Changed("n1", "Other 1")));
        rows.RemoveAll(r => r.Id == "x1");
        var (attempts, listings, broken) = (0, 0, true);
        async Task Run() => listings = (await RunAsync(b, rows, delete: true, null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order)
            { Export = export, OnOpen = r => { if (r.Id == "new id") { attempts++; if (broken) throw new IOException("cannot be read"); } } })).Source.Listings;
        for (var run = 0; run < 6; run++) await Run();
        Assert.InRange(attempts, 1, 12);
        Assert.Contains(rows, r => r.Id == "new id");
        using (var map = Map(b)) Assert.Equal(0, map.Rechecks.Open);
        broken = false;
        b.Clock.Advance(TimeSpan.FromDays(8));
        for (var run = 0; run < 3; run++) await Run();
        Assert.True(await b.HoldsAsync(Changed("n1", "Other 1")));
    }

    /// <summary>In IMAP the same number in another folder is another email.</summary>
    [Fact]
    public async Task An_imap_item_never_settles_an_entry_of_another_folder()
    {
        using var b = new LegacyBench();
        var rows = await SetUpAsync(b, SourceKind.Imap);
        rows.Add(new FolderSource.Row("x1", "Inbox", 50, new BenchMail("new")));
        await RunAsync(b, rows, delete: false, new RunnerOptions { RecheckItemsPerRun = 1 }, kind: SourceKind.Imap);
        using (var map = Map(b)) Assert.False((await map.TryGetAsync("Old", "x1", default))!.IsProven);
        for (var run = 0; run < 3; run++) await RunAsync(b, rows, delete: true, kind: SourceKind.Imap);
        Assert.True(await b.HoldsAsync(Changed("n1", "Other 1")));
        Assert.True(await b.HoldsAsync(new BenchMail("new")));
    }

    /// <summary>The user leaves the trash out and the server cannot open it. New mail in a folder before it is no sign that the reading gets on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trash_that_cannot_be_opened_is_left_out_also_when_new_mail_keeps_coming(bool newMail)
    {
        using var b = new LegacyBench { IncludeTrash = false };
        var rows = await SetUpAsync(b, SourceKind.Imap);
        var runs = 0;
        for (var open = true; open; runs++)
        {
            Assert.True(runs < 10, "the folders behind the trash are never read again");
            if (newMail) rows.Add(new FolderSource.Row("new" + runs, "Inbox", 100 + runs, new BenchMail("new" + runs)));
            await RunAsync(b, rows, delete: false, null, export => new FolderSource(Account, SourceKind.Imap, rows, Order) { Broken = "Trash" }, SourceKind.Imap);
            using var map = Map(b);
            open = map.Rechecks.Open > 0;
        }
        foreach (var row in rows) Assert.True(await b.HoldsAsync(row.Mail), "not in the archive: " + row.Id);
    }

    /// <summary>Looked up for every item of the mailbox. A file that has the table already gets the index too.</summary>
    [Fact]
    public async Task Entries_are_found_by_the_item_through_an_index()
    {
        using var b = new LegacyBench();
        await SetUpAsync(b);
        Sql(b, "DROP INDEX IF EXISTS recheck_item");
        Map(b).Dispose();
        using var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", Account + ".db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN SELECT folder FROM recheck WHERE item_id = 'x' AND folder <> 'y'";
        using var plan = cmd.ExecuteReader();
        Assert.True(plan.Read());
        Assert.Contains("recheck_item", plan.GetString(3));
    }

    [Theory]
    [InlineData(1)] [InlineData(11)] [InlineData(21)] [InlineData(31)]
    public async Task Items_that_are_changed_and_moved_at_random_are_archived_before_they_are_deleted(int first)
    {
        var (moves, deleted) = (0, 0);
        for (var seed = first; seed < first + 10; seed++)
        {
            var counts = await RandomAsync(seed);
            (moves, deleted) = (moves + counts.Moves, deleted + counts.Deleted);
        }
        Assert.True(moves > 40 && deleted > 10, $"{moves} moves, {deleted} deleted");
    }

    /// <summary>MAILGROVE_MOVED_SEEDS=100-199 runs other seeds as well.</summary>
    [Fact]
    public async Task More_seeds_on_request()
    {
        if (Environment.GetEnvironmentVariable("MAILGROVE_MOVED_SEEDS")?.Split('-') is not [var from, var to]) return;
        for (var seed = int.Parse(from); seed <= int.Parse(to); seed++) await RandomAsync(seed);
    }

    /// <summary>
    /// Some runs of 1.3.0 and then runs of this version, with failures, limits and lost connections. In between the user moves items to other folders and changes most of them at the same time. While 1.3.0
    /// runs, an item can also come back to a folder where it was, when 1.3.0 has met it in the other one (not in the trash, that left no trace). Later it only goes to folders that are new to it: an item that was archived in a folder and is changed there
    /// is not read again, whether it was away in between or not, and no version could tell. Some emails were skipped by an earlier version without a trace. In every second mailbox a moved item gets a new id.
    /// One that was in the trash, which the user leaves out, was reported as not found by then; when it is taken out of there later, nothing leads to it.
    /// </summary>
    private static async Task<(int Moves, int Deleted)> RandomAsync(int seed)
    {
        var random = new Random(seed);
        using var b = new LegacyBench { IncludeTrash = random.Next(2) == 0 };
        var (moves, deleted, version) = (0, 0, 0);
        var log = new List<string>();
        var rows = Enumerable.Range(0, random.Next(4, 9)).Select(i => new FolderSource.Row("i" + i, Order[random.Next(Order.Length)], i, new BenchMail("r" + i)) { NewIds = seed % 2 == 0 }).ToList();
        foreach (var folder in Order.Where(_ => random.Next(2) == 0)) rows.Add(new FolderSource.Row("top" + folder, folder, 1000, new BenchMail("top" + folder)));
        await RunAs130Async(b, rows);

        void Move(bool old)
        {
            var items = rows.Where(r => r.Id[0] == 'i').ToList();
            if (items.Count == 0) return;
            var item = items[random.Next(items.Count)];
            if (!old && item.NewIds && item.Folder == "Trash" && !b.IncludeTrash) return;
            var to = Order.Where(f => f != item.Folder && (old && item.Seen == item.Mail && item.SeenIn == item.Folder && item.Folder != "Trash" || !item.Places.Contains(f))).ToList();
            if (to.Count == 0) return;
            item.MoveTo(to[random.Next(to.Count)], random.Next(4) == 0 ? item.Mail : Changed("r" + item.Id[1..].TrimEnd('\''), $"Changed {100 + version++}"));
            log.Add($"{item.Id} to {item.Folder}: {item.Mail.Text}");
            moves++;
        }

        for (var run = random.Next(1, 4); run > 0; run--)
        {
            for (var n = random.Next(1, 4); n > 0; n--) Move(old: true);
            // 1.3.0 meets only what is above the mark of its folder: now and then a mark is lost.
            if (random.Next(3) > 0) File.Delete(new CursorStore(b.Local).PathFor(Account));
            await RunAs130Async(b, rows);
            log.Add("1.3.0; met: " + string.Join(", ", rows.Where(r => r.Seen == r.Mail && r.SeenIn == r.Folder).Select(r => r.Id)));
        }

        // The date filter of an earlier version has skipped these: the mark is past them, and nothing names them.
        for (var i = random.Next(4); i > 0; i--)
        {
            var folder = Order[random.Next(Order.Length)];
            if (rows.Any(r => r.Id == "top" + folder)) rows.Add(new FolderSource.Row("s" + i, folder, 500 + i, new BenchMail("s" + i) { MessageId = random.Next(3) == 0 ? null : "s" + i + "@example.com" }));
        }
        log.Add("skipped: " + string.Join(", ", rows.Where(r => r.Id[0] == 's').Select(r => r.Id + " in " + r.Folder)));

        var brokeOffWhileDeleting = false;                                      // then an email can be stored twice, as it always was
        for (var (run, quiet) = (0, 0); quiet < 4; run++)
        {
            Assert.True(run < 60, $"seed {seed}: no end");
            var calm = run >= 5;
            var delete = random.Next(3) == 0;
            log.Add($"run {run}{(delete ? ", deleting" : "")}");
            await RunAsync(b, rows, delete, !calm && random.Next(2) == 0 ? new RunnerOptions { RecheckItemsPerRun = random.Next(1, 4) } : null, export => new FolderSource(Account, SourceKind.OutlookStore, rows, Order)
            {
                Export = export,
                OnNext = _ => { if (!calm && random.Next(50) == 0) { brokeOffWhileDeleting |= delete; throw new SourceUnavailableException("gone", new IOException()); } },
                OnOpen = row => { var fails = !calm && random.Next(6) == 0; log.Add($"  {(fails ? "cannot open" : "open")} {row.Id} in {row.Folder}"); if (fails) throw new IOException("not now"); },
                OnDelete = async row => { deleted++; Assert.True(await b.HoldsAsync(row.Mail), $"seed {seed}: {row.Id} in {row.Folder} is deleted, and '{row.Mail.Text}' is not in the archive\n{string.Join('\n', log)}"); },
            });
            if (!calm) for (var n = random.Next(0, 3); n > 0; n--) Move(old: false);
            b.Clock.Advance(TimeSpan.FromDays(calm ? 8 : 1));
            using var map = Map(b);
            quiet = calm && map.Rechecks is { Open: 0, Unreadable: 0 } && map.RecheckState == SourceMap.RecheckDone ? quiet + 1 : 0;
        }
        var stored = await b.StoredAsync();
        foreach (var row in rows.Where(r => (r.Seen == r.Mail || r.Id[0] == 's') && (r.Folder != "Trash" || b.IncludeTrash)))
            Assert.True(stored.Any(new MessageParser().Print(new MemoryStream(row.Mail.Bytes(1)), MessageFormat.Eml).IsSameAs), $"seed {seed}: {row.Id} in {row.Folder}: '{row.Mail.Text}' is not in the archive\n{string.Join('\n', log)}");
        if (!brokeOffWhileDeleting) foreach (var copies in stored.GroupBy(p => p.Hash)) Assert.True(copies.Count() == 1, $"seed {seed}: stored twice\n{string.Join('\n', log)}");
        return (moves, deleted);
    }
}
