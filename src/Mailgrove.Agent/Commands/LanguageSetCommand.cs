using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class LanguageSetCommand : CliCommand
{
    public override string Path => "language set";
    public override string PositionalHint => "<system|en|de>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var change = ConfigurationEdits.SetLanguage(ctx.Settings, ctx.Positional(0));
        var language = change.Settings.Ui.Language;
        return Task.FromResult(ctx.Apply(change, new { language }, o => o.WriteLine(Loc.Format("Cli2.LanguageSet", language))));
    }
}
