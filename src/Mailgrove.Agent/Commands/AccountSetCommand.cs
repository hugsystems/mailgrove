using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountSetCommand : CliCommand
{
    public override string Path => "account set";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("name", "text"), new("enable"), new("disable"), new("host", "name"), new("port", "number"), new("ssl"), new("no-ssl"),
        new("email", "address"), new("exclude-folder", "path", Repeatable: true), new("clear-excluded"), new("include-trash"), new("no-trash"),
    ];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (ctx.Flag("enable") && ctx.Flag("disable")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.EnableDisable")));
        if (ctx.Flag("include-trash") && ctx.Flag("no-trash")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.TrashConflict")));
        if (ctx.Flag("ssl") && ctx.Flag("no-ssl")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.SslConflict")));
        if (!AccountAddImapCommand.TryInt(ctx.Opt("port"), 0, out var port)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.NumberExpected", "--port")));
        var excluded = ctx.Flag("clear-excluded") ? [] : ctx.Invocation.GetAll("exclude-folder").Count > 0 ? ctx.Invocation.GetAll("exclude-folder") : null;
        var edit = new AccountEdit(ctx.Opt("name"), ctx.Flag("enable") ? true : ctx.Flag("disable") ? false : null, ctx.Opt("host"),
            ctx.Opt("port") is null ? null : port, ctx.Flag("ssl") ? true : ctx.Flag("no-ssl") ? false : null, ctx.Opt("email"), excluded?.ToList(),
            ctx.Flag("include-trash") ? true : ctx.Flag("no-trash") ? false : null);
        var change = ConfigurationEdits.SetAccount(ctx.Settings, ctx.Positional(0), edit);
        var account = ConfigurationEdits.FindAccount(change.Settings, ctx.Positional(0));
        return Task.FromResult(ctx.Apply(change, new { account = CliViews.Account(change.Settings, account, null) },
            o => o.WriteLine(Loc.Format("Cli2.AccountChanged", account.Id))));
    }
}
