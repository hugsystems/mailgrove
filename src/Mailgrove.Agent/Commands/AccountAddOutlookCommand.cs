using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountAddOutlookCommand : CliCommand
{
    public override string Path => "account add outlook";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("store-id", "id"), new("store-path", "file"), new("name", "text"), new("id", "slug"), new("email", "address")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (ctx.Opt("name") is not { } name) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--name")));
        var change = ConfigurationEdits.AddOutlookAccount(ctx.Settings, ctx.Opt("store-id"), ctx.Opt("store-path"), name, ctx.Opt("id"), ctx.Opt("email"));
        var account = change.Settings.Accounts[^1];
        return Task.FromResult(ctx.Apply(change, new { account = CliViews.Account(change.Settings, account, null) },
            o => o.WriteLine(Loc.Format("Cli2.AccountAdded", account.Id))));
    }
}
