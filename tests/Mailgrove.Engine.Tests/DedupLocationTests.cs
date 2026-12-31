using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Several storage locations: one is away, was replaced, comes back later or is new.</summary>
public sealed class DedupLocationTests
{
    [Fact]
    public async Task A_required_location_that_is_away_stops_it_before_anything_is_hidden()
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        Directory.Move(b.PathOf("two"), b.PathOf("two-away"));

        var result = await b.DedupAsync();
        Assert.Equal((DedupOutcome.Failed, 0L), (result.Outcome, result.Report!.Hidden));
        Assert.Equal(13, b.VisibleMails());
        Assert.DoesNotContain(await b.JournalAsync(), e => e.Type != JournalEventType.Added && e.Reason is not null);

        Directory.Move(b.PathOf("two-away"), b.PathOf("two"));
        await b.DedupAsync();
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>The location goes away in the middle: after the places were written, before the tombstones.</summary>
    [Fact]
    public async Task A_required_location_that_goes_away_in_the_middle()
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        var result = await b.DedupAsync(prepare: s => s.StoreAt(0).FaultHook = (stage, path) =>
        {
            if (stage == StoreStage.BeforeJournalRename && File.ReadAllText(path).Contains("\"tombstoned\"")) Directory.Move(b.PathOf("two"), b.PathOf("two-away"));
        });
        Assert.Equal(DedupOutcome.Failed, result.Outcome);
        Directory.Move(b.PathOf("two-away"), b.PathOf("two"));
        foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));
        await b.DedupAsync();
        await b.AssertDeduplicatedAsync();
    }

    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public async Task A_replaced_location_is_filled_first_and_ends_in_the_same_state(string replaced)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        Directory.Delete(b.PathOf(replaced), true);
        Directory.CreateDirectory(b.PathOf(replaced));
        await b.DedupAsync();
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>Replaced after the deduplication: the packs come back with their Added events, and the hidden copies must not come back with them.</summary>
    [Theory]
    [InlineData("one", false)]
    [InlineData("two", false)]
    [InlineData("one", true)]
    [InlineData("two", true)]
    public async Task A_location_that_is_replaced_later_shows_no_duplicates(string replaced, bool refill)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("one", true), ("two", true));
        await b.DedupAsync();
        Directory.Delete(b.PathOf(replaced), true);
        Directory.CreateDirectory(b.PathOf(replaced));
        if (refill) { await using var store = b.OpenStore(); Assert.True((await store.SyncAsync(new SyncOptions(), null, default)).Ok); }
        else await b.FlushAsync();
        await b.AssertDeduplicatedAsync();
    }

    [Fact]
    public async Task A_new_location_gets_the_hidden_state_with_the_packs()
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await b.DedupAsync();
        b.Locations.Add(("new", true));
        Directory.CreateDirectory(b.PathOf("new"));
        await b.FlushAsync();
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>An optional location is away during the deduplication and blocks nothing. Until it has caught up, the other one is read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_optional_location_that_comes_back_later_catches_up(bool alsoUndone)
    {
        using var b = await DedupSetups.TwoPstFilesAsync(("optional", false), ("one", true));
        var original = b.Visible();
        Directory.Move(b.PathOf("optional"), b.PathOf("away"));
        var run = await b.DedupAsync();
        Assert.Equal(DedupOutcome.Completed, run.Outcome);
        if (alsoUndone) await b.DedupAsync(undo: run.Report!.RunId);
        await b.RunAsync("pst-b");
        Directory.Move(b.PathOf("away"), b.PathOf("optional"));

        Assert.Equal(b.Visible(), await b.RebuiltAsync());                     // the first location in the list, but it is behind
        await b.FlushAsync();
        Assert.Equal(b.Visible(), await b.RebuiltAsync("optional"));
        if (alsoUndone) Assert.Equal(original, b.Visible());
        else await b.AssertDeduplicatedAsync();
        var files = DedupBench.Files(b.PathOf("optional")).Count;
        await b.FlushAsync();
        Assert.Equal(files, DedupBench.Files(b.PathOf("optional")).Count);      // once is enough
    }

    /// <summary>The bytes of the copy that would stay are damaged on one required location: the pair is left alone, or it is stored again first.</summary>
    [Fact]
    public async Task A_damaged_copy_never_stands_for_another_one()
    {
        using var b = new DedupBench(("one", true));
        var mail = new BenchMail("m") { Attachments = [("a.txt", string.Concat(Enumerable.Repeat("content ", 200)))] };
        b.Put("pst-a", "1", mail, 1);
        b.Put("pst-b", "1", mail, 2);
        await b.RunOldAsync("pst-a");
        await b.RunOldAsync("pst-b");
        await b.DedupAsync(apply: false);                                       // the contents are known from now on
        var pack = Directory.GetFiles(b.PathOf("one"), "*.zip", SearchOption.AllDirectories).Order().First();
        var bytes = File.ReadAllBytes(pack);
        for (var i = 120; i < 300; i++) bytes[i] ^= 0x55;
        File.WriteAllBytes(pack, bytes);

        var result = await b.DedupAsync();
        Assert.NotEqual(DedupOutcome.Completed, result.Outcome);
        Assert.Equal((0L, 1L), (result.Report!.Hidden, result.Report.NotConfirmed));
        Assert.Contains(DedupBench.ShaOf(mail, 2) + " pst-b/Inbox", b.Visible());
        Assert.DoesNotContain(await b.JournalAsync(), e => e.Type == JournalEventType.Tombstoned);
    }

    /// <summary>
    /// Replaced by an empty folder, and the first thing that comes is the same email from another account: the new location holds it before it is filled from the other one, so it lacks no
    /// pack. It still lacks the place the email had.
    /// </summary>
    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public async Task A_replaced_location_that_gets_the_same_mail_again_knows_its_old_places(string replaced)
    {
        using var b = new DedupBench(("one", true), ("two", true));
        b.Put("pst-a", "1", new BenchMail("m"), 1);
        b.Put("pst-b", "1", new BenchMail("m"), 1);
        await b.RunAsync("pst-a");
        Directory.Delete(b.PathOf(replaced), true);
        Directory.CreateDirectory(b.PathOf(replaced));
        await b.RunAsync("pst-b");
        await b.FlushAsync();
        foreach (var location in new[] { "one", "two" }) await b.AssertNothingLostAsync(await b.RebuiltAsync(location));
    }

    /// <summary>A replaced location gets the further place first and the pack with the email after it. The place must be known there all the same.</summary>
    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public async Task A_place_found_right_after_a_location_was_replaced_is_known_on_every_location(string replaced)
    {
        using var b = new DedupBench(("one", true), ("two", true));
        b.Put("pst-a", "1", new BenchMail("m"), 1);
        b.Put("pst-b", "1", new BenchMail("m"), 2);
        await b.RunAsync("pst-a");
        Directory.Delete(b.PathOf(replaced), true);
        Directory.CreateDirectory(b.PathOf(replaced));
        Assert.Equal(1, (await b.RunAsync("pst-b")).Duplicates);
        foreach (var location in new[] { "one", "two" }) Assert.Equal(b.Visible(), await b.RebuiltAsync(location));
        Assert.Equal(2, b.Visible().Count);
    }
}
