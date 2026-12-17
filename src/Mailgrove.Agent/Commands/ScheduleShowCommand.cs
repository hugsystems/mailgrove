using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class ScheduleShowCommand : CliCommand
{
    public override string Path => "schedule show";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var s = ctx.Settings.Schedule;
        var next = s.IsActive ? SchedulerService.ComputeNextRun(TimeProvider.System, s) : null;
        return Task.FromResult(ctx.Emit(new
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
        }));
    }
}
