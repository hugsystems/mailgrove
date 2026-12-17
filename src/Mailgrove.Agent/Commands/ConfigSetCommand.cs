using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Sets one plain value ("schedule.mode daily"). Accounts, storage locations and retention have their own commands with their own safety rules.</summary>
public sealed class ConfigSetCommand : CliCommand
{
    public override string Path => "config set";
    public override string PositionalHint => "<key> <value>";
    public override int MinPositionals => 2;
    public override int MaxPositionals => 2;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationFile.Set(ctx.Settings, ctx.Positional(0), ctx.Positional(1));
        var value = ConfigurationFile.Get(change.Settings, ctx.Positional(0));
        return Task.FromResult(ctx.Apply(change, new { key = ctx.Positional(0), value }, o => o.WriteLine(Loc.Format("Cli2.ConfigSet", ctx.Positional(0)))));
    }
}
