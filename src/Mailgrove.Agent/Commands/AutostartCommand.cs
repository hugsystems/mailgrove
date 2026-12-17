using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>"autostart on" / "autostart off": start the app with Windows (hidden in the notification area).</summary>
public sealed class AutostartCommand(bool on) : CliCommand
{
    public override string Path => on ? "autostart on" : "autostart off";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.SetAutostart(ctx.Settings, on);
        var exit = ctx.Apply(change, new { autostart = on }, o => o.WriteLine(Loc.Get(on ? "Cli2.AutostartOn" : "Cli2.AutostartOff")));
        if (exit == 0 && ctx.Platform.ApplyAutostart(on) is { } note) ctx.Warn(note);
        return Task.FromResult(exit);
    }
}
