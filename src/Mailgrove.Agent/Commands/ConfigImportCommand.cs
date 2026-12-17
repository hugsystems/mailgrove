using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// Replaces the settings with the content of a settings file (same schema as settings.json, without secrets). Needs --yes: it overwrites the
/// current configuration. The local data folder is never taken from the file. Passwords are set afterwards with "credential set".
/// </summary>
public sealed class ConfigImportCommand : CliCommand
{
    public override string Path => "config import";
    public override string PositionalHint => "<file>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var file = System.IO.Path.GetFullPath(ctx.Positional(0));
        if (!File.Exists(file)) return Task.FromResult(ctx.Fail("not-found", Loc.Format("Cli2.FileNotFound", file)));
        var imported = ConfigurationFile.Parse(File.ReadAllText(file)) with { LocalDataDir = ctx.Settings.LocalDataDir };
        var problems = ConfigurationValidator.Validate(imported);
        if (problems.Count > 0) return Task.FromResult(ctx.Fail(ConfigurationCodes.Invalid, string.Join(" ", problems)));
        var missing = CredentialService.UsedTargets(imported).Where(t => ctx.Credentials.Read(t.Target) is null).Select(t => t.Target).Distinct().ToList();
        var warnings = missing.Select(t => Loc.Format("Cli2.CredentialStillMissing", t)).ToList();
        var change = new ConfigurationChange(imported, warnings, Destructive: true, Loc.Get("Cli2.ImportOverwrites"));
        return Task.FromResult(ctx.Apply(change, new { imported = true, accounts = imported.Accounts.Count, storages = imported.Storages.Count, missingCredentials = missing },
            o => o.WriteLine(Loc.Format("Cli2.ConfigImported", imported.Accounts.Count, imported.Storages.Count))));
    }
}
