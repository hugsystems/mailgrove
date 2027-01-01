using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Index;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// The same email reaches a mailbox twice, or two mailboxes, and each copy names the address it was delivered to. Only the first file is stored. The address of the other one is in no file, so it stands in the
/// journal: in every location, before the copy is deleted in the mailbox, and through everything that a place survives.
/// </summary>
public sealed class DeliveredToTests
{
    private sealed class Bench : IDisposable
    {
        public DedupBench B { get; }
        public bool Msg { get; }
        private readonly Dictionary<string, List<FolderSource.Row>> _mailboxes = [];
        private int _number;
        public Bench(bool msg, params (string, bool)[] locations) => (Msg, B) = (msg, new DedupBench(locations.Length == 0 ? [("one", true), ("two", true)] : locations));
        public void Dispose() => B.Dispose();

        private static string Lines(string[] to) => string.Join("\r\n", to.Select(t => t.Contains(':') ? t : "Delivered-To: " + t));

        /// <param name="to">Addresses, or whole header lines.</param>
        public FolderSource.Row Put(string account, string folder, string key, params string[] to)
        {
            if (!_mailboxes.TryGetValue(account, out var rows)) _mailboxes[account] = rows = [];
            var row = new FolderSource.Row("E" + ++_number, folder, _number, new BenchMail(key) { Date = new DateTimeOffset(MarkedMsg.Sent) });
            Deliver(row, key, to);
            rows.Add(row);
            return row;
        }

        public void Deliver(FolderSource.Row row, string key, params string[] to)
        {
            row.Mail = row.Mail with { DeliveryHeaders = to.Length == 0 ? [] : Lines(to).Split("\r\n") };
            if (Msg) row.Msg = _ => new MarkedMsg(key, DeliveryHeaders: Lines(to)).Bytes();
        }

        public List<FolderSource.Row> Rows(string account) => _mailboxes[account];

        public async Task<AccountRunResult> RunAsync(string account = "a", bool delete = false, Action<ReplicatedArchiveStore>? prepare = null, bool trash = true)
        {
            await using var store = B.OpenAgentStore();
            prepare?.Invoke(store.Inner);
            using var index = B.OpenIndex();
            var kind = Msg ? SourceKind.OutlookStore : SourceKind.Imap;
            return await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a => new FolderSource(a.Id, kind, Rows(a.Id), ["Inbox", "Project", "Done", "Trash"])), B.Local, null, B.Clock)
                .RunAccountAsync(Fixture.Account(account, delete ? Fixture.DeleteAfter(1) : null) with { Kind = kind, IncludeTrash = trash }, new AccountRunOptions { AllowDelete = delete, RequiredLocations = 2 }, null, default);
        }

        /// <summary>"account/folder: addresses" of every line of one location that has some, in the order of the journal.</summary>
        public async Task<List<string>> NotedAsync(string location = "one") => (await B.JournalAsync(location)).Where(e => e.Envelope?.DeliveredTo is not null)
            .Select(e => $"{e.Envelope!.AccountId}/{e.Envelope.FolderPath}: {string.Join(", ", e.Envelope.DeliveredTo!)}").ToList();

        /// <summary>What holds now: the lines of every email since its last tombstone, in every location.</summary>
        public async Task<List<string>> HeldAsync(string location = "one")
        {
            var held = new Dictionary<string, SortedSet<string>>();
            foreach (var e in await B.JournalAsync(location))
            {
                if (e.Type == JournalEventType.Tombstoned) { held.Remove(e.Sha256); continue; }
                if (!held.TryGetValue(e.Sha256, out var set)) held[e.Sha256] = set = new(StringComparer.Ordinal);
                foreach (var a in e.Envelope?.DeliveredTo ?? []) set.Add($"{e.Sha256[..6]} {e.Envelope!.AccountId}/{e.Envelope.FolderPath}: {a}");
            }
            return held.Values.SelectMany(s => s).Order(StringComparer.Ordinal).ToList();
        }

        public async Task AssertSameEverywhereAsync()
        {
            var first = await HeldAsync(B.Locations[0].Name);
            foreach (var (location, _) in B.Locations.Skip(1)) Assert.Equal(first, await HeldAsync(location));
            // And the index says the same, as it is and when it is made again from any of them (that is what a restore does, too).
            var byAccount = first.Select(h => h[..h.IndexOf('/')] + h[h.IndexOf(':')..]).Distinct().Order(StringComparer.Ordinal).ToList();
            Assert.Equal(byAccount, await InIndexAsync("index.db"));
            foreach (var (location, _) in B.Locations)
            {
                var name = "again-" + Guid.NewGuid().ToString("N") + ".db";
                await using (var store = new PackArchiveStore(B.PathOf(location), B.Dir.Combine("look-" + Guid.NewGuid().ToString("N")), 1 << 20, "PC"))
                using (var index = B.OpenIndex(name)) Assert.Empty((await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default)).Errors);
                Assert.Equal(byAccount, await InIndexAsync(name));
            }
        }

        private async Task<List<string>> InIndexAsync(string name)
        {
            using var index = B.OpenIndex(name);
            var list = new List<string>();
            foreach (var (sha, account) in B.Visible(name).Select(v => (v[..64], v[65..v.IndexOf('/')])).Distinct())
                foreach (var address in await index.GetDeliveredToAsync(sha, account, default)) list.Add($"{sha[..6]} {account}: {address}");
            return list.Order(StringComparer.Ordinal).ToList();
        }

        public async Task<int> FilesAsync() => (await B.JournalAsync(B.Locations[0].Name)).Count(e => e.Type == JournalEventType.Added);
    }

    private static string[] ById(IEnumerable<string> held) => held.Select(h => h[7..]).ToArray();

    // ------------------------------------------------------------------ noted once

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_address_of_a_copy_that_is_not_stored_is_in_the_journal_once(bool msg)
    {
        using var b = new Bench(msg);
        b.Put("a", "Inbox", "m1", "info@example.com");
        Assert.Equal(1, (await b.RunAsync()).Added);
        b.Put("a", "Project", "m1", "sales@example.com");
        b.Put("b", "Inbox", "m1", "office@example.com");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, (await b.RunAsync()).Added);
            Assert.Equal(0, (await b.RunAsync("b")).Added);
        }
        foreach (var location in new[] { "one", "two" }) Assert.Equal(["a/Project: sales@example.com", "b/Inbox: office@example.com"], await b.NotedAsync(location));
        await b.AssertSameEverywhereAsync();
        Assert.Equal(1, await b.FilesAsync());
    }

    /// <summary>The address of the stored file, in whatever case, or no address at all: nothing to say.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_noted_that_the_stored_file_says(bool msg)
    {
        using var b = new Bench(msg);
        b.Put("a", "Inbox", "m1", "info@example.com", "X-Original-To: sales@example.com");
        await b.RunAsync();
        b.Put("a", "Project", "m1", "X-Envelope-To: <INFO@example.com>", "X-Original-To: Sales <sales@example.com>");
        b.Put("a", "Done", "m1");
        await b.RunAsync();
        Assert.Equal((1, 0), (await b.FilesAsync(), (await b.NotedAsync()).Count));
        Assert.DoesNotContain("deliveredTo", string.Join("", Directory.GetFiles(b.B.PathOf("one"), "*.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    /// <summary>Several headers, several addresses in one, folded, with a name, and one that is no address: it is kept as it is written.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_value_counts_by_itself(bool msg)
    {
        using var b = new Bench(msg);
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        b.Put("a", "Project", "m1", "info@example.com", "Delivered-To:\r\n\tSales Team\r\n <sales@example.com>", "x-original-to: a1@example.com, a2@example.com", "X-Envelope-To: ", "Delivered-To: not an (address", "Delivered-To: SALES@example.com",
            "X-Other-To: nobody@example.com");
        await b.RunAsync();
        Assert.Equal(["a/Project: sales@example.com, a1@example.com, a2@example.com, not an (address"], await b.NotedAsync());
    }

    /// <summary>The account has the email already and the copy lies in its trash: usually nothing is written about that. Its address still is. What Mailgrove has moved there itself says nothing new.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_in_the_trash_is_noted_when_its_address_is_new(bool msg)
    {
        using var b = new Bench(msg);
        b.Put("a", "Inbox", "m1", "info@example.com");
        b.Put("a", "Project", "m1", "sales@example.com");
        await b.RunAsync();
        b.Put("a", "Trash", "m1", "office@example.com");
        b.Put("a", "Trash", "m1", "sales@example.com");
        b.Put("a", "Trash", "m1", "info@example.com");
        b.Put("a", "Trash", "m1");
        for (var i = 0; i < 3; i++) Assert.Equal(0, (await b.RunAsync()).Added);
        Assert.Equal(["a/Project: sales@example.com", "a/Trash: office@example.com"], await b.NotedAsync());
        Assert.Equal(1, await b.FilesAsync());
    }

    // ------------------------------------------------------------------ before deleting

    /// <summary>The second required location does not take the line: the copy stays, whether the run met it while archiving or only right before deleting.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Nothing_is_deleted_before_every_required_location_has_the_address(bool msg, bool onlyWhileDeleting)
    {
        using var b = new Bench(msg);
        var first = b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        if (onlyWhileDeleting) b.Deliver(first, "m1", "sales@example.com"); else b.Put("a", "Project", "m1", "sales@example.com");
        var rows = b.Rows("a").Count;
        var run = await b.RunAsync(delete: true, prepare: s => s.StoreAt(1).FaultHook = (stage, _) => { if (stage == StoreStage.BeforeJournalRename) throw new IOException("the location does not answer"); });
        Assert.Equal((0, true, rows), (run.Deleted, run.DeletePassFailed, b.Rows("a").Count));
        Assert.Empty(await b.NotedAsync("two"));

        Assert.Equal(rows, (await b.RunAsync(delete: true)).Deleted);
        foreach (var location in new[] { "one", "two" }) Assert.Equal([$"a/{(onlyWhileDeleting ? "Inbox" : "Project")}: sales@example.com"], await b.NotedAsync(location));
        Assert.Equal(1, await b.FilesAsync());
    }

    /// <summary>A required location was restored from a state before the line. The other one still has it, and so has the index.</summary>
    [Fact]
    public async Task A_required_location_that_has_lost_the_address_gets_it_before_anything_is_deleted()
    {
        using var b = new Bench(msg: true);
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        var before = Directory.GetFiles(b.B.PathOf("two"), "*.jsonl", SearchOption.AllDirectories).ToHashSet();
        b.Put("a", "Project", "m1", "sales@example.com");
        await b.RunAsync();
        foreach (var f in Directory.GetFiles(b.B.PathOf("two"), "*.jsonl", SearchOption.AllDirectories).Where(f => !before.Contains(f))) File.Delete(f);
        Assert.Equal(2, (await b.RunAsync(delete: true)).Deleted);
        await b.AssertSameEverywhereAsync();
        Assert.Equal(["a/Project: sales@example.com"], ById(await b.HeldAsync("two")));
    }

    // ------------------------------------------------------------------ other locations

    /// <summary>Two addresses for one place, in two lines: a location that is filled later needs both, not only the first line of the place.</summary>
    [Theory]
    [InlineData("replaced one", false)]
    [InlineData("replaced two", true)]
    [InlineData("new", false)]
    [InlineData("new", true)]
    [InlineData("away", false)]
    public async Task A_location_that_was_filled_later_has_the_addresses(string how, bool refill)
    {
        using var b = new Bench(true, ("one", true), ("two", how != "away"));
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        if (how == "away") Directory.Move(b.B.PathOf("two"), b.B.PathOf("two-away"));
        foreach (var to in new[] { "sales@example.com", "office@example.com" }) { b.Put("a", "Project", "m1", to); await b.RunAsync(); }
        Assert.Equal(2, (await b.NotedAsync()).Count);

        if (how == "away") Directory.Move(b.B.PathOf("two-away"), b.B.PathOf("two"));
        else if (how == "new") { b.B.Locations.Add(("three", true)); Directory.CreateDirectory(b.B.PathOf("three")); }
        else { Directory.Delete(b.B.PathOf(how[9..]), true); Directory.CreateDirectory(b.B.PathOf(how[9..])); }
        if (refill) { await using var store = b.B.OpenStore(); Assert.True((await store.SyncAsync(new SyncOptions(), null, default)).Ok); }
        else await b.B.FlushAsync();

        await b.AssertSameEverywhereAsync();
        Assert.Equal(2, (await b.HeldAsync(b.B.Locations[^1].Name)).Count);
        var files = b.B.Locations.Sum(l => DedupBench.Files(b.B.PathOf(l.Name)).Count);
        await b.B.FlushAsync();
        Assert.Equal(files, b.B.Locations.Sum(l => DedupBench.Files(b.B.PathOf(l.Name)).Count));   // once is enough
    }

    // ------------------------------------------------------------------ mailgrove dedup

    /// <summary>Both copies are stored, as 1.3.1 did it. Then the second one is hidden: its address, and what was noted about it, goes to the copy that stays. An undo takes it back.</summary>
    [Theory]
    [InlineData(true, "b")]
    [InlineData(true, "a")]
    [InlineData(false, "b")]
    [InlineData(false, "a")]
    public async Task Dedup_moves_the_addresses_and_undo_takes_them_back(bool msg, string secondAccount)
    {
        using var b = new Bench(msg);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, secondAccount, secondAccount == "a" ? "Inbox" : "Old", "sales@example.com");
        Assert.Equal(2, await b.FilesAsync());
        var before = await b.HeldAsync();

        var run = await b.B.DedupAsync();
        Assert.Equal(1, run.Report!.Hidden);
        Assert.Equal([secondAccount == "a" ? "a/Inbox: sales@example.com" : "b/Old: sales@example.com"], ById(await b.HeldAsync()));
        await b.AssertSameEverywhereAsync();
        // Nothing more to do, and a later location gets it too.
        var lines = (await b.B.JournalAsync()).Count;
        await b.B.DedupAsync();
        Assert.Equal(lines, (await b.B.JournalAsync()).Count);
        b.B.Locations.Add(("three", true));
        Directory.CreateDirectory(b.B.PathOf("three"));
        await b.B.FlushAsync();
        await b.AssertSameEverywhereAsync();

        await b.B.DedupAsync(undo: run.Report.RunId);
        Assert.Equal(before, await b.HeldAsync());
        Assert.Equal(2, b.B.VisibleMails());
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>The copy that is hidden names one address in its file, and another one is noted for the same place. Both go to the copy that stays and are found, and an undo brings back what was there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dedup_moves_the_address_in_the_file_also_when_another_one_is_noted_for_the_place(bool msg)
    {
        using var b = new Bench(msg);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "b", "Old", "sales@example.com");
        await NoteAsync(b, 1, e => e with { DeliveredTo = ["office@example.com"] });
        var before = await b.HeldAsync();
        Assert.Equal(["b/Old: office@example.com"], ById(before));

        var run = await b.B.DedupAsync();
        Assert.Equal(1, run.Report!.Hidden);
        Assert.Equal(["b/Old: office@example.com", "b/Old: sales@example.com"], ById(await b.HeldAsync()));
        await b.AssertSameEverywhereAsync();
        using (var index = b.B.OpenIndex())
            foreach (var to in new[] { "info", "sales", "office" }) Assert.Equal(1, (await index.SearchAsync(new SearchQuery { Text = $"to:{to}@example.com" }, default)).TotalCount);
        var lines = (await b.B.JournalAsync()).Count;
        await b.B.DedupAsync();
        Assert.Equal(lines, (await b.B.JournalAsync()).Count);

        await b.B.DedupAsync(undo: run.Report.RunId);
        Assert.Equal(before, await b.HeldAsync());
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>A further line about the email that was stored as this one, as a run writes it.</summary>
    private static async Task NoteAsync(Bench b, int file, Func<MessageEnvelope, MessageEnvelope> change, MailMarks? marks = null)
    {
        var added = (await b.B.JournalAsync()).Where(e => e.Type == JournalEventType.Added).ElementAt(file);
        var place = change(added.Envelope! with { Size = null });
        await using var store = b.B.OpenAgentStore();
        using var index = b.B.OpenIndex();
        await store.LocateAsync(added.Sha256, place, marks, default);
        await store.FlushAsync(default);
        await index.AddLocationAsync(added.Sha256, place, default);
    }

    /// <summary>Two runs have moved the same address to the same place, each from another hidden copy. A location that was filled again knows both, so taking back the first one leaves the address. Filling it once is enough.</summary>
    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public async Task A_location_that_was_filled_again_knows_every_copy_an_address_came_from(string replaced)
    {
        using var b = new Bench(msg: true);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        var first = await b.B.DedupAsync();
        b.B.Clock.Advance(TimeSpan.FromHours(1));
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        Assert.Equal(1, (await b.B.DedupAsync()).Report!.Hidden);

        Directory.Delete(b.B.PathOf(replaced), true);
        Directory.CreateDirectory(b.B.PathOf(replaced));
        await b.B.FlushAsync();
        async Task<List<string>> OriginsAsync(string location) => (await b.B.JournalAsync(location)).Where(e => e.Envelope?.DeliveredTo is not null).Select(e => e.Reason!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, (await OriginsAsync("one")).Count);
        Assert.Equal(await OriginsAsync("one"), await OriginsAsync("two"));
        int Files() => b.B.Locations.Sum(l => DedupBench.Files(b.B.PathOf(l.Name)).Count);
        var files = Files();
        for (var i = 0; i < 2; i++)
        {
            await b.B.FlushAsync();
            await using var store = b.B.OpenStore();
            Assert.True((await store.SyncAsync(new SyncOptions(), null, default)).Ok);
            Assert.Equal(files, Files());
        }

        b.B.Clock.Advance(TimeSpan.FromHours(1));
        await b.B.DedupAsync(undo: first.Report!.RunId);
        Assert.Equal(["a/Inbox: sales@example.com"], ById(await b.HeldAsync()));
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>A location lacks a line with an address and older marks, and has the newer marks of the same place. It gets the address, and the marks stay the newer ones.</summary>
    [Fact]
    public async Task A_line_that_is_filled_in_for_its_address_brings_no_older_marks()
    {
        using var b = new Bench(msg: true);
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        HashSet<string> Lines() => [.. Directory.GetFiles(b.B.PathOf("two"), "*.jsonl", SearchOption.AllDirectories)];
        MailMarks Category(string name, int hour) => new() { Categories = [name], SeenAt = b.B.Clock.GetUtcNow().AddHours(hour) };
        var before = Lines();
        await NoteAsync(b, 0, e => e with { FolderPath = "Project", DeliveredTo = ["sales@example.com"] }, Category("old", 1));
        var lost = Assert.Single(Lines().Except(before));
        await NoteAsync(b, 0, e => e with { FolderPath = "Project" }, Category("new", 2));
        File.Delete(lost);
        await b.B.FlushAsync();
        await using (var store = b.B.OpenStore()) Assert.True((await store.SyncAsync(new SyncOptions(), null, default)).Ok);

        Assert.Equal(["a/Project: sales@example.com"], ById(await b.HeldAsync("two")));
        Assert.Equal(["new"], (await b.B.JournalAsync("two")).Where(e => e.Marks is not null).Select(e => Assert.Single(e.Marks!.Categories)));
        using var index = b.B.OpenIndex("again.db");
        await using var two = new PackArchiveStore(b.B.PathOf("two"), b.B.Dir.Combine("look"), 1 << 20, "PC");
        await new IndexRebuilder(two, index, new MessageParser()).RebuildAsync(null, default);
        Assert.Equal(["new"], Assert.Single(await index.GetMarksAsync(b.B.Visible("again.db")[0][..64], default), p => p.Marks is not null).Marks!.Categories);
    }

    /// <summary>A long value is cut. What is left is the same text again when it is read from the journal, so it is written once.</summary>
    [Fact]
    public async Task A_value_that_is_cut_at_a_character_of_two_halves_is_noted_once()
    {
        using var b = new Bench(msg: true);
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync();
        var value = new string('x', 499) + "\U0001F600 and more";
        for (var i = 0; i < 4; i++)
        {
            b.Put("a", "Trash", "m1", "Delivered-To: " + value);                // another copy of the same kind in every run
            await b.RunAsync();
        }
        Assert.Single(await b.NotedAsync());
        Assert.Equal(1, (await b.RunAsync(delete: true)).Deleted);
    }

    /// <summary>A location was away while the undo took an address back from a place that both copies have. It must not keep it.</summary>
    [Fact]
    public async Task A_location_that_was_away_during_an_undo_gives_the_address_back_too()
    {
        using var b = new Bench(true, ("one", true), ("two", false));
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        var run = await b.B.DedupAsync();
        await b.AssertSameEverywhereAsync();
        Directory.Move(b.B.PathOf("two"), b.B.PathOf("two-away"));
        b.B.Clock.Advance(TimeSpan.FromHours(1));
        await b.B.DedupAsync(undo: run.Report!.RunId);
        Directory.Move(b.B.PathOf("two-away"), b.B.PathOf("two"));
        await b.B.FlushAsync();
        Assert.Empty(await b.HeldAsync("two"));
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>Two hidden copies from two runs with the same address: taking back one of them leaves the address of the other one.</summary>
    [Fact]
    public async Task An_undo_leaves_the_address_of_another_copy_that_is_still_hidden()
    {
        using var b = new Bench(msg: true);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        var first = await b.B.DedupAsync();
        b.B.Clock.Advance(TimeSpan.FromHours(1));
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        var second = await b.B.DedupAsync();
        Assert.Equal(1, second.Report!.Hidden);
        await b.B.DedupAsync(undo: first.Report!.RunId);
        Assert.Equal(["a/Inbox: sales@example.com"], ById(await b.HeldAsync()));
        await b.B.DedupAsync(undo: second.Report.RunId);
        Assert.Empty(await b.HeldAsync());
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>A further copy is met while the second one is hidden. Its address belongs to its place, and an undo does not lose it.</summary>
    [Theory]
    [InlineData("a", "Inbox")]
    [InlineData("b", "Inbox")]
    [InlineData("c", "Inbox")]
    public async Task What_is_noted_after_a_dedup_survives_its_undo(string account, string folder)
    {
        using var b = new Bench(msg: true);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "b", "Inbox", "sales@example.com");
        var run = await b.B.DedupAsync();
        b.Put(account, folder, "m1", "office@example.com");
        Assert.Equal(0, (await b.RunAsync(account)).Added);
        Assert.Contains($"{account}/{folder}: office@example.com", ById(await b.HeldAsync()));
        await b.B.DedupAsync(undo: run.Report!.RunId);
        Assert.Equal([$"{account}/{folder}: office@example.com"], ById(await b.HeldAsync()));
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>Another PC has hidden the second copy at the same time and gave its place to none: the next deduplication moves the place, with the address in the file of the hidden copy.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_place_that_got_stuck_at_a_hidden_copy_is_moved_with_its_address(bool msg, bool noted)
    {
        using var b = new Bench(msg);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "b", "Old", "sales@example.com");
        if (noted) await NoteAsync(b, 1, e => e with { DeliveredTo = ["office@example.com"] });
        var files = (await b.B.JournalAsync()).Where(e => e.Type == JournalEventType.Added).Select(e => e.Sha256).ToList();
        await using (var store = b.B.OpenAgentStore())
            await store.CommitEventsAsync([new JournalEvent { Type = JournalEventType.Tombstoned, Timestamp = b.B.Clock.GetUtcNow(), Sha256 = files[1], Reason = new DuplicateMark("20270101T000000Z-abcdef", files[0]).ToString() }], default);
        Assert.Empty(await b.HeldAsync());
        await b.B.DedupAsync();
        Assert.Equal(noted ? ["b/Old: office@example.com", "b/Old: sales@example.com"] : ["b/Old: sales@example.com"], ById(await b.HeldAsync()));
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>Stopped at any step and started again: the same end as without a stop.</summary>
    [Theory]
    [InlineData("located")]
    [InlineData("indexed")]
    [InlineData("hidden")]
    [InlineData("undo:shown")]
    [InlineData("undo:trimmed")]
    public async Task A_stopped_dedup_or_undo_comes_to_the_same_addresses(string at)
    {
        using var b = new Bench(msg: true);
        await StoreAsync(b, "a", "Inbox", "info@example.com");
        await StoreAsync(b, "a", "Inbox", "sales@example.com");
        var undo = at.StartsWith("undo:", StringComparison.Ordinal);
        if (!undo) await Assert.ThrowsAsync<DedupBench.Crash>(() => b.B.DedupAsync(crashAt: at));
        await b.B.DedupAsync();
        Assert.Equal(["a/Inbox: sales@example.com"], ById(await b.HeldAsync()));
        var runs = (await b.B.JournalAsync()).Where(e => e.Type == JournalEventType.Tombstoned).Select(e => DuplicateMark.Parse(e.Reason)!.RunId).Distinct().ToList();
        foreach (var run in runs)
        {
            if (undo) await Assert.ThrowsAsync<DedupBench.Crash>(() => b.B.DedupAsync(undo: run, crashAt: at[5..]));
            await b.B.DedupAsync(undo: run);
        }
        Assert.Equal(2, b.B.VisibleMails());
        if (undo) Assert.Empty(await b.HeldAsync());
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>Stored by itself, as it was before copies were compared by what they say.</summary>
    private static async Task StoreAsync(Bench b, string account, string folder, string to)
    {
        b.B.Clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(30);                                                   // the time of archiving decides which copy stays
        await using var store = b.B.OpenAgentStore();
        using var index = b.B.OpenIndex();
        var env = new MessageEnvelope
        {
            AccountId = account, FolderPath = folder, Source = b.Msg ? SourceKind.OutlookStore : SourceKind.Imap, SourceItemId = account + folder + to, Format = b.Msg ? MessageFormat.Msg : MessageFormat.Eml,
            Date = new DateTimeOffset(MarkedMsg.Sent), Subject = "Subject m1", From = "Max <max@example.com>", To = ["Anna"], MessageIdHeader = "<m1@example.com>",
        };
        var bytes = b.Msg ? new MarkedMsg("m1", DeliveryHeaders: "Delivered-To: " + to).Bytes() : new BenchMail("m1") { Date = env.Date.Value, DeliveryHeaders = ["Delivered-To: " + to] }.Bytes(Environment.TickCount);
        var put = await store.PutAsync(env, new MemoryStream(bytes), default);
        await store.FlushAsync(default);
        await index.AddAsync([await IndexDocuments.BuildAsync(store, new MessageParser(), put.Sha256, env, "", NullLog.Instance, null, default)], default);
    }

    // ------------------------------------------------------------------ found

    /// <summary>The address of the stored file and that of the copy, with the search there is. Also after the index is made again, a deduplication and its undo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_addresses_are_found(bool msg)
    {
        using var b = new Bench(msg);
        b.Put("a", "Inbox", "m1", "info@example.com");
        b.Put("a", "Inbox", "m2", "info@example.com");
        await b.RunAsync();
        b.Put("b", "Inbox", "m1", "sales@example.com");
        Assert.Equal(0, (await b.RunAsync("b")).Added);
        async Task<(long Info, long Sales, long None)> FoundAsync(string name = "index.db")
        {
            using var index = b.B.OpenIndex(name);
            async Task<long> In(string text) => (await index.SearchAsync(new SearchQuery { Text = text }, default)).TotalCount;
            Assert.Equal(await In("info@example.com"), await In("to:info@example.com"));
            return (await In("to:info@example.com"), await In("to:sales@example.com"), await In("to:nobody@example.com"));
        }
        Assert.Equal((2, 1, 0), await FoundAsync());
        await using (var store = b.B.OpenAgentStore())
        using (var index = b.B.OpenIndex("again.db")) await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default);
        Assert.Equal((2, 1, 0), await FoundAsync("again.db"));

        await StoreAsync(b, "c", "Inbox", "office@example.com");
        var run = await b.B.DedupAsync();
        Assert.Equal(1, run.Report!.Hidden);
        Assert.Equal((2, 1, 0), await FoundAsync());
        using (var index = b.B.OpenIndex()) Assert.Equal(1, (await index.SearchAsync(new SearchQuery { Text = "to:office@example.com" }, default)).TotalCount);
        await b.B.DedupAsync(undo: run.Report.RunId);
        Assert.Equal((2, 1, 0), await FoundAsync());
        using (var index = b.B.OpenIndex())
        {
            var hit = Assert.Single((await index.SearchAsync(new SearchQuery { Text = "to:office@example.com" }, default)).Hits);   // the copy that is shown again, by its own file
            Assert.Equal("c", hit.Message.Envelope.AccountId);
        }
    }

    // ------------------------------------------------------------------ format, GoBD

    [Fact]
    public async Task The_line_is_what_the_format_says_and_part_of_the_chain()
    {
        using var b = new Bench(true, ("one", true));
        var gobd = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = b.B.Clock.GetUtcNow() };
        void Chained(ReplicatedArchiveStore s) => s.JournalChain = new GobdJournalChain(() => gobd);
        b.Put("a", "Inbox", "m1", "info@example.com");
        await b.RunAsync(prepare: Chained);
        b.Put("a", "Project", "m1", "sales@example.com");
        await b.RunAsync(prepare: Chained);
        b.Put("a", "Inbox", "m2");
        await b.RunAsync(prepare: Chained);
        Assert.True(GobdChainCheck.Instance.Check(b.B.PathOf("one"), new IntegrityCheckOptions(true)).Ok);
        var file = Directory.GetFiles(b.B.PathOf("one"), "*.jsonl", SearchOption.AllDirectories).Single(f => f.Contains("journal") && File.ReadAllText(f).Contains("sales@example.com"));
        using var line = JsonDocument.Parse(File.ReadAllLines(file).Single(l => l.Contains("sales@example.com")));
        Assert.Equal("located", line.RootElement.GetProperty("type").GetString());
        Assert.Equal(["sales@example.com"], line.RootElement.GetProperty("envelope").GetProperty("deliveredTo").EnumerateArray().Select(e => e.GetString()));
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllText(file, File.ReadAllText(file).Replace("sales@example.com", "other@example.com"));
        Assert.False(GobdChainCheck.Instance.Check(b.B.PathOf("one"), new IntegrityCheckOptions(true)).Ok);
    }
}
