using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// verify-state.json: what a lock, a swap or a damaged file may do to the check results of the storage locations. None of them may be lost, and no
/// problem with the file may lift the pause of deleting without a word.
/// </summary>
public class Review130VerifyStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static VerificationState Good => new(Now, Now, Now, "full", true);
    private static VerificationState Bad => new(Now, Now, Now, "full", false, 1, "broken");

    private static string PathIn(TempDir dir) => dir.Combine("verify-state.json");
    private static string[] PutAside(TempDir dir) => Directory.GetFiles(dir.Path, "verify-state.json.defekt-*");

    private static AppSettings Settings(TempDir dir, params string[] ids) => new()
    {
        LocalDataDir = dir.Path,
        Storages = ids.Select(id => new StorageTarget { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = dir.Combine(id) }).ToList(),
    };

    /// <summary>The file is held (as a virus scanner or a backup does) for longer than the old code tried: it took it for damaged and wrote only its own target.</summary>
    [Theory]
    [InlineData(800)]
    [InlineData(1500)]
    public async Task A_write_waits_for_a_locked_file_and_keeps_the_other_targets(int milliseconds)
    {
        using var dir = new TempDir();
        new VerificationStateStore(dir.Path).Write("a", Bad);
        new VerificationStateStore(dir.Path).Write("b", Good);
        var held = new FileStream(PathIn(dir), FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(milliseconds); held.Dispose(); });

        new VerificationStateStore(dir.Path).Write("c", Good);

        await release;
        var all = new VerificationStateStore(dir.Path).ReadEvery();
        Assert.Equal(["a", "b", "c"], all.Keys.Order());
        Assert.False(all["a"].LastOk);
        Assert.Empty(PutAside(dir));
        Assert.NotNull(VerificationGate.DeleteBlockedReason(Settings(dir, "a", "b", "c")));
    }

    /// <summary>Many writers while something else opens the file again and again for a moment: the situation in which targets went missing.</summary>
    [Fact]
    public async Task Concurrent_writers_lose_nothing_while_a_scanner_opens_the_file()
    {
        using var dir = new TempDir();
        using var stop = new CancellationTokenSource();
        var scanner = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { using var fs = new FileStream(PathIn(dir), FileMode.Open, FileAccess.Read, FileShare.None); Thread.Sleep(120); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                Thread.Sleep(5);
            }
        });

        Parallel.For(0, 24, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => new VerificationStateStore(dir.Path).Write("t" + i, Good));

        stop.Cancel();
        await scanner;
        Assert.Equal(24, new VerificationStateStore(dir.Path).ReadEvery().Count);
        Assert.Empty(PutAside(dir));
    }

    [Fact]
    public async Task While_the_file_is_swapped_the_pause_of_deleting_never_disappears()
    {
        using var dir = new TempDir();
        var settings = Settings(dir, "a", "b");
        new VerificationStateStore(dir.Path).Write("a", Bad);
        var end = DateTime.UtcNow.AddSeconds(6);
        var open = 0;
        var writer = Task.Run(() => { while (DateTime.UtcNow < end) new VerificationStateStore(dir.Path).Write("b", Good); });
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() => { while (DateTime.UtcNow < end) if (VerificationGate.DeleteBlockedReason(settings) is null) Interlocked.Increment(ref open); }));
        await Task.WhenAll([writer, .. readers]);
        Assert.Equal(0, open);
    }

    /// <summary>A damaged file is put aside. What it said about the other targets is unknown then: deleting stays paused until each one was checked.</summary>
    [Fact]
    public void After_a_damaged_file_the_other_targets_stay_blocked_until_they_are_checked()
    {
        using var dir = new TempDir();
        File.WriteAllText(PathIn(dir), "{ \"a\": { \"lastOk\": false");

        new VerificationStateStore(dir.Path).Write("b", Good);

        Assert.Single(PutAside(dir));
        Assert.Null(VerificationGate.DeleteBlockedReason(Settings(dir, "b")));
        Assert.Contains("a", VerificationGate.DeleteBlockedReason(Settings(dir, "a", "b"))!);
        var unknown = new VerificationStateStore(dir.Path).Read("a");
        Assert.Equal(VerificationKind.Full, VerificationPlanner.Due(new VerificationSettings { Enabled = true }, unknown, Now));

        new VerificationStateStore(dir.Path).Write("a", Good);
        Assert.Null(VerificationGate.DeleteBlockedReason(Settings(dir, "a", "b")));
        Assert.Equal(["a", "b"], new VerificationStateStore(dir.Path).ReadEvery().Keys.Order());
    }
}
