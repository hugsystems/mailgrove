using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>The global hotkey of the quick search ("Win+Shift+F"). The running app picks it up at its next start.</summary>
public sealed class HotkeySetCommand : CliCommand
{
    public override string Path => "hotkey set";
    public override string PositionalHint => "<keys>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.SetHotkey(ctx.Settings, ctx.Positional(0));
        var keys = change.Settings.Integration.QuickSearchHotkey;
        return Task.FromResult(ctx.Apply(change, new { hotkey = keys }, o => o.WriteLine(Loc.Format("Cli2.HotkeySet", keys))));
    }
}
