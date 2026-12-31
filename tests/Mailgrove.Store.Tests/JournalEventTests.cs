using System.Text;
using Mailgrove.Contracts;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>Journal events without a pack: batches that belong together, their order, and what an IMAP target makes of a deduplication.</summary>
public sealed class JournalEventTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-events-" + Guid.NewGuid().ToString("N"));
    private string Local => Path.Combine(_dir, "local");
    private string Share => Path.Combine(_dir, "one");

    public JournalEventTests() => Directory.CreateDirectory(Share);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private PackArchiveStore Open() => new(Share, Local, 1 << 20, "PC");

    private static MessageEnvelope At(string account, string folder) => new()
    {
        AccountId = account, FolderPath = folder, Source = SourceKind.PstFile, SourceItemId = account + folder, Format = MessageFormat.Eml, Subject = "Offer", From = "a@example.org",
    };

    private static JournalEvent Event(JournalEventType type, string sha, MessageEnvelope? at = null, string? reason = null) =>
        new() { Type = type, Timestamp = DateTimeOffset.UtcNow, Sha256 = sha, Envelope = at, Reason = reason };

    private static async Task<string> PutAsync(PackArchiveStore s, string text, MessageEnvelope at) => (await s.PutAsync(at, new MemoryStream(Encoding.UTF8.GetBytes(text)), default)).Sha256;

    private static async Task<List<JournalEvent>> JournalAsync(PackArchiveStore s)
    {
        var list = new List<JournalEvent>();
        await foreach (var e in s.ReadJournalAsync(default)) list.Add(e);
        return list;
    }

    [Fact]
    public async Task A_batch_that_was_only_half_written_is_never_used()
    {
        await using var s = Open();
        var a = await PutAsync(s, "a", At("x", "Inbox"));
        await s.FlushAsync(default);
        var staging = Path.Combine(Local, "staging", "pending-batches");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "pending-20200101000000000-00000000.jsonl.tmp"), $"{{\"type\":\"tombstoned\",\"timestamp\":\"2020-01-01T00:00:00Z\",\"sha256\":\"{a}\"}}\n");
        await s.LocateAsync(a, At("y", "Inbox"), default);
        await s.FlushAsync(default);
        Assert.Equal([JournalEventType.Added, JournalEventType.Located], (await JournalAsync(s)).Select(e => e.Type));
    }

    /// <summary>A clock that was set back must not put a new batch in front of an older one that still waits.</summary>
    [Fact]
    public async Task Batches_keep_their_order_when_the_clock_was_set_back()
    {
        await using var s = Open();
        var a = await PutAsync(s, "a", At("x", "Inbox"));
        await s.FlushAsync(default);
        var staging = Path.Combine(Local, "staging", "pending-batches");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "pending-20990101000000000-ffffffff.jsonl"), $"{{\"type\":\"tombstoned\",\"timestamp\":\"2099-01-01T00:00:00Z\",\"sha256\":\"{a}\"}}\n");
        await s.CommitEventsAsync([Event(JournalEventType.Located, a, At("x", "Inbox"))], default);
        Assert.Equal([JournalEventType.Added, JournalEventType.Tombstoned, JournalEventType.Located], (await JournalAsync(s)).Select(e => e.Type));
    }

    /// <summary>
    /// The IMAP server holds both copies where they came from. Moving a place to the copy that stays must not upload it there once more, and nothing on the
    /// server is given up. A place that a later run finds is delivered as always.
    /// </summary>
    [Fact]
    public async Task A_deduplication_asks_nothing_new_of_an_imap_target()
    {
        await using var s = Open();
        var keep = await PutAsync(s, "a", At("pst-a", "Inbox"));
        var hidden = await PutAsync(s, "b", At("pst-b", "Old"));
        await s.FlushAsync(default);
        var expectations = new ImapExpectations();
        var before = await expectations.RefreshAsync(s, default);
        Assert.Equal(2, before.Count);

        await s.CommitEventsAsync([Event(JournalEventType.Located, keep, At("pst-b", "Old"), new DuplicateMark("run", hidden).ToString())], default);
        await s.CommitEventsAsync([Event(JournalEventType.Tombstoned, hidden, null, new DuplicateMark("run", keep).ToString())], default);
        Assert.Equal(before, await expectations.RefreshAsync(s, default));
        Assert.Equal(before, await new ImapExpectations().RefreshAsync(s, default));   // the same from a fresh start

        await s.LocateAsync(keep, At("pst-c", "Inbox"), default);
        await s.FlushAsync(default);
        Assert.Contains(await expectations.RefreshAsync(s, default), d => d.Sha256 == keep && d.AccountId == "pst-c");
    }

    [Theory]
    [InlineData("dedup:run:" + Sha, "run")]
    [InlineData("dedup-undo:run:" + Sha, null)]
    [InlineData("dedup:run:abc", null)]
    [InlineData("dedup::" + Sha, null)]
    [InlineData("retention", null)]
    [InlineData(null, null)]
    public void Only_a_complete_mark_counts(string? reason, string? run) => Assert.Equal(run, DuplicateMark.Parse(reason)?.RunId);

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
}
