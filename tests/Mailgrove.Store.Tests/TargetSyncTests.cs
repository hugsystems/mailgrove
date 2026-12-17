using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>Package S2: copy status per target, analysis of a new target, sync (fill up) with resume, retry and per-target verify.</summary>
public sealed class TargetSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mtsync-" + Guid.NewGuid().ToString("N")[..10]);
    private string A => Path.Combine(_root, "a");
    private string B => Path.Combine(_root, "b");
    private string C => Path.Combine(_root, "c");
    private string Local => Path.Combine(_root, "local");
    private string ViewDir => Path.Combine(_root, "view");
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly TimeSpan[] NoWait = [];

    public TargetSyncTests()
    {
        foreach (var d in new[] { A, B, C, Local, ViewDir }) Directory.CreateDirectory(d);
    }

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); return; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    private static StoreTarget T(string id, string path, bool required = true) => new(id, id, path, required);

    private ReplicatedArchiveStore Store(params StoreTarget[] targets) =>
        new(targets, Local, 20_000, "HOSTA");                      // ~ a pack every few mails

    private ReplicatedArchiveStore View(params StoreTarget[] targets) => ReplicatedArchiveStore.CreateView(targets, ViewDir);

    private static MessageEnvelope Env(string itemId) => new()
    {
        AccountId = "acc1", FolderPath = "Posteingang", Source = SourceKind.Imap, SourceItemId = itemId, Format = MessageFormat.Eml,
        Subject = "Test", From = "a@example.org", To = ["b@example.org"], Date = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
    };

    private static byte[] Mail(int i, int size = 6000)
    {
        var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
        var body = new byte[Math.Max(0, size - head.Length)];
        new Random(i).NextBytes(body);
        return head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray();
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    /// <summary>An archive on A and B with many small packs. Returns the mails.</summary>
    private async Task<List<byte[]>> ArchiveOnAAndB(int count = 24)
    {
        var mails = Enumerable.Range(1, count).Select(i => Mail(i)).ToList();
        await using var s = Store(T("a", A), T("b", B));
        foreach (var m in mails)
        {
            using var ms = new MemoryStream(m);
            await s.PutAsync(Env(Sha(m)[..8]), ms, Ct);
        }
        await s.FlushAsync(Ct);
        return mails;
    }

    private static string[] Packs(string share) =>
        Directory.Exists(Path.Combine(share, "packs")) ? Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories) : [];

    private static string[] Journals(string share) =>
        Directory.Exists(Path.Combine(share, "journal")) ? Directory.GetFiles(Path.Combine(share, "journal"), "*.jsonl", SearchOption.AllDirectories) : [];

    private static string Snapshot(string dir) =>
        string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => f[dir.Length..] + "|" + new FileInfo(f).Length));

    // ------------------------------------------------------------- copy status

    [Fact]
    public async Task CopyStates_TwoCompleteTargets_AreComplete()
    {
        var mails = await ArchiveOnAAndB();
        await using var view = View(T("a", A), T("b", B));

        var states = await view.GetCopyStatesAsync(Ct);

        Assert.Equal(2, states.Count);
        Assert.All(states, s =>
        {
            Assert.True(s.Complete);
            Assert.Equal(mails.Count, s.Messages);
            Assert.Equal(mails.Count, s.TotalMessages);
            Assert.Equal(s.Packs, s.TotalPacks);
            Assert.True(s.Packs > 1);
            Assert.True(s.Bytes > 0);
            Assert.Equal(0, s.MissingPacks);
        });
    }

    [Fact]
    public async Task CopyStates_NewEmptyTarget_ShowsWhatIsMissing_WithoutWritingAnything()
    {
        var mails = await ArchiveOnAAndB();
        var before = Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C);
        await using var view = View(T("a", A), T("b", B), T("c", C));

        var states = await view.GetCopyStatesAsync(Ct);

        var c = states.Single(s => s.Target.Id == "c");
        Assert.False(c.Complete);
        Assert.False(c.HasArchive);
        Assert.Equal(0, c.Messages);
        Assert.Equal(mails.Count, c.TotalMessages);
        Assert.Equal(mails.Count, c.MissingMessages);
        Assert.Equal(states[0].Packs, c.MissingPacks);
        Assert.Equal(states[0].Bytes, c.MissingBytes);
        Assert.True(states[0].Complete);
        Assert.Equal(before, Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C));      // read only, also the new target
        Assert.False(Directory.Exists(Path.Combine(ViewDir, "staging")));            // the view never touches staging
    }

    [Fact]
    public async Task CopyStates_UnreachableTarget_IsReportedAndTheRestStillWorks()
    {
        await ArchiveOnAAndB();
        Directory.Move(B, B + ".away");
        await using var view = View(T("a", A), T("b", B));

        var states = await view.GetCopyStatesAsync(Ct);

        Assert.True(states[0].Complete);
        Assert.False(states[1].Reachable);
        Assert.False(states[1].Complete);
    }

    [Fact]
    public async Task CopyStates_ForeignArchive_IsFlagged_AndNothingIsPlannedForIt()
    {
        await ArchiveOnAAndB();
        await using (var other = new PackArchiveStore(C, Path.Combine(_root, "other-local"), 1 << 20, "PC7"))
        {
            using var ms = new MemoryStream(Mail(999));
            await other.PutAsync(Env("x"), ms, Ct);
            await other.FlushAsync(Ct);
        }
        await using var view = View(T("a", A), T("b", B), T("c", C));

        var c = (await view.GetCopyStatesAsync(Ct)).Single(s => s.Target.Id == "c");

        Assert.True(c.ForeignArchive);
        Assert.False(c.Complete);
        Assert.Equal(0, c.MissingPacks);
    }

    // -------------------------------------------------------------- folder probe

    [Fact]
    public async Task FolderProbe_TellsMissingEmptyArchiveAndForeign()
    {
        Assert.Equal(TargetFolderKind.Missing, TargetFolderProbe.Inspect(Path.Combine(_root, "nope")).Kind);
        Assert.Equal(TargetFolderKind.Empty, TargetFolderProbe.Inspect(C).Kind);
        Directory.CreateDirectory(Path.Combine(C, ".mailgrove-storagetest-abc"));
        Assert.Equal(TargetFolderKind.Empty, TargetFolderProbe.Inspect(C).Kind);      // own test folder does not count

        await ArchiveOnAAndB();
        var archive = TargetFolderProbe.Inspect(A);
        Assert.Equal(TargetFolderKind.Archive, archive.Kind);
        Assert.False(string.IsNullOrEmpty(archive.SetId));
        Assert.Equal(archive.SetId, TargetFolderProbe.Inspect(B).SetId);                // same set
        Assert.NotEqual(TargetFolderProbe.Inspect(A).ArchiveId, TargetFolderProbe.Inspect(B).ArchiveId);

        File.WriteAllText(Path.Combine(C, "urlaub.docx"), "x");
        Assert.Equal(TargetFolderKind.ForeignFiles, TargetFolderProbe.Inspect(C).Kind);
    }

    // ---------------------------------------------------------------------- sync

    [Fact]
    public async Task Sync_DryRun_ReportsWhatIsMissing_AndWritesNothing()
    {
        await ArchiveOnAAndB();
        var before = Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C);
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var report = await s.SyncAsync(new SyncOptions { DryRun = true, TargetId = "c" }, null, Ct);

        var c = Assert.Single(report.Targets);
        Assert.True(report.DryRun);
        Assert.True(c.PacksMissing > 1);
        Assert.Equal(c.PacksMissing, c.Planned.Count);
        Assert.Equal(0, c.PacksCopied);
        Assert.True(c.BytesMissing > 0);
        Assert.Equal(before, Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C));
    }

    [Fact]
    public async Task Sync_FillsANewTarget_ByteIdenticalReadableAndVerified()
    {
        var mails = await ArchiveOnAAndB();
        var aBefore = Snapshot(A);
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var report = await s.SyncAsync(new SyncOptions { TargetId = "c" }, null, Ct);

        Assert.True(report.Ok);
        var c = report.Targets.Single();
        Assert.Equal(c.PacksMissing, c.PacksCopied);
        Assert.Equal(mails.Count, c.MessagesCopied);
        Assert.Equal(aBefore, Snapshot(A));                                              // sources untouched
        Assert.Empty(Directory.GetFiles(C, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(Packs(A).Length, Packs(C).Length);
        Assert.Equal(Packs(A).Select(p => new FileInfo(p).Length).Order(), Packs(C).Select(p => new FileInfo(p).Length).Order());

        await using var onlyC = new PackArchiveStore(C, Path.Combine(_root, "reader-c"), 1 << 20, "PC9");
        Assert.True((await onlyC.VerifyAsync(true, Ct)).Ok);
        foreach (var m in mails)
        {
            await using var st = await onlyC.OpenAsync(Sha(m), Ct);
            using var ms = new MemoryStream();
            await st.CopyToAsync(ms);
            Assert.Equal(m, ms.ToArray());
        }

        await using var view = View(T("a", A), T("b", B), T("c", C));
        Assert.All(await view.GetCopyStatesAsync(Ct), st => Assert.True(st.Complete));
    }

    [Fact]
    public async Task Sync_Cancelled_KeepsFinishedPacks_AndTheNextSyncCopiesOnlyTheRest()
    {
        await ArchiveOnAAndB(36);
        using var cts = new CancellationTokenSource();
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var first = await s.SyncAsync(new SyncOptions { TargetId = "c" },
            new Progress2(p => { if (p.PacksDone >= 2) cts.Cancel(); }), cts.Token);

        var c1 = first.Targets.Single();
        Assert.True(first.Cancelled);
        Assert.True(c1.Cancelled);
        Assert.InRange(c1.PacksCopied, 2, c1.PacksMissing - 1);
        Assert.Empty(Directory.GetFiles(C, "*.tmp", SearchOption.AllDirectories));      // no half copy stays behind
        Assert.Equal(c1.PacksCopied, Packs(C).Length);
        Assert.Equal(c1.PacksCopied, Journals(C).Length);                                // every finished pack has its journal entry
        await using (var check = new PackArchiveStore(C, Path.Combine(_root, "check-c"), 1 << 20, "PC9"))
            Assert.True((await check.VerifyAsync(true, Ct)).Ok);                         // no orphan pack without journal

        // A new store (new process) continues.
        await using var s2 = Store(T("a", A), T("b", B), T("c", C));
        var second = await s2.SyncAsync(new SyncOptions { TargetId = "c" }, null, Ct);

        var c2 = second.Targets.Single();
        Assert.True(second.Ok);
        Assert.Equal(c1.PacksMissing - c1.PacksCopied, c2.PacksMissing);                // only the rest was planned
        Assert.Equal(c2.PacksMissing, c2.PacksCopied);
        Assert.Equal(Packs(A).Length, Packs(C).Length);                                  // nothing copied twice
        await using var final = new PackArchiveStore(C, Path.Combine(_root, "final-c"), 1 << 20, "PC9");
        Assert.True((await final.VerifyAsync(true, Ct)).Ok);

        var third = await s2.SyncAsync(new SyncOptions { TargetId = "c" }, null, Ct);
        Assert.Equal(0, third.Targets.Single().PacksMissing);
    }

    [Fact]
    public async Task Sync_NetworkError_IsRetried_AndAPackThatKeepsFailingStaysMissing()
    {
        await ArchiveOnAAndB(24);
        await using var s = Store(T("a", A), T("b", B), T("c", C));
        var dest = s.StoreAt(2);

        // First pack: 3 failures in a row = no retries left (2 retries). The following packs work.
        var failures = 0;
        dest.FaultHook = (stage, _) =>
        {
            if (stage == StoreStage.CopyingPack && failures < 3) { failures++; throw new IOException("simulated connection loss"); }
        };
        var report = await s.SyncAsync(new SyncOptions { TargetId = "c", RetryDelays = [TimeSpan.Zero, TimeSpan.Zero] }, null, Ct);

        var c = report.Targets.Single();
        Assert.False(report.Ok);
        Assert.Single(c.Failed);
        Assert.Contains("simulated connection loss", c.Failed[0]);
        Assert.Equal(c.PacksMissing - 1, c.PacksCopied);
        Assert.Empty(Directory.GetFiles(C, "*.tmp", SearchOption.AllDirectories));

        // One hiccup is absorbed by a retry.
        dest.FaultHook = null;
        var again = await s.SyncAsync(new SyncOptions { TargetId = "c" }, null, Ct);
        Assert.True(again.Ok);
        Assert.Equal(1, again.Targets.Single().PacksCopied);                              // exactly the pack that was missing
        Assert.Equal(Packs(A).Length, Packs(C).Length);
    }

    [Fact]
    public async Task Sync_SingleHiccup_IsAbsorbedByTheRetry()
    {
        await ArchiveOnAAndB(12);
        await using var s = Store(T("a", A), T("b", B), T("c", C));
        var hiccups = 0;
        s.StoreAt(2).FaultHook = (stage, _) =>
        {
            if (stage == StoreStage.CopyingPack && hiccups == 0) { hiccups++; throw new IOException("short outage"); }
        };

        var report = await s.SyncAsync(new SyncOptions { TargetId = "c", RetryDelays = [TimeSpan.Zero] }, null, Ct);

        Assert.True(report.Ok);
        Assert.Equal(1, hiccups);
        Assert.Equal(Packs(A).Length, Packs(C).Length);
    }

    [Fact]
    public async Task Sync_ForeignArchiveOnTarget_IsRefused_AndNothingIsWritten()
    {
        await ArchiveOnAAndB();
        await using (var other = new PackArchiveStore(C, Path.Combine(_root, "other-local"), 1 << 20, "PC7"))
        {
            using var ms = new MemoryStream(Mail(999));
            await other.PutAsync(Env("x"), ms, Ct);
            await other.FlushAsync(Ct);
        }
        var before = Snapshot(C);
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var report = await s.SyncAsync(new SyncOptions { TargetId = "c" }, null, Ct);

        var c = report.Targets.Single();
        Assert.False(c.Ok);
        Assert.Contains("different archive", c.Error);
        Assert.Equal(0, c.PacksCopied);
        Assert.Equal(before, Snapshot(C));
    }

    [Fact]
    public async Task Sync_UnreachableTarget_ReportsItWithoutThrowing()
    {
        await ArchiveOnAAndB();
        Directory.Delete(C, true);
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var report = await s.SyncAsync(new SyncOptions { TargetId = "c", DryRun = true }, null, Ct);

        // C does not exist: sync does not create a target folder (that is what adding the target does), it reports it.
        Assert.False(Directory.Exists(C));
        Assert.Contains("not reachable", report.Targets.Single().Error);

        Directory.Move(B, B + ".away");
        var fromBGone = await s.SyncAsync(new SyncOptions { TargetId = "b" }, null, Ct);
        Assert.Contains("not reachable", fromBGone.Targets.Single().Error);
    }

    [Fact]
    public async Task Sync_UnknownTargetId_IsAnArgumentError()
    {
        await ArchiveOnAAndB();
        await using var s = Store(T("a", A), T("b", B));
        await Assert.ThrowsAsync<ArgumentException>(() => s.SyncAsync(new SyncOptions { TargetId = "gibt-es-nicht" }, null, Ct));
    }

    [Fact]
    public async Task Sync_OnlyFromTheChosenSource()
    {
        await ArchiveOnAAndB();
        await using var s = Store(T("a", A), T("b", B), T("c", C));

        var report = await s.SyncAsync(new SyncOptions { TargetId = "c", SourceId = "b", DryRun = true }, null, Ct);

        Assert.All(report.Targets.Single().Planned, p => Assert.StartsWith("b: ", p));
    }

    [Fact]
    public async Task Sync_ReportsProgress_WithGrowingBytesUpToTheTotal()
    {
        await ArchiveOnAAndB();
        await using var s = Store(T("a", A), T("b", B), T("c", C));
        var seen = new List<SyncProgress>();

        await s.SyncAsync(new SyncOptions { TargetId = "c" }, new Progress2(seen.Add), Ct);

        Assert.NotEmpty(seen);
        var last = seen[^1];
        Assert.Equal(last.PacksTotal, last.PacksDone);
        Assert.Equal(last.BytesTotal, last.BytesDone);
        Assert.Equal("c", last.TargetId);
        Assert.True(seen.Select(p => p.BytesDone).SequenceEqual(seen.Select(p => p.BytesDone).Order()));
    }

    [Fact]
    public async Task SyncOnAViewStore_IsRefused()
    {
        await ArchiveOnAAndB();
        await using var view = View(T("a", A), T("b", B), T("c", C));
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.SyncAsync(new SyncOptions(), null, Ct));
    }

    // ------------------------------------------------------------ verify per target

    [Fact]
    public async Task VerifyPerTarget_ListsEachCopy_AndCountsDifferentMessagesOnce()
    {
        var mails = await ArchiveOnAAndB();
        await using var s = Store(T("a", A), T("b", B));

        var report = await s.VerifyPerTargetAsync(true, Ct);

        Assert.True(report.Ok);
        Assert.Equal(2, report.Targets.Count);
        Assert.All(report.Targets, t =>
        {
            Assert.Equal(mails.Count, t.Messages);
            Assert.Equal(mails.Count, t.UniqueMessages);
            Assert.True(t.Packs > 1);
        });
        Assert.Equal(mails.Count, report.UniqueMessages);                                 // not 2 x
        Assert.Equal(report.Targets[0].Packs, report.Targets[1].Packs);
    }

    [Fact]
    public async Task VerifyPerTarget_NamesTheBadCopy_AndKeepsCheckingTheOthers()
    {
        await ArchiveOnAAndB();
        File.WriteAllBytes(Packs(B).First(), [1, 2, 3]);
        await using var s = Store(T("a", A), T("b", B));

        var report = await s.VerifyPerTargetAsync(true, Ct);

        Assert.False(report.Ok);
        Assert.True(report.Targets[0].Ok);
        Assert.False(report.Targets[1].Ok);
        Assert.NotEmpty(report.Targets[1].Problems);
    }

    [Fact]
    public async Task VerifyPerTarget_UnreachableCopy_IsAProblemOfThatCopyOnly()
    {
        await ArchiveOnAAndB();
        Directory.Move(B, B + ".away");
        await using var s = Store(T("a", A), T("b", B));

        var report = await s.VerifyPerTargetAsync(false, Ct);

        Assert.True(report.Targets[0].Ok);
        Assert.False(report.Targets[1].Reachable);
        Assert.False(report.Ok);
    }

    private sealed class Progress2(Action<SyncProgress> onReport) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => onReport(value);
    }
}
