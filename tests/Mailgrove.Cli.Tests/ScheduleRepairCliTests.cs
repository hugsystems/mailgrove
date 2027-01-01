using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>"schedule repair" and the state of the Windows task in "status" (fake platform: the real Task Scheduler is never touched).</summary>
[Collection("cli")]
public sealed class ScheduleRepairCliTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private void Seed(ScheduleSettings? schedule = null) => _h.Seed(new AppSettings
    {
        LocalDataDir = _h.Dir,
        Storages = [new StorageTarget { Id = "lokal", DisplayName = "lokal", Kind = StorageKind.LocalFolder, Path = Path.Combine(_h.Dir, "lokal"), Required = true }],
        Schedule = schedule ?? new ScheduleSettings(),
    });

    [Fact]
    public async Task Repair_creates_a_missing_task_again_and_says_so_in_json()
    {
        Seed();
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.TaskMissing);

        var r = await _h.RunAsync("schedule", "repair", "--json");

        Assert.Equal(0, r.Exit);
        var schedule = r.Json().GetProperty("schedule");
        Assert.Equal("taskMissing", schedule.GetProperty("task").GetString());
        Assert.True(schedule.GetProperty("repaired").GetBoolean());
        Assert.True(schedule.GetProperty("active").GetBoolean());
        Assert.Equal(1, _h.Platform.RepairCalls);
    }

    [Fact]
    public async Task Repair_with_a_task_that_is_fine_changes_nothing_and_says_so_in_words()
    {
        Seed();

        var r = await _h.RunAsync("schedule", "repair");

        Assert.Equal(0, r.Exit);
        Assert.Contains("in place", r.Out);
        var json = (await _h.RunAsync("schedule", "repair", "--json")).Json().GetProperty("schedule");
        Assert.Equal("ok", json.GetProperty("task").GetString());
        Assert.False(json.GetProperty("repaired").GetBoolean());
    }

    [Fact]
    public async Task Repair_of_a_task_that_starts_another_agent_names_the_state()
    {
        Seed();
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.WrongAgentPath, @"C:\old\Mailgrove.Agent.exe", @"C:\new\Mailgrove.Agent.exe");

        var r = await _h.RunAsync("schedule", "repair");

        Assert.Equal(0, r.Exit);
        Assert.Contains("created again", r.Out);
    }

    [Fact]
    public async Task Repair_with_the_schedule_off_needs_no_task()
    {
        Seed(new ScheduleSettings { Mode = ScheduleMode.Manual });

        var r = await _h.RunAsync("schedule", "repair", "--json");

        Assert.Equal(0, r.Exit);
        var schedule = r.Json().GetProperty("schedule");
        Assert.Equal("notScheduled", schedule.GetProperty("task").GetString());
        Assert.False(schedule.GetProperty("active").GetBoolean());
        Assert.False(schedule.GetProperty("repaired").GetBoolean());
    }

    [Fact]
    public async Task A_refused_repair_exits_with_1_gives_the_reason_and_the_hint()
    {
        Seed();
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.TaskMissing);
        _h.Platform.RepairResult = new ScheduleRepairResult(ScheduleRepairOutcome.Failed, _h.Platform.Health,
            "schtasks /Create failed (exit 1): FEHLER: etwas ging schief", AccessDenied: false);

        var text = await _h.RunAsync("schedule", "repair");
        var json = await _h.RunAsync("schedule", "repair", "--json");

        Assert.Equal(1, text.Exit);
        Assert.Contains("etwas ging schief", text.Err);
        Assert.Contains("First remove the old task in Task Scheduler", text.Err);    // the hint
        Assert.DoesNotContain("administrator", text.Err);
        Assert.Equal(1, json.Exit);
        var error = json.Json().GetProperty("error");
        Assert.Equal("scheduleRepairFailed", error.GetProperty("code").GetString());
        Assert.Contains("etwas ging schief", error.GetProperty("message").GetString());
    }

    /// <summary>The time of the next run is computed from the settings. Without the task there is none.</summary>
    [Theory]
    [InlineData(ScheduleHealthState.Ok, true)]
    [InlineData(ScheduleHealthState.Unknown, true)]
    [InlineData(ScheduleHealthState.TaskMissing, false)]
    public async Task Status_names_a_next_run_only_when_the_task_is_there(ScheduleHealthState state, bool shown)
    {
        Seed();
        new RunStatusStore(_h.Dir).Write(new RunStatus { State = RunState.Succeeded, NextRunAt = new DateTimeOffset(2027, 1, 2, 3, 0, 0, TimeSpan.Zero) });
        _h.Platform.Health = new ScheduleHealth(state);

        var next = (await _h.RunAsync("status", "--json")).Json().GetProperty("run").GetProperty("nextRunAt");
        var planned = (await _h.RunAsync("schedule", "show", "--json")).Json().GetProperty("schedule").GetProperty("nextRunAt");

        Assert.Equal((shown, shown), (next.ValueKind == System.Text.Json.JsonValueKind.String, planned.ValueKind == System.Text.Json.JsonValueKind.String));
        Assert.Equal(shown, (await _h.RunAsync("status")).Out.Contains("2027"));
    }

    [Fact]
    public async Task Without_a_settings_file_repair_creates_no_task_from_the_defaults_and_status_reports_none_missing()
    {
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.TaskMissing);

        var repair = await _h.RunAsync("schedule", "repair", "--json");
        var status = await _h.RunAsync("status", "--json");

        Assert.Equal(1, repair.Exit);
        Assert.Equal("settings-missing", repair.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, _h.Platform.RepairCalls);
        Assert.Equal("notScheduled", status.Json().GetProperty("schedule").GetProperty("task").GetString());
    }

    [Fact]
    public async Task With_a_damaged_settings_file_repair_does_nothing()
    {
        Seed();
        File.WriteAllText(_h.SettingsPath, "{ \"schedule\": ");
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.TaskMissing);

        var repair = await _h.RunAsync("schedule", "repair", "--json");

        Assert.Equal("settings-invalid", repair.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, _h.Platform.RepairCalls);
    }

    [Fact]
    public async Task Status_shows_the_state_of_the_task_in_words_and_in_json()
    {
        Seed();
        _h.Platform.Health = new ScheduleHealth(ScheduleHealthState.TaskMissing);

        var text = await _h.RunAsync("status");
        var json = await _h.RunAsync("status", "--json");

        Assert.Equal(0, text.Exit);
        Assert.Contains("Scheduled runs are off: the Windows task is missing.", text.Out);
        Assert.Contains("mailgrove schedule repair", text.Out);
        var schedule = json.Json().GetProperty("schedule");
        Assert.Equal("taskMissing", schedule.GetProperty("task").GetString());
        Assert.True(schedule.GetProperty("active").GetBoolean());
        Assert.Equal("mailgrove schedule repair", schedule.GetProperty("repairCommand").GetString());
        Assert.Equal(0, _h.Platform.RepairCalls);                                    // status only looks
    }

    [Fact]
    public async Task Status_with_a_good_task_or_a_schedule_that_is_off_has_no_warning()
    {
        Seed();
        var good = await _h.RunAsync("status");
        Assert.DoesNotContain("Scheduled runs are off", good.Out);
        var ok = (await _h.RunAsync("status", "--json")).Json().GetProperty("schedule");
        Assert.Equal("ok", ok.GetProperty("task").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, ok.GetProperty("repairCommand").ValueKind);

        Seed(new ScheduleSettings { Mode = ScheduleMode.Manual });
        var off = (await _h.RunAsync("status", "--json")).Json().GetProperty("schedule");
        Assert.Equal("notScheduled", off.GetProperty("task").GetString());
        Assert.False(off.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task The_command_is_listed_in_the_help()
    {
        var r = await _h.RunAsync("schedule", "help");
        var all = (await _h.RunAsync("help")).All + r.All;
        Assert.Contains("schedule repair", all);
    }
}
