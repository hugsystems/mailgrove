using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class StorageSetCommand : CliCommand
{
    public override string Path => "storage set";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("name", "text"), new("path", "folder"), new("required"), new("optional"), new("enable"), new("disable"),
        new("host", "name"), new("port", "number"), new("ssl"), new("no-ssl"), new("user", "login"), new("base-folder", "folder"),
    ];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (ctx.Flag("required") && ctx.Flag("optional")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.RequiredOptional")));
        if (ctx.Flag("enable") && ctx.Flag("disable")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.EnableDisable")));
        if (ctx.Flag("ssl") && ctx.Flag("no-ssl")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.SslConflict")));
        if (!AccountAddImapCommand.TryInt(ctx.Opt("port"), 0, out var port)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.NumberExpected", "--port")));
        var edit = new StorageEdit(ctx.Opt("name"), ctx.Opt("path"), ctx.Flag("required") ? true : ctx.Flag("optional") ? false : null,
            ctx.Flag("enable") ? true : ctx.Flag("disable") ? false : null, ctx.Opt("host"), ctx.Opt("port") is null ? null : port,
            ctx.Flag("ssl") ? true : ctx.Flag("no-ssl") ? false : null, ctx.Opt("user"), ctx.Opt("base-folder"));
        var change = ConfigurationEdits.SetStorage(ctx.Settings, ctx.Positional(0), edit);
        var target = ConfigurationEdits.FindStorage(change.Settings, ctx.Positional(0));
        return Task.FromResult(ctx.Apply(change, new { storage = CliViews.Storage(target, null) }, o => o.WriteLine(Loc.Format("Cli2.StorageChanged", target.Id))));
    }
}
