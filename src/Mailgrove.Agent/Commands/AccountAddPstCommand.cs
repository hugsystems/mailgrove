using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountAddPstCommand : CliCommand
{
    public override string Path => "account add pst";
    public override string PositionalHint => "<file>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("once"), new("name", "text"), new("id", "slug")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.AddPstAccount(ctx.Settings, ctx.Positional(0), ctx.Opt("id"), ctx.Opt("name"), ctx.Flag("once"));
        var account = change.Settings.Accounts[^1];
        return Task.FromResult(ctx.Apply(change, new { account = CliViews.Account(change.Settings, account, null) },
            o => o.WriteLine(Loc.Format(account.OneTimeImport ? "Cli2.PstAddedOnce" : "Cli2.AccountAdded", account.Id))));
    }
}
