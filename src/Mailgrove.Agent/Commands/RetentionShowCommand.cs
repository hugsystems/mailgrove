using Mailgrove.Contracts;
using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class RetentionShowCommand : CliCommand
{
    public override string Path => "retention show";
    public override string PositionalHint => "[<account-id>]";
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var accounts = ctx.Invocation.Positionals.Count == 1
            ? [ConfigurationEdits.FindAccount(ctx.Settings, ctx.Positional(0))]
            : ctx.Settings.Accounts.ToList();
        var items = accounts.Select(a => new { id = a.Id, name = a.DisplayName, retention = CliViews.Retention(a) }).ToList();
        var pause = ConfigurationRetention.DeletePausedReason(ctx.Settings);
        return Task.FromResult(ctx.Emit(new { accounts = items, deletePaused = pause is not null, deletePausedReason = pause, requiredCopies = ctx.Settings.RequiredStorages().Count }, o =>
        {
            foreach (var i in items)
            {
                var r = i.retention;
                o.WriteLine($"{i.id}: " + Loc.Format("Cli2.RetentionLine", r.ArchiveOlderThanDays, CliViews.YesNo(r.DeleteFromSource), r.DeleteOlderThanDays, CliViews.YesNo(r.PermanentDelete)));
            }
            if (pause is not null) o.WriteLine(pause);
        }));
    }
}
