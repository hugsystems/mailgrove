using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Checks the current settings, or a file ("config validate file.json").</summary>
public sealed class ConfigValidateCommand : CliCommand
{
    public override string Path => "config validate";
    public override string PositionalHint => "[<file>]";
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var settings = ctx.Settings;
        if (ctx.Invocation.Positionals.Count == 1)
        {
            if (!File.Exists(ctx.Positional(0))) return Task.FromResult(ctx.Fail("not-found", Loc.Format("Cli2.FileNotFound", ctx.Positional(0))));
            settings = ConfigurationFile.Parse(File.ReadAllText(ctx.Positional(0)));
        }
        var problems = ConfigurationValidator.Validate(settings);
        return Task.FromResult(ctx.Emit(new { valid = problems.Count == 0, problems }, o =>
        {
            if (problems.Count == 0) o.WriteLine(Loc.Get("Cli2.ConfigValid"));
            else foreach (var p in problems) ctx.Err.WriteLine(Loc.Format("Cli.Problem", p));
        }, problems.Count == 0 ? ExitCodes.Ok : ExitCodes.Error));
    }
}
