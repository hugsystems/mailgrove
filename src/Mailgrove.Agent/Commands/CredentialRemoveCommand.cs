using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class CredentialRemoveCommand : CliCommand
{
    public override string Path => "credential remove";
    public override string PositionalHint => "<account-id|storage-id|target>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var target = CredentialSetCommand.ResolveTarget(ctx.Settings, ctx.Positional(0));
        if (ctx.RequireConfirmation(Loc.Format("Cli2.CredentialRemoveReason", target)) is { } refused) return Task.FromResult(refused);
        new CredentialService(ctx.Credentials).Remove(target);
        return Task.FromResult(ctx.Emit(new { target, removed = true }, o => o.WriteLine(Loc.Format("Cli2.CredentialRemoved", target))));
    }
}
