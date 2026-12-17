using System.Text;
using Mailgrove.Agent;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Package S2: agent commands "sync", "verify" and "status" with one line per target.</summary>
public sealed class AgentSyncCommandTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string A => _dir.Combine("a");
    private string B => _dir.Combine("b");
    private string C => _dir.Combine("c");
    private string Local => _dir.Combine("local");
    private readonly string _lockName = @"Local\Mailgrove.Test.AgentSync." + Guid.NewGuid().ToString("N");

    public AgentSyncCommandTests()
    {
        foreach (var d in new[] { A, B, C, Local }) Directory.CreateDirectory(d);
    }

    public void Dispose() => _dir.Dispose();

    private static StoreTarget T(string id, string name, string path) => new(id, name, path, true);

    private ReplicatedArchiveStore Store(params StoreTarget[] targets) => new(targets, Local, 20_000, "HOSTA");

    private AppSettings Settings(params (string Id, string Name, string Path)[] targets) => new()
    {
        LocalDataDir = Local,
        Storages = targets.Select(t => new StorageTarget { Id = t.Id, DisplayName = t.Name, Kind = StorageKind.LocalFolder, Path = t.Path }).ToList(),
    };

    private AppSettings AllSettings() => Settings(("lokal", "lokal", A), ("zweit", "zweit", B), ("neu", "neu", C));

    private async Task ArchiveOnAAndB(int count = 24)
    {
        await using var s = Store(T("lokal", "lokal", A), T("zweit", "zweit", B));
        for (var i = 1; i <= count; i++)
        {
            var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
            var body = new byte[6000 - head.Length];
            new Random(i).NextBytes(body);
            using var ms = new MemoryStream(head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray());
            await s.PutAsync(new MessageEnvelope
            {
                AccountId = "acc", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
            }, ms, default);
        }
        await s.FlushAsync(default);
    }

    private ReplicatedArchiveStore ThreeTargets() => Store(T("lokal", "lokal", A), T("zweit", "zweit", B), T("neu", "neu", C));

    private async Task<(int Code, string Out, string Err)> Sync(IReplicaStore store, string[] args, AppSettings? settings = null,
        CancellationToken ct = default, Func<IDisposable?>? acquire = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await AgentProgram.SyncCommand(CommandLine.Parse(["sync", .. args]), settings ?? AllSettings(), store, NullLog.Instance, ct, o, e,
            acquire ?? (() => SingleInstance.TryAcquire(_lockName)));
        return (code, o.ToString(), e.ToString());
    }

    // ------------------------------------------------------------------ parsing

    [Fact]
    public void Parse_Sync_WithStorageAndDryRun()
    {
        var cmd = CommandLine.Parse(["sync", "--storage", "nas", "--dry-run"]);

        Assert.Null(cmd.Error);
        Assert.Equal("sync", cmd.Name);
        Assert.Equal("nas", cmd.Option("storage"));
        Assert.True(cmd.Flag("dry-run"));
        Assert.Null(CommandLine.Parse(["sync"]).Error);
    }

    [Fact]
    public void Parse_Sync_RejectsUnknownOptionsAndLooseArguments()
    {
        Assert.NotNull(CommandLine.Parse(["sync", "--bogus"]).Error);
        Assert.NotNull(CommandLine.Parse(["sync", "irgendwas"]).Error);
        Assert.NotNull(CommandLine.Parse(["sync", "--storage"]).Error);
    }

    [Fact]
    public void Usage_ListsSync()
    {
        Assert.Contains("sync [--storage <id>] [--dry-run]", CommandLine.Usage);
    }

    // --------------------------------------------------------------------- sync

    [Fact]
    public async Task Sync_DryRun_ShowsWhatIsMissing_AndCopiesNothing()
    {
        await ArchiveOnAAndB();
        await using var store = ThreeTargets();

        var (code, output, _) = await Sync(store, ["--storage", "neu", "--dry-run"]);

        Assert.Equal(0, code);
        Assert.Contains("Dry run", output);
        Assert.Contains("neu:", output);
        Assert.Contains("missing", output);
        Assert.Contains("lokal: pack-", output);
        Assert.False(Directory.Exists(Path.Combine(C, "packs")));
        Assert.Empty(new RunHistory(Local).ReadLast(5));
    }

    [Fact]
    public async Task Sync_CopiesThePacks_AndVerifyIsOkForEveryTarget()
    {
        await ArchiveOnAAndB();
        await using var store = ThreeTargets();

        var (code, output, error) = await Sync(store, ["--storage", "neu"]);

        Assert.Equal(0, code);
        Assert.Contains("neu:", output);
        Assert.Contains("of 8 archive files", output);
        Assert.Equal("", error.Trim());
        var entry = new RunHistory(Local).ReadLast(5).Single();
        Assert.Equal("sync", entry.Kind);

        var report = await store.VerifyPerTargetAsync(true, default);
        Assert.True(report.Ok);
        Assert.Equal(3, report.Targets.Count);
        Assert.Equal(24, report.UniqueMessages);
    }

    [Fact]
    public async Task Sync_Cancelled_ExitsWith130_AndExplainsTheResume()
    {
        await ArchiveOnAAndB(36);
        using var cts = new CancellationTokenSource();
        await using var store = new CancelAfterFirstPack(ThreeTargets(), cts);

        var (code, _, error) = await Sync(store, ["--storage", "neu"], ct: cts.Token);

        Assert.Equal(130, code);
        Assert.Contains("resume", error);
        Assert.Equal(RunState.Cancelled, new RunHistory(Local).ReadLast(1).Single().State);

        // second start: only the rest
        await using var again = ThreeTargets();
        var (code2, output2, _) = await Sync(again, ["--storage", "neu"]);
        Assert.Equal(0, code2);
        var packsA = Directory.GetFiles(Path.Combine(A, "packs"), "*.zip", SearchOption.AllDirectories).Length;
        var packsC = Directory.GetFiles(Path.Combine(C, "packs"), "*.zip", SearchOption.AllDirectories).Length;
        Assert.Equal(packsA, packsC);
        Assert.Contains("of 11 archive files", output2);
    }

    [Fact]
    public async Task Sync_WhileAnotherRunHoldsTheLock_ExitsWith3()
    {
        await ArchiveOnAAndB();
        await using var store = ThreeTargets();
        using var other = SingleInstance.TryAcquire(_lockName);

        var (code, _, error) = await Sync(store, ["--storage", "neu"]);

        Assert.Equal(3, code);
        Assert.Contains("already in progress", error);
        Assert.False(Directory.Exists(Path.Combine(C, "packs")));
    }

    [Fact]
    public async Task Sync_UnknownOrDisabledStorage_IsAnError_WithoutTouchingAnything()
    {
        await ArchiveOnAAndB();
        await using var store = ThreeTargets();

        var (code, _, error) = await Sync(store, ["--storage", "gibts-nicht"]);
        Assert.Equal(1, code);
        Assert.Contains("gibts-nicht", error);

        var disabled = new AppSettings
        {
            LocalDataDir = Local,
            Storages = [new StorageTarget { Id = "neu", DisplayName = "neu", Kind = StorageKind.LocalFolder, Path = C, Enabled = false }],
        };
        var (code2, _, error2) = await Sync(store, ["--storage", "neu"], disabled);
        Assert.Equal(1, code2);
        Assert.Contains("disabled", error2);
        Assert.False(Directory.Exists(Path.Combine(C, "packs")));
    }

    [Fact]
    public async Task Sync_UnreachableTarget_ExitsWith4()
    {
        await ArchiveOnAAndB();
        Directory.Delete(C, true);
        await using var store = ThreeTargets();

        var (code, _, error) = await Sync(store, ["--storage", "neu"]);

        Assert.Equal(4, code);
        Assert.Contains("not reachable", error);
    }

    [Fact]
    public async Task Sync_PackThatStaysMissing_ExitsWith1_AndSaysWhich()
    {
        await ArchiveOnAAndB();
        await using var inner = ThreeTargets();
        await using var store = new AlwaysFailing(inner);

        var (code, _, error) = await Sync(store, ["--storage", "neu"]);

        Assert.Equal(1, code);
        Assert.Contains("still missing", error);
    }

    [Fact]
    public async Task Sync_WithAStoreThatCannotSync_SaysSo()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await AgentProgram.SyncCommand(CommandLine.Parse(["sync"]), AllSettings(), null, NullLog.Instance, default, o, e);
        Assert.Equal(1, code);
        Assert.Contains("refill", e.ToString());
    }

    // ------------------------------------------------------------ verify / status

    [Fact]
    public async Task Verify_PrintsOneEntryPerTarget_AndTheNumberOfDifferentMails()
    {
        await ArchiveOnAAndB();
        await using var store = Store(T("lokal", "lokal", A), T("zweit", "zweit", B));
        var o = new StringWriter();
        var e = new StringWriter();

        var code = await AgentProgram.VerifyCommand(CommandLine.Parse(["verify", "--deep"]), store, default, o, e);

        Assert.Equal(0, code);
        var text = o.ToString();
        var packs = Directory.GetFiles(Path.Combine(A, "packs"), "*.zip", SearchOption.AllDirectories).Length;
        Assert.Contains($"lokal: {packs} archive files, 24 emails, ok", text);
        Assert.Contains($"zweit: {packs} archive files, 24 emails, ok", text);
        Assert.Contains("distinct: 24 emails", text);
        Assert.DoesNotContain("48", text);                          // not the sum over the copies
        Assert.Contains("Problems: 0", text);
        Assert.Equal("", e.ToString().Trim());
    }

    [Fact]
    public async Task Verify_SingleTarget_ReadsAlike_AndASingularPackIsNotPlural()
    {
        await using (var one = Store(T("lokal", "lokal", A)))
        {
            using var ms = new MemoryStream(Encoding.ASCII.GetBytes("Message-ID: <1@x>\r\nSubject: eins\r\n\r\nhallo"));
            await one.PutAsync(new MessageEnvelope
            {
                AccountId = "acc", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
            }, ms, default);
            await one.FlushAsync(default);
        }
        await using var store = Store(T("lokal", "lokal", A));
        var o = new StringWriter();

        var code = await AgentProgram.VerifyCommand(CommandLine.Parse(["verify"]), store, default, o, new StringWriter());

        Assert.Equal(0, code);
        Assert.Contains("lokal: 1 archive file, 1 email, ok · distinct: 1 email", o.ToString());
    }

    [Fact]
    public async Task Verify_BadCopy_IsNamed_AndExitsWith1()
    {
        await ArchiveOnAAndB();
        File.WriteAllBytes(Directory.GetFiles(Path.Combine(B, "packs"), "*.zip", SearchOption.AllDirectories).First(), [1, 2, 3]);
        await using var store = Store(T("lokal", "lokal", A), T("zweit", "zweit", B));
        var o = new StringWriter();
        var e = new StringWriter();

        var code = await AgentProgram.VerifyCommand(CommandLine.Parse(["verify", "--deep"]), store, default, o, e);

        Assert.Equal(1, code);
        Assert.Contains("lokal:", o.ToString());
        Assert.Matches(@"zweit: .*problem", o.ToString());
        Assert.Contains("[zweit]", e.ToString());
    }

    [Fact]
    public async Task Verify_WithAStoreWithoutTargets_KeepsTheOldLine()
    {
        var o = new StringWriter();
        var code = await AgentProgram.VerifyCommand(CommandLine.Parse(["verify"]), new Mailgrove.Engine.InMemory.InMemoryArchiveStore(), default, o, new StringWriter());
        Assert.Equal(0, code);
        Assert.Contains("Problems: 0", o.ToString());
    }

    [Fact]
    public async Task Status_ShowsTheCopyStatePerTarget()
    {
        await ArchiveOnAAndB();
        await using var view = ReplicatedArchiveStore.CreateView(
            [T("lokal", "lokal", A), T("zweit", "zweit", B), T("neu", "neu", C)], _dir.Combine("view"));
        var o = new StringWriter();

        await AgentProgram.StatusCommand(AllSettings(), view, o, default);

        var text = o.ToString();
        Assert.Contains("Storage locations:", text);
        Assert.Contains("lokal: ", text);
        Assert.Contains("complete", text);
        Assert.Matches(@"neu: .*0 of 24 emails.*missing", text.Replace("\r", ""));
        Assert.Contains("distinct: 24 emails", text);
    }

    // ------------------------------------------------------------------ helpers

    private sealed class CancelAfterFirstPack(IReplicaStore inner, CancellationTokenSource cts) : IReplicaStore
    {
        public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct) => inner.GetCopyStatesAsync(ct);
        public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => inner.VerifyPerTargetAsync(deep, ct);
        public Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct) =>
            inner.SyncAsync(options, new Relay(p => { progress?.Report(p); if (p.PacksDone >= 1) cts.Cancel(); }), ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class AlwaysFailing(IReplicaStore inner) : IReplicaStore
    {
        public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct) => inner.GetCopyStatesAsync(ct);
        public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => inner.VerifyPerTargetAsync(deep, ct);
        public async Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
        {
            var plan = await inner.SyncAsync(options with { DryRun = true }, null, ct);
            return new SyncReport([plan.Targets[0] with { Failed = ["pack-20261216-HOSTA-0001: Netzwerkfehler"] }], false, false);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Relay(Action<SyncProgress> onReport) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => onReport(value);
    }
}
