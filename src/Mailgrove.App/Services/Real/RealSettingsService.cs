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

    public async Task ApplyAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (IsDisabledByEnvironment) return;
        var agent = AgentProcess.Locate() ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        await new SchedulerService().ApplyAsync(schedule, agent, ct);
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

    public RealSettingsService(ISchedulerApplier scheduler, SettingsService? file = null)
    {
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
        try
        {
            // Auto-save writes often: schtasks only runs for the first save of a session and when the schedule changed.
            if (_appliedSchedule != settings.Schedule)
            {
                await _scheduler.ApplyAsync(settings.Schedule, ct);
                _appliedSchedule = settings.Schedule;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastWarning = L10n.Format("Real.SchedulerFailed", ex.Message);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
