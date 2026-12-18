using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountShowCommand : CliCommand
{
    public override string Path => "account show";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var account = ConfigurationEdits.FindAccount(ctx.Settings, ctx.Positional(0));
        var view = CliViews.Account(ctx.Settings, account, ctx.Credentials);
        return Task.FromResult(ctx.Emit(new { account = view }, o =>
        {
            o.WriteLine($"{view.Id}: {view.DisplayName} [{view.Kind}]");
            o.WriteLine("  " + Loc.Format("Cli2.AccountEnabled", CliViews.YesNo(view.Enabled)));
            if (view.Host is not null) o.WriteLine("  " + Loc.Format("Cli2.AccountServer", view.Host, view.Port, CliViews.YesNo(view.Ssl == true)));
            if (view.PstFile is not null) o.WriteLine("  " + Loc.Format("Cli2.AccountPst", view.PstFile, CliViews.YesNo(view.OneTimeImport)));
            if (view.CredentialTarget is not null) o.WriteLine("  " + Loc.Format("Cli2.AccountCredential", view.CredentialTarget, view.CredentialStored is { } s ? CliViews.YesNo(s) : Loc.Get("Cli.Unknown")));
            o.WriteLine("  " + Loc.Format("Cli2.AccountTrash", CliViews.YesNo(view.IncludeTrash)));
            var r = view.Retention;
            o.WriteLine("  " + Loc.Format("Cli2.RetentionLine", r.ArchiveOlderThanDays, CliViews.YesNo(r.DeleteFromSource), r.DeleteOlderThanDays, CliViews.YesNo(r.PermanentDelete)));
        }));
    }
}
