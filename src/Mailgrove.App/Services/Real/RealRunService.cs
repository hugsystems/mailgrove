using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using System.Diagnostics;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using EngineRunStatus = Mailgrove.Engine.RunStatus;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// Starts a run as a separate process (Mailgrove.Agent.exe run) and follows it through status.json and runs.jsonl. App and the
/// nightly Task Scheduler run therefore behave the same and only the agent ever writes the index and the archive.
/// "Running" also counts when the run was started by the scheduler: status.json says Running AND the run lock is held.
/// </summary>
public sealed class RealRunService : IRunService, IDisposable
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BusyInterval = TimeSpan.FromSeconds(1);

    private readonly ISettingsService _settings;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private Process? _started;
    private RunStatus _status;
    private string _signature = "";
    private DateTimeOffset? _newestEntry;

    private readonly string? _instanceName;

    /// <param name="instanceName">Name of the run lock (the agent's mutex). Null = the machine-wide default; tests pass their own so parallel runs do not share it.</param>
    public RealRunService(ISettingsService settings, string? instanceName = null)
    {
        _settings = settings;
        _instanceName = instanceName;
        _status = Compute();
        _signature = Signature(_status);
        _timer = new Timer(_ => Poll(), null, BusyInterval, BusyInterval);
    }

    public RunStatus Status { get { lock (_gate) return _status; } }
    public event EventHandler<RunStatus>? StatusChanged;

    private string Dir => _settings.Current.LocalDataDir;

    public Task StartAsync(CancellationToken ct)
    {
        if (Status.IsRunning) return Task.CompletedTask;
        var agent = AgentProcess.Locate()
            ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        // Not redirected: the run must survive closing the app; progress comes from status.json.
        var psi = AgentProcess.CreateStartInfo(agent, ["run"], redirectOutput: false);
        var process = Process.Start(psi) ?? throw new InvalidOperationException(L10n.Get("Real.AgentStart"));
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => Poll();
        lock (_gate) _started = process;
        Poll();
        return Task.CompletedTask;
    }

    public void Cancel()
    {
        try { CancelRequest.Request(Dir); } catch (IOException) { }
    }

    public async Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct)
    {
        var entries = await new RunHistory(Dir).ReadLastAsync(100, ct);
        return entries.Reverse().Select(ToSummary).ToList();
    }

    private RunSummary ToSummary(RunHistoryEntry e) =>
        new(e.Started, e.Finished, e.Added, e.Duplicates, e.Deleted, e.Errors, e.WouldDelete,
            e.Kind, e.Packs, e.Bytes, e.Target is null ? null : StorageName(e.Target));

    private string StorageName(string id) => _settings.Current.Storages.FirstOrDefault(s => s.Id == id)?.DisplayName ?? id;

    private RunStatus Compute()
    {
        var dir = Dir;
        EngineRunStatus? file = null;
        try { file = new RunStatusStore(dir).Read(); } catch (IOException) { }

        Process? started;
        lock (_gate) started = _started;
        var processAlive = false;
        try { processAlive = started is { HasExited: false }; } catch (InvalidOperationException) { }

        var running = processAlive || (file?.State == RunState.Running && IsRunLockHeld());
        RunProgress? progress = null;
        if (running)
            progress = file?.State == RunState.Running
                ? new RunProgress(file.Phase == "sync" ? SyncName(file.CurrentAccountId) : AccountName(file.CurrentAccountId), file.Phase ?? "", file.Processed, file.Total, file.CurrentItem)
                : null;

        RunSummary? last = null;
        try
        {
            if (ReadLastArchiveRun(new RunHistory(dir)) is { } h) last = ToSummary(h);
        }
        catch (IOException) { }

        return new RunStatus(running, progress, last, file?.ShareReachable ?? true, file?.NextRunAt);
    }

    /// <summary>
    /// The last run that archived: a refill or a deduplication is not "the last run" of the status bar. Only the end of runs.jsonl is read
    /// (synchronously, no sync-over-async on the UI thread), and more of it only when nothing else stands there.
    /// </summary>
    private RunHistoryEntry? ReadLastArchiveRun(RunHistory history)
    {
        for (var count = 8; ; count *= 8)
        {
            var entries = history.ReadLast(count);
            _newestEntry = entries.Count == 0 ? null : entries[^1].Finished;
            if (entries.LastOrDefault(e => RunKinds.Archives(e.Kind)) is { } run) return run;
            if (entries.Count < count) return null;
        }
    }

    private string SyncName(string? id) => id is null ? "" : StorageName(id);

    private string AccountName(string? id) =>
        id is null ? "" : _settings.Current.Accounts.FirstOrDefault(a => a.Id == id)?.DisplayName ?? id;

    /// <summary>The run lock is the mutex of the agent; if we can take it, nobody runs (and status.json is stale).</summary>
    private bool IsRunLockHeld()
    {
        using var gate = SingleInstance.TryAcquire(_instanceName);
        return gate is null;
    }

    /// <summary>The newest entry of any kind is part of it: the runs list also shows a run that began and ended between two looks at status.json.</summary>
    private string Signature(RunStatus s) =>
        $"{_newestEntry:O}|{s.IsRunning}|{s.Progress?.AccountId}|{s.Progress?.Phase}|{s.Progress?.CurrentItem}|{s.Progress?.Processed}|{s.ShareReachable}|{s.LastRun?.Finished:O}|{s.LastRun?.Added}|{s.NextRun:O}";

    private void Poll()
    {
        RunStatus status;
        try { status = Compute(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return; }
        var sig = Signature(status);
        bool changed;
        lock (_gate)
        {
            changed = sig != _signature;
            _status = status;
            _signature = sig;
        }
        _timer.Change(status.IsRunning ? BusyInterval : IdleInterval, status.IsRunning ? BusyInterval : IdleInterval);
        if (changed) StatusChanged?.Invoke(this, status);
    }

    public void Dispose() => _timer.Dispose();
}
