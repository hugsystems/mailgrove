using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Index;
using Mailgrove.Store;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// The notes about flags and categories with the real store, index and parser: they are in the journal of every location, survive everything that a place survives, and older versions read the archive as before.
/// </summary>
public sealed class MarksTests
{
    private const string Id = "ol";

    private sealed class Bench : IDisposable
    {
        public DedupBench B { get; }
        public List<FolderSource.Row> Rows { get; } = [];
        private int _number;

        public Bench(params (string, bool)[] locations) => B = new DedupBench(locations);
        public void Dispose() => B.Dispose();

        private static BenchMail Mail(MarkedMsg m) => new(m.Key) { MessageId = m.MessageId ? m.Key + "@example.com" : null, Date = new DateTimeOffset(MarkedMsg.Sent) };

        public FolderSource.Row Put(string folder, MarkedMsg msg)
        {
            var row = new FolderSource.Row("E" + ++_number, folder, _number, Mail(msg)) { Msg = _ => msg.Bytes() };
            Rows.Add(row);
            return row;
        }

        public static void Change(FolderSource.Row row, MarkedMsg msg) => row.Msg = _ => msg.Bytes();

        public async Task<AccountRunResult> RunAsync(string account = Id, bool delete = false, Action<ReplicatedArchiveStore>? prepare = null, List<FolderSource.Row>? rows = null)
        {
            await using var store = B.OpenAgentStore();
            prepare?.Invoke(store.Inner);
            using var index = B.OpenIndex();
            return await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a => new FolderSource(a.Id, a.Kind, rows ?? Rows, ["Inbox", "Project", "Done", "Trash"])), B.Local, null, B.Clock)
                .RunAccountAsync(Fixture.Account(account, delete ? Fixture.DeleteAfter(1) : null) with { Kind = SourceKind.OutlookStore }, new AccountRunOptions { AllowDelete = delete, RequiredLocations = 2 }, null, default);
        }

        /// <summary>"account/folder flag categories" of every place in the search index.</summary>
        public async Task<List<string>> ShownAsync(string index = "index.db")
        {
            using var i = B.OpenIndex(index);
            var list = new List<string>();
            foreach (var sha in B.Visible(index).Select(v => v[..64]).Distinct())
                foreach (var p in await i.GetMarksAsync(sha, default)) list.Add($"{sha[..8]} {p.AccountId}/{p.FolderPath} {p.Marks?.Flag ?? "-"} {string.Join(',', p.Marks?.Categories ?? [])}".TrimEnd());
            return list.Order(StringComparer.Ordinal).ToList();
        }

        /// <summary>The same from an index that is rebuilt from the journal of one location.</summary>
        public async Task<List<string>> RebuiltAsync(string location)
        {
            var name = "again-" + Guid.NewGuid().ToString("N") + ".db";
            await using var store = new PackArchiveStore(B.PathOf(location), B.Dir.Combine("look-" + Guid.NewGuid().ToString("N")), 1 << 20, "PC");
            using (var index = B.OpenIndex(name)) Assert.Empty((await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default)).Errors);
            return await ShownAsync(name);
        }

        public async Task AssertSameEverywhereAsync()
        {
            var shown = await ShownAsync();
            foreach (var (location, _) in B.Locations) Assert.Equal(shown, await RebuiltAsync(location));
        }

        /// <summary>What the program shows for the only email that is visible.</summary>
        public async Task AssertShownAsync(string flag, string categories, int flags = 1)
        {
            using var index = B.OpenIndex();
            var sha = Assert.Single(B.Visible().Select(v => v[..64]).Distinct());
            await using var store = B.OpenStore();
            await using var file = await store.OpenAsync(sha, default);
            var shown = await ShownMarks.ReadAsync(sha, () => file, MessageFormat.Msg, new MessageParser(), () => index, default, ownsIndex: false);
            Assert.Equal((flag, categories, flags), (shown.Flag, string.Join(',', shown.Categories.Order(StringComparer.Ordinal)), shown.Flags.Count()));
        }

        public string Line(string end) => ShownAsync().Result.Single(l => l.Contains(end))[9..];
    }

    [Fact]
    public async Task A_note_is_in_every_location_and_survives_a_rebuilt_index()
    {
        using var b = new Bench(("one", true), ("two", true));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        Assert.Equal(1, (await b.RunAsync()).Added);
        Bench.Change(row, new MarkedMsg("m1", Flag: 2, Categories: ["Customer", "Größe"]));
        row.MoveTo("Project", row.Mail);
        b.Put("Inbox", new MarkedMsg("m2"));
        row = b.Rows[0];
        b.Rows[0] = new FolderSource.Row("E1x", "Project", 50, row.Mail) { Msg = row.Msg };

        Assert.Equal(1, (await b.RunAsync()).Added);                            // m2 only

        Assert.Equal("ol/Project flagged Customer,Größe", b.Line("Project"));
        await b.AssertSameEverywhereAsync();
        foreach (var location in new[] { "one", "two" })
        {
            var note = Assert.Single(await b.B.JournalAsync(location), e => e.Marks is not null);
            Assert.Equal(("Project", "E1x", "2024-03-15", "Follow up"), (note.Envelope!.FolderPath, note.Envelope.SourceItemId, note.Marks!.Due, note.Marks.Text));
        }
        await using var store = b.B.OpenStore();
        Assert.True((await store.VerifyAsync(true, default)).Ok);
    }

    /// <summary>A location that was replaced, is new, or was away gets the notes with the emails.</summary>
    [Theory]
    [InlineData("replaced one", false)]
    [InlineData("replaced two", false)]
    [InlineData("replaced one", true)]
    [InlineData("new", false)]
    [InlineData("new", true)]
    [InlineData("away", false)]
    public async Task A_location_that_was_filled_later_has_the_notes(string how, bool refill)
    {
        using var b = new Bench(("one", true), ("two", how != "away"));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        b.Put("Inbox", new MarkedMsg("m2"));
        await b.RunAsync();
        if (how == "away") Directory.Move(b.B.PathOf("two"), b.B.PathOf("two-away"));
        // Two changes in one place, and one that takes everything away in another.
        foreach (var (folder, msg) in new[] { ("Project", new MarkedMsg("m1", Flag: 2)), ("Project", new MarkedMsg("m1", Flag: 1, Categories: ["Done"])), ("Done", new MarkedMsg("m1")) })
        {
            b.Rows[0] = new FolderSource.Row(b.Rows[0].Id + "x", folder, b.Rows[0].Number + 100, row.Mail) { Msg = _ => msg.Bytes() };
            await b.RunAsync();
        }
        var shown = await b.ShownAsync();
        Assert.Contains(shown, l => l.EndsWith("Project complete Done"));
        Assert.Contains(shown, l => l.EndsWith("Done none"));

        if (how == "away") Directory.Move(b.B.PathOf("two-away"), b.B.PathOf("two"));
        else if (how == "new") { b.B.Locations.Add(("three", true)); Directory.CreateDirectory(b.B.PathOf("three")); }
        else { Directory.Delete(b.B.PathOf(how[9..]), true); Directory.CreateDirectory(b.B.PathOf(how[9..])); }
        if (refill) { await using var store = b.B.OpenStore(); Assert.True((await store.SyncAsync(new SyncOptions(), null, default)).Ok); }
        else await b.B.FlushAsync();

        await b.AssertSameEverywhereAsync();
        var files = b.B.Locations.Sum(l => DedupBench.Files(b.B.PathOf(l.Name)).Count);
        await b.B.FlushAsync();
        Assert.Equal(files, b.B.Locations.Sum(l => DedupBench.Files(b.B.PathOf(l.Name)).Count));   // once is enough
    }

    /// <summary>The second required location goes away after the emails are there and before it takes the note. Nothing is deleted until it has it.</summary>
    [Fact]
    public async Task Nothing_is_deleted_before_every_required_location_has_the_note()
    {
        using var b = new Bench(("one", true), ("two", true));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        await b.RunAsync();
        Bench.Change(row, new MarkedMsg("m1", Flag: 2));
        var failed = false;
        var run = await b.RunAsync(delete: true, prepare: s => s.StoreAt(1).FaultHook = (stage, path) =>
        {
            if (stage == StoreStage.BeforeJournalRename) { failed = true; throw new IOException("the location does not answer"); }
        });
        Assert.True(failed);
        Assert.Equal((0, true), (run.Deleted, run.DeletePassFailed));
        Assert.Single(b.Rows);
        Assert.Equal(1, (await b.RunAsync(delete: true)).Deleted);
        await b.AssertSameEverywhereAsync();
        foreach (var location in new[] { "one", "two" }) Assert.Contains(await b.B.JournalAsync(location), e => e.Marks?.Flag == MailMarks.Flagged);
    }

    /// <summary>One required location was restored from a state before the note, and the other one still has it: the index and the first location say that all is well.</summary>
    [Fact]
    public async Task A_required_location_that_has_lost_the_note_gets_it_before_anything_is_deleted()
    {
        using var b = new Bench(("one", true), ("two", true));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        await b.RunAsync();
        var before = Directory.GetFiles(b.B.PathOf("two"), "*.jsonl", SearchOption.AllDirectories).ToHashSet();
        b.Rows[0] = new FolderSource.Row("E1x", "Project", 50, row.Mail) { Msg = _ => new MarkedMsg("m1", Flag: 2).Bytes() };
        await b.RunAsync();
        foreach (var f in Directory.GetFiles(b.B.PathOf("two"), "*.jsonl", SearchOption.AllDirectories).Where(f => !before.Contains(f))) File.Delete(f);
        Assert.Equal(1, (await b.RunAsync(delete: true)).Deleted);
        Assert.Contains(await b.B.JournalAsync("two"), e => e.Marks?.Flag == MailMarks.Flagged);
        await b.AssertSameEverywhereAsync();
    }

    /// <summary>The clock of the PC was set back between two changes of a single email. The later look still counts, also in an index that is rebuilt.</summary>
    [Fact]
    public async Task A_clock_that_was_set_back_does_not_bring_back_old_marks()
    {
        using var b = new Bench(("one", true));
        var mail = b.Put("Inbox", new MarkedMsg("m1")).Mail;
        await b.RunAsync();
        async Task Moved(string id, string folder, MarkedMsg msg)
        {
            b.Rows[0] = new FolderSource.Row(id, folder, b.Rows[0].Number + 10, mail) { Msg = _ => msg.Bytes() };
            await b.RunAsync();
        }
        await Moved("E1x", "Project", new MarkedMsg("m1", Flag: 2));
        await b.AssertShownAsync(MailMarks.Flagged, "");
        b.B.Clock.Advance(TimeSpan.FromHours(-1));
        await Moved("E1y", "Done", new MarkedMsg("m1"));
        await b.AssertShownAsync(MailMarks.NoFlag, "", flags: 0);
        await b.AssertSameEverywhereAsync();
    }

    // ------------------------------------------------------------------ mailgrove dedup

    /// <summary>Two PST files that 1.3.0 has stored completely: the same emails, but the second file has other marks.</summary>
    private static async Task<(Bench Bench, List<string> Before)> TwoFilesAsync(MarkedMsg a, MarkedMsg second, string folderA = "Inbox", string folderB = "Inbox", string accountB = "pst-b")
    {
        var b = new Bench(("one", true), ("two", true));
        await StoreAsync(b, "pst-a", folderA, a);
        b.B.Clock.Advance(TimeSpan.FromHours(1));
        await Task.Delay(30);                                                   // the time of archiving decides which copy stays
        await StoreAsync(b, accountB, folderB, second);
        return (b, await b.ShownAsync());
    }

    private static async Task StoreAsync(Bench b, string account, string folder, MarkedMsg msg)
    {
        await using var store = b.B.OpenAgentStore();
        using var index = b.B.OpenIndex();
        var env = new MessageEnvelope
        {
            AccountId = account, FolderPath = folder, Source = SourceKind.OutlookStore, SourceItemId = account + folder, Format = MessageFormat.Msg, Date = new DateTimeOffset(MarkedMsg.Sent), Subject = "Subject " + msg.Key,
            From = "Max <max@example.com>", To = ["Anna"], MessageIdHeader = msg.MessageId ? $"<{msg.Key}@example.com>" : null,
        };
        var put = await store.PutAsync(env, new MemoryStream(msg.Bytes()), default);
        await store.FlushAsync(default);
        await index.AddAsync([new IndexDocument(new ArchivedMessage(put.Sha256, put.Size, env, ""), msg.Text, "")], default);
    }

    [Fact]
    public async Task Dedup_hides_a_copy_that_differs_only_in_its_marks_and_notes_them_at_the_other_one()
    {
        var (b, before) = await TwoFilesAsync(new MarkedMsg("m1"), new MarkedMsg("m1", Flag: 2, Categories: ["Customer"]));
        using (b)
        {
            var run = await b.B.DedupAsync();
            Assert.Equal((1L, 1L, 0L, 0L), (run.Report!.Duplicates, run.Report.Hidden, run.Report.Different, run.Report.Unclear));
            Assert.Equal(["pst-a/Inbox -", "pst-b/Inbox flagged Customer"], (await b.ShownAsync()).Select(l => l[9..]));
            await b.AssertSameEverywhereAsync();
            var note = Assert.Single(await b.B.JournalAsync(), e => e.Marks is not null);
            Assert.StartsWith("dedup:", note.Reason);
            Assert.NotNull(note.Marks!.SeenAt);

            Assert.Equal(0, (await b.B.DedupAsync()).Report!.Duplicates);
            await b.B.DedupAsync(undo: run.Report.RunId);
            Assert.Equal(before, await b.ShownAsync());                         // the marks are in the file of the hidden copy
            await b.AssertSameEverywhereAsync();
        }
    }

    /// <summary>The same email from two PST files, with another id of the transport or none: one of the two is hidden. With another text both stay.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Dedup_takes_no_notice_of_the_correlator_of_the_transport(bool messageId, bool otherText)
    {
        foreach (var second in new[] { new byte[] { 2, 2 }, null })
        {
            var (b, _) = await TwoFilesAsync(new MarkedMsg("m1", MessageId: messageId, Correlator: [1, 1]), new MarkedMsg("m1", otherText ? "Other text" : "Text", MessageId: messageId, Correlator: second));
            using (b)
            {
                Assert.Equal(otherText ? 0 : 1, (await b.B.DedupAsync()).Report!.Hidden);
                Assert.Equal(otherText ? 2 : 1, b.B.VisibleMails());
                Assert.DoesNotContain(await b.B.JournalAsync(), e => e.Marks is not null);
            }
        }
    }

    /// <summary>Two PST files with the same email from two deliveries: one is hidden, and an undo brings it back. With another text or another address for replies both stay.</summary>
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [InlineData(true, "text")]
    [InlineData(false, "text")]
    [InlineData(true, "reply")]
    [InlineData(false, "reply")]
    public async Task Dedup_takes_no_notice_of_what_differs_between_two_deliveries(bool messageId, string other)
    {
        foreach (var delivery in new[] { 2, 3 })
        {
            var second = new MarkedMsg("m1", other == "text" ? "Other text" : "Text", MessageId: messageId, Delivery: delivery, ReplyTo: other == "reply" ? "eva@example.com" : "anna@example.com");
            var (b, before) = await TwoFilesAsync(new MarkedMsg("m1", MessageId: messageId, Delivery: 1), second);
            using (b)
            {
                var run = await b.B.DedupAsync();
                Assert.Equal(other.Length > 0 ? 0 : 1, run.Report!.Hidden);
                Assert.Equal(other.Length > 0 ? 2 : 1, b.B.VisibleMails());
                await b.AssertSameEverywhereAsync();
                if (other.Length > 0) continue;
                await b.B.DedupAsync(undo: run.Report.RunId);
                Assert.Equal(2, b.B.VisibleMails());
                Assert.Equal(before, await b.ShownAsync());
                await b.AssertSameEverywhereAsync();
            }
        }
    }

    /// <summary>A new run meets the email in another account: a further place, no second file.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_run_takes_no_notice_of_the_correlator_of_the_transport(bool messageId)
    {
        using var b = new Bench(("one", true));
        FolderSource.Row Row(string id, MarkedMsg msg) =>
            new(id, "Inbox", 1, new BenchMail("m1") { MessageId = messageId ? "m1@example.com" : null, Subject = "Subject m1", Date = new DateTimeOffset(MarkedMsg.Sent) }) { Msg = _ => msg.Bytes() };
        Assert.Equal(1, (await b.RunAsync("pst-a", rows: [Row("a", new MarkedMsg("m1", MessageId: messageId, Correlator: [1, 1]))])).Added);
        Assert.Equal(0, (await b.RunAsync("pst-b", rows: [Row("b", new MarkedMsg("m1", MessageId: messageId, Correlator: [2, 2]))])).Added);
        Assert.Equal(0, (await b.RunAsync("pst-c", rows: [Row("c", new MarkedMsg("m1", MessageId: messageId))])).Added);
        Assert.Equal(1, (await b.RunAsync("pst-d", rows: [Row("d", new MarkedMsg("m1", "Other text", MessageId: messageId, Correlator: [1, 1]))])).Added);
        Assert.Equal(2, b.B.VisibleMails());
    }

    /// <summary>The file of the copy that stays is flagged, the hidden one was not: that must be said, or its place would show the flag too.</summary>
    [Fact]
    public async Task An_unmarked_hidden_copy_does_not_take_over_the_marks_in_the_file_of_the_other_one()
    {
        var (b, _) = await TwoFilesAsync(new MarkedMsg("m1", Flag: 2), new MarkedMsg("m1"));
        using (b)
        {
            await b.B.DedupAsync();
            Assert.Equal(["pst-a/Inbox -", "pst-b/Inbox none"], (await b.ShownAsync()).Select(l => l[9..]));
            using var index = b.B.OpenIndex();
            var sha = b.B.Visible()[0][..64];
            await using var store = b.B.OpenStore();
            await using var file = await store.OpenAsync(sha, default);
            var shown = await ShownMarks.ReadAsync(sha, () => file, MessageFormat.Msg, new MessageParser(), () => index, default, ownsIndex: false);
            Assert.Equal(MailMarks.Flagged, shown.Flag);                        // in the first file it still is
        }
    }

    /// <summary>Both copies lie in one folder of one account: nobody can tell two copies from one that was marked again, so the marks of both are shown. An undo brings back what was there.</summary>
    [Fact]
    public async Task In_the_same_place_the_marks_of_both_copies_are_shown_and_undo_takes_them_back()
    {
        var (b, before) = await TwoFilesAsync(new MarkedMsg("m1", Categories: ["old"]), new MarkedMsg("m1", Flag: 1, Categories: ["new"]), accountB: "pst-a");
        using (b)
        {
            Assert.Equal(2, before.Count);
            var run = await b.B.DedupAsync();
            Assert.Equal(1, run.Report!.Hidden);
            Assert.Equal(["pst-a/Inbox complete new,old"], (await b.ShownAsync()).Select(l => l[9..]));
            await b.AssertSameEverywhereAsync();
            await b.B.DedupAsync(undo: run.Report.RunId);
            Assert.Equal(before, await b.ShownAsync());
            await b.AssertSameEverywhereAsync();
        }
    }

    /// <summary>One copy is marked and the other one, stored later or earlier, is not: whichever is hidden, the marks stay visible, also in a location that is added afterwards.</summary>
    [Theory]
    [InlineData(true, "Inbox", "pst-a")]
    [InlineData(false, "Inbox", "pst-a")]
    [InlineData(true, "Project", "pst-a")]
    [InlineData(false, "Project", "pst-a")]
    [InlineData(true, "Inbox", "pst-b")]
    [InlineData(false, "Inbox", "pst-b")]
    public async Task Dedup_never_hides_the_marks_of_a_copy(bool markedFirst, string folder, string account)
    {
        var marked = new MarkedMsg("m1", Flag: 2, Categories: ["Customer"]);
        var (b, before) = await TwoFilesAsync(markedFirst ? marked : new MarkedMsg("m1"), markedFirst ? new MarkedMsg("m1") : marked, folderB: folder, accountB: account);
        using (b)
        {
            var run = await b.B.DedupAsync();
            Assert.Equal(1, run.Report!.Hidden);
            await b.AssertShownAsync(MailMarks.Flagged, "Customer");
            b.B.Locations.Add(("three", true));
            Directory.CreateDirectory(b.B.PathOf("three"));
            await b.B.FlushAsync();
            await b.AssertSameEverywhereAsync();
            await b.AssertShownAsync(MailMarks.Flagged, "Customer");
            await b.B.DedupAsync(undo: run.Report.RunId);
            Assert.Equal(before, await b.ShownAsync());
            await b.AssertSameEverywhereAsync();
        }
    }

    /// <summary>Two copies in one folder of the mailbox, one of them marked. Archived, deleted, and then a location is added: it gets only the last note of the folder, and that says everything.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_location_that_is_added_later_shows_the_marks_of_both_copies(bool markedFirst, bool bothMarked)
    {
        using var b = new Bench(("one", true), ("two", true));
        foreach (var n in new[] { 1, 2 }) b.Put("Inbox", new MarkedMsg("m1"));
        await b.RunAsync();
        Bench.Change(b.Rows[markedFirst ? 0 : 1], new MarkedMsg("m1", Flag: 2, Categories: ["Customer"]));
        if (bothMarked) Bench.Change(b.Rows[markedFirst ? 1 : 0], new MarkedMsg("m1", Flag: 1, FlagText: "Call", Categories: ["Project"]));
        Assert.Equal(2, (await b.RunAsync(delete: true)).Deleted);
        b.B.Locations.Add(("three", true));
        Directory.CreateDirectory(b.B.PathOf("three"));
        await b.B.FlushAsync();
        await b.AssertSameEverywhereAsync();
        await b.AssertShownAsync(MailMarks.Flagged, bothMarked ? "Customer,Project" : "Customer", bothMarked ? 2 : 1);
    }

    /// <summary>What one required location says is not enough: the other one lacks the note, or knows an older one.</summary>
    [Fact]
    public async Task The_ledger_asks_every_required_location()
    {
        var env = new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Msg };
        var sha = new string('a', 64);
        var flagged = new MailMarks { Flag = MailMarks.Flagged, SeenAt = DateTimeOffset.UnixEpoch };
        JournalEvent Line(JournalEventType type, MailMarks? marks = null) => new() { Type = type, Timestamp = DateTimeOffset.UnixEpoch, Sha256 = sha, Envelope = env, Marks = marks };
        async Task<MailMarks?> Ask(params JournalEvent[][] journals) => (await MarksLedger.LoadAsync(new Journals(journals), default)).NewState(sha, "a", flagged, MailMarks.None, otherCopies: false);
        JournalEvent[] with = [Line(JournalEventType.Added), Line(JournalEventType.Located, flagged)], without = [Line(JournalEventType.Added)], older = [.. with, Line(JournalEventType.Located, MailMarks.None with { SeenAt = DateTimeOffset.UnixEpoch.AddDays(1) })];
        Assert.Null(await Ask(with, with));
        Assert.Equal(flagged.Key, (await Ask(with, without))?.Key);
        Assert.Equal(flagged.Key, (await Ask(without, with))?.Key);
        Assert.Equal(flagged.Key, (await Ask(with, older))?.Key);
        Assert.Equal(flagged.Key, (await Ask([Line(JournalEventType.Located, flagged), Line(JournalEventType.Added)]))?.Key);   // in front of the email: does not count

        // The same for the address of a copy that is not stored.
        JournalEvent To(JournalEventType type, params string[] to) => Line(type) with { Envelope = env with { FolderPath = "Old", DeliveredTo = to.Length == 0 ? null : to } };
        async Task<bool> Lacks(params JournalEvent[][] journals) => (await MarksLedger.LoadAsync(new Journals(journals), default)).LacksAddress(sha, "a", ["sales@example.com"]);
        JournalEvent[] named = [To(JournalEventType.Added), To(JournalEventType.Located, "SALES@example.com", "x@example.com")], unnamed = [To(JournalEventType.Added), To(JournalEventType.Located, "x@example.com")];
        Assert.False(await Lacks(named, named));
        Assert.True(await Lacks(named, unnamed));
        Assert.True(await Lacks(unnamed, named));
        Assert.True(await Lacks([.. named, Line(JournalEventType.Tombstoned) with { Envelope = null }, To(JournalEventType.Located)]));
        Assert.True(await Lacks(named.Select(e => e with { Envelope = e.Envelope! with { AccountId = "b" } }).ToArray()));
    }

    private sealed class Journals(JournalEvent[][] journals) : IArchiveStore, IConfirmsEvents
    {
        private static async IAsyncEnumerable<JournalEvent> Of(JournalEvent[] events) { await Task.CompletedTask; foreach (var e in events) yield return e; }
        public Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadRequiredJournalsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<IAsyncEnumerable<JournalEvent>>>(journals.Select(Of).ToList());
        public Task<bool> AreEventsConfirmedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<StorePutResult> PutAsync(MessageEnvelope e, Stream s, CancellationToken ct) => throw new NotSupportedException();
        public Task FlushAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsDurableAsync(string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> s, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetArchiveIdAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAsync(string s, CancellationToken ct) => throw new NotSupportedException();
        public Task LocateAsync(string s, MessageEnvelope e, MailMarks? m, CancellationToken ct) => throw new NotSupportedException();
        public Task TombstoneAsync(string s, string r, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Flagged after the duplicates were hidden: the note stands at the copy that is shown. After an undo it belongs to the copy whose place it is about.</summary>
    [Fact]
    public async Task What_is_noted_after_the_dedup_goes_back_with_the_place()
    {
        var (b, _) = await TwoFilesAsync(new MarkedMsg("m1"), new MarkedMsg("m1", Categories: ["old"]));
        using (b)
        {
            var run = await b.B.DedupAsync();
            await b.RunAsync("pst-b", rows: [new FolderSource.Row("pst-bInbox", "Inbox", 1, new BenchMail("m1") { Date = new DateTimeOffset(MarkedMsg.Sent) }) { Msg = _ => new MarkedMsg("m1", Flag: 2).Bytes() }]);
            Assert.Equal("pst-b/Inbox flagged", b.Line("pst-b"));
            await b.B.DedupAsync(undo: run.Report!.RunId);
            Assert.Equal(["pst-a/Inbox -", "pst-b/Inbox flagged"], (await b.ShownAsync()).Select(l => l[9..]).Order(StringComparer.Ordinal));
            await b.AssertSameEverywhereAsync();
        }
    }

    /// <summary>Stopped at any step and started again: the same end as without a stop.</summary>
    [Theory]
    [InlineData("verified")]
    [InlineData("located")]
    [InlineData("indexed")]
    [InlineData("repointed")]
    [InlineData("hidden")]
    [InlineData("removed")]
    [InlineData("undo:shown")]
    [InlineData("undo:indexedAgain")]
    [InlineData("undo:forgotten")]
    [InlineData("undo:trimmed")]
    public async Task A_stopped_dedup_or_undo_comes_to_the_same_marks(string at)
    {
        foreach (var account in new[] { "pst-a", "pst-b" })
        {
            var (b, before) = await TwoFilesAsync(new MarkedMsg("m1", Categories: ["old"]), new MarkedMsg("m1", Flag: 1), accountB: account);
            using (b)
            {
                var undo = at.StartsWith("undo:", StringComparison.Ordinal);
                if (!undo) await Assert.ThrowsAsync<DedupBench.Crash>(() => b.B.DedupAsync(crashAt: at));
                await b.B.DedupAsync();
                Assert.Contains(await b.ShownAsync(), l => l.EndsWith(account + (account == "pst-a" ? "/Inbox complete old" : "/Inbox complete")));
                await b.AssertSameEverywhereAsync();
                await using (var store = b.B.OpenStore())
                using (var index = b.B.OpenIndex())
                {
                    var runs = await new ArchiveDeduplicator(new AppSettings { LocalDataDir = b.B.Local }, store, index, new MessageParser(), () => new MemoryStream()).ListRunsAsync(default);
                    foreach (var run in runs!)
                    {
                        if (undo) await Assert.ThrowsAsync<DedupBench.Crash>(() => UndoAsync(b, run.RunId, at[5..]));
                        await UndoAsync(b, run.RunId, null);
                    }
                }
                // Every copy has its own place and marks again. (The place that a stopped run had moved stays at the other copy as well, as in 1.3.1: shown twice, never not at all.)
                var after = await b.ShownAsync();
                Assert.Empty(before.Except(after));
                Assert.All(after.Except(before), l => Assert.EndsWith(account == "pst-b" && at is "located" or "indexed" or "repointed" ? "pst-b/Inbox -" : "nothing", l));
                await b.AssertSameEverywhereAsync();
            }
        }
        static Task<DedupResult> UndoAsync(Bench b, string run, string? crash) => b.B.DedupAsync(undo: run, crashAt: crash);
    }

    // ------------------------------------------------------------------ other versions, GoBD

    /// <summary>The journal event of 1.3.0 and 1.3.1, as it was: without the field.</summary>
    private sealed record EventOf130
    {
        public required JournalEventType Type { get; init; }
        public required DateTimeOffset Timestamp { get; init; }
        public required string Sha256 { get; init; }
        public MessageEnvelope? Envelope { get; init; }
        public string? PackId { get; init; }
        public string? Reason { get; init; }
        public string? Prev { get; init; }
    }

    /// <summary>An older version reads a note as what it is without the field: the email was seen in this place. (Checked with the real 1.3.0 and 1.3.1 too, see docs/FORMAT.md, section 4.2.)</summary>
    [Fact]
    public async Task An_older_version_reads_a_note_as_a_place()
    {
        using var b = new Bench(("one", true));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        await b.RunAsync();
        b.Rows[0] = new FolderSource.Row("E1x", "Project", 50, row.Mail) { Msg = _ => new MarkedMsg("m1", Flag: 2, Categories: ["Customer"]).Bytes() };
        await b.RunAsync();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
        var lines = Directory.GetFiles(b.B.PathOf("one"), "*.jsonl", SearchOption.AllDirectories).Where(f => f.Contains("journal")).Order().SelectMany(File.ReadAllLines).ToList();
        var note = Assert.Single(lines, l => l.Contains("\"marks\""));
        Assert.Contains("\"marks\":{\"categories\":[\"Customer\"],\"flag\":\"flagged\",\"text\":\"Follow up\",\"due\":\"2024-03-15\",\"replyRequested\":true,\"seenAt\":\"2026-12-16T12:00:00+00:00\"}", note);
        var old = lines.Select(l => JsonSerializer.Deserialize<EventOf130>(l, options)!).ToList();
        Assert.Equal([JournalEventType.Added, JournalEventType.Located], old.Select(e => e.Type));
        Assert.Equal((old[0].Sha256, "Project"), (old[1].Sha256, old[1].Envelope!.FolderPath));
    }

    [Fact]
    public async Task In_gobd_mode_a_note_is_a_line_of_the_chain()
    {
        using var b = new Bench(("one", true));
        var row = b.Put("Inbox", new MarkedMsg("m1"));
        var gobd = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = b.B.Clock.GetUtcNow() };
        void Chained(ReplicatedArchiveStore s) => s.JournalChain = new GobdJournalChain(() => gobd);
        await b.RunAsync(prepare: Chained);
        Bench.Change(row, new MarkedMsg("m1", Flag: 1));
        Assert.Equal(1, (await b.RunAsync(delete: true, prepare: Chained)).Deleted);
        var note = Assert.Single(await b.B.JournalAsync(), e => e.Marks is not null);
        Assert.Equal(64, note.Prev!.Length);
        Assert.True(GobdChainCheck.Instance.Check(b.B.PathOf("one"), new IntegrityCheckOptions(true)).Ok);
        b.Put("Inbox", new MarkedMsg("m2"));
        await b.RunAsync(prepare: Chained);
        Assert.True(GobdChainCheck.Instance.Check(b.B.PathOf("one"), new IntegrityCheckOptions(true)).Ok);
        // Somebody changes the note afterwards.
        var file = Directory.GetFiles(b.B.PathOf("one"), "*.jsonl", SearchOption.AllDirectories).Single(f => f.Contains("journal") && File.ReadAllText(f).Contains("\"complete\""));
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"complete\"", "\"flagged\""));
        Assert.False(GobdChainCheck.Instance.Check(b.B.PathOf("one"), new IntegrityCheckOptions(true)).Ok);
    }
}
