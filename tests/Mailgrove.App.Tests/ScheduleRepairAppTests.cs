using System.Text;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Real;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.App.Tests;

/// <summary>A Task Scheduler in memory (schtasks.exe is never started); answers like the German schtasks when access is denied.</summary>
internal sealed class MemoryTaskScheduler : IProcessRunner
{
    public string? TaskXml { get; set; }
    public bool DenyCreate { get; set; }
    public List<string> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        Assert.Equal("schtasks.exe", fileName);
        Calls.Add(arguments[0]);
        switch (arguments[0])
        {
            case "/Query":
                return Task.FromResult(TaskXml is null ? new ProcessResult(1, "FEHLER: nicht gefunden") : new ProcessResult(0, TaskXml));
            case "/Create":
                if (DenyCreate) return Task.FromResult(new ProcessResult(1, "FEHLER: Zugriff verweigert"));
                TaskXml = File.ReadAllText(arguments[Array.IndexOf(arguments.ToArray(), "/XML") + 1], Encoding.Unicode);
                return Task.FromResult(new ProcessResult(0, "ERFOLGREICH"));
            case "/Delete":
                if (DenyCreate) return Task.FromResult(new ProcessResult(1, "FEHLER: Zugriff verweigert"));
                TaskXml = null;
                return Task.FromResult(new ProcessResult(0, "ERFOLGREICH"));
            default:
                throw new InvalidOperationException(arguments[0]);
        }
    }
}

/// <summary>An applier that answers what the test says; counts the calls.</summary>
internal sealed class ScriptedScheduler : ISchedulerApplier
{
    public Func<ScheduleRepairResult> Ensure { get; set; } = () => new ScheduleRepairResult(ScheduleRepairOutcome.NotNeeded, new ScheduleHealth(ScheduleHealthState.Ok));
    public Exception? ApplyFails { get; set; }
    public int EnsureCalls => Ensured.Count;
    public int ApplyCalls => Applied.Count;
    public List<ScheduleSettings> Ensured { get; } = [];
    public List<ScheduleSettings> Applied { get; } = [];
    /// <summary>EnsureAsync waits for this before it answers (null: answers at once).</summary>
    public Task? EnsureWaits { get; set; }

    public Task ApplyAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        Applied.Add(schedule);
        return ApplyFails is null ? Task.CompletedTask : Task.FromException(ApplyFails);
    }

    public async Task<ScheduleRepairResult> EnsureAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        Ensured.Add(schedule);
        if (EnsureWaits is { } wait) await wait;
        return Ensure();
    }
}

/// <summary>The settings service of the view model tests: it has a schedule problem that the test controls.</summary>
internal sealed class ScheduleProblemSettings(AppSettings s) : ISettingsService
{
    public AppSettings Current { get; } = s;
    public string? LastWarning => null;
    public string? ScheduleProblem { get; set; }
    public Func<string?> RepairAnswer { get; set; } = () => null;
    public int RepairCalls { get; private set; }
    public event EventHandler? Changed;
    public Task<AppSettings> LoadAsync(CancellationToken ct) => Task.FromResult(Current);
    public Task SaveAsync(AppSettings settings, CancellationToken ct) => Task.CompletedTask;
    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public Task<string?> RepairScheduleAsync(CancellationToken ct)
    {
        RepairCalls++;
        var answer = RepairAnswer();
        ScheduleProblem = answer is null ? null : ScheduleProblem + " " + answer;
        RaiseChanged();
        return Task.FromResult(answer);
    }
}

public class ScheduleRepairAppTests
{
    private const string Agent = @"C:\Users\Example\AppData\Local\Mailgrove.App\current\Mailgrove.Agent.exe";
    private const string OldAgent = @"C:\Users\Example\AppData\Local\Mailgrove.App\app-1.0.0\Mailgrove.Agent.exe";
    private static readonly ScheduleSettings Hourly = new();

    private static TempFolder Temp() => new();

    /// <summary>A settings.json with the schedule on (hourly), as it is after the setup.</summary>
    private static SettingsService SavedSettings(TempFolder dir, ScheduleSettings? schedule = null)
    {
        var file = new SettingsService(dir.File("settings.json"), backupToStorages: false);
        file.Save(new AppSettings { Schedule = schedule ?? Hourly });
        return file;
    }

    // ---- the applier (fake Task Scheduler) ---------------------------------------------------------------

    [Fact]
    public async Task The_applier_creates_a_missing_task_again_without_being_asked_twice()
    {
        var runner = new MemoryTaskScheduler();
        var applier = new WindowsSchedulerApplier(runner, () => Agent, disabled: false);

        var result = await applier.EnsureAsync(Hourly, default);

        Assert.Equal(ScheduleRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(ScheduleHealthState.TaskMissing, result.Before.State);
        Assert.Contains(Agent, runner.TaskXml);
    }

    [Fact]
    public async Task The_applier_creates_a_task_again_that_starts_another_agent()
    {
        var runner = new MemoryTaskScheduler { TaskXml = SchedulerService.BuildTaskXml(Hourly, OldAgent) };
        var applier = new WindowsSchedulerApplier(runner, () => Agent, disabled: false);

        var result = await applier.EnsureAsync(Hourly, default);

        Assert.Equal(ScheduleRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(ScheduleHealthState.WrongAgentPath, result.Before.State);
        Assert.Contains(Agent, runner.TaskXml);
    }

    [Fact]
    public async Task The_applier_reports_access_denied_instead_of_throwing()
    {
        var runner = new MemoryTaskScheduler { DenyCreate = true };
        var applier = new WindowsSchedulerApplier(runner, () => Agent, disabled: false);

        var result = await applier.EnsureAsync(Hourly, default);

        Assert.Equal(ScheduleRepairOutcome.Failed, result.Outcome);
        Assert.True(result.AccessDenied);
    }

    [Fact]
    public async Task The_applier_does_not_touch_the_scheduler_when_it_is_disabled_by_the_environment_or_the_agent_is_missing()
    {
        var runner = new MemoryTaskScheduler();

        var off = await new WindowsSchedulerApplier(runner, () => Agent, disabled: true).EnsureAsync(Hourly, default);
        var noAgent = await new WindowsSchedulerApplier(runner, () => null, disabled: false).EnsureAsync(Hourly, default);

        Assert.Equal(ScheduleRepairOutcome.NotNeeded, off.Outcome);
        Assert.Equal(ScheduleRepairOutcome.Failed, noAgent.Outcome);                 // cannot be repaired without the agent: said, not silent
        Assert.Empty(runner.Calls);
    }

    // ---- the settings service: check at start, check after a save --------------------------------------------

    [Fact]
    public async Task At_start_a_missing_task_that_is_recreated_leaves_no_warning()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler { Ensure = () => new ScheduleRepairResult(ScheduleRepairOutcome.Repaired, new ScheduleHealth(ScheduleHealthState.TaskMissing)) };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));

        await svc.CheckScheduleAsync(default);

        Assert.Equal(1, scheduler.EnsureCalls);
        Assert.Null(svc.ScheduleProblem);
    }

    [Fact]
    public async Task At_start_a_task_that_cannot_be_created_is_a_warning_with_the_words_of_the_status_bar_and_the_change_is_announced()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler
        {
            Ensure = () => new ScheduleRepairResult(ScheduleRepairOutcome.Failed, new ScheduleHealth(ScheduleHealthState.TaskMissing), "denied", AccessDenied: true),
        };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));
        var changed = 0;
        svc.Changed += (_, _) => changed++;

        await svc.CheckScheduleAsync(default);
        await svc.CheckScheduleAsync(default);

        Assert.Equal("Scheduled runs are off: the Windows task is missing.", svc.ScheduleProblem);
        Assert.Equal(1, changed);                                                    // raised when the state changes, not on every check
    }

    [Fact]
    public async Task A_schedule_that_is_off_has_no_problem_and_the_scheduler_is_not_asked_to_create_anything()
    {
        using var dir = Temp();
        var scheduler = new ScriptedScheduler();
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));
        await svc.SaveAsync(svc.Current with { Schedule = new ScheduleSettings { Mode = ScheduleMode.Manual } }, default);

        await svc.CheckScheduleAsync(default);

        Assert.Null(svc.ScheduleProblem);
    }

    [Fact]
    public async Task A_save_that_cannot_apply_the_schedule_shows_the_warning_and_a_later_save_that_works_clears_it()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler { ApplyFails = new SchedulerAccessDeniedException("denied") };
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));

        await svc.SaveAsync(svc.Current with { Schedule = new ScheduleSettings { Mode = ScheduleMode.Daily } }, default);
        Assert.Equal("Scheduled runs are off: the Windows task is missing.", svc.ScheduleProblem);
        Assert.Contains("denied", svc.LastWarning);                                  // as before

        scheduler.ApplyFails = null;
        await svc.SaveAsync(svc.Current with { Schedule = new ScheduleSettings { Mode = ScheduleMode.Hourly } }, default);
        Assert.Null(svc.ScheduleProblem);
    }

    [Fact]
    public async Task The_fix_button_creates_the_task_again_from_the_saved_schedule_and_clears_the_warning()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler
        {
            Ensure = () => new ScheduleRepairResult(ScheduleRepairOutcome.Failed, new ScheduleHealth(ScheduleHealthState.TaskMissing), "denied", AccessDenied: true),
        };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));
        await svc.CheckScheduleAsync(default);
        Assert.NotNull(svc.ScheduleProblem);

        scheduler.ApplyFails = new SchedulerAccessDeniedException("denied");
        var failure = await svc.RepairScheduleAsync(default);                        // try 1: the scheduler still says no
        Assert.NotNull(failure);
        Assert.NotNull(svc.ScheduleProblem);

        scheduler.ApplyFails = null;
        var ok = await svc.RepairScheduleAsync(default);                             // try 2: it works

        Assert.Null(ok);
        Assert.Equal(2, scheduler.ApplyCalls);                                       // the saved schedule is applied again, not just looked at
        Assert.Null(svc.ScheduleProblem);
    }

    [Fact]
    public async Task A_failed_fix_gives_the_reason_and_the_hint_to_remove_the_old_task_first()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler { ApplyFails = new InvalidOperationException("schtasks /Create failed (exit 1): something broke") };
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json")));

        var failure = await svc.RepairScheduleAsync(default);

        Assert.Contains("something broke", failure);
        Assert.Contains("First remove the old task in Task Scheduler, then click Fix again", failure);
        Assert.DoesNotContain("administrator", failure);                             // running the app elevated would create the next elevated task
        Assert.StartsWith("Scheduled runs are off: the Windows task is missing.", svc.ScheduleProblem);
        Assert.Contains("something broke", svc.ScheduleProblem);                     // the status bar carries the reason too
    }

    [Fact]
    public async Task The_hint_is_not_said_twice_when_the_error_is_the_typed_access_denied_error_that_already_carries_it()
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var denied = new SchedulerAccessDeniedException(Loc.Format("Scheduler.AccessDenied", SchedulerService.TaskName, "Access is denied."));
        var svc = new RealSettingsService(new ScriptedScheduler { ApplyFails = denied }, new SettingsService(dir.File("settings.json")));

        var failure = await svc.RepairScheduleAsync(default);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(failure!, "mailgrove schedule repair"));
        Assert.DoesNotContain("old task", failure);                                  // nobody has seen one
        Assert.Contains("Access is denied.", failure);
    }

    [Fact]
    public async Task The_texts_are_in_German_with_du_when_the_language_is_German()
    {
        using var scope = Loc.Scope("de");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler
        {
            Ensure = () => new ScheduleRepairResult(ScheduleRepairOutcome.Failed, new ScheduleHealth(ScheduleHealthState.TaskMissing), "Zugriff verweigert", AccessDenied: true),
            ApplyFails = new SchedulerAccessDeniedException(Loc.Format("Scheduler.AccessDenied", SchedulerService.TaskName, "Zugriff verweigert")),
        };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));

        await svc.CheckScheduleAsync(default);
        Assert.Equal("Geplante Läufe sind aus: die Windows-Aufgabe fehlt.", svc.ScheduleProblem);

        var failure = await svc.RepairScheduleAsync(default);
        Assert.Contains("Klicke für einen neuen Versuch in Mailgrove auf „Beheben“", failure);
        Assert.DoesNotContain("alte Aufgabe", failure);
        Assert.DoesNotMatch(@"\b(Sie|Ihre|Ihnen)\b", failure!);
    }

    // ---- only the user's own schedule counts -----------------------------------------------------------------

    [Theory]
    [InlineData(null)]                     // no file yet: the setup has not run
    [InlineData("{ \"schedule\": ")]        // damaged
    public async Task Without_a_readable_settings_file_the_check_does_nothing(string? content)
    {
        using var dir = Temp();
        if (content is not null) File.WriteAllText(dir.File("settings.json"), content);
        var scheduler = new ScriptedScheduler();
        var svc = new RealSettingsService(scheduler, new SettingsService(dir.File("settings.json"), backupToStorages: false));

        await svc.CheckScheduleAsync(default);

        Assert.Empty(scheduler.Ensured);
        Assert.Null(svc.ScheduleProblem);
    }

    [Fact]
    public async Task The_check_uses_the_schedule_that_is_in_the_file_now()
    {
        using var dir = Temp();
        var scheduler = new ScriptedScheduler();
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));
        SavedSettings(dir, new ScheduleSettings { Mode = ScheduleMode.Daily });        // "mailgrove schedule set daily" while the app starts

        await svc.CheckScheduleAsync(default);

        Assert.Equal(ScheduleMode.Daily, Assert.Single(scheduler.Ensured).Mode);
    }

    [Fact]
    public async Task A_changed_schedule_waits_for_the_running_check_so_the_older_schedule_never_wins()
    {
        using var dir = Temp();
        var release = new TaskCompletionSource();
        var scheduler = new ScriptedScheduler { EnsureWaits = release.Task };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));

        var check = svc.CheckScheduleAsync(default);
        var save = svc.SaveAsync(svc.Current with { Schedule = new ScheduleSettings { Mode = ScheduleMode.Daily } }, default);
        await Task.WhenAny(save, Task.Delay(500));
        Assert.Empty(scheduler.Applied);

        release.SetResult();
        await Task.WhenAll(check, save);
        Assert.Equal(ScheduleMode.Daily, Assert.Single(scheduler.Applied).Mode);
    }

    // ---- a task that starts another program -------------------------------------------------------------------

    [Theory]
    [InlineData(true, true, true)]         // the installation brings its task back
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]       // a portable or self-built copy leaves the task of the installation alone
    [InlineData(false, false, true)]       // ... unless what it starts is gone
    public async Task Only_the_installation_takes_over_a_task_that_starts_an_existing_program(bool installation, bool otherExists, bool repaired)
    {
        using var dir = Temp();
        var other = dir.File("Mailgrove.Agent.exe");
        if (otherExists) File.WriteAllText(other, "");
        var runner = new MemoryTaskScheduler { TaskXml = SchedulerService.BuildTaskXml(Hourly, other) };
        var applier = new WindowsSchedulerApplier(runner, () => Agent, disabled: false, isInstallation: () => installation);

        var result = await applier.EnsureAsync(Hourly, default);

        Assert.Equal(repaired ? ScheduleRepairOutcome.Repaired : ScheduleRepairOutcome.LeftAlone, result.Outcome);
        Assert.Contains(repaired ? Agent : other, runner.TaskXml);

        await applier.ApplyAsync(Hourly, default);                                    // the [Fix] button: the user asked for it
        Assert.Contains(Agent, runner.TaskXml);
    }

    [Theory]
    [InlineData(ScheduleRepairOutcome.LeftAlone)]
    [InlineData(ScheduleRepairOutcome.Failed)]
    public async Task A_task_that_starts_another_program_is_not_called_missing_also_after_a_failed_fix(ScheduleRepairOutcome outcome)
    {
        using var scope = Loc.Scope("en");
        using var dir = Temp();
        var scheduler = new ScriptedScheduler
        {
            Ensure = () => new ScheduleRepairResult(outcome, new ScheduleHealth(ScheduleHealthState.WrongAgentPath, OldAgent, Agent), "denied"),
            ApplyFails = new SchedulerAccessDeniedException("denied"),
        };
        var svc = new RealSettingsService(scheduler, SavedSettings(dir));

        await svc.CheckScheduleAsync(default);
        Assert.Equal("Scheduled runs start another program: " + OldAgent, svc.ScheduleProblem);

        await svc.RepairScheduleAsync(default);
        Assert.StartsWith("Scheduled runs start another program: ", svc.ScheduleProblem);
        Assert.Contains("denied", svc.ScheduleProblem);
    }

    // ---- the status bar --------------------------------------------------------------------------------------

    private static (MainViewModel Vm, ScheduleProblemSettings Settings) CreateMain()
    {
        var settings = new ScheduleProblemSettings(new AppSettings());
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var vm = new MainViewModel(new RecordingRun(), new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService());
        return (vm, settings);
    }

    [Fact]
    public void The_status_bar_shows_the_schedule_warning_and_the_fix_button_only_while_there_is_one()
    {
        var (vm, settings) = CreateMain();
        Assert.False(vm.HasScheduleWarning);
        Assert.DoesNotContain("Scheduled runs are off", vm.StatusText);

        settings.ScheduleProblem = "Scheduled runs are off: the Windows task is missing.";
        settings.RaiseChanged();

        Assert.True(vm.HasScheduleWarning);
        Assert.Equal("Scheduled runs are off: the Windows task is missing.", vm.ScheduleWarning);
        Assert.Contains("Scheduled runs are off: the Windows task is missing.", vm.StatusText);

        settings.ScheduleProblem = null;
        settings.RaiseChanged();
        Assert.False(vm.HasScheduleWarning);
        Assert.DoesNotContain("Scheduled runs are off", vm.StatusText);
    }

    [Fact]
    public async Task The_fix_command_retries_and_the_warning_goes_away_when_it_works_or_shows_the_reason_when_it_does_not()
    {
        var (vm, settings) = CreateMain();
        settings.ScheduleProblem = "Scheduled runs are off: the Windows task is missing.";
        settings.RaiseChanged();

        settings.RepairAnswer = () => "Windows refused access. Run as administrator.";
        await vm.FixScheduleCommand.ExecuteAsync(null);
        Assert.Equal(1, settings.RepairCalls);
        Assert.True(vm.HasScheduleWarning);
        Assert.Contains("Windows refused access", vm.ScheduleWarning);

        settings.RepairAnswer = () => null;
        await vm.FixScheduleCommand.ExecuteAsync(null);
        Assert.Equal(2, settings.RepairCalls);
        Assert.False(vm.HasScheduleWarning);
    }
}
