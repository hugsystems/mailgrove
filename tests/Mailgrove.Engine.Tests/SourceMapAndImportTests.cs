using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

public class SourceMapTests
{
    [Fact]
    public async Task SetAndGet_PersistAcrossInstances_AndUpsert()
    {
        using var dir = new TempDir();
        var date = new DateTimeOffset(2025, 3, 1, 10, 0, 0, TimeSpan.Zero);
        using (var map = new SourceMap(dir.Path, "acc"))
        {
            await map.SetBatchAsync([new SourceMapRecord("Inbox", "1", "sha-a", date)], default);
            Assert.Null(await map.TryGetAsync("Inbox", "2", default));
        }

        using (var map = new SourceMap(dir.Path, "acc"))
        {
            var hit = await map.TryGetAsync("Inbox", "1", default);
            Assert.Equal("sha-a", hit!.Sha256);
            Assert.Equal(date, hit.Date);

            await map.SetBatchAsync([new SourceMapRecord("Inbox", "1", "sha-b", null)], default);
            Assert.Equal("sha-b", (await map.TryGetAsync("Inbox", "1", default))!.Sha256);
            Assert.Null((await map.TryGetAsync("Inbox", "1", default))!.Date);
        }
    }

    [Fact]
    public async Task SameItemId_InDifferentFolders_IsKeptApart()
    {
        using var dir = new TempDir();
        using var map = new SourceMap(dir.Path, "acc");
        await map.SetBatchAsync([
            new SourceMapRecord("Inbox", "1:5", "sha-inbox", null),
            new SourceMapRecord("Sent", "1:5", "sha-sent", null)], default);

        Assert.Equal("sha-inbox", (await map.TryGetAsync("Inbox", "1:5", default))!.Sha256);
        Assert.Equal("sha-sent", (await map.TryGetAsync("Sent", "1:5", default))!.Sha256);
    }

    [Fact]
    public void AccountIdWithInvalidCharacters_GivesSafeFileName()
    {
        using var dir = new TempDir();
        using var map = new SourceMap(dir.Path, "a/b:c");
        Assert.StartsWith(dir.Combine("sourcemap"), map.FilePath);
        Assert.True(File.Exists(map.FilePath));
    }

    [Fact]
    public async Task HalfMillionEntries_AreWrittenAndLookedUpFast_WithoutLoadingAll()
    {
        using var dir = new TempDir();
        using var map = new SourceMap(dir.Path, "big");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var chunk = 0; chunk < 50; chunk++)
        {
            var batch = Enumerable.Range(chunk * 10_000, 10_000)
                .Select(i => new SourceMapRecord("Inbox/Sub", "id-" + i, new string('a', 64), null)).ToList();
            await map.SetBatchAsync(batch, default);
        }
        for (var i = 0; i < 20_000; i++)
            Assert.NotNull(await map.TryGetAsync("Inbox/Sub", "id-" + (i * 25), default));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"zu langsam: {sw.Elapsed}");
    }
}

public class ImportStatusTests
{
    private sealed class NoopLock : IDisposable { public void Dispose() { } }

    private static RunCoordinator Coordinator(Fixture f, Func<bool>? share = null, Func<IDisposable?>? gate = null) =>
        new(new AppSettings { SharePath = "share" }, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path),
            share ?? (() => true), gate ?? (() => new NoopLock()), f.Clock);

    [Fact]
    public async Task Import_WritesStatusAndHistory_ButDoesNotMoveLastSuccess()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"));
        var status = new RunStatusStore(f.Dir.Path);
        var earlier = f.Clock.GetUtcNow().AddDays(-1);
        status.Write(new RunStatus { State = RunState.Succeeded, LastSuccessAt = earlier });

        var result = await Coordinator(f).RunImportAsync(Account("a"),
            new AccountRunOptions { CursorKey = "a.pst-1", IgnoreRetention = true, AllowDelete = false }, default);

        Assert.Equal(CoordinatorOutcome.Completed, result.Outcome);
        var s = status.Read()!;
        Assert.Equal(RunState.Succeeded, s.State);
        Assert.Equal(2, s.Added);
        Assert.Equal(earlier, s.LastSuccessAt);
        var history = await new RunHistory(f.Dir.Path).ReadLastAsync(10);
        Assert.Single(history);
        Assert.Equal(2, history[0].Added);
        Assert.Equal("import-pst", history[0].Kind);
        Assert.False(File.Exists(f.CursorFile("a")));           // own cursor key only
        Assert.True(File.Exists(f.CursorFile("a.pst-1")));
    }

    [Fact]
    public async Task Import_ShareUnreachable_FailsAndRecordsIt()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"));

        var result = await Coordinator(f, share: () => false).RunImportAsync(Account("a"), new AccountRunOptions(), default);

        Assert.Equal(CoordinatorOutcome.ShareUnreachable, result.Outcome);
        Assert.Equal(0, src.EnumerateCalls);
        var s = new RunStatusStore(f.Dir.Path).Read()!;
        Assert.Equal(RunState.Failed, s.State);
        Assert.Single(await new RunHistory(f.Dir.Path).ReadLastAsync(10));
    }

    [Fact]
    public async Task Import_WhileAnotherRunIsActive_ReportsAlreadyRunning_AndWritesNothing()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"));

        var result = await Coordinator(f, gate: () => null).RunImportAsync(Account("a"), new AccountRunOptions(), default);

        Assert.Equal(CoordinatorOutcome.AlreadyRunning, result.Outcome);
        Assert.Equal(0, src.EnumerateCalls);
        Assert.Null(new RunStatusStore(f.Dir.Path).Read());
    }

    [Fact]
    public async Task Import_WithErrors_IsFailedAndListsThem()
    {
        using var f = new Fixture();
        f.Add("a", new FakeItem("bad", "Inbox", null, "S", "B", FailOpen: true));

        var result = await Coordinator(f).RunImportAsync(Account("a"), new AccountRunOptions { CursorKey = "k" }, default);

        Assert.Equal(CoordinatorOutcome.CompletedWithErrors, result.Outcome);
        Assert.Single(new RunStatusStore(f.Dir.Path).Read()!.Errors);
    }
}
