using System.Text.Json;
using Mailgrove.Agent;
using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>In-memory Credential Manager.</summary>
internal sealed class FakeCredentials : ICredentialStore
{
    public Dictionary<string, (string User, string Secret)> Entries { get; } = new(StringComparer.Ordinal);
    public (string User, string Secret)? Read(string target) => Entries.TryGetValue(target, out var e) ? e : null;
    public void Write(string target, string user, string secret) => Entries[target] = (user, secret);
    public void Delete(string target) => Entries.Remove(target);
}

internal sealed class FakePlatform : ICliPlatform
{
    public List<ScheduleSettings> AppliedSchedules { get; } = [];
    public Task<string?> ApplyScheduleAsync(ScheduleSettings schedule, CancellationToken ct) { AppliedSchedules.Add(schedule); return Task.FromResult<string?>(null); }

    /// <summary>What the pretend Task Scheduler holds: the answer of <see cref="CheckScheduleAsync"/> (the default is a healthy task).</summary>
    public ScheduleHealth Health { get; set; } = new(ScheduleHealthState.Ok);
    /// <summary>The answer of <see cref="RepairScheduleAsync"/>; null: derived from <see cref="Health"/> (a broken task is repaired).</summary>
    public ScheduleRepairResult? RepairResult { get; set; }
    public int RepairCalls { get; private set; }
    public Task<ScheduleHealth> CheckScheduleAsync(ScheduleSettings schedule, CancellationToken ct) =>
        Task.FromResult(schedule.IsActive ? Health : new ScheduleHealth(ScheduleHealthState.NotScheduled));
    public Task<ScheduleRepairResult> RepairScheduleAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        RepairCalls++;
        var before = schedule.IsActive ? Health : new ScheduleHealth(ScheduleHealthState.NotScheduled);
        return Task.FromResult(RepairResult ?? new ScheduleRepairResult(before.NeedsRepair ? ScheduleRepairOutcome.Repaired : ScheduleRepairOutcome.NotNeeded, before));
    }
    public string? ApplyAutostart(bool on) => null;
    public bool? AutostartEnabled() => null;
    public bool AddinToolAvailable => false;
    public Task<(int ExitCode, string Output)> RunAddinToolAsync(IReadOnlyList<string> arguments, CancellationToken ct) => Task.FromResult((-1, ""));
    public string AddinDllPath => "";
    public string? AppExePath => null;
    public List<(string Dir, string? SettingsFile)> WorkerStarts { get; } = [];
    public bool EnsureImportWorker(string localDataDir, string? settingsFile) { WorkerStarts.Add((localDataDir, settingsFile)); return false; }
}

internal sealed record CliResult(int Exit, string Out, string Err)
{
    public JsonElement Json() => JsonDocument.Parse(Out.Trim().Split('\n').Last()).RootElement;
    public string All => Out + Err;
}

/// <summary>
/// Runs the CLI in process against a temp data folder, a fake Credential Manager and a fake platform (no scheduler, no registry).
/// The data folder variable is process wide, so the classes that use this harness share one non-parallel collection.
/// </summary>
internal sealed class CliHarness : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailgrove-cli-" + Guid.NewGuid().ToString("N")[..8]);
    public string SettingsPath => Path.Combine(Dir, "settings.json");
    public FakeCredentials Credentials { get; } = new();
    public FakePlatform Platform { get; } = new();
    private readonly string? _previousData = Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable);
    private readonly ICliPlatform _previousPlatform = CliHost.Platform;
    private readonly CompositionRoot _previousRoot = CompositionRoot.Current;

    public CliHarness()
    {
        Directory.CreateDirectory(Dir);
        Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, Dir);
        CliHost.Platform = Platform;
        // The whole real stack (IMAP source, pack store, SQLite index, parser) with the fake Credential Manager: no test writes to the real one.
        CompositionRoot.Current = CompositionRoot.CreateReal() with
        {
            CreateCredentials = () => Credentials,
            CreateSources = s => RealBackend.CreateSources(s, Credentials),
            CreateStore = s => RealBackend.CreateStore(s, Credentials),
        };
        // Never ask GitHub or Velopack from a test: behave like a development build that cannot update itself.
        Mailgrove.Updates.UpdateClientFactory.Override = () => new NotInstalledUpdateClient();
    }

    public string StorageDir => Path.Combine(Dir, "archive");

    public AppSettings Settings => new SettingsService(SettingsPath).Load();

    public async Task<CliResult> RunAsync(string[] args, string? stdin = null, bool interactive = false)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var all = args.Concat(["--settings", SettingsPath, "--lang", "en"]).ToArray();
        var exit = await CliHost.RunAsync(all, new StringReader(stdin ?? ""), o, e, interactive);
        return new CliResult(exit, o.ToString(), e.ToString());
    }

    public Task<CliResult> RunAsync(params string[] args) => RunAsync(args, null);

    public void Seed(AppSettings settings) => new SettingsService(SettingsPath).Save(settings);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, _previousData);
        CliHost.Platform = _previousPlatform;
        CompositionRoot.Current = _previousRoot;
        Mailgrove.Updates.UpdateClientFactory.Override = null;
        try { Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A copy that was not installed by Setup.exe/MSI: "update check" reports supported = false.</summary>
internal sealed class NotInstalledUpdateClient : Mailgrove.Updates.IUpdateClient
{
    public bool IsInstalled => false;
    public string CurrentVersion => "0.0.0";
    public string? PendingVersion => null;
    public Task<Mailgrove.Updates.UpdateOffer?> CheckAsync(CancellationToken ct) => Task.FromResult<Mailgrove.Updates.UpdateOffer?>(null);
    public Task DownloadAsync(Mailgrove.Updates.UpdateOffer offer, Action<int> progress, CancellationToken ct) => throw new InvalidOperationException("Not installed.");
    public void ApplyAfterExit(Mailgrove.Updates.UpdateOffer offer, bool restart) => throw new InvalidOperationException("Not installed.");
    public void ApplyPendingNowAndRestart() => throw new InvalidOperationException("Not installed.");
}

[CollectionDefinition("cli", DisableParallelization = true)]
public sealed class CliCollection : ICollectionFixture<Mailgrove.AgentTests.AgentTestTurn>;
