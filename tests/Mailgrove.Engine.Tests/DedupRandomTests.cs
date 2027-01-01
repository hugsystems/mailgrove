using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// Any order of imports, repeated imports, deduplications (also stopped ones), undoing, deleting in the source, and locations that go, come back or are
/// replaced, a second PC that hides duplicates at the same time, source maps that version 1.3.0 left, texts in charsets that do not fit: every email that was ever archived can still be
/// found with its content, under every place it had, and nothing is deleted in a mailbox that the archive does not hold.
/// </summary>
public abstract class DedupRandomRuns
{
    protected static async Task RunAsync(int seed)
    {
        var random = new Random(seed);
        using var b = new DedupBench(("one", true), ("two", true), ("optional", false));
        var accounts = new[] { "pst-a", "pst-b", "pst-c" };
        var variants = new[] { "original", "text", "attachment content", "bcc", "sent copy", "unreadable", "charset 1", "charset 2", "preamble", "importance" };
        var steps = Enum.GetNames<Action_>();
        var crashes = new[] { "verified", "located", "indexed", "remembered", "repointed", "hidden", "removed", "shown", "indexedAgain", "forgotten", "trimmed", "returned" };
        var log = new List<string>();
        var archived = new HashSet<string>();
        var skipped = new HashSet<string>();                                   // accounts in which 1.3.0 may have left out emails that nobody has read again yet
        var optionalAway = false;
        void BringBack()
        {
            // It went away before anything was in it: then the agent does not know it yet and has made a new folder in its place.
            if (Directory.Exists(b.PathOf("optional"))) { Assert.Empty(Directory.GetFileSystemEntries(b.PathOf("optional-away"))); Directory.Delete(b.PathOf("optional-away")); }
            else Directory.Move(b.PathOf("optional-away"), b.PathOf("optional"));
        }
        int items = 0;
        void Log(AccountRunResult r) => log[^1] += $" (added {r.Added}, duplicates {r.Duplicates}, deleted {r.Deleted}{string.Concat(r.Errors.Select(e => ", " + e))})";

        for (var i = 0; i < 28; i++)
        {
            var action = Enum.Parse<Action_>(steps[random.Next(steps.Length)]);
            var account = accounts[random.Next(accounts.Length)];
            log.Add($"{i}: {action} {account}");
            switch (action)
            {
                case Action_.Import or Action_.ImportOld:
                    for (var n = random.Next(1, 5); n > 0; n--)
                    {
                        var key = "r" + random.Next(6);
                        var mail = CrossSourceDedupTests.Variant(variants[random.Next(variants.Length)]) with { Key = key, MessageId = random.Next(4) == 0 ? null : key + "@example.com", Subject = "Subject " + key };
                        b.Put(account, "i" + items++, mail, random.Next(1, 40), random.Next(3) == 0 ? "Other" : "Inbox");
                    }
                    if (!b.Mailboxes.ContainsKey(account)) break;
                    if (action == Action_.Import) Log(await b.RunAsync(account, import: true)); else { await b.RunAs130Async(account); skipped.Add(account); }
                    archived.Add(account);
                    if (action == Action_.Import) skipped.Remove(account);
                    break;
                case Action_.ReadAgain when archived.Contains(account):
                    if (random.Next(2) == 0) b.Reexport(account);
                    b.ForgetCursor(account + ".pst-1");
                    Log(await b.RunAsync(account, import: true));
                    skipped.Remove(account);
                    break;
                case Action_.TwoPcs:
                    var step = crashes[random.Next(7)];
                    var (met, otherOrder, inner) = (false, random.Next(2) == 0, random.Next(1, 6));
                    await DedupTwoPcsTests.SecondPcAsync(b, otherOrder, async s => { if (s == step && !met) { met = true; await b.DedupAsync(batch: inner); } }, batch: random.Next(1, 6));
                    break;
                case Action_.Dedup:
                    await b.DedupAsync(batch: random.Next(1, 6));
                    break;
                case Action_.DedupStopped:
                    try { await b.DedupAsync(batch: random.Next(1, 6), crashAt: crashes[random.Next(crashes.Length)]); } catch (DedupBench.Crash) { }
                    break;
                case Action_.Undo or Action_.UndoStopped:
                    if (await RunsAsync(b) is not { Count: > 0 } runs) break;
                    try { await b.DedupAsync(undo: runs[random.Next(runs.Count)].RunId, crashAt: action == Action_.Undo ? null : crashes[random.Next(crashes.Length)]); } catch (DedupBench.Crash) { }
                    break;
                case Action_.DeleteInSource when archived.Contains(account):
                    // The account goes on with the map and the cursor of the import, so that the delete pass meets the entries of 1.3.0.
                    b.UseImportStateFor(account);
                    Log(await b.RunAsync(account, deleteAfterDays: 30));
                    foreach (var gone in b.TakeRemoved(account)) Assert.True(await b.HoldsContentAsync(gone), $"seed {seed}: deleted but not in the archive: {gone}\n{string.Join('\n', log)}");
                    b.UseAccountStateForImport(account);
                    skipped.Remove(account);
                    break;
                case Action_.Replace:
                    var replaced = b.PathOf(random.Next(2) == 0 ? "one" : "two");
                    await b.FlushAsync();
                    Directory.Delete(replaced, true);
                    Directory.CreateDirectory(replaced);
                    break;
                case Action_.OptionalAwayOrBack:
                    if (optionalAway) BringBack(); else Directory.Move(b.PathOf("optional"), b.PathOf("optional-away"));
                    optionalAway = !optionalAway;
                    break;
            }
            // At every moment: the journal shows everything.
            if (archived.Count == skipped.Count) continue;
            try { await b.AssertNothingLostAsync(await b.RebuiltAsync(), [.. archived.Except(skipped)]); }
            catch (Exception ex) { throw new Xunit.Sdk.XunitException($"seed {seed}: {ex.Message}\n{string.Join('\n', log)}"); }
        }

        if (optionalAway) BringBack();
        foreach (var account in skipped) Log(await b.RunAsync(account, import: true));   // the user imports the file again
        await b.DedupAsync();                                                   // finishes whatever was stopped
        await b.FlushAsync();
        try
        {
            await b.AssertNothingLostAsync(b.Visible(), [.. archived]);
            foreach (var (location, _) in b.Locations)
            {
                var (rebuilt, visible) = (await b.RebuiltAsync(location), b.Visible());
                Assert.Empty(rebuilt.Except(visible));
                Assert.All(visible.Except(rebuilt), extra => Assert.Contains(extra[65..], b.PlacesOnlyInTheIndex));
            }
            await using var store = b.OpenStore();
            // An email that was stored again after a location was replaced lies in two packs of the other locations. The check then takes the older pack for one
            // that no journal names (also without any deduplication). Only that message is let through, and only if the journal does name the pack.
            var announced = new HashSet<string>();
            foreach (var (location, _) in b.Locations)
                foreach (var e in await b.JournalAsync(location)) if (e is { Type: JournalEventType.Added, PackId: { } pack }) announced.Add($"[{location}] {Mailgrove.Localization.Loc.Format("Store.PackNotInJournal", pack)}");
            Assert.DoesNotContain((await store.VerifyAsync(true, default)).Problems, p => !announced.Contains(p));
        }
        catch (Exception ex) { throw new Xunit.Sdk.XunitException($"seed {seed}: {ex.Message}\n{string.Join('\n', log)}"); }
    }

    private enum Action_ { Import, ImportOld, ReadAgain, Dedup, DedupStopped, Undo, UndoStopped, DeleteInSource, Replace, OptionalAwayOrBack, TwoPcs }

    private static async Task<IReadOnlyList<DedupRun>?> RunsAsync(DedupBench b)
    {
        await using var store = b.OpenStore();
        using var index = b.OpenIndex();
        return await new ArchiveDeduplicator(new AppSettings { LocalDataDir = b.Local }, store, index, new Mailgrove.Index.MessageParser(), () => new MemoryStream()).ListRunsAsync(default);
    }
}

/// <summary>Two classes, so that they run side by side. MAILGROVE_DEDUP_SEEDS=100-200 runs other seeds as well.</summary>
public sealed class DedupRandomTests : DedupRandomRuns
{
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public Task Every_mail_stays_visible_with_its_content_under_every_place(int seed) => RunAsync(seed);

    [Fact]
    public async Task More_seeds_on_request()
    {
        if (Environment.GetEnvironmentVariable("MAILGROVE_DEDUP_SEEDS")?.Split('-') is not [var from, var to]) return;
        await Parallel.ForEachAsync(Enumerable.Range(int.Parse(from), int.Parse(to) - int.Parse(from) + 1), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (seed, _) => await RunAsync(seed));
    }
}

public sealed class DedupRandomTests2 : DedupRandomRuns
{
    [Theory]
    [InlineData(6)] [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)]
    public Task Every_mail_stays_visible_with_its_content_under_every_place(int seed) => RunAsync(seed);
}
