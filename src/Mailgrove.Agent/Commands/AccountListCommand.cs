using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountListCommand : CliCommand
{
    public override string Path => "account list";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var credentials = ctx.Credentials;
        var accounts = ctx.Settings.Accounts.Select(a => CliViews.Account(ctx.Settings, a, credentials)).ToList();
        return Task.FromResult(ctx.Emit(new { accounts }, o =>
        {
            if (accounts.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoAccounts")); return; }
            foreach (var a in accounts)
                o.WriteLine($"{a.Id}  {a.DisplayName}  [{a.Kind}]  {(a.Enabled ? Loc.Get("Cli2.Enabled") : Loc.Get("Cli2.Disabled"))}" +
                            (a.Group is null ? "" : $"  ({a.Group})"));
        }));
    }
}
