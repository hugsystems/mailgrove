using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Checks that an account can be read: IMAP logs in with the stored password; a PST file must exist; an Outlook store needs classic Outlook (Outlook is not started).</summary>
public sealed class AccountTestCommand : CliCommand
{
    public override string Path => "account test";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var a = ConfigurationEdits.FindAccount(ctx.Settings, ctx.Positional(0));
        bool ok;
        string message;
        switch (a.Kind)
        {
            case SourceKind.Imap:
                if (string.IsNullOrWhiteSpace(a.CredentialTarget)) { ok = false; message = Loc.Get("Storage.Invalid.NoCredentials"); break; }
                var r = await new CredentialService(ctx.Credentials).TestAsync(ctx.Settings, a.CredentialTarget!, ctx.Ct);
                (ok, message) = (r.Ok, r.Message);
                break;
            case SourceKind.PstFile:
                ok = File.Exists(a.PstFilePath ?? "");
                message = ok ? Loc.Format("Cli2.PstFound", a.PstFilePath) : Loc.Format("Cli.PstNotFound", a.PstFilePath);
                break;
            default:
                ok = RealBackend.ClassicOutlookInstalled();
                message = Loc.Get(ok ? "Cli2.OutlookFound" : "Cli2.OutlookMissing");
                break;
        }
        return ctx.Emit(new { id = a.Id, ok, message }, o => (ok ? o : ctx.Err).WriteLine((ok ? "✓ " : "✗ ") + message), ok ? ExitCodes.Ok : ExitCodes.Error);
    }
}
