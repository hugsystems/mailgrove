using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Removes a location from the settings. The files on it stay; it just no longer holds a current copy. Needs --yes.</summary>
public sealed class StorageRemoveCommand : CliCommand
{
    public override string Path => "storage remove";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("remove-credential"), new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var target = ConfigurationEdits.FindStorage(ctx.Settings, ctx.Positional(0));
        var change = ConfigurationEdits.RemoveStorage(ctx.Settings, target.Id);
        var credential = ctx.Flag("remove-credential") ? target.CredentialTarget : null;
        var exit = ctx.Apply(change, new { removed = target.Id, credentialRemoved = credential is not null }, o => o.WriteLine(Loc.Format("Cli2.StorageRemoved", target.Id)));
        if (exit == 0 && !ctx.Flag("dry-run") && !string.IsNullOrWhiteSpace(credential)) new CredentialService(ctx.Credentials).Remove(credential);
        return Task.FromResult(exit);
    }
}
