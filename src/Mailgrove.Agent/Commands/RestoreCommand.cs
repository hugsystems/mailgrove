using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// Restore after losing the PC: picks up an archive folder (local or share), rebuilds settings and index, pauses deleting. The same
/// <see cref="RestoreService"/> as the app's restore assistant. --dry-run shows the plan and writes nothing. A PC that already has accounts needs --yes
/// (the old settings.json stays as settings.json.bak). Passwords are set afterwards with "credential set".
/// </summary>
public sealed class RestoreCommand : CliCommand
{
    public override string Path => "restore";
    public override string PositionalHint => "<path>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("dry-run")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var dry = ctx.Flag("dry-run");
        var replace = false;
        if (!dry && ctx.Settings.Accounts.Count > 0)
        {
            if (ctx.RequireConfirmation(Loc.Get("Cli2.RestoreReplaces")) is { } refused) return refused;
            replace = true;
        }
        var service = RestoreServiceFactory.CreateForFile(ctx.Settings, ctx.Opt("settings"), ctx.Credentials, ctx.Log);
        var progress = new InlineProgress<RestoreProgress>(p => { if (!ctx.Json) ctx.Err.WriteLine($"{p.Phase}: {p.Processed}"); });
        var result = await service.RestoreAsync(ctx.Positional(0), new RestoreOptions { DryRun = dry, ReplaceExisting = replace }, progress, ctx.Ct);

        var data = new
        {
            outcome = result.Outcome.ToString().ToLowerInvariant(), ok = result.Ok, message = result.Message, deletePaused = result.DeletePaused,
            indexedMessages = result.IndexedMessages, located = result.Located, tombstoned = result.Tombstoned, errors = result.ProblemList.Take(100).ToList(),
            plan = result.Plan is null ? null : new
            {
                fromBackup = result.Plan.FromBackup,
                accounts = result.Plan.Accounts.Select(a => new { id = a.Account.Id, name = a.Account.DisplayName, kind = CliViews.KindName(a.Account.Kind), fromBackup = a.FromBackup, needsServerData = a.NeedsServerData, needsPassword = a.NeedsPassword }).ToList(),
                storages = result.Plan.Storages.Select(s => new { id = s.Target.Id, name = s.Target.DisplayName, state = s.State.ToString().ToLowerInvariant(), message = s.Message }).ToList(),
                passwordsNeeded = result.Plan.PasswordsNeeded,
            },
        };
        var exit = result.Outcome switch
        {
            RestoreOutcome.Restored or RestoreOutcome.DryRun => ExitCodes.Ok,
            RestoreOutcome.RestoredWithProblems => ExitCodes.Partial,
            RestoreOutcome.Cancelled => ExitCodes.Cancelled,
            _ => ExitCodes.Error,
        };
        if (!result.Ok && ctx.Json) return ctx.Fail(result.Outcome.ToString().ToLowerInvariant(), result.Message, exit);
        return ctx.Emit(data, o =>
        {
            (result.Ok ? o : ctx.Err).WriteLine(result.Message);
            if (result.Plan is { } plan)
            {
                foreach (var a in plan.Accounts) o.WriteLine($"  {a.Account.Id}  {a.Account.DisplayName}" + (a.NeedsPassword ? "  " + Loc.Get("Cli2.RestoreNeedsPassword") : ""));
                foreach (var s in plan.Storages) o.WriteLine($"  {s.Target.DisplayName}: {s.State}" + (s.Message is null ? "" : " (" + s.Message + ")"));
            }
            if (result.Outcome is RestoreOutcome.Restored or RestoreOutcome.RestoredWithProblems) o.WriteLine(Loc.Get("Cli2.RestoreDeletePaused"));
            foreach (var e in result.ProblemList.Take(20)) ctx.Err.WriteLine(Loc.Format("Cli.Error", e));
        }, exit);
    }
}
