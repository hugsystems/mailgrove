using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

public class ArchiveRunnerTests
{
    [Fact]
    public async Task Run_StoresIndexesAndSavesCursorOnlyAfterFlush()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"), Item("3"));
        var cursorExistedAtFlush = true;
        f.Store.BeforeFlush = () => cursorExistedAtFlush = File.Exists(f.CursorFile("a"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(3, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Empty(report.Summary.Errors);
        Assert.Equal(3, f.Store.BlobCount);
        Assert.Equal(3, f.Index.Count);
        Assert.False(cursorExistedAtFlush);
        Assert.Equal(1, f.Store.FlushCount);
        var cursor = await new CursorStore(f.Dir.Path).LoadAsync("a", default);
        Assert.Equal("3", cursor!.State);
    }

    [Fact]
    public async Task SecondRun_ResumesFromSavedCursor()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"));
        await f.Runner().RunAsync([Account("a")]);

        src.Items.Add(Item("3"));
        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal("2", src.ReceivedCursor!.State);
        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(3, f.Store.BlobCount);
    }

    [Fact]
    public async Task FlushFailure_DoesNotAdvanceCursorAndReportsError()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"));
        f.Store.ShareAvailable = false;

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.False(File.Exists(f.CursorFile("a")));
        Assert.Single(report.Summary.Errors);
        Assert.Contains("a:", report.Summary.Errors[0]);
        Assert.Equal(0, f.Index.Count);
    }

    [Fact]
    public async Task Cancel_DoesNotFlushNorAdvanceCursor()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3"));
        using var cts = new CancellationTokenSource();
        src.OnYield = n => { if (n == 2) cts.Cancel(); };

        var report = await f.Runner().RunAsync([Account("a")], ct: cts.Token);

        Assert.True(report.Cancelled);
        Assert.Equal(0, f.Store.FlushCount);
        Assert.False(File.Exists(f.CursorFile("a")));
    }

    [Fact]
    public async Task SourceFailureMidRun_KeepsCursorOfLastSuccessfulFlush()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3"), Item("4"), Item("5"));
        src.ThrowAfterYield = 3;

        // Flush after every message so each one is checkpointed.
        var report = await f.Runner(new RunnerOptions { FlushEveryBytes = 1 }).RunAsync([Account("a")]);

        Assert.Single(report.Summary.Errors);
        Assert.Equal(3, f.Store.FlushCount);
        var cursor = await new CursorStore(f.Dir.Path).LoadAsync("a", default);
        Assert.Equal("3", cursor!.State);
    }

    [Fact]
    public async Task SourceGoneMidRun_SavesTheCursorUpToTheLastArchivedItem_WithDefaultFlushSettings()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3"), Item("4"), Item("5"));
        src.ThrowAfterYield = 3;
        const string text = "Outlook was closed or stopped responding during the run. The next run continues where this one stopped.";
        src.ThrowWith = () => new SourceUnavailableException(text);

        // Default flush settings: nothing is flushed before the failure, so only the failure path can save the progress.
        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(3, report.Summary.Added);
        Assert.Equal("a: " + text, Assert.Single(report.Summary.Errors));            // account id + the clear text, nothing raw
        Assert.True(f.Store.FlushCount >= 1);
        var cursor = await new CursorStore(f.Dir.Path).LoadAsync("a", default);
        Assert.Equal("3", cursor!.State);

        // The next run continues behind item 3.
        src.ThrowAfterYield = null;
        var next = await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(2, next.Summary.Added);
        Assert.Equal("3", src.ReceivedCursor!.State);
    }

    [Fact]
    public async Task ComTimeout_FromTheSource_KeepsTheArchivedItemsInTheCursor_AndTheErrorNamesTheStep()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3"), Item("4"), Item("5"));
        src.ThrowAfterYield = 3;
        const string text = "Outlook did not answer within 120 s (next item in \"Inbox/Projects\")";
        src.ThrowWith = () => new SourceUnavailableException(text, new TimeoutException(text));   // what the Outlook source makes of a COM timeout

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(3, report.Summary.Added);
        Assert.Equal("a: " + text, Assert.Single(report.Summary.Errors));            // the run notice names the step and the folder
        Assert.True(f.Store.FlushCount >= 1);
        var cursor = await new CursorStore(f.Dir.Path).LoadAsync("a", default);
        Assert.Equal("3", cursor!.State);                                            // up to the last archived item
    }

    /// <summary>The Outlook source counts a failed retry in its cursor: without this save an item that hangs would never be given up.</summary>
    [Fact]
    public async Task SourceGone_WithNothingArchivedInThisRun_StillSavesACursorThatChanged()
    {
        using var f = new Fixture();
        var src = new CursorOnlySource { ThrowWith = () => new SourceUnavailableException("Outlook did not answer") };
        await new CursorStore(f.Dir.Path).SaveAsync("a", new SourceCursor("a", "tries=0"), default);

        var report = await f.RunnerFor(new DelegateMailSourceFactory(_ => src)).RunAsync([Account("a")]);

        Assert.Equal(0, report.Summary.Added);
        Assert.Single(report.Summary.Errors);
        Assert.Equal("tries=1", (await new CursorStore(f.Dir.Path).LoadAsync("a", default))!.State);
    }

    private sealed class CursorOnlySource : IMailSource
    {
        private string _state = "";
        public required Func<Exception> ThrowWith { get; init; }
        public SourceKind Kind => SourceKind.OutlookStore;
        public SourceCursor CurrentCursor => new("a", _state);
        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            _state = "tries=1";
            if (_state.Length > 0) throw ThrowWith();
            yield break;
        }
    }

    [Fact]
    public async Task ATimeoutOfTheStorageLocation_IsNotReportedAsASourceThatIsGone()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"));
        var log = new Lines();
        f.Store.BeforeFlush = () => throw new TimeoutException("storage did not answer");
        var runner = new ArchiveRunner(f.Store, f.Index, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path,
            new RunnerOptions { FlushEveryBytes = 1 }, f.Clock, log);

        var report = await runner.RunAsync([Account("a")]);

        Assert.Contains(report.Summary.Errors, e => e.Contains("storage did not answer"));
        Assert.DoesNotContain(log.All, l => l.Contains("source became unavailable"));
        Assert.False(File.Exists(f.CursorFile("a")));
    }

    private sealed class Lines : ILog
    {
        public List<string> All { get; } = [];
        public void Info(string message) => All.Add(message);
        public void Warn(string message) => All.Add(message);
        public void Error(string message, Exception? ex = null) => All.Add(message);
    }

    /// <summary>The delete pass enumerates the same source again, which starts its notes afresh.</summary>
    [Fact]
    public async Task NotesOfTheArchivePass_SurviveTheDeletePass_AndAreReportedOnce()
    {
        using var f = new Fixture();
        var src = new NotingSource("a", [Item("1", date: f.Clock.GetUtcNow().AddDays(-100))]);
        f.Sources["a"] = src;

        var report = await f.Runner().RunAsync([Account("a", DeleteAfter(30))]);

        Assert.Equal(2, src.EnumerateCalls);
        var note = Assert.Single(report.Summary.Errors, e => e.Contains("note of pass"));
        Assert.Contains("note of pass 1", note);
    }

    private sealed class NotingSource(string id, IEnumerable<FakeItem> items) : FakeDeletableSource(id, items), ISourceNotes
    {
        public IReadOnlyList<string> Notes => ["note of pass " + EnumerateCalls];
    }

    [Fact]
    public async Task ExportFailure_IsRetriedInTheNextRuns_AndNotLostWhenLaterItemsGoOn()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2") with { FailOpen = true }, Item("3"));

        var first = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(2, first.Summary.Added);                                        // 1 and 3 are archived, 2 failed to open
        Assert.Contains(first.Summary.Errors, e => e.Contains("cannot open item"));
        Assert.False(File.Exists(f.CursorFile("a")));                                // the cursor does not move past the failing item

        src.Items[1] = Item("2");                                                    // Outlook can export it now
        var second = await f.Runner().RunAsync([Account("a")]);

        Assert.Empty(second.Summary.Errors);
        Assert.Equal(3, f.Store.BlobCount);                                          // item 2 was offered again and archived
        Assert.True(File.Exists(f.CursorFile("a")));
    }

    [Fact]
    public async Task ExportFailure_ThatNeverGoesAway_IsQuarantinedAfterThreeRuns_AndThenTheCursorMovesOn()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2") with { FailOpen = true }, Item("3"));

        for (var run = 1; run <= QuarantineStore.MaxFailedRuns; run++)
        {
            var report = await f.Runner().RunAsync([Account("a")]);
            Assert.Contains(report.Summary.Errors, e => e.Contains("cannot open item"));
            Assert.Equal(run == QuarantineStore.MaxFailedRuns, File.Exists(f.CursorFile("a")));   // blocked until the item is given up
        }

        Assert.Contains("\"sourceItemId\":\"2\"", File.ReadAllText(new QuarantineStore(f.Dir.Path).QuarantinePath));   // kept in the list, not lost
        var next = await f.Runner().RunAsync([Account("a")]);
        Assert.Empty(next.Summary.Errors);                                           // quarantined: skipped, no error every night
    }

    /// <summary>Hands out the given messages; <c>Retry</c> marks one from the source's own list of unreadable items.</summary>
    private sealed class RetrySource(params (string Id, string Folder, bool Retry, Func<Exception>? Fails)[] messages) : IMailSource
    {
        public List<string> Opened { get; } = [];
        public SourceKind Kind => SourceKind.OutlookStore;
        public SourceCursor CurrentCursor => new("a", "done");
        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var (id, folder, retry, fails) in messages)
                yield return new SourceMessage(new MessageEnvelope
                {
                    AccountId = "a", FolderPath = folder, Source = SourceKind.OutlookStore, SourceItemId = id, Format = MessageFormat.Msg, Subject = id,
                }, _ =>
                {
                    Opened.Add(id);
                    if (fails is not null) throw fails();
                    return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(id + Guid.NewGuid())));   // never the same bytes
                }, IsRetry: retry);
        }
    }

    [Theory]
    [InlineData("F")]
    [InlineData("G")]     // moved meanwhile
    public async Task RetriedItem_ArchivedEarlierInTheSameRun_IsNotOpenedAgain(string folder)
    {
        using var f = new Fixture();
        var src = new RetrySource(("1", "F", false, null), ("1", folder, true, null));

        var report = await f.RunnerFor(new DelegateMailSourceFactory(_ => src)).RunAsync([Account("a")]);   // nothing is written to the source map before the end

        Assert.Equal(["1"], src.Opened);
        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.Empty(report.Summary.Errors);
    }

    [Fact]
    public async Task RetriedItems_OnlyAnExportFailureOfTheSourceLetsTheCursorBeSaved()
    {
        using var f = new Fixture();
        async Task<RunReport> Run(params (string Id, string Folder, bool Retry, Func<Exception>? Fails)[] messages) =>
            await f.RunnerFor(new DelegateMailSourceFactory(_ => new RetrySource(messages))).RunAsync([Account("a")]);

        for (var run = 0; run < QuarantineStore.MaxFailedRuns + 1; run++)
        {
            var report = await Run(("1", "F", true, () => new IOException("disk full")));
            Assert.Contains(report.Summary.Errors, e => e.Contains("F [1]: disk full"));
            Assert.False(File.Exists(f.CursorFile("a")));
        }
        for (var run = 0; run < QuarantineStore.MaxFailedRuns; run++)
        {
            var report = await Run(Enumerable.Range(0, 30).Select<int, (string, string, bool, Func<Exception>?)>(i => ("r" + i, "F", true, () => new SourceExportException("no export"))).ToArray());
            Assert.Contains(report.Summary.Errors, e => e.Contains("F [r0]: no export"));
            Assert.True(File.Exists(f.CursorFile("a")));
        }
        Assert.False(File.Exists(new QuarantineStore(f.Dir.Path).QuarantinePath));

        File.Delete(f.CursorFile("a"));                                              // an item that is not from the list: as before
        await Run(("2", "F", false, () => new SourceExportException("no export")));
        Assert.False(File.Exists(f.CursorFile("a")));
    }

    [Fact]
    public async Task SourceGoneWhileOpeningAnItem_IsNotQuarantined_AndTheCursorKeepsTheEarlierItems()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"), Item("2"), Item("3") with { FailOpen = true }, Item("4"));
        src.OpenFailsWith = () => new SourceUnavailableException("Outlook is gone.");

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(2, report.Summary.Added);
        Assert.Equal("a: Outlook is gone.", Assert.Single(report.Summary.Errors));
        Assert.DoesNotContain("4", src.OpenedIds);                                   // the run ended, no further items were tried
        Assert.Equal(["1", "2", "3"], src.OpenedIds.ToArray());                      // the failing item was tried once, not retried as "unreadable"
        Assert.True(File.Exists(f.CursorFile("a")));

        // An ordinary unreadable item still is an item failure (quarantine counting), not a source failure.
        using var g = new Fixture();
        var other = g.Add("b", Item("1"), Item("2") with { FailOpen = true }, Item("3"));
        var r2 = await g.Runner().RunAsync([Account("b")]);
        Assert.Equal(2, r2.Summary.Added);
        Assert.Contains(r2.Summary.Errors, e => e.Contains("cannot open item"));
    }

    [Fact]
    public async Task Duplicate_IsCountedAndGetsSecondLocation()
    {
        using var f = new Fixture();
        f.Add("a",
            Item("1", folder: "Inbox", subject: "Same", body: "Same body"),
            Item("2", folder: "Archive", subject: "Same", body: "Same body"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(1, report.Summary.Duplicates);
        Assert.Equal(1, f.Index.Count);
        var sha = f.Index.AllHashes.Single();
        Assert.Equal(["Archive", "Inbox"], f.Index.LocationsOf(sha).Select(l => l.FolderPath).Order().ToArray());
    }

    [Fact]
    public async Task DuplicateMissingFromIndex_IsIndexedAfterAll()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        await f.Runner().RunAsync([Account("a")]);
        await f.Index.ClearAsync(default);
        File.Delete(f.CursorFile("a")); // force re-enumeration

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(1, report.Summary.Duplicates);
        Assert.Equal(1, f.Index.Count);
    }

    [Fact]
    public async Task FailingAccount_DoesNotStopOtherAccounts()
    {
        using var f = new Fixture();
        f.Add("bad", Item("1")).ThrowAfterYield = 0;
        f.Add("good", Item("2"));

        var report = await f.Runner().RunAsync([Account("bad"), Account("good")]);

        Assert.Equal(1, report.Summary.Added);
        Assert.Single(report.Summary.Errors);
        Assert.StartsWith("bad:", report.Summary.Errors[0]);
        Assert.True(File.Exists(f.CursorFile("good")));
        Assert.False(File.Exists(f.CursorFile("bad")));
    }

    [Fact]
    public async Task DisabledAccount_IsSkipped()
    {
        using var f = new Fixture();
        f.Add("off", Item("1"));

        var report = await f.Runner().RunAsync([Account("off", enabled: false)]);

        Assert.Equal(0, report.Summary.Added);
        Assert.Null(f.Sources["off"].ReceivedFilter);
    }

    [Fact]
    public async Task ArchiveOlderThanDays_BecomesSourceFilter()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"));
        var account = Account("a", new RetentionSettings { ArchiveOlderThanDays = 30 });
        account = account with { ExcludedFolders = ["Spam"] };

        await f.Runner().RunAsync([account]);

        Assert.Equal(f.Clock.GetUtcNow().AddDays(-30), src.ReceivedFilter!.OlderThan);
        Assert.Equal(["Spam"], src.ReceivedFilter.ExcludedFolders);
    }

    [Fact]
    public async Task ArchiveOlderThanZero_MeansNoFilter()
    {
        using var f = new Fixture();
        var src = f.Add("a", Item("1"));

        await f.Runner().RunAsync([Account("a")]);

        Assert.Null(src.ReceivedFilter!.OlderThan);
    }

    [Fact]
    public async Task UnreadableItem_IsReportedAndBlocksCursorButOthersAreArchived()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2") with { FailOpen = true }, Item("3"));

        var report = await f.Runner().RunAsync([Account("a")]);

        Assert.Equal(2, report.Summary.Added);
        Assert.Single(report.Summary.Errors);
        Assert.False(File.Exists(f.CursorFile("a"))); // the failed item must be retried next run
    }

    [Fact]
    public async Task Progress_IsReportedPerMessage()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"), Item("2"));
        var seen = new List<RunProgress>();

        await f.Runner().RunAsync([Account("a")], progress: new SyncProgress<RunProgress>(seen.Add));

        Assert.Contains(seen, p => p.AccountId == "a" && p.Processed == 2);
    }

    [Fact]
    public async Task PstImport_UsesSeparateCursorKeyAndNeverDeletes()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-1000)));
        var account = Account("a", DeleteAfter(10));

        var result = await f.Runner().RunAccountAsync(account,
            new AccountRunOptions { CursorKey = "a.pst-import", IgnoreRetention = true, AllowDelete = false },
            null, default);

        Assert.True(File.Exists(f.CursorFile("a.pst-import")));
        Assert.False(File.Exists(f.CursorFile("a")));
        Assert.Empty(src.Deleted);
        Assert.Equal(1, result.Added);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
