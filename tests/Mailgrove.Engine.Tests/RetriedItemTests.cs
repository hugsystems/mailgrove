using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Index;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// An Outlook item was archived in one folder, moved to another one, and could not be read there once, so it is on the list of the source. What is proven for the first folder says nothing about its
/// content now: it is read and compared.
/// </summary>
public sealed class RetriedItemTests
{
    private static readonly string[] Order = ["First", "Inbox", "Last"];
    private const string Id = "retried";

    private static BenchMail Mail(string text, bool messageId) => new BenchMail("r1") { Text = text, MessageId = messageId ? "r1@example.com" : null };

    private static async Task<AccountRunResult> RunAsync(LegacyBench b, List<FolderSource.Row> rows, bool delete, string? retry = null, Action<FolderSource.Row>? onOpen = null, Action<FolderSource.Row>? onNext = null,
        AccountRunOptions? options = null)
    {
        await using var store = b.OpenStore();
        using var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db"));
        return await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a => new FolderSource(a.Id, a.Kind, rows, Order)
        {
            Export = b.NextExport(), Retry = retry, OnOpen = onOpen, OnNext = onNext,
            OnDelete = async row => Assert.True(await b.HoldsAsync(row.Mail), $"{row.Id} is deleted, and '{row.Mail.Text}' is not in the archive"),
        }), b.Local, null, b.Clock).RunAccountAsync(b.Account(Id, delete ? 1 : null) with { Kind = SourceKind.OutlookStore }, options ?? new AccountRunOptions { AllowDelete = delete }, null, default);
    }

    /// <summary>r1 is archived in "Inbox" and is in "Last" now, with this text; the cursor is past it there.</summary>
    private static async Task<List<FolderSource.Row>> MovedAsync(LegacyBench b, bool messageId, string text)
    {
        var rows = new List<FolderSource.Row> { new("r1", "Inbox", 1, Mail("first text", messageId)), new("top", "Last", 100, new BenchMail("top")) };
        Assert.Equal(2, (await RunAsync(b, rows, delete: false)).Added);
        rows[0].MoveTo("Last", Mail(text, messageId));
        return rows;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_changed_item_is_archived_before_it_is_deleted(bool delete, bool messageId)
    {
        using var b = new LegacyBench();
        var rows = await MovedAsync(b, messageId, "other text");
        var item = rows[0];
        var r = await RunAsync(b, rows, delete, retry: "r1");
        Assert.Equal(1, r.Added);
        Assert.True(await b.HoldsAsync(item.Mail));
        for (var run = 0; run < 2; run++) Assert.Equal(0, (await RunAsync(b, rows, delete)).Added);
        Assert.Equal(!delete, rows.Contains(item));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task An_unchanged_item_is_not_stored_twice(bool delete, bool messageId)
    {
        using var b = new LegacyBench();
        var rows = await MovedAsync(b, messageId, "first text");
        var item = rows[0];
        for (var run = 0; run < 3; run++) Assert.Equal(0, (await RunAsync(b, rows, delete, retry: run == 0 ? "r1" : null)).Added);
        Assert.Equal(!delete, rows.Contains(item));
        await using var store = b.OpenStore();
        var places = new List<string>();
        await foreach (var e in store.ReadJournalAsync(default)) if (e.Envelope is { SourceItemId: "r1" } p) places.Add($"{e.Type} {p.FolderPath}");
        Assert.Equal(["Added Inbox", "Located Last"], places);                    // its new place is in the journal
    }

    /// <summary>It still cannot be read: the run goes on with everything else, and the item stays in the mailbox until it was read.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_that_still_cannot_be_read_stays_and_stops_nothing(bool delete)
    {
        using var b = new LegacyBench();
        var rows = await MovedAsync(b, messageId: true, "other text");
        var item = rows[0];
        for (var run = 0; run < 4; run++)
        {
            var fresh = new FolderSource.Row("new" + run, "Last", 200 + run, new BenchMail("new" + run));
            rows.Add(fresh);
            var r = await RunAsync(b, rows, delete, retry: "r1", onOpen: x => { if (x.Id == "r1") throw new SourceExportException("cannot be exported", new IOException()); });
            Assert.Equal((1, false, false), (r.Added, r.Aborted, r.DeletePassFailed));
            Assert.Contains(item, rows);
            Assert.Equal(!delete, rows.Contains(fresh));
        }
        await RunAsync(b, rows, delete, retry: "r1");
        Assert.True(await b.HoldsAsync(item.Mail));
        await RunAsync(b, rows, delete);
        Assert.Equal(!delete, rows.Contains(item));
    }

    /// <summary>Entered in this run without a look at its content, because another import of the same file knows it. Then it is moved and changed, and comes from the list as well.</summary>
    [Fact]
    public async Task An_entry_of_this_run_that_was_not_read_is_no_proof()
    {
        using var b = new LegacyBench();
        var rows = new List<FolderSource.Row> { new("r1", "Inbox", 1, Mail("first text", true)), new("r2", "Inbox", 2, new BenchMail("r2")) };
        AccountRunOptions Import(string key) => new() { CursorKey = key, IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true };
        const string file = Id + ".pst-0a1b2c3d-outlook";
        Assert.Equal(2, (await RunAsync(b, rows, delete: false, options: Import(file))).Added);

        var range = SourceMap.RangeKey(file, new DateOnly(2020, 1, 1), null);
        File.WriteAllText(new CursorStore(b.Local).PathFor(range), JsonSerializer.Serialize(new { accountId = Id, state = "{}" }));
        var opened = new List<string>();
        await RunAsync(b, rows, delete: false, retry: "r1", onOpen: x => opened.Add(x.Id), onNext: x => { if (x.Id == "r2") rows[0].MoveTo("First", Mail("other text", true)); }, options: Import(range));
        Assert.Equal(["r1"], opened);
        Assert.True(await b.HoldsAsync(rows[0].Mail));
    }
}
