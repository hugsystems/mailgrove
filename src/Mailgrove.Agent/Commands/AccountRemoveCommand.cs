using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountRemoveCommand : CliCommand
{
    public override string Path => "account remove";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("remove-credential"), new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var account = ConfigurationEdits.FindAccount(ctx.Settings, ctx.Positional(0));
        var change = ConfigurationEdits.RemoveAccount(ctx.Settings, account.Id);
        var target = ctx.Flag("remove-credential") ? account.CredentialTarget : null;
        // The confirmation comes first (Apply asks); the password is removed only after the settings are saved.
        var exit = ctx.Apply(change, new { removed = account.Id, credentialRemoved = target is not null }, o => o.WriteLine(Loc.Format("Cli2.AccountRemoved", account.Id)));
        if (exit == 0 && !ctx.Flag("dry-run") && !string.IsNullOrWhiteSpace(target)) new CredentialService(ctx.Credentials).Remove(target);
        return Task.FromResult(exit);
    }
}
