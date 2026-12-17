using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountGroupUnmergeCommand : CliCommand
{
    public override string Path => "account group unmerge";
    public override string PositionalHint => "<account-id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.UnmergeAccount(ctx.Settings, ctx.Positional(0));
        return Task.FromResult(ctx.Apply(change, new { unmerged = ctx.Positional(0) }, o => o.WriteLine(Loc.Format("Cli2.GroupUnmerged", ctx.Positional(0)))));
    }
}
