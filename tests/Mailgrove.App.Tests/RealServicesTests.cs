using System.Text.Json;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Real;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using EngineRunStatus = Mailgrove.Engine.RunStatus;

namespace Mailgrove.App.Tests;

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mtapp-test-" + Guid.NewGuid().ToString("N")[..10]);
    public TempFolder() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

internal sealed class StubSettings(AppSettings s) : ISettingsService
{
    public AppSettings Current { get; set; } = s;
    public string? LastWarning => null;
    public event EventHandler? Changed { add { } remove { } }
    public Task<AppSettings> LoadAsync(CancellationToken ct) => Task.FromResult(Current);
    public Task SaveAsync(AppSettings settings, CancellationToken ct) { Current = settings; return Task.CompletedTask; }
}

internal sealed class RecordingScheduler : ISchedulerApplier
{
    public List<ScheduleSettings> Applied { get; } = [];
    public Exception? Fail { get; set; }
    public Task ApplyAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (Fail is not null) throw Fail;
        Applied.Add(schedule);
        return Task.CompletedTask;
    }
}

public class RealSettingsServiceTests
{
    private static StorageTarget Nas(string path) => new() { Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = path };

    [Fact]
    public async Task MissingFile_GivesDefaults_SaveWritesJson_RaisesChanged_AndAppliesSchedule()
    {
        using var dir = new TempFolder();
        var scheduler = new RecordingScheduler();
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));
        Assert.Equal(StorageTarget.CreateDefaultLocal().Path, Assert.Single(svc.Current.Storages).Path);

        var changed = 0;
        svc.Changed += (_, _) => changed++;
        var next = svc.Current with { Storages = [Nas(@"\\nas\archiv")], PstImport = PstImportMode.Reconstruct, Schedule = new ScheduleSettings { Enabled = false } };
        await svc.SaveAsync(next, default);

        Assert.Equal(1, changed);
        Assert.Equal(next, svc.Current);
        Assert.Null(svc.LastWarning);
        Assert.False(Assert.Single(scheduler.Applied).Enabled);
        var again = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));
        Assert.Equal(@"\\nas\archiv", Assert.Single(again.Current.Storages).Path);
        Assert.Equal(PstImportMode.Reconstruct, again.Current.PstImport);
    }

    [Fact]
    public async Task SchedulerFailure_IsAWarning_NotAFailedSave()
    {
        using var dir = new TempFolder();
        var scheduler = new RecordingScheduler { Fail = new InvalidOperationException("schtasks kaputt") };
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));

        await svc.SaveAsync(svc.Current with { Storages = [Nas("X")] }, default);

        Assert.Contains("schtasks kaputt", svc.LastWarning);
        Assert.Equal("X", new SettingsService(dir.File("settings.json")).Load().Storages[0].Path);   // saved anyway
    }

    [Fact]
    public async Task CorruptFile_IsKeptAsBackup_BeforeItIsOverwritten()
    {
        using var dir = new TempFolder();
        File.WriteAllText(dir.File("settings.json"), "{ das ist kein json");
        var svc = new RealSettingsService(new RecordingScheduler(), new SettingsService(dir.File("settings.json")));
        Assert.Contains("invalid", svc.LastWarning);                         // user is told
        Assert.Equal("{ das ist kein json", File.ReadAllText(dir.File("settings.json")));   // not touched by loading

        await svc.SaveAsync(svc.Current with { Storages = [Nas("Y")] }, default);

        var backup = Assert.Single(Directory.GetFiles(dir.Path, "settings.json.defekt-*"));
        Assert.Equal("{ das ist kein json", File.ReadAllText(backup));
        Assert.Equal("Y", new SettingsService(dir.File("settings.json")).Load().Storages[0].Path);
    }

    [Fact]
    public async Task WindowsScheduler_IsDisabledWhenADataDirIsSet()
    {
        var old = Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, Path.GetTempPath());
            Assert.True(WindowsSchedulerApplier.IsDisabledByEnvironment);
            await new WindowsSchedulerApplier().ApplyAsync(new ScheduleSettings(), default);   // must not touch schtasks (nor throw)
        }
        finally { Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, old); }
    }
}

[Collection("run-lock")]
public class RealRunServiceTests
{
    private static AppSettings Settings(string dir) => new()
    {
        LocalDataDir = dir,
        Accounts = [new AccountSettings { Id = "lima", DisplayName = "Example Mail", Kind = SourceKind.Imap }],
    };

    private static void WriteStatus(string dir, EngineRunStatus status) =>
        File.WriteAllText(Path.Combine(dir, "status.json"), JsonSerializer.Serialize(status, SettingsService.JsonOptions));

    /// <summary>Own run-lock name per test, so parallel test runs (and a running Mailgrove) never share the machine-wide mutex.</summary>
    private static string UniqueLockName() => $@"Local\Mailgrove.Test.{Guid.NewGuid():N}";

    [Fact]
    public async Task IdleStatus_ShowsLastRunNextRunAndShare_AndHistoryNewestFirst()
    {
        using var dir = new TempFolder();
        var t0 = new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);
        var history = new RunHistory(dir.Path);
        await history.AppendAsync(new RunHistoryEntry(t0, t0.AddMinutes(5), RunState.Succeeded, 10, 2, 0, 0, [], true));
        await history.AppendAsync(new RunHistoryEntry(t0.AddDays(1), t0.AddDays(1).AddMinutes(9), RunState.Failed, 7, 1, 3, 4, ["Konto lima: kaputt"], false));
        WriteStatus(dir.Path, new EngineRunStatus { State = RunState.Failed, ShareReachable = false, NextRunAt = t0.AddDays(2) });

        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());

        Assert.False(svc.Status.IsRunning);
        Assert.Null(svc.Status.Progress);
        Assert.False(svc.Status.ShareReachable);
        Assert.Equal(t0.AddDays(2), svc.Status.NextRun);
        Assert.Equal(7, svc.Status.LastRun!.Added);
        var h = await svc.GetHistoryAsync(default);
        Assert.Equal([7L, 10L], h.Select(r => r.Added).ToArray());
        Assert.Equal(4, h[0].WouldDelete);
        Assert.Equal(["Konto lima: kaputt"], h[0].Errors);
    }

    [Fact]
    public void RunningStatus_WithoutAliveAgent_IsStale_AndNotShownAsRunning()
    {
        using var dir = new TempFolder();
        WriteStatus(dir.Path, new EngineRunStatus { State = RunState.Running, CurrentAccountId = "lima", Phase = "Enumerate", Processed = 5 });
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        Assert.False(svc.Status.IsRunning);      // nobody holds the run lock: the agent crashed
    }

    [Fact]
    public void RunningStatus_WithRunLockHeld_ShowsProgressWithAccountDisplayName()
    {
        using var dir = new TempFolder();
        var lockName = UniqueLockName();
        using var lockHolder = SingleInstance.TryAcquire(lockName);
        Assert.NotNull(lockHolder);               // the "agent"
        WriteStatus(dir.Path, new EngineRunStatus { State = RunState.Running, CurrentAccountId = "lima", Phase = "Enumerate", Processed = 42, Total = 100 });

        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), lockName);

        Assert.True(svc.Status.IsRunning);
        var p = svc.Status.Progress!;
        Assert.Equal("Example Mail", p.AccountId);
        Assert.Equal((42L, 100L), (p.Processed, p.Total));
    }

    [Fact]
    public async Task StatusChanged_IsRaisedWhenTheAgentWritesNewProgress()
    {
        using var dir = new TempFolder();
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        var raised = new TaskCompletionSource<Mailgrove.App.Services.RunStatus>();
        svc.StatusChanged += (_, s) => { if (s.LastRun is not null) raised.TrySetResult(s); };

        var t = DateTimeOffset.UtcNow;
        await new RunHistory(dir.Path).AppendAsync(new RunHistoryEntry(t, t.AddSeconds(3), RunState.Succeeded, 3, 0, 0, 0, [], false));
        WriteStatus(dir.Path, new EngineRunStatus { State = RunState.Succeeded, ShareReachable = true });

        var s = await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, s.LastRun!.Added);
    }

    [Fact]
    public void Cancel_WritesTheCancelRequestForTheAgent()
    {
        using var dir = new TempFolder();
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        svc.Cancel();
        Assert.True(File.Exists(CancelRequest.PathFor(dir.Path)));
    }

    [Fact]
    public async Task Start_WithoutAgentExe_FailsWithClearMessage()
    {
        using var dir = new TempFolder();
        var old = Environment.GetEnvironmentVariable(Mailgrove.Composition.AgentProcess.OverrideEnvironmentVariable);
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        // The test host folder has no Mailgrove.Agent.exe.
        if (Mailgrove.Composition.AgentProcess.Locate() is not null) return;
        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => svc.StartAsync(default));
        Assert.Contains("Mailgrove.Agent.exe", ex.Message);
        Environment.SetEnvironmentVariable(Mailgrove.Composition.AgentProcess.OverrideEnvironmentVariable, old);
    }
}

public class RealMaintenanceServiceTests
{
    [Fact]
    public async Task VerifyWithoutShare_FailsClearly()
    {
        using var dir = new TempFolder();
        var svc = new RealMaintenanceService(new StubSettings(new AppSettings { LocalDataDir = dir.Path }), new Mailgrove.Engine.InMemory.InMemorySearchIndex());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.VerifyArchiveAsync(false, default));
        Assert.Contains("storage location", ex.Message);
    }

    [Fact]
    public async Task DeletionEstimate_CountsArchivedMailsOlderThanLimit_OfOneAccount()
    {
        using var dir = new TempFolder();
        using var index = new Mailgrove.Index.SqliteSearchIndex(dir.File("index.db"));
        MessageEnvelope Env(string account, DateTimeOffset date, string id) => new()
        {
            AccountId = account, FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = id, Format = MessageFormat.Eml, Date = date,
        };
        var now = DateTimeOffset.UtcNow;
        await index.AddAsync(
        [
            new IndexDocument(new ArchivedMessage("h1", 1, Env("a", now.AddDays(-800), "1"), ""), "x", ""),
            new IndexDocument(new ArchivedMessage("h2", 1, Env("a", now.AddDays(-10), "2"), ""), "x", ""),
            new IndexDocument(new ArchivedMessage("h3", 1, Env("a", now.AddDays(-400), "4"), ""), "x", ""),
            new IndexDocument(new ArchivedMessage("h4", 1, Env("b", now.AddDays(-800), "3"), ""), "x", ""),
        ], default);
        var svc = new RealMaintenanceService(new StubSettings(new AppSettings()), index);

        Assert.Equal(2, await svc.EstimateDeletionAsync("a", 365, default));
        Assert.Equal(1, await svc.EstimateDeletionAsync("a", 600, default));
        Assert.Equal(1, await svc.EstimateDeletionAsync("b", 365, default));
        Assert.Equal(0, await svc.EstimateDeletionAsync("zzz", 365, default));
    }
}
