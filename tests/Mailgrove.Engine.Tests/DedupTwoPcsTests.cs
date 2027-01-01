using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Several PCs with one archive hide duplicates at the same time; each has its own lock and its own local data. Whatever the order of the lines is: every email stays visible.</summary>
public sealed class DedupTwoPcsTests
{
    /// <summary>The second PC. <paramref name="reversed"/>: it reads a journal in which the copies were announced the other way round, like in a location that was filled later.</summary>
    internal static async Task<DedupResult> SecondPcAsync(DedupBench b, bool reversed, Func<string, Task>? atStep = null, string name = "local2", int batch = 500)
    {
        var local = b.Dir.Combine(name);
        Directory.CreateDirectory(local);
        await using var store = new ReplicatedArchiveStore(b.Locations.Select(l => new StoreTarget(l.Name, l.Name, b.PathOf(l.Name), l.Required)).ToList(), local, 1 << 20, name.ToUpperInvariant());
        using var index = new SqliteSearchIndex(Path.Combine(local, "index.db"));
        await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, default);
        var d = new ArchiveDeduplicator(new AppSettings { LocalDataDir = local }, reversed ? new Reversed(store) : store, index, new MessageParser(), () => new MemoryStream())
        {
            Step = step => atStep?.Invoke(step).GetAwaiter().GetResult(),
        };
        return await d.RunAsync(new DedupRequest { Apply = true, BatchSize = batch }, null, default);
    }

    /// <summary>The Added events of the journal in the opposite order.</summary>
    private sealed class Reversed(ReplicatedArchiveStore inner) : IArchiveStore, IJournalWriter
    {
        public Task<StorePutResult> PutAsync(MessageEnvelope e, Stream s, CancellationToken ct) => inner.PutAsync(e, s, ct);
        public Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public Task<bool> IsDurableAsync(string s, CancellationToken ct) => inner.IsDurableAsync(s, ct);
        public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> s, CancellationToken ct) => inner.VerifyDurableOnShareAsync(s, ct);
        public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> s, CancellationToken ct) => inner.MissingAsync(s, ct);
        public Task<string?> GetArchiveIdAsync(CancellationToken ct) => inner.GetArchiveIdAsync(ct);
        public Task<Stream> OpenAsync(string s, CancellationToken ct) => inner.OpenAsync(s, ct);
        public Task LocateAsync(string s, MessageEnvelope e, MailMarks? m, CancellationToken ct) => inner.LocateAsync(s, e, m, ct);
        public Task TombstoneAsync(string s, string r, CancellationToken ct) => inner.TombstoneAsync(s, r, ct);
        public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => inner.VerifyAsync(deep, ct);
        public Task CommitEventsAsync(IReadOnlyList<JournalEvent> e, CancellationToken ct) => inner.CommitEventsAsync(e, ct);
        public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var all = new List<JournalEvent>();
            await foreach (var e in inner.ReadJournalAsync(ct)) all.Add(e);
            foreach (var e in all.Where(e => e.Type == JournalEventType.Added).Reverse()) yield return e;
            foreach (var e in all.Where(e => e.Type != JournalEventType.Added)) yield return e;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<DedupBench> CopiesAsync(int copies, int mails = 1, params (string, bool)[] locations)
    {
        var b = new DedupBench(locations);
        for (var c = 0; c < copies; c++)
        {
            for (var m = 0; m < mails; m++) b.Put("pst-" + (char)('a' + c), "i" + m, new BenchMail("m" + m), c + 1, "Folder " + c);
            await b.RunOldAsync("pst-" + (char)('a' + c));
        }
        return b;
    }

    /// <summary>What another PC writes when it hides <c>Duplicate</c> under <c>Keep</c>: places, then tombstones.</summary>
    private static async Task HideByAnotherPcAsync(DedupBench b, string run, params (string Duplicate, string Keep)[] pairs)
    {
        var journal = await b.JournalAsync(b.Locations[0].Name);
        await using var store = new ReplicatedArchiveStore(b.Locations.Select(l => new StoreTarget(l.Name, l.Name, b.PathOf(l.Name), l.Required)).ToList(), b.Dir.Combine("other-pc"), 1 << 20, "OTHER");
        var now = DateTimeOffset.UtcNow;
        await store.CommitEventsAsync(pairs.SelectMany(p => journal.Where(e => e.Sha256 == p.Duplicate && e.Type == JournalEventType.Added)
            .Select(e => new JournalEvent { Type = JournalEventType.Located, Timestamp = now, Sha256 = p.Keep, Envelope = e.Envelope, Reason = new DuplicateMark(run, p.Duplicate).ToString() })).ToList(), default);
        await store.CommitEventsAsync(pairs.Select(p => new JournalEvent { Type = JournalEventType.Tombstoned, Timestamp = now, Sha256 = p.Duplicate, Reason = new DuplicateMark(run, p.Keep).ToString() }).ToList(), default);
    }

    private static string Sha(int copy, int mail = 0) => DedupBench.ShaOf(new BenchMail("m" + mail), copy + 1);

    private static async Task AssertAllShownAsync(DedupBench b, int? mails = null)
    {
        foreach (var (location, _) in b.Locations)
        {
            var rebuilt = await b.RebuiltAsync(location);
            await b.AssertNothingLostAsync(rebuilt);
            Assert.Equal(b.Visible(), rebuilt);
            if (mails is { } n) Assert.Equal(n, rebuilt.Select(v => v[..64]).Distinct().Count());
        }
    }

    [Theory]
    [InlineData(false, "verified")]
    [InlineData(true, "verified")]
    [InlineData(true, "located")]
    [InlineData(false, "repointed")]
    [InlineData(true, "repointed")]
    [InlineData(true, "hidden")]
    public async Task At_the_same_time(bool otherOrder, string step)
    {
        using var b = await CopiesAsync(2, 5);
        var done = false;
        await SecondPcAsync(b, otherOrder, async s => { if (s == step && !done) { done = true; Assert.NotEqual(DedupOutcome.Failed, (await b.DedupAsync()).Outcome); } });
        await b.AssertNothingLostAsync(await b.RebuiltAsync());
        await b.DedupAsync();
        await AssertAllShownAsync(b, 5);
    }

    /// <summary>Which copy stays follows from the copies, not from the journal that was read.</summary>
    [Fact]
    public async Task The_copy_that_stays_does_not_depend_on_the_order_of_the_journal()
    {
        var kept = new List<string>();
        foreach (var reversed in new[] { false, true })
        {
            using var b = await CopiesAsync(3);
            await SecondPcAsync(b, reversed);
            kept.Add((await b.RebuiltAsync()).Select(v => v[..64]).Distinct().Single());
        }
        Assert.Equal([Sha(0), Sha(0)], kept);
    }

    /// <summary>Copies that hide each other, made by an earlier version or by a PC that stopped: the next start shows one of them again, under every place.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task A_circle_that_is_there_is_opened(int copies)
    {
        using var b = await CopiesAsync(copies, 2, ("one", true), ("two", true));
        for (var c = 0; c < copies; c++) await HideByAnotherPcAsync(b, $"20260101T0000{c:00}Z-abcdef", (Sha(c), Sha((c + 1) % copies)));   // every run closes the circle a bit more
        Assert.Empty((await b.RebuiltAsync()).Where(v => Enumerable.Range(0, copies).Any(c => v.StartsWith(Sha(c)))).Select(v => v[..64]).Distinct().Skip(1));
        await b.DedupAsync();
        await AssertAllShownAsync(b, 2);
    }

    /// <summary>All hidden at once: nothing of this email is visible until somebody looks.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Copies_that_were_hidden_in_one_go(int copies)
    {
        using var b = await CopiesAsync(copies);
        await HideByAnotherPcAsync(b, "20260101T000000Z-abcdef", Enumerable.Range(0, copies).Select(c => (Sha(c), Sha((c + 1) % copies))).ToArray());
        Assert.Empty(await b.RebuiltAsync());
        await b.DedupAsync();
        await AssertAllShownAsync(b, 1);
    }

    /// <summary>The other PC writes after our tombstones, before we are done: we look once more and find it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task Hidden_the_other_way_round_right_after_our_own_step(int batch)
    {
        using var b = await CopiesAsync(2, 3, ("one", true), ("two", true));
        var done = false;
        await SecondPcAsync(b, false, async s =>
        {
            if (s != "removed" || done) return;
            done = true;
            await HideByAnotherPcAsync(b, "20260101T000000Z-abcdef", (Sha(0), Sha(1)));
        }, batch: batch);
        foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));
        await b.DedupAsync();
        await AssertAllShownAsync(b, 3);
    }

    /// <summary>The PC stops right then. Its next archive run finishes the job, nobody has to start a deduplication for it.</summary>
    [Fact]
    public async Task The_next_archive_run_opens_a_circle_that_a_stopped_deduplication_left()
    {
        using var b = await CopiesAsync(2, 3);
        await Assert.ThrowsAsync<DedupBench.Crash>(() => b.DedupAsync(crashAt: "hidden"));
        await HideByAnotherPcAsync(b, "20260101T000000Z-abcdef", (Sha(0), Sha(1)), (Sha(0, 1), Sha(1, 1)));
        await b.RunAllAsync("pst-a");
        await b.AssertNothingLostAsync(await b.RebuiltAsync());
        await b.AssertNothingLostAsync(b.Visible());
    }

    /// <summary>The copy that stays was hidden by a later run under a third one, and the places that came in between are missing there.</summary>
    [Fact]
    public async Task Places_that_got_stuck_at_a_hidden_copy_are_moved_on()
    {
        using var b = await CopiesAsync(3);
        await HideByAnotherPcAsync(b, "20260101T000000Z-aaaaaa", (Sha(1), Sha(0)));      // 1 under 0, and at the same time another PC:
        await HideByAnotherPcAsync(b, "20260101T000000Z-bbbbbb", (Sha(2), Sha(1)));      // 2 under 1, which shows 1 again
        await HideByAnotherPcAsync(b, "20260101T000000Z-cccccc", (Sha(1), Sha(0)));      // 1 under 0 again, without the place of 2
        Assert.DoesNotContain(await b.RebuiltAsync(), v => v.EndsWith("pst-c/Folder 2"));
        await b.DedupAsync();
        await AssertAllShownAsync(b, 1);
    }

    /// <summary>Both PCs hid the same copy. Undoing either run gives every place back; none may vanish between the two copies.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_copy_that_two_runs_have_hidden_comes_back_with_its_places(int undone)
    {
        using var b = await CopiesAsync(2, 2);
        var before = b.Visible();
        var runs = new[] { "20260101T000000Z-aaaaaa", "20260101T000001Z-bbbbbb" };
        await HideByAnotherPcAsync(b, runs[0], (Sha(1), Sha(0)));
        await HideByAnotherPcAsync(b, runs[1], (Sha(1), Sha(0)));
        await b.DedupAsync();
        await AssertAllShownAsync(b, 2);
        foreach (var run in new[] { runs[undone], runs[1 - undone] })
        {
            await b.DedupAsync(undo: run);
            await AssertAllShownAsync(b);
        }
        // The other email was hidden by a third run.
        Assert.Superset(before.Where(v => v.StartsWith(Sha(0)) || v.StartsWith(Sha(1))).ToHashSet(), b.Visible().ToHashSet());
    }

    /// <summary>A tombstone that is not from a deduplication was set on purpose.</summary>
    [Fact]
    public async Task A_copy_that_was_removed_on_purpose_stays_away()
    {
        using var b = await CopiesAsync(2);
        await b.DedupAsync();
        await using (var store = b.OpenStore()) { await store.TombstoneAsync(Sha(0), "user", default); await store.FlushAsync(default); }
        await b.DedupAsync();
        Assert.Empty(await b.RebuiltAsync());
    }
}
