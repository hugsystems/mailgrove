using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.Composition;
using Mailgrove.Engine;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// Runs <c>Mailgrove.Agent.exe sync --storage &lt;id&gt;</c> as a separate process (only the agent writes to the archive) and follows it
/// through <c>sync-progress.json</c> in the local data folder. That file is written by the agent at most once a second; the timer only
/// reads this local file while a sync runs. The share itself is never polled. Cancel uses the existing cancel.request mechanism.
/// </summary>
public sealed class RealSyncService(ISettingsService settings, string? instanceName = null) : ISyncService, IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private Timer? _timer;
    private SyncProgressInfo? _progress;
    private bool _running;
    private bool _ours;
    private string _signature = "";

    private string Dir => settings.Current.LocalDataDir;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public SyncProgressInfo? Progress { get { lock (_gate) return _progress; } }
    public event EventHandler? Changed;

    public async Task<SyncRunResult> RunAsync(string targetId, CancellationToken ct)
    {
        var agent = AgentProcess.Locate() ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        lock (_gate) { _ours = true; _running = true; }
        StartTimer();
        Update();
        var errors = new List<string>();
        try
        {
            var (code, output) = await AgentProcess.RunAsync(agent, ["sync", "--storage", targetId], Dir,
                line => { if (IsErrorLine(line)) lock (errors) errors.Add(line); },
                ct);
            string? message;
            lock (errors) message = errors.Count > 0 ? string.Join(" ", errors.Take(3)) : null;
            message ??= code is 1 or 3 or 4 ? LastLines(output) : null;
            return new SyncRunResult(code, message);
        }
        finally
        {
            lock (_gate) { _ours = false; _running = false; _progress = null; }
            Update();
            StopTimerIfIdle();
        }
    }

    public void Cancel()
    {
        try { CancelRequest.Request(Dir); } catch (IOException) { }
    }

    /// <summary>A sync that is already running (page opened later, started by another window): status.json says Running in phase "sync" and the run lock is held.</summary>
    public void Refresh()
    {
        Update();
        if (IsRunning) StartTimer();
    }

    private void Update()
    {
        SyncProgressInfo? progress = null;
        var running = false;
        try
        {
            var status = new RunStatusStore(Dir).Read();
            var file = SyncProgressFile.Read(Dir);
            bool ours;
            lock (_gate) ours = _ours;
            running = ours || (status is { State: RunState.Running, Phase: "sync" } && file is { IsRunning: true } && IsRunLockHeld());
            if (running && file is { IsRunning: true }) progress = file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var signature = $"{running}|{progress?.TargetId}|{progress?.BytesDone}|{progress?.PacksDone}|{progress?.UpdatedAt:O}";
        bool changed;
        lock (_gate)
        {
            changed = signature != _signature;
            _signature = signature;
            _running = running;
            _progress = progress;
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    private bool IsRunLockHeld()
    {
        using var gate = SingleInstance.TryAcquire(instanceName);
        return gate is null;
    }

    private void StartTimer()
    {
        lock (_gate) _timer ??= new Timer(_ => { Update(); StopTimerIfIdle(); }, null, Interval, Interval);
    }

    private void StopTimerIfIdle()
    {
        lock (_gate)
        {
            if (_running || _timer is null) return;
            _timer.Dispose();
            _timer = null;
        }
    }

    /// <summary>The agent writes errors with the "Error:" lead-in of the current language and the busy message of the run lock.</summary>
    private static bool IsErrorLine(string line) =>
        line.StartsWith(Mailgrove.Localization.Loc.Format("Cli.Error", "").TrimEnd(), StringComparison.Ordinal)
        || line == Mailgrove.Localization.Loc.Get("Run.AlreadyRunningAny") || line == Mailgrove.Localization.Loc.Get("Run.AlreadyRunning");

    private static string? LastLines(string output) =>
        string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(2)) is { Length: > 0 } t ? t : null;

    public void Dispose()
    {
        lock (_gate) { _timer?.Dispose(); _timer = null; }
    }
}
