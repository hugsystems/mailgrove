using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Index;
using Mailgrove.Sources.Outlook;
using MailKit;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Entries of version 1.3.0 in the source map, with the real Outlook and IMAP sources: the second look at the mailbox has a cursor of its own, opens only what is open, and changes neither
/// the cursor of the account nor its list of unreadable items.
/// </summary>
internal static class OlderEntries
{
    /// <summary>The entry of <paramref name="item"/> names the email of <paramref name="other"/>, as 1.3.0 wrote it for an email it did not store.</summary>
    public static void Mistake(string dir, string account, string item, string other)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "sourcemap", account + ".db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE map SET sha = (SELECT sha FROM map WHERE item_id = $o), proof = NULL WHERE item_id = $i; DELETE FROM meta WHERE key LIKE 'recheck%'";
        cmd.Parameters.AddWithValue("$i", item);
        cmd.Parameters.AddWithValue("$o", other);
        Assert.InRange(cmd.ExecuteNonQuery(), 1, 3);   // the entry, and what stood in meta
    }

    public static async Task<SourceMapEntry> EntryAsync(string dir, string account, string folder, string item)
    {
        using var map = new SourceMap(dir, account);
        return (await map.TryGetAsync(folder, item, default))!;
    }
}

public sealed class OlderEntriesOutlookTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly OutlookArchive _a = new();
    private FakeOutlook Outlook => _a.Outlook;
    private readonly List<string> _exported = [];

    public void Dispose() => _a.Dispose();

    private async Task<RunReport> SetUpAsync()
    {
        for (var i = 0; i < 6; i++) Outlook.Add(i < 3 ? "Inbox" : "Old", "E" + i, T0.AddDays(i));
        Outlook.Add("Old", "U", null);                                          // without a receive date
        var bad = Outlook.Add("Inbox", "X", T0.AddDays(1).AddHours(1));
        bad.Fail["*"] = FakeOutlook.Failed;                                     // on the list of the account
        var first = await _a.RunAsync();
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _exported.Add };
        return first;
    }

    [Fact]
    public async Task Only_open_items_are_exported_and_the_cursor_of_the_account_stays()
    {
        await SetUpAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E1", "E0");
        OlderEntries.Mistake(_a.Dir, "ol", "U", "E0");
        var (state, attempts) = (_a.State.Where(s => !s.Key.Contains(OutlookArchive.RetryKey)).OrderBy(s => s.Key).ToList(), _a.Attempts("X"));

        var run = await _a.RunAsync();

        Assert.Equal(["E1", "U"], _exported.Order());
        Assert.Equal(state, _a.State.Where(s => !s.Key.Contains(OutlookArchive.RetryKey)).OrderBy(s => s.Key));
        Assert.Equal(attempts + 1, _a.Attempts("X"));                           // one more run, not two
        Assert.False(File.Exists(new CursorStore(_a.Dir).PathFor("ol.recheck")));
        foreach (var (folder, id) in new[] { ("Inbox", "E1"), ("Old", "U") })
        {
            var entry = await OlderEntries.EntryAsync(_a.Dir, "ol", folder, id);
            Assert.True(entry.IsProven);
            Assert.NotEqual((await OlderEntries.EntryAsync(_a.Dir, "ol", "Inbox", "E0")).Sha256, entry.Sha256);
        }
        Assert.Contains(run.Summary.Errors, e => e.Contains("2 emails were read again"));

        _exported.Clear();
        await _a.RunAsync();
        Assert.Empty(_exported);
    }

    /// <summary>Outlook stops answering in the second look: the run has done its work by then and ends normally, and goes on from there the next time.</summary>
    [Fact]
    public async Task Outlook_that_stops_answering_does_not_fail_the_run()
    {
        await SetUpAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E4", "E0");
        var looks = 0;
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { _exported.Add(id); if (id == "E4" && ++looks == 1) throw new TimeoutException("Outlook does not answer (export)"); } };
        var run = await _a.RunAsync();
        Assert.False(run.Accounts.Single().Aborted);
        Assert.False((await OlderEntries.EntryAsync(_a.Dir, "ol", "Old", "E4")).IsProven);
        await _a.RunAsync();
        Assert.True((await OlderEntries.EntryAsync(_a.Dir, "ol", "Old", "E4")).IsProven);
    }

    /// <summary>
    /// Outlook lists the store to its end, but one folder could not be opened, or an item in it could not be looked at. What is in there is not gone, and it is read when that works again.
    /// </summary>
    [Theory]
    [InlineData("folder")]
    [InlineData("item")]
    public async Task What_outlook_could_not_list_is_not_gone(string what)
    {
        await SetUpAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E4", "E0");
        var item = Outlook["Old"].Items.Single(i => i.Id == "E4");
        if (what == "item") item.Fail["*"] = FakeOutlook.Failed;
        else _a.Wrap = s => new HookedSession(s) { ClosedFolder = "Old" };
        await _a.RunAsync();
        using (var map = new SourceMap(_a.Dir, "ol")) Assert.Equal(0, map.Rechecks.Gone);

        item.Fail.Clear();
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _exported.Add };
        for (var run = 0; run < 3; run++) await _a.RunAsync();
        Assert.Contains("E4", _exported);
        Assert.True((await OlderEntries.EntryAsync(_a.Dir, "ol", "Old", "E4")).IsProven);
    }

    private RecheckCounts Counts() { using var map = new SourceMap(_a.Dir, "ol"); return map.Rechecks; }

    /// <summary>
    /// "First" is read before "Inbox" and holds a newer email. An item that the user moves there while a pass is past it already is older than the mark of that folder, so this pass does not meet
    /// it. It is not gone: another look from the start finds it.
    /// </summary>
    [Theory]
    [InlineData("between two runs", "First")]
    [InlineData("between two runs", "Deleted Items")]
    [InlineData("while the pass runs", "First")]
    [InlineData("while the pass runs", "Deleted Items")]
    public async Task An_item_moved_to_a_folder_that_the_pass_has_read_is_not_gone(string when, string target)
    {
        Outlook.TrashPath = "Deleted Items";
        Outlook.Add("Deleted Items", "D", T0.AddDays(50));
        Outlook.Add("First", "F", T0.AddDays(50));
        for (var i = 0; i < 4; i++) Outlook.Add(i < 3 ? "Inbox" : "Old", "E" + i, T0.AddDays(i));
        await _a.RunAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E1", "E0");
        OlderEntries.Mistake(_a.Dir, "ol", "E3", "E0");
        void Move() => Outlook.Move(Outlook["Old"].Items.Single(i => i.Id == "E3"), target);
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { _exported.Add(id); if (id == "E1" && when == "while the pass runs") Move(); } };
        if (when == "between two runs") _a.Options = new RunnerOptions { RecheckItemsPerRun = 1 };
        await _a.RunAsync();
        Assert.Equal("E1", _exported[0]);
        if (when == "between two runs") { Assert.Single(_exported); Move(); }
        _a.Options = null;
        Assert.Equal(0, Counts().Gone);
        for (var run = 0; run < 3; run++) Assert.DoesNotContain((await _a.RunAsync()).Summary.Errors, e => e.Contains("not found"));

        Assert.Equal(["E1", "E3"], _exported);
        Assert.Equal(1, _a.Copies("E3"));
        Assert.Equal(new RecheckCounts(0, 0, 0), Counts());
    }

    /// <summary>The mark went past it because of the date filter, nothing is open and nothing is deleted. A build of 1.3.1 before this one has finished its reading here already.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_that_the_date_filter_has_skipped_is_caught_up(bool hasMessageId)
    {
        (_a.Compares, Outlook.NewIdOnMove) = (true, true);
        foreach (var (id, day) in new[] { ("E0", 0), ("E1", 1), ("late", 100) }) Outlook.Add("Inbox", id, T0.AddDays(day));
        Outlook.Add("First", "F", T0.AddDays(100));
        await _a.RunAsync();
        using (var c = new SqliteConnection($"Data Source={Path.Combine(_a.Dir, "sourcemap", "ol.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM meta WHERE key = 'recheckCatchUp'";
            cmd.ExecuteNonQuery();
        }
        Outlook.Add("Inbox", "skipped", T0.AddDays(50)).HasMessageId = hasMessageId;
        Outlook.Move(Outlook["Inbox"].Items.Single(i => i.Id == "E1"), "First");
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _exported.Add };
        var added = (await _a.RunAsync()).Summary.Added;
        Assert.Equal(["E1'", "skipped"], _exported.Order());
        Assert.Equal((1, 1, 0), (added, _a.Copies("skipped"), _a.Copies("E1'")));
        _exported.Clear();
        await _a.RunAsync();
        Assert.Empty(_exported);
    }

    /// <summary>In a PST file the moved item has a new id, so nothing leads from its entry to it. It is older than the mark of the folder, and no entry names it: only this look at the mailbox can find it.</summary>
    [Theory]
    [InlineData("before the first run", "First", false)]
    [InlineData("before the first run", "Deleted Items", false)]
    [InlineData("between two runs", "First", false)]
    [InlineData("between two runs", "Deleted Items", false)]
    [InlineData("while the pass runs", "First", false)]
    [InlineData("while the pass runs", "Deleted Items", false)]
    [InlineData("before the first run", "First", true)]
    [InlineData("between two runs", "First", true)]
    [InlineData("while the pass runs", "First", true)]
    public async Task An_item_that_got_a_new_id_when_it_was_moved_is_read(string when, string target, bool delete)
    {
        (Outlook.TrashPath, Outlook.NewIdOnMove, _a.Compares) = ("Deleted Items", true, true);
        Outlook.Add("Deleted Items", "D", T0.AddDays(50));
        Outlook.Add("First", "F", T0.AddDays(50));
        for (var i = 0; i < 4; i++) Outlook.Add(i < 3 ? "Inbox" : "Old", "E" + i, T0.AddDays(i));
        await _a.RunAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E1", "E0");
        OlderEntries.Mistake(_a.Dir, "ol", "E3", "E0");
        var item = Outlook["Old"].Items.Single(i => i.Id == "E3");
        item.Text = " not archived yet";
        _a.DeleteFromSource = delete;                                           // a dry run: the number is what would be deleted
        void Move() => Outlook.Move(item, target);
        if (when == "before the first run") Move();
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { _exported.Add(id); if (id == "E1" && when == "while the pass runs") Move(); } };
        if (when == "between two runs") _a.Options = new RunnerOptions { RecheckItemsPerRun = 1 };
        await _a.RunAsync();
        if (when == "between two runs") Move();
        _a.Options = null;
        RunReport last = null!;
        for (var run = 0; run < 4; run++) last = await _a.RunAsync();

        Assert.Equal(1, _exported.Count(id => id == "E3'"));
        Assert.Equal(1, _a.Copies("E3'"));
        Assert.Equal(0, Counts().Open + Counts().Unreadable);
        if (delete) Assert.Equal(5, last.WouldDelete);                          // all but the one in the trash
    }

    /// <summary>Really deleted, and no look at the mailbox comes to its end in one run: nothing is called gone, the reading ends all the same, and the notice says why.</summary>
    [Fact]
    public async Task What_only_interrupted_passes_did_not_find_is_reported_as_not_checked()
    {
        await SetUpAsync();
        Outlook["Inbox"].Items.Single(i => i.Id == "X").Fail.Clear();
        await _a.RunAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E4", "E0");
        Outlook.Remove(Outlook["Old"].Items.Single(i => i.Id == "E4"));
        var (runs, looks, said) = (0, 0, new List<string>());
        // Every other run ends in the middle of the second look at the mailbox.
        _a.Wrap = s => new HookedSession(s) { BeforeUndated = folder => { if (folder == "Old" && ++looks == 2 && runs % 2 == 0) throw new TimeoutException("Outlook does not answer"); } };
        for (; runs < 14; runs++)
        {
            looks = 0;
            said.AddRange((await _a.RunAsync()).Summary.Errors);
            Assert.Equal(0, Counts().Gone);
        }
        Assert.Equal(new RecheckCounts(0, 0, 1), Counts());
        Assert.Equal(1, looks);                                                 // the last run listed the mailbox once: nothing is left to do
        Assert.Contains(said, e => e.Contains("not readable, or not found in a search that was not complete"));
    }

    /// <summary>An entry of a folder that is excluded now, and the item was moved to another folder since: it is found there, also when the trash is left out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_that_was_moved_out_of_a_folder_that_is_excluded_now_is_read_again(bool includeTrash)
    {
        await SetUpAsync();
        Outlook["Inbox"].Items.Single(i => i.Id == "X").Fail.Clear();
        Outlook.Add("Inbox", "N", T0.AddDays(50));                               // the mark of the folder is past the item
        await _a.RunAsync();
        _exported.Clear();
        OlderEntries.Mistake(_a.Dir, "ol", "E3", "E0");
        Outlook.Move(Outlook["Old"].Items.Single(i => i.Id == "E3"), "Inbox");
        (_a.Excluded, _a.IncludeTrash) = (["Old"], includeTrash);
        for (var run = 0; run < 3; run++) await _a.RunAsync();
        Assert.Equal(1, _exported.Count(id => id == "E3"));
        Assert.Equal(1, _a.Copies("E3"));
        Assert.Equal(new RecheckCounts(0, 0, 0), Counts());
    }

    /// <summary>Outlook cannot open the trash in the first pass. What an earlier version skipped there left no trace, so the trash is looked at again.</summary>
    [Fact]
    public async Task A_trash_that_could_not_be_opened_is_read_later()
    {
        Outlook.TrashPath = "Deleted Items";
        Outlook.Add("Deleted Items", "D0", T0.AddDays(50));
        for (var i = 0; i < 3; i++) Outlook.Add("Inbox", "E" + i, T0.AddDays(i));
        await _a.RunAsync();
        Outlook.Add("Deleted Items", "D1", T0.AddDays(1));                      // older than the mark: skipped by 1.3.0
        OlderEntries.Mistake(_a.Dir, "ol", "E1", "E0");
        _a.Wrap = s => new HookedSession(s) { ClosedFolder = "Deleted Items", BeforeExport = _exported.Add };
        await _a.RunAsync();
        Assert.Equal(["E1"], _exported);
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _exported.Add };
        for (var run = 0; run < 3; run++) await _a.RunAsync();
        Assert.Equal(["E1", "D1"], _exported.Where(id => id != "D0"));
        Assert.Equal(1, _a.Copies("D1"));
    }

    /// <summary>With deleting on, the delete pass meets the entry first. It is read again before it becomes a candidate.</summary>
    [Fact]
    public async Task The_delete_pass_reads_an_open_item_before_it_counts_it()
    {
        await SetUpAsync();
        OlderEntries.Mistake(_a.Dir, "ol", "E1", "E0");
        _a.DeleteFromSource = true;                                             // a dry run: the number is what would be deleted
        var run = await _a.RunAsync();
        Assert.Equal(["E1"], _exported);
        Assert.Equal(7, run.WouldDelete);
        Assert.True((await OlderEntries.EntryAsync(_a.Dir, "ol", "Inbox", "E1")).IsProven);
    }
}

[Collection("greenmail")]
public sealed class OlderEntriesImapTests(GreenMailFixture fx)
{
    /// <summary>Two emails with one Message-ID, the second one skipped by 1.3.0, and the cursor is past both.</summary>
    [DockerFact]
    public async Task An_imap_mailbox_is_read_again_only_where_an_entry_is_open()
    {
        var name = "older-" + Guid.NewGuid().ToString("N")[..8];
        using (var c = await fx.ConnectAsync())
        {
            var folder = await fx.CreateFolderAsync(c, name);
            await folder.OpenAsync(FolderAccess.ReadWrite);
            foreach (var body in new[] { "original", "changed later", "original" }) await folder.AppendAsync(GreenMailFixture.MakeMessage("Offer", body, "older@example.test"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        List<string> others;
        using (var c = await fx.ConnectAsync())
        {
            others = (await c.GetFolder(c.PersonalNamespaces[0]).GetSubfoldersAsync(false)).Select(f => f.FullName).Where(f => f != name).ToList();
            await c.DisconnectAsync(true);
        }
        var dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (factory, _) = fx.NewAccount();
            var (store, index) = (new InMemoryArchiveStore(), new InMemorySearchIndex());
            var account = new AccountSettings { Id = "imap-test", DisplayName = "x", Kind = SourceKind.Imap, ImapHost = "localhost", ExcludedFolders = others };
            var opened = new List<string>();
            Task<RunReport> RunAsync() => new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(_ => new Opening(factory.Create(), opened)), dir).RunAsync([account]);

            Assert.Equal(2, (await RunAsync()).Summary.Added);
            var cursor = File.ReadAllText(new CursorStore(dir).PathFor("imap-test"));
            var second = opened.Single(id => id.EndsWith(":2"));
            OlderEntries.Mistake(dir, "imap-test", second, opened.Single(id => id.EndsWith(":1")));
            opened.Clear();

            await RunAsync();

            Assert.Equal([second], opened);
            Assert.Equal(cursor, File.ReadAllText(new CursorStore(dir).PathFor("imap-test")));
            Assert.True((await OlderEntries.EntryAsync(dir, "imap-test", name, second)).IsProven);
            using var stored = new StreamReader(await store.OpenAsync((await OlderEntries.EntryAsync(dir, "imap-test", name, second)).Sha256, default));
            Assert.Contains("changed later", await stored.ReadToEndAsync());
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }

    /// <summary>Notes which items are opened.</summary>
    private sealed class Opening(IMailSource inner, List<string> opened) : IMailSource
    {
        public SourceKind Kind => inner.Kind;
        public SourceCursor CurrentCursor => inner.CurrentCursor;
        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var m in inner.EnumerateAsync(cursor, filter, ct))
                yield return m with { OpenContent = t => { opened.Add(m.Envelope.SourceItemId); return m.OpenContent(t); } };
        }
    }
}
