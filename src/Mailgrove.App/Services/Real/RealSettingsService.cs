using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Services.Real;

/// <summary>Applies the schedule settings to the Windows Task Scheduler (seam so that tests never touch it).</summary>
public interface ISchedulerApplier
{
    Task ApplyAsync(ScheduleSettings schedule, CancellationToken ct);

    /// <summary>
    /// The silent check at the start: when the schedule is on and the task is missing or starts another agent, it is created again (see
    /// <see cref="ScheduleGuard"/>). A task that starts another program that exists is taken over only by the installation, not by a portable or
    /// self-built copy (<see cref="ScheduleRepairOutcome.LeftAlone"/>). Never throws for a task that cannot be created: the result says why.
    /// </summary>
    Task<ScheduleRepairResult> EnsureAsync(ScheduleSettings schedule, CancellationToken ct) =>
        Task.FromResult(new ScheduleRepairResult(ScheduleRepairOutcome.NotNeeded, new ScheduleHealth(ScheduleHealthState.NotScheduled)));
}

/// <summary>
/// Real scheduler: creates/removes the task "\Mailgrove\ArchiveRun" via schtasks.exe (Engine.SchedulerService), pointing at
/// the Mailgrove.Agent.exe next to the app. Disabled when MAILGROVE_DATA_DIR is set (test/demo data directory) or
/// MAILGROVE_NO_SCHEDULER=1, so that test runs never create tasks in the real scheduler.
/// </summary>
public sealed class WindowsSchedulerApplier : ISchedulerApplier
{
    public static bool IsDisabledByEnvironment =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable))
        || Environment.GetEnvironmentVariable("MAILGROVE_NO_SCHEDULER") == "1";

    private readonly IProcessRunner? _runner;
    private readonly Func<string?> _locateAgent;
    private readonly bool? _disabled;
    private readonly Func<bool> _isInstallation;

    /// <param name="runner">Runs schtasks.exe; tests pass a fake (default: the real one).</param>
    /// <param name="locateAgent">Path of Mailgrove.Agent.exe (default: next to the app).</param>
    /// <param name="disabled">Overrides <see cref="IsDisabledByEnvironment"/> (tests).</param>
    /// <param name="isInstallation">Whether this process runs from the Velopack installation (default: no, then it takes no task over by itself).</param>
    public WindowsSchedulerApplier(IProcessRunner? runner = null, Func<string?>? locateAgent = null, bool? disabled = null, Func<bool>? isInstallation = null)
    {
        _isInstallation = isInstallation ?? (() => false);
        _runner = runner;
        _locateAgent = locateAgent ?? (() => AgentProcess.Locate());
        _disabled = disabled;
    }

    private bool Disabled => _disabled ?? IsDisabledByEnvironment;

    public async Task<ScheduleRepairResult> EnsureAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (Disabled || !schedule.IsActive)
            return new ScheduleRepairResult(ScheduleRepairOutcome.NotNeeded, new ScheduleHealth(ScheduleHealthState.NotScheduled));
        var agent = _locateAgent();
        if (agent is null)
            return new ScheduleRepairResult(ScheduleRepairOutcome.Failed, new ScheduleHealth(ScheduleHealthState.Unknown), L10n.Get("Real.AgentMissing"));
        return await new ScheduleGuard(new SchedulerService(_runner)).RepairAsync(schedule, agent, ct,
            mayTakeOver: actual => _isInstallation() || ScheduleGuard.IsProgramGone(actual));
    }

    public async Task ApplyAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (Disabled) return;
        var agent = _locateAgent() ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        await new SchedulerService(_runner).ApplyAsync(schedule, agent, ct);
    }
}

/// <summary>settings.json in the local data directory (Engine.SettingsService). A corrupt file is kept as a backup before it is overwritten.</summary>
public sealed class RealSettingsService : ISettingsService
{
    private readonly SettingsService _file;
    private readonly ISchedulerApplier _scheduler;
    private string? _loadError;
    /// <summary>The schedule that was last handed to the Task Scheduler in this session (null = not yet): saves that do not change it leave the task alone.</summary>
    private ScheduleSettings? _appliedSchedule;

    private readonly Action<string> _log;

    /// <summary>One at a time: the check at the start, the [Fix] button and a changed schedule all write the same Windows task.</summary>
    private readonly SemaphoreSlim _scheduleGate = new(1, 1);

    /// <summary>The headline of <see cref="ScheduleProblem"/> without the reason of a failed fix.</summary>
    private string? _scheduleHeadline;

    /// <param name="log">Where schedule events go (the app passes its log file; tests pass nothing and so never write to the real one).</param>
    public RealSettingsService(ISchedulerApplier scheduler, SettingsService? file = null, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
        _scheduler = scheduler;
        _file = file ?? new SettingsService();
        try { Current = _file.Load(); }
        catch (InvalidDataException ex)
        {
            Current = new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] };
            _loadError = ex.Message;
            LastWarning = L10n.Format("Real.SettingsBackup", ex.Message);
        }
    }

    public AppSettings Current { get; private set; }
    public string? LastWarning { get; private set; }
    public event EventHandler? Changed;

    public string? ScheduleProblem { get; private set; }

    private void SetScheduleProblem(string? headline, string? detail = null, bool announce = true)
    {
        _scheduleHeadline = headline;
        var text = detail is null ? headline : headline + " " + detail;
        if (ScheduleProblem == text) return;
        ScheduleProblem = text;
        if (announce) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The schedule in settings.json as it is now, or null when there is no file or it cannot be read. Called while the gate is held.</summary>
    private ScheduleSettings? ReadSavedSchedule()
    {
        try { return File.Exists(_file.FilePath) ? _file.Load().Schedule : null; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// At the start of the app: when the schedule is on but the Windows task is missing or starts another program (a failed update hook, an
    /// old install folder), it is created again, silently. When that fails, or the task belongs to another copy, there is a warning in the
    /// status bar (<see cref="ScheduleProblem"/>). Without a readable settings.json nothing is done: the defaults are not the user's schedule.
    /// </summary>
    public async Task CheckScheduleAsync(CancellationToken ct)
    {
        await _scheduleGate.WaitAsync(ct);
        try
        {
            if (ReadSavedSchedule() is not { } schedule)
            {
                _log("Schedule check skipped: there is no readable settings.json.");
                return;
            }
            var result = await _scheduler.EnsureAsync(schedule, ct);
            if (result.Outcome != ScheduleRepairOutcome.NotNeeded)
                _log($"Schedule check: task {result.Before.State}, {result.Outcome}" + (result.Error is null ? "" : ": " + result.Error));
            SetScheduleProblem(result.Outcome is not (ScheduleRepairOutcome.Failed or ScheduleRepairOutcome.LeftAlone) ? null
                : result.Before.State == ScheduleHealthState.WrongAgentPath ? L10n.Format("Real.ScheduleOtherProgram", result.Before.ActualAgentPath ?? "")
                : L10n.Get("Real.ScheduleOff"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"Schedule check failed ({ex.GetType().Name}): {ex.Message}");
            SetScheduleProblem(L10n.Get("Real.ScheduleOff"));
        }
        finally { _scheduleGate.Release(); }
    }

    /// <summary>The [Fix] button: applies the saved schedule again (a task that is in the way is replaced). Null if it worked, else the reason with a hint.</summary>
    public async Task<string?> RepairScheduleAsync(CancellationToken ct)
    {
        await _scheduleGate.WaitAsync(ct);
        try
        {
            var schedule = ReadSavedSchedule() ?? Current.Schedule;
            await _scheduler.ApplyAsync(schedule, ct);
            _appliedSchedule = schedule;
            _log("Schedule repaired from the status bar.");
            SetScheduleProblem(null);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"Schedule repair failed ({ex.GetType().Name}): {ex.Message}");
            // The message of an access-denied error already says what to do; for any other error the hint is added.
            var detail = L10n.Format(ex is SchedulerAccessDeniedException ? "Real.ScheduleFixFailedShort" : "Real.ScheduleFixFailed", ex.Message);
            SetScheduleProblem(_scheduleHeadline ?? L10n.Get("Real.ScheduleOff"), detail);
            return detail;
        }
        finally { _scheduleGate.Release(); }
    }

    public Task<AppSettings> LoadAsync(CancellationToken ct)
    {
        try { Current = _file.Load(); _loadError = null; }
        catch (InvalidDataException ex) { _loadError = ex.Message; }
        return Task.FromResult(Current);
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct)
    {
        if (_loadError is not null && File.Exists(_file.FilePath))
        {
            File.Copy(_file.FilePath, _file.FilePath + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), overwrite: false);
            _loadError = null;
        }
        await _file.SaveAsync(settings, ct);
        Current = settings;
        LastWarning = null;
        await _scheduleGate.WaitAsync(ct);
        try
        {
            // Auto-save writes often: schtasks only runs for the first save of a session and when the schedule changed. Read again here: while
            // this save waited, a later one may have written another schedule.
            var schedule = ReadSavedSchedule() ?? settings.Schedule;
            if (_appliedSchedule != schedule)
            {
                await _scheduler.ApplyAsync(schedule, ct);
                _appliedSchedule = schedule;
                SetScheduleProblem(null, announce: false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastWarning = L10n.Format("Real.SchedulerFailed", ex.Message);
            _log($"The schedule could not be applied ({ex.GetType().Name}): {ex.Message}");
            // A schedule that is on without a (current) task: said in the status bar, with the fix button, until it is repaired.
            SetScheduleProblem(settings.Schedule.IsActive ? L10n.Get("Real.ScheduleOff") : null, announce: false);
        }
        finally { _scheduleGate.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
