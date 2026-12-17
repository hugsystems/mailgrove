using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>"hourly", "daily --at HH:mm" or "manual". Also creates, changes or removes the Windows task, like the app does when it saves.</summary>
public sealed class ScheduleSetCommand : CliCommand
{
    public override string Path => "schedule set";
    public override string PositionalHint => "<hourly|daily|manual>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 2;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("at", "HH:mm"), new("dry-run")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        // "daily 03:30" as two words works as well as "daily --at 03:30".
        var at = ctx.Opt("at") ?? (ctx.Invocation.Positionals.Count > 1 ? ctx.Positional(1) : null);
        var change = ConfigurationEdits.SetSchedule(ctx.Settings, ctx.Positional(0), at);
        string? note = null;
        var exit = ctx.Apply(change, new { schedule = new { mode = change.Settings.Schedule.Mode.ToString().ToLowerInvariant(), dailyAt = change.Settings.Schedule.DailyAt.ToString("HH:mm") } },
            o => o.WriteLine(Loc.Format("Cli2.ScheduleSet", change.Settings.Schedule.Mode.ToString().ToLowerInvariant())));
        if (exit == 0 && !ctx.Flag("dry-run")) note = await ctx.Platform.ApplyScheduleAsync(change.Settings.Schedule, ctx.Ct);
        if (note is not null) ctx.Warn(note);
        return exit;
    }
}
