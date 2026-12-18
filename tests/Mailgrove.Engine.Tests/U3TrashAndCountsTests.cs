using System.Runtime.CompilerServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// An IMAP-like source with a trash folder. The trash is only read when the filter asks for it (like <c>ImapMailSource</c>); deleting
/// "moves" a mail to the trash as a new item with the same bytes (like IMAP MOVE), and anything in the trash that a caller offers for
/// deleting is recorded, so the tests can prove it never happens.
/// </summary>
internal sealed class TrashSource : FakeMailSource, IDeletableSource
{
    public const string TrashFolder = "Trash";
    private readonly HashSet<string> _gone = [];
    private int _nextId = 1000;

    public TrashSource(string accountId, params FakeItem[] items) : base(accountId, items) { }

    public List<SourceFilter> Filters { get; } = [];
    public List<MessageEnvelope> DeleteRequests { get; } = [];
    public IEnumerable<MessageEnvelope> TrashDeleteRequests => DeleteRequests.Where(e => e.FolderPath == TrashFolder);

    public override async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Filters.Add(filter);
        await foreach (var m in base.EnumerateAsync(cursor, filter, ct).WithCancellation(ct))
        {
            if (_gone.Contains(m.Envelope.SourceItemId)) continue;
            var inTrash = m.Envelope.FolderPath == TrashFolder;
            if (inTrash && !filter.IncludeTrash) continue;
            // the Message-ID follows the subject: two items with one subject are "the same message" for the secondary dedup
            yield return m with { Envelope = m.Envelope with { MessageIdHeader = "<" + m.Envelope.Subject.Replace(' ', '-') + "@example.test>" }, FromTrash = inTrash };
        }
    }

    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        DeleteRequests.AddRange(items);
        foreach (var e in items)
        {
            if (e.FolderPath == TrashFolder) continue;                      // what a correct source does with trash items: nothing
            var original = Items.First(i => i.ItemId == e.SourceItemId);
            _gone.Add(original.ItemId);
            if (!permanent)
                Items.Add(original with { ItemId = (_nextId++).ToString(), Folder = TrashFolder });   // same subject and body = same bytes
        }
        return Task.CompletedTask;
    }
}

public class U3TrashTests
{
    private static readonly DateTimeOffset Old = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TrashSource Source(Fixture f, string id, params FakeItem[] items)
    {
        var s = new TrashSource(id, items);
        f.Sources[id] = s;
        return s;
    }

    private static IEnumerable<string> TrashLocations(Fixture f) =>
        f.Index.AllHashes.SelectMany(f.Index.LocationsOf).Where(e => e.FolderPath == TrashSource.TrashFolder).Select(e => e.SourceItemId);

    [Fact]
    public async Task The_trash_is_on_by_default_and_a_mail_the_archive_does_not_hold_yet_is_archived_from_it()
    {
        Assert.True(Account("a").IncludeTrash);
        using var f = new Fixture();
        // "deleted before Mailgrove ran": it is only in the trash, the archive has never seen it
        var src = Source(f, "a", Item("1", "Inbox"), Item("2", "Trash", subject: "Deleted by the user", body: "never archived"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.True(src.Filters.Single().IncludeTrash);
        Assert.Equal(2, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Equal(0, report.Accounts.Single().TrashSkipped);
        Assert.Equal(["2"], TrashLocations(f));
    }

    [Fact]
    public async Task Include_trash_off_leaves_the_trash_alone()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox"), Item("2", "Trash"));

        var report = await f.Runner().RunAsync([Account("a") with { IncludeTrash = false }]);

        Assert.Equal(1, report.Summary.Added);
        Assert.False(src.Filters.Single().IncludeTrash);
        Assert.Empty(TrashLocations(f));
    }

    /// <summary>Trash rule 1: the hash is already in the archive: skipped completely (no location, no duplicate).</summary>
    [Fact]
    public async Task Trash_case_1_a_mail_whose_hash_is_known_is_skipped_completely()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox", Old, "Rechnung", "Betrag 100"));
        await f.Runner().RunAsync([Account("a")]);
        var blobs = f.Store.BlobCount;
        src.Items.Add(Item("2", "Trash", Old, "Rechnung", "Betrag 100"));         // the user deleted it: same bytes in the trash

        var report = await f.Runner().RunAsync([Account("a")]);

        var run = report.Accounts.Single();
        Assert.Equal(0, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);                              // never a duplicate
        Assert.Equal(1, run.TrashSkipped);                                       // shown separately
        Assert.Equal(blobs, f.Store.BlobCount);
        Assert.Empty(TrashLocations(f));                                         // and no extra location "Trash"
        Assert.Equal(new ArchiveCounts(1, 1, 0), SourceMap.ReadCounts(f.Dir.Path, "a"));   // the map has no row for it either
    }

    /// <summary>Trash rule 2: other bytes, but the secondary dedup knows the message by its Message-ID: skipped the same way.</summary>
    [Fact]
    public async Task Trash_case_2_a_mail_known_only_by_its_message_id_is_skipped_completely()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox", Old, "Rechnung", "Betrag 100 EUR"));
        await f.Runner().RunAsync([Account("a")]);
        // an Outlook-like re-export: not byte-identical (other body), same Message-ID, date and size class
        src.Items.Add(Item("2", "Trash", Old, "Rechnung", "Betrag 100 USD"));
        var blobs = f.Store.BlobCount;

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(0, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Equal(1, report.Accounts.Single().TrashSkipped);
        Assert.Equal(blobs, f.Store.BlobCount);
        Assert.Equal(1, f.Index.Count);
        Assert.Empty(TrashLocations(f));
    }

    /// <summary>Trash rule 3: neither the hash nor the Message-ID is known: it is stored.</summary>
    [Fact]
    public async Task Trash_case_3_a_mail_nobody_has_archived_is_stored()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox", Old, "Rechnung", "Betrag 100"));
        await f.Runner().RunAsync([Account("a")]);
        src.Items.Add(Item("2", "Trash", Old, "Ganz etwas anderes", "Nie archiviert"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Equal(0, report.Accounts.Single().TrashSkipped);
        Assert.Equal(2, f.Index.Count);
        Assert.Equal(["2"], TrashLocations(f));
    }

    [Fact]
    public async Task Trash_the_same_unknown_mail_in_the_trash_twice_is_stored_once_and_the_second_is_skipped()
    {
        using var f = new Fixture();
        Source(f, "a", Item("1", "Trash", Old, "Weg", "x"), Item("2", "Trash", Old, "Weg", "x"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Equal(1, report.Accounts.Single().TrashSkipped);
    }

    /// <summary>Requirement 1: a mail that Mailgrove moved to the trash is not archived twice and does not raise the duplicates.</summary>
    [Fact]
    public async Task A_mail_moved_to_the_trash_by_the_delete_pass_is_skipped_not_stored_twice_and_not_a_duplicate()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox", Old, "Rechnung", "Betrag 100"));
        var account = Account("a", DeleteAfter(30));

        var first = await f.Runner().RunAsync([account]);
        Assert.Equal(1, first.Summary.Added);
        Assert.Equal(1, first.Summary.Deleted);                       // moved to the trash
        Assert.Contains(src.Items, i => i.Folder == "Trash");
        var blobsAfterFirst = f.Store.BlobCount;

        var second = await f.Runner().RunAsync([account]);

        Assert.Equal(0, second.Summary.Added);
        Assert.Equal(0, second.Summary.Duplicates);                   // not a duplicate ...
        Assert.Equal(1, second.Accounts.Single().TrashSkipped);       // ... skipped
        Assert.Equal(blobsAfterFirst, f.Store.BlobCount);             // no second copy
        Assert.Equal(1, f.Index.Count);
        Assert.Empty(TrashLocations(f));
    }

    /// <summary>Requirement 2: the delete pass never deletes or moves anything that is in the trash.</summary>
    [Fact]
    public async Task The_delete_pass_never_deletes_or_moves_anything_in_the_trash()
    {
        using var f = new Fixture();
        var src = Source(f, "a",
            Item("1", "Inbox", Old, "Old mail in the inbox"),
            Item("2", "Trash", Old, "Old mail the user deleted"),
            Item("3", "Trash", Old, "Another old mail in the trash"));
        var account = Account("a", DeleteAfter(30, permanent: false));

        var report = await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);                         // and again: still nothing from the trash

        Assert.Equal(3, report.Summary.Added);                        // all three are archived ...
        Assert.Empty(src.TrashDeleteRequests);                        // ... but the trash was never offered for deleting
        Assert.Equal(["1"], src.DeleteRequests.Select(e => e.SourceItemId).Distinct().ToArray());
        Assert.Contains(src.Items, i => i.ItemId == "2" && i.Folder == "Trash");
        Assert.Contains(src.Items, i => i.ItemId == "3" && i.Folder == "Trash");
        // the archive pass asked the source with the trash, the delete pass (a filter with a delete threshold) without it
        Assert.Contains(src.Filters, x => x.IncludeTrash && x.OlderThan is null);
        Assert.Contains(src.Filters, x => !x.IncludeTrash && x.OlderThan is not null);
        Assert.DoesNotContain(src.Filters, x => x.IncludeTrash && x.OlderThan is not null);
    }

    [Fact]
    public async Task Permanent_delete_also_leaves_the_trash_alone()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", "Inbox", Old), Item("2", "Trash", Old));
        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(30, permanent: true))], requiredLocations: 2);

        Assert.Empty(src.TrashDeleteRequests);
        Assert.Equal(1, report.Summary.Deleted);
    }

    // ------------------------------------------------------------------ counts (archive against mailbox)

    [Fact]
    public async Task The_counts_show_the_emails_in_the_archive_the_items_read_and_the_duplicates()
    {
        using var f = new Fixture();
        // the same email in Inbox and in Sent, one other email, one more copy of the first one: 3 items of the first, 1 of the second
        Source(f, "a",
            Item("1", "Inbox", subject: "Same", body: "x"), Item("2", "Sent", subject: "Same", body: "x"), Item("3", "Archive", subject: "Same", body: "x"),
            Item("4", "Inbox", subject: "Other", body: "y"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(2, report.Summary.Added);
        Assert.Equal(2, report.Summary.Duplicates);
        var c = SourceMap.ReadCounts(f.Dir.Path, "a")!;
        Assert.Equal(new ArchiveCounts(Archived: 2, InMailbox: 4, Duplicates: 2), c);
    }

    [Fact]
    public async Task A_second_run_adds_to_the_counts_and_an_account_without_a_run_has_none()
    {
        using var f = new Fixture();
        var src = Source(f, "a", Item("1", subject: "A", body: "1"), Item("2", subject: "A", body: "1"));
        Assert.Null(SourceMap.ReadCounts(f.Dir.Path, "a"));

        await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(new ArchiveCounts(1, 2, 1), SourceMap.ReadCounts(f.Dir.Path, "a"));

        src.Items.Add(Item("3", subject: "B", body: "2"));
        await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(new ArchiveCounts(2, 3, 1), SourceMap.ReadCounts(f.Dir.Path, "a"));
    }

    /// <summary>A mail that Mailgrove moved to the trash is neither a duplicate nor "in the mailbox" any more (the trash is not the mailbox).</summary>
    [Fact]
    public async Task Mail_moved_by_the_delete_pass_is_not_counted_as_a_duplicate_and_leaves_the_mailbox_count()
    {
        using var f = new Fixture();
        Source(f, "a", Item("1", "Inbox", Old, "Rechnung", "Betrag 100"), Item("2", "Inbox", subject: "Young", body: "z"));
        var account = Account("a", DeleteAfter(30));

        await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);                         // reads the moved mail again from the trash and skips it

        Assert.Equal(new ArchiveCounts(Archived: 2, InMailbox: 1, Duplicates: 0), SourceMap.ReadCounts(f.Dir.Path, "a"));
    }

    [Fact]
    public void Counts_of_a_map_without_the_deletion_table_count_everything()
    {
        using var dir = new TempDir();
        var map = new SourceMap(dir.Path, "old");
        map.SetBatchAsync([new("Inbox", "1", "sha-a", null), new("Inbox", "2", "sha-a", null)], default).GetAwaiter().GetResult();
        map.Dispose();
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir.Path, "sourcemap", "old.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE gone";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(new ArchiveCounts(1, 2, 1), SourceMap.ReadCounts(dir.Path, "old"));
    }
}

public class U3AccountSettingsTests
{
    [Fact]
    public void A_120_settings_file_without_the_field_loads_with_the_trash_on_and_off_survives_a_save()
    {
        using var dir = new TempDir();
        var file = dir.Combine("settings.json");
        File.WriteAllText(file, """
            { "accounts": [ { "id": "a", "displayName": "A", "kind": "Imap", "imapHost": "imap.example.test", "excludedFolders": ["Spam"] } ] }
            """);
        var service = new SettingsService(file);

        var loaded = service.Load();
        Assert.True(loaded.Accounts.Single().IncludeTrash);
        Assert.Equal(["Spam"], loaded.Accounts.Single().ExcludedFolders);

        service.Save(loaded with { Accounts = [loaded.Accounts.Single() with { IncludeTrash = false }] });
        Assert.False(service.Load().Accounts.Single().IncludeTrash);
        Assert.Contains("\"includeTrash\": false", File.ReadAllText(file));
    }
}
