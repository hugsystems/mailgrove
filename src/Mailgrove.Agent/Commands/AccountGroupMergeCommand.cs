using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountGroupMergeCommand : CliCommand
{
    public override string Path => "account group merge";
    public override string PositionalHint => "<id> <id>...";
    public override int MinPositionals => 2;
    public override int MaxPositionals => 50;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("name", "text")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.MergeAccounts(ctx.Settings, ctx.Invocation.Positionals, ctx.Opt("name"));
        var first = ConfigurationEdits.FindAccount(change.Settings, ctx.Positional(0));
        var group = AccountGroups.GroupNameOf(change.Settings, first);
        return Task.FromResult(ctx.Apply(change, new { group = new { id = first.AccountGroupId, name = group }, members = ctx.Invocation.Positionals },
            o => o.WriteLine(Loc.Format("Cli2.GroupMerged", group))));
    }
}
