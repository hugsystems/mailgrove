using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Logs in with the stored password (IMAP). The password is used once and never printed.</summary>
public sealed class CredentialTestCommand : CliCommand
{
    public override string Path => "credential test";
    public override string PositionalHint => "<account-id|storage-id|target>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var target = CredentialSetCommand.ResolveTarget(ctx.Settings, ctx.Positional(0));
        var r = await new CredentialService(ctx.Credentials).TestAsync(ctx.Settings, target, ctx.Ct);
        return ctx.Emit(new { target, ok = r.Ok, message = r.Message }, o => (r.Ok ? o : ctx.Err).WriteLine((r.Ok ? "✓ " : "✗ ") + r.Message), r.Ok ? ExitCodes.Ok : ExitCodes.Error);
    }
}
