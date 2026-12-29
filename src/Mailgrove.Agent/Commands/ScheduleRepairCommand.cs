using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// "schedule repair": when the schedule is on but the Windows task is missing or starts another agent, it is created again (the same repair the
/// app does at its start and with its [Fix] button). A schedule that is off needs no task; a healthy task is not touched.
/// </summary>
public sealed class ScheduleRepairCommand : CliCommand
{
    public override string Path => "schedule repair";

    public override async Task<int> RunAsync(CliContext ctx)
    {
        // Without a file the settings are only the defaults (hourly), not a schedule the user chose. (A damaged file never gets this far.)
        if (!File.Exists(ctx.SettingsFile.FilePath)) return ctx.Fail("settings-missing", Loc.Get("Cli2.RepairNoSettings"));
        var schedule = ctx.Settings.Schedule;
        var result = await ctx.Platform.RepairScheduleAsync(schedule, ctx.Ct);
        if (result.Outcome == ScheduleRepairOutcome.Failed)
        {
            // An access-denied error already says what to do; any other error gets the hint added.
            var message = result.AccessDenied ? result.Error ?? "" : Loc.Format("Cli2.ScheduleRepairFailed", result.Error ?? "");
            return ctx.Fail("scheduleRepairFailed", message);
        }

        var repaired = result.Outcome == ScheduleRepairOutcome.Repaired;
        return ctx.Emit(new
        {
            schedule = new
            {
                mode = schedule.Mode.ToString().ToLowerInvariant(),
                active = schedule.IsActive,
                task = result.Before.State,     // what it was before the repair
                repaired,
            },
        }, o => o.WriteLine(repaired ? Loc.Get("Cli2.RepairDone") : result.Before.State switch
        {
            ScheduleHealthState.NotScheduled => Loc.Get("Cli2.RepairOff"),
            ScheduleHealthState.Unknown => Loc.Get("Cli2.RepairUnknown"),
            _ => Loc.Get("Cli2.RepairOk"),
        }));
    }
}
