using System.IO.Compression;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Store;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>The data folder that version 1.3.0 left behind, and one start of the agent on it after the other. Real store, index and parser; only the mailboxes are invented.</summary>
internal sealed class LegacyBench : IDisposable
{
    private readonly IDisposable _language = Mailgrove.Localization.Loc.Scope("en");
    public TempDir Dir { get; } = new();
    public string Local => Dir.Combine("local");
    public Dictionary<string, List<LegacyMails.Item>> Mailboxes { get; } = new() { ["imap"] = LegacyMails.Imap(), ["ol"] = LegacyMails.Outlook(), ["pst-x"] = LegacyMails.Pst() };
    public LegacySource Source { get; private set; } = null!;
    public Action<LegacySource>? Prepare { get; set; }
    public RunnerOptions? Options { get; set; }
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    public bool IncludeTrash { get; set; } = true;
    public IReadOnlyList<string> Excluded { get; set; } = [];

    public LegacyBench() => ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "TestData", "legacy-1.3.0.zip"), Dir.Path);

    public void Dispose() { SqliteConnection.ClearAllPools(); Dir.Dispose(); _language.Dispose(); }

    public ReplicatedArchiveStore OpenStore()
    {
        var store = new ReplicatedArchiveStore([new StoreTarget("one", "one", Dir.Combine("one"), true)], Local, 1 << 20, "PC");
        store.StoreAt(0).LossRecheckDelay = TimeSpan.FromMilliseconds(20);
        return store;
    }

    private static SourceKind KindOf(string account) => account == "imap" ? SourceKind.Imap : SourceKind.OutlookStore;

    public AccountSettings Account(string id, int? deleteAfterDays = null) =>
        Fixture.Account(id, deleteAfterDays is { } d ? Fixture.DeleteAfter(d) : null) with { Kind = KindOf(id), IncludeTrash = IncludeTrash, ExcludedFolders = Excluded };

    public async Task<T> WithRunnerAsync<T>(Func<ArchiveRunner, Task<T>> work)
    {
        // What the agent opens, with the wrapper around the store.
        var settings = new AppSettings { LocalDataDir = Local, PackTargetBytes = 1 << 20, Storages = [new StorageTarget { Id = "one", DisplayName = "one", Kind = StorageKind.LocalFolder, Path = Dir.Combine("one") }] };
        await using var store = Mailgrove.Composition.RealBackend.CreateReplicatedStore(settings, new Dictionary<string, (string, string)>().AsCredentialStore(), _ => { });
        store.Inner.StoreAt(0).LossRecheckDelay = TimeSpan.FromMilliseconds(20);
        using var index = new SqliteSearchIndex(Path.Combine(Local, "index.db"));
        return await work(new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a =>
        {
            Source = new LegacySource(a.Id, a.Kind, Mailboxes[a.Id]) { ExportStep = a.Kind == SourceKind.OutlookStore ? ++_exports * 10 : 0 };
            Prepare?.Invoke(Source);
            return Source;
        }), Local, Options, Clock));
    }

    private int _exports;
    /// <summary>For a source of its own: every run exports with other numbers.</summary>
    public int NextExport() => ++_exports * 1000;

    public Task<AccountRunResult> RunAsync(string account, int? deleteAfterDays = null, CancellationToken ct = default) =>
        WithRunnerAsync(r => r.RunAccountAsync(Account(account, deleteAfterDays), new AccountRunOptions { AllowDelete = deleteAfterDays is not null }, null, ct));

    public Task<AccountRunResult> ImportAsync(CancellationToken ct = default) => WithRunnerAsync(r => r.RunAccountAsync(Account("pst-x"),
        new AccountRunOptions { CursorKey = LegacyMails.PstKey, IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true }, null, ct));

    /// <summary>
    /// A mailbox "many" as 1.3.0 leaves it: <paramref name="count"/> emails, and behind them as many others with the same Message-IDs that it did not store. The ids are o0, o1, ... and x0, x1, ...
    /// </summary>
    public async Task ManyAsync(int count)
    {
        Mailboxes["many"] = Enumerable.Range(0, count).Select(i => new LegacyMails.Item("o" + i, "Inbox", new BenchMail("n" + i), 1))
            .Concat(Enumerable.Range(0, count).Select(i => new LegacyMails.Item("x" + i, "Old", LegacyMails.Other("n" + i, "Other " + i), 2))).ToList();
        await using (var store = OpenStore())
        using (var index = new SqliteSearchIndex(Path.Combine(Local, "index.db")))
            Assert.Empty((await new ArchiveRunner(new DedupSetups.NoLocate(store), index, new DedupSetups.OldParser(), new DelegateMailSourceFactory(a => new LegacySource(a.Id, a.Kind, Mailboxes[a.Id])), Local, null, Clock)
                .RunAccountAsync(Account("many"), new AccountRunOptions { AllowDelete = false }, null, default)).Errors);
        using var c = new SqliteConnection($"Data Source={Path.Combine(Local, "sourcemap", "many.db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE map SET proof = NULL; DELETE FROM recheck; DELETE FROM meta WHERE key LIKE 'recheck%'";
        cmd.ExecuteNonQuery();
    }

    /// <summary>The state of the disk right now, as it is when the process is ended at this moment.</summary>
    public void SnapshotTo(string folder)
    {
        foreach (var file in Directory.GetFiles(Dir.Path, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(folder, Path.GetRelativePath(Dir.Path, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(to);
            from.CopyTo(copy);
        }
    }

    /// <summary>Goes on with a snapshot.</summary>
    public void GoOnFrom(string folder)
    {
        SqliteConnection.ClearAllPools();
        foreach (var d in Directory.GetDirectories(Dir.Path)) Directory.Delete(d, true);
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(Dir.Path, Path.GetRelativePath(folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
    }

    /// <summary>Every email that is stored (one per Added event), as the fingerprint of its content.</summary>
    public async Task<List<ContentPrint>> StoredAsync()
    {
        await using var store = OpenStore();
        var list = new List<ContentPrint>();
        await foreach (var e in store.ReadJournalAsync(default))
        {
            if (e.Type != JournalEventType.Added) continue;
            await using var s = await store.OpenAsync(e.Sha256, default);
            list.Add(new MessageParser().Print(s, e.Envelope!.Format));
        }
        return list;
    }

    private static ContentPrint PrintOf(BenchMail mail) => new MessageParser().Print(new MemoryStream(mail.Bytes(1)), MessageFormat.Eml);

    public async Task<bool> HoldsAsync(BenchMail mail) => (await StoredAsync()).Any(PrintOf(mail).IsSameAs);

    /// <summary>The archive holds the content of each of these, and no content twice.</summary>
    public async Task AssertHoldsAsync(IEnumerable<LegacyMails.Item> items)
    {
        var stored = await StoredAsync();
        foreach (var i in items) Assert.True(stored.Any(PrintOf(i.Mail).IsSameAs), $"not in the archive: {i.Id} {i.Mail.Text}");
        foreach (var account in stored.GroupBy(p => p.Hash)) Assert.True(account.Count() == 1, "stored twice");
    }
}

/// <summary>
/// Version 1.3.0 took an email for a duplicate when another one of the account had the same Message-ID, second and about the same size, and did not store it. The source map
/// names the other email. No such email may be deleted in the mailbox, and what is still there is added.
/// </summary>
public sealed class LegacyUpgradeTests
{
    [Theory]
    [InlineData("imap")]
    [InlineData("ol")]
    public async Task Nothing_is_deleted_in_the_mailbox_that_the_archive_does_not_hold(string account)
    {
        using var b = new LegacyBench();
        var before = b.Mailboxes[account].ToList();
        for (var run = 0; run < 3; run++)
        {
            var r = await b.RunAsync(account, deleteAfterDays: 30);
            Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
            await b.AssertHoldsAsync(before.Where(i => !b.Mailboxes[account].Contains(i)));
        }
        Assert.Equal(account == "imap" ? ["6:1", "6:2"] : [], b.Mailboxes[account].Select(i => i.Id));   // the trash is never touched
        await b.AssertHoldsAsync(before);
    }

    /// <summary>The cursor is at the end of the mailbox: nothing would ever read these emails again.</summary>
    [Theory]
    [InlineData("imap", 3)]
    [InlineData("ol", 2)]
    public async Task What_was_skipped_is_added_once_also_without_deleting(string account, int missing)
    {
        using var b = new LegacyBench();
        var first = await b.RunAsync(account);
        Assert.Equal(missing, first.Added);
        Assert.Equal(0, first.Duplicates);
        Assert.DoesNotContain(first.Errors, e => !RunNotice.IsNotice(e));
        await b.AssertHoldsAsync(b.Mailboxes[account]);

        var second = await b.RunAsync(account);
        Assert.Equal((0, 0), (second.Added, second.Errors.Count));
        Assert.Empty(b.Source.Opened);
    }

    [Fact]
    public async Task Importing_the_same_pst_file_again_adds_only_what_was_skipped()
    {
        using var b = new LegacyBench();
        var again = await b.ImportAsync();
        Assert.Equal((1, 0), (again.Added, again.Duplicates));
        Assert.Equal(["P3"], b.Source.Opened);
        await b.AssertHoldsAsync(b.Mailboxes["pst-x"]);
        Assert.Equal(0, (await b.ImportAsync()).Added);
        Assert.Empty(b.Source.Opened);
    }

    /// <summary>One that cannot be read ends no run, holds nothing up, and is never deleted.</summary>
    [Theory]
    [InlineData("imap", "8:1")]
    [InlineData("ol", "E3")]
    public async Task An_email_that_cannot_be_read_again_stays_in_the_mailbox(string account, string id)
    {
        using var b = new LegacyBench();
        var at = b.Mailboxes[account].FindIndex(i => i.Id == id);
        b.Mailboxes[account][at] = b.Mailboxes[account][at] with { Fails = true };
        for (var run = 0; run < 5; run++)
        {
            var r = await b.RunAsync(account, deleteAfterDays: 30);
            Assert.False(r.Aborted);
            Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
        }
        Assert.Contains(b.Mailboxes[account], i => i.Id == id);
        Assert.Empty(b.Source.Opened);                                           // it was given up, and everything else is done
        await b.AssertHoldsAsync((account == "imap" ? LegacyMails.Imap() : LegacyMails.Outlook()).Where(i => i.Id != id));
    }

    /// <summary>Also an email with the same content gets its line: without it, a rebuilt index would not know the place, and the next update would find the entry open again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Afterwards_every_item_has_a_line_in_the_journal(bool deleting)
    {
        using var b = new LegacyBench();
        foreach (var account in new[] { "imap", "ol" }) await b.RunAsync(account, deleteAfterDays: deleting ? 30 : null);
        await b.ImportAsync();
        await using var store = b.OpenStore();
        var lines = new HashSet<string>();
        await foreach (var e in store.ReadJournalAsync(default)) if (e.Envelope is { } at) lines.Add($"{at.AccountId} {at.FolderPath} {at.SourceItemId}");
        foreach (var (account, items) in new[] { ("imap", LegacyMails.Imap()), ("ol", LegacyMails.Outlook()), ("pst-x", LegacyMails.Pst()) })
            foreach (var i in items.Where(i => i.Folder != "Trash")) Assert.Contains($"{account} {i.Folder} {i.Id}", lines);
    }

    /// <summary>What the journal says is the same as what the index says, for the emails that were added now.</summary>
    [Fact]
    public async Task A_rebuilt_index_knows_the_added_emails()
    {
        using var b = new LegacyBench();
        foreach (var account in new[] { "imap", "ol" }) await b.RunAsync(account);
        await b.ImportAsync();
        await using var store = b.OpenStore();
        using var index = new SqliteSearchIndex(b.Dir.Combine("rebuilt.db"));
        Assert.Empty((await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default)).Errors);
        foreach (var text in new[] { "\"Sent a\"", "\"Trash c\"", "\"Other x\"", "\"Other y\"", "\"Other p\"" })
            Assert.Equal(1, (await index.SearchAsync(new SearchQuery { Text = text }, default)).TotalCount);
    }

    private static readonly string[] Quiet = [];
    private static string[] Said(AccountRunResult r) => r.Errors.Count == 0 ? Quiet : r.Errors.Select(e => e[RunNotice.Prefix.Length..]).ToArray();

    [Fact]
    public async Task The_run_says_what_was_read_again_and_added()
    {
        using var b = new LegacyBench();
        // Three with an entry, and two in the trash without one.
        Assert.Equal(["5 emails were read again, because an earlier version may not have compared their content.", "3 emails that were missing are in the archive now."], Said(await b.RunAsync("imap")));
        Assert.Empty(Said(await b.RunAsync("imap")));
    }

    /// <summary>Deleted by the user since: the number is said once, without anything about the emails.</summary>
    [Fact]
    public async Task Emails_that_are_no_longer_in_the_mailbox_are_counted()
    {
        using var b = new LegacyBench();
        b.Mailboxes["ol"].RemoveAll(i => i.Id is "E3" or "E5");
        // The cursor of this mailbox counts items, so it is put to the new end.
        File.WriteAllText(Path.Combine(b.Local, "cursors", "ol.json"), """{"accountId":"ol","state":"3"}""");
        var said = Said(await b.RunAsync("ol"));
        Assert.Contains(said, t => t.StartsWith("2 emails whose content an earlier version may not have compared were not found in the mailbox again"));
        Assert.DoesNotContain(said, t => t.Contains("Other") || t.Contains("Subject") || t.Contains("example.com"));
        Assert.Empty(Said(await b.RunAsync("ol")));
    }

    /// <summary>Every run does a part, saves how far it came and ends. Deleting waits for the emails that are still open.</summary>
    [Theory]
    [InlineData("imap", false)]
    [InlineData("ol", false)]
    [InlineData("imap", true)]
    [InlineData("ol", true)]
    public async Task It_goes_on_in_the_next_run_when_the_limit_of_a_run_is_reached(string account, bool deleting)
    {
        using var b = new LegacyBench { Options = new RunnerOptions { RecheckItemsPerRun = 1 } };
        var before = b.Mailboxes[account].ToList();
        long added = 0;
        var runs = 0;
        for (var last = false; !last; runs++)
        {
            Assert.True(runs < 12, "does not end");
            var r = await b.RunAsync(account, deleteAfterDays: deleting ? 30 : null);
            Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
            // (In Outlook every email is read before it is deleted; that is not what the limit is about.)
            Assert.True(b.Source.Opened.Count - (account == "ol" ? b.Source.Deleted.Count : 0) <= 1, string.Join(' ', b.Source.Opened));
            added += r.Added;
            last = b.Source.Opened.Count == 0;
            await b.AssertHoldsAsync(before.Where(i => !b.Mailboxes[account].Contains(i)));
        }
        Assert.Equal(account == "imap" ? 3 : 2, added);
        Assert.InRange(runs, 3, 7);
        await b.AssertHoldsAsync(before);
        if (deleting) Assert.All(b.Mailboxes[account], i => Assert.Equal("Trash", i.Folder));
    }

    /// <summary>Stopped at every item, one run after the other: nothing is stored twice and nothing is left out.</summary>
    [Theory]
    [InlineData("imap")]
    [InlineData("ol")]
    public async Task Stopped_in_the_middle_it_goes_on_where_it_was(string account)
    {
        using var b = new LegacyBench();
        for (var n = 1; n <= 6; n++)
        {
            using var cts = new CancellationTokenSource();
            var opened = 0;
            b.Prepare = s => s.OnOpen = _ => { if (++opened == 2) cts.Cancel(); };
            await b.RunAsync(account, ct: cts.Token);
        }
        b.Prepare = null;
        await b.RunAsync(account);
        await b.AssertHoldsAsync(b.Mailboxes[account]);
    }

    /// <summary>The mailbox goes away, or does not answer at one item, in every run: the runs end normally, and after some of them the rest is given up.</summary>
    [Theory]
    [InlineData("while listing")]
    [InlineData("while reading")]
    public async Task A_mailbox_that_fails_at_the_same_item_every_time_stops_no_run(string when)
    {
        using var b = new LegacyBench();
        b.Prepare = s =>
        {
            // Only the second look at the mailbox gets there: the cursor of the account is past it.
            void Fail(string id) { if (id == "E3") throw new SourceUnavailableException("Outlook does not answer", new TimeoutException()); }
            if (when == "while listing") s.OnNext = Fail; else s.OnOpen = Fail;
        };
        for (var run = 0; run < 8; run++)
        {
            var r = await b.RunAsync("ol");
            Assert.False(r.Aborted);
            Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
        }
        Assert.Empty(Said(await b.RunAsync("ol")));
        Assert.True(when == "while listing" || await b.HoldsAsync(LegacyMails.Other("y", "Other y")));   // behind the one that fails
        // It works again some days later, and nothing was given up for good.
        b.Prepare = null;
        b.Clock.Advance(TimeSpan.FromDays(8));
        Assert.True((await b.RunAsync("ol")).Added >= 1);
        await b.AssertHoldsAsync(b.Mailboxes["ol"]);
    }

    /// <summary>Not readable in three runs: from then on it costs nothing for a week. When it can be read then, it is archived.</summary>
    [Fact]
    public async Task What_was_given_up_is_tried_again_after_a_week()
    {
        using var b = new LegacyBench();
        b.Prepare = s => s.OnOpen = id => { if (id == "E3") throw new IOException("cannot be read"); };
        for (var run = 0; run < 3; run++) await b.RunAsync("ol");
        b.Prepare = null;
        Assert.Empty((await b.RunAsync("ol")).Errors);
        Assert.Empty(b.Source.Opened);
        b.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(1, (await b.RunAsync("ol")).Added);
        await b.AssertHoldsAsync(b.Mailboxes["ol"]);
    }

    /// <summary>Somebody imports the file again: then everything is tried, whatever happened before.</summary>
    [Fact]
    public async Task An_import_that_is_repeated_tries_everything_again()
    {
        using var b = new LegacyBench();
        b.Prepare = s => s.OnOpen = id => { if (id == "P3") throw new IOException("cannot be read"); };
        for (var run = 0; run < 4; run++) await b.ImportAsync();
        b.Prepare = null;
        Assert.Equal(1, (await b.ImportAsync()).Added);
        await b.AssertHoldsAsync(b.Mailboxes["pst-x"]);
    }

    /// <summary>A folder that is left out now is not reported as gone, and is checked when it is read again.</summary>
    [Fact]
    public async Task A_folder_that_is_excluded_waits_until_it_is_read_again()
    {
        using var b = new LegacyBench { Excluded = ["Old"] };
        Assert.Empty(Said(await b.RunAsync("ol")));
        b.Excluded = [];
        Assert.Equal(2, (await b.RunAsync("ol")).Added);
        await b.AssertHoldsAsync(b.Mailboxes["ol"]);
    }

    /// <summary>The user moved it since; Outlook keeps its id. The folder it is in now is what counts.</summary>
    [Fact]
    public async Task An_outlook_item_that_was_moved_since_is_found()
    {
        using var b = new LegacyBench();
        var at = b.Mailboxes["ol"].FindIndex(i => i.Id == "E3");
        b.Mailboxes["ol"][at] = b.Mailboxes["ol"][at] with { Folder = "New" };
        var r = await b.RunAsync("ol");
        Assert.Equal(2, r.Added);
        Assert.DoesNotContain(Said(r), t => t.Contains("not found"));
        Assert.Equal(1, (await b.RunAsync("ol", deleteAfterDays: 30)).Deleted - 4);
        await b.AssertHoldsAsync(LegacyMails.Outlook());
    }

    /// <summary>Without the journal nobody knows which entries are right: nothing is deleted, nothing is read again, and the next run looks once more.</summary>
    [Fact]
    public async Task A_journal_that_cannot_be_read_stops_all_deleting()
    {
        using var b = new LegacyBench();
        var file = Directory.GetFiles(b.Dir.Combine("one", "journal"), "*.jsonl", SearchOption.AllDirectories).Order().First();
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text[..^40]);
        var r = await b.RunAsync("ol", deleteAfterDays: 30);
        Assert.Equal((0, 5), (r.Deleted, b.Mailboxes["ol"].Count));
        Assert.Contains(Said(r), t => t.StartsWith("The journal of the archive could not be read completely."));
        File.WriteAllText(file, text);
        await b.RunAsync("ol", deleteAfterDays: 30);
        await b.AssertHoldsAsync(LegacyMails.Outlook());
    }

    /// <summary>1.3.0 is started once more after the update and leaves new entries. They are found like the first ones.</summary>
    [Fact]
    public async Task Entries_that_an_older_version_writes_later_are_found_as_well()
    {
        using var b = new LegacyBench();
        await b.RunAsync("ol");
        var late = new LegacyMails.Item("E9", "Old", LegacyMails.Other("x", "Late x"), 9);
        b.Mailboxes["ol"].Add(late);
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", "ol.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            // The statement of 1.3.0: a new entry, and one that changes the hash of an entry that was proven.
            cmd.CommandText = """
                INSERT INTO map (folder, item_id, sha, date) SELECT 'Old', 'E9', sha, date FROM map WHERE item_id = 'E1';
                INSERT INTO map (folder, item_id, sha, date) SELECT 'Inbox', 'E2', sha, date FROM map WHERE item_id = 'E1' ON CONFLICT (folder, item_id) DO UPDATE SET sha = excluded.sha, date = excluded.date;
                """;
            cmd.ExecuteNonQuery();
        }
        File.WriteAllText(Path.Combine(b.Local, "cursors", "ol.json"), """{"accountId":"ol","state":"6"}""");
        await b.RunAsync("ol", deleteAfterDays: 30);
        await b.AssertHoldsAsync(LegacyMails.Outlook().Append(late));
        Assert.Empty(b.Mailboxes["ol"]);
    }

    /// <summary>A completed import does not run by itself. The number is reported once, and "import list" shows it until the file was imported again.</summary>
    [Fact]
    public async Task An_import_that_should_be_repeated_is_reported()
    {
        using var b = new LegacyBench();
        Task<RunReport> RunAllAsync() => b.WithRunnerAsync(r => r.RunAsync([b.Account("ol")]));
        Assert.Equal([new OpenImport(LegacyMails.PstKey, "pst-x", 1)], (await RunAllAsync()).OpenImports);
        Assert.Empty((await RunAllAsync()).OpenImports);
        Assert.Equal(1, SourceMap.ReadOpenRechecks(b.Local, "pst-x"));
        await b.ImportAsync();
        Assert.Empty((await RunAllAsync()).OpenImports);
        Assert.Equal(0, SourceMap.ReadOpenRechecks(b.Local, "pst-x"));
    }

    /// <summary>The run says it in the words of the user: the name of the import, the number, and what to do.</summary>
    [Fact]
    public async Task The_notice_names_the_import()
    {
        using var b = new LegacyBench();
        var settings = new AppSettings
        {
            LocalDataDir = b.Local, Accounts = [b.Account("ol")], Imports = [new ImportEntry { Id = "pst-x", DisplayName = "archive-2019", PstFilePath = @"C:\mail\archive-2019.pst" }],
            Storages = [new StorageTarget { Id = "one", DisplayName = "one", Kind = StorageKind.LocalFolder, Path = b.Dir.Combine("one"), Required = true }],
        };
        var result = await b.WithRunnerAsync(r => new RunCoordinator(settings, r, new RunStatusStore(b.Local), new RunHistory(b.Local), () => true, () => new MemoryStream(), b.Clock).RunAsync(new RunRequest(), default));
        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        Assert.Contains(RunNotice.Prefix + "1 email from the import \"archive-2019\" may be missing in the archive, because an earlier version did not compare its content. " +
                        "Import the same file again: Mailgrove then adds only what is missing.", result.Report!.Summary.Errors);
    }

    /// <summary>The same file with a time range is another import. What the first one did not compare is no reason to skip it there.</summary>
    [Fact]
    public async Task An_import_of_another_time_range_does_not_trust_the_old_entries()
    {
        using var b = new LegacyBench();
        var r = await b.WithRunnerAsync(x => x.RunAccountAsync(b.Account("pst-x"), new AccountRunOptions
        {
            CursorKey = LegacyMails.PstKey + ".r20200101-20301231", IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true, OnlyFrom = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
        }, null, default));
        Assert.Equal(1, r.Added);
        Assert.Equal(["P3"], b.Source.Opened);
        await b.AssertHoldsAsync(b.Mailboxes["pst-x"]);
    }
}
