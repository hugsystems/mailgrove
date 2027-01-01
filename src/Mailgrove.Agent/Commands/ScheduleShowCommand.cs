using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class ScheduleShowCommand : CliCommand
{
    public override string Path => "schedule show";

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var s = ctx.Settings.Schedule;
        // Computed from the settings: without the task nothing starts at that time.
        var missing = s.IsActive && File.Exists(ctx.SettingsFile.FilePath) && (await ctx.Platform.CheckScheduleAsync(s, ctx.Ct)).State == ScheduleHealthState.TaskMissing;
        var next = s.IsActive && !missing ? SchedulerService.ComputeNextRun(TimeProvider.System, s) : null;
        return ctx.Emit(new
        {
            schedule = new
            {
                mode = s.Mode.ToString().ToLowerInvariant(), active = s.IsActive, dailyAt = s.DailyAt.ToString("HH:mm"), runAtLogon = s.RunAtLogon,
                runOnIdle = s.RunOnIdle, catchUpMissedRuns = s.CatchUpMissedRuns, nextRunAt = next,
            },
        }, o =>
        {
            o.WriteLine(Loc.Format("Cli2.ScheduleMode", s.Mode.ToString().ToLowerInvariant()) + (s.Mode == ScheduleMode.Daily ? " " + s.DailyAt.ToString("HH:mm") : ""));
            if (next is not null) o.WriteLine(Loc.Format("Cli.NextRun", next.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
            if (missing) o.WriteLine(Loc.Get("Cli2.TaskMissing"));
        });
    }
}
