using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountGroupRenameCommand : CliCommand
{
    public override string Path => "account group rename";
    public override string PositionalHint => "<group-id> <name>";
    public override int MinPositionals => 2;
    public override int MaxPositionals => 2;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.RenameGroup(ctx.Settings, ctx.Positional(0), ctx.Positional(1));
        return Task.FromResult(ctx.Apply(change, new { group = new { id = ctx.Positional(0), name = ctx.Positional(1) } },
            o => o.WriteLine(Loc.Format("Cli2.GroupRenamed", ctx.Positional(1)))));
    }
}
