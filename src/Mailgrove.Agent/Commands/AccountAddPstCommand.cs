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
        // --once is an import entry, not an account (U1): "mailgrove import list" shows it, "import-pst <file>" runs it.
        if (ctx.Flag("once"))
        {
            var imported = ConfigurationEdits.AddImport(ctx.Settings, ctx.Positional(0), null, ctx.Opt("name"));
            var entry = imported.Settings.Imports[^1];
            return Task.FromResult(ctx.Apply(imported, new { import = new { id = entry.Id, name = entry.DisplayName, file = entry.PstFilePath, address = entry.EmailAddress } },
                o => o.WriteLine(Loc.Format("Cli2.PstAddedOnce", entry.Id))));
        }
        var change = ConfigurationEdits.AddPstAccount(ctx.Settings, ctx.Positional(0), ctx.Opt("id"), ctx.Opt("name"), false);
        var account = change.Settings.Accounts[^1];
        return Task.FromResult(ctx.Apply(change, new { account = CliViews.Account(change.Settings, account, null) },
            o => o.WriteLine(Loc.Format("Cli2.AccountAdded", account.Id))));
    }
}
