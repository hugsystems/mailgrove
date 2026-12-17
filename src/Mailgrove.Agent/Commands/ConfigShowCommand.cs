using Mailgrove.Agent.Cli;
using Mailgrove.Composition;

namespace Mailgrove.Agent.Commands;

public sealed class ConfigShowCommand : CliCommand
{
    public override string Path => "config show";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var node = ConfigurationFile.ToNode(ctx.Settings);
        return Task.FromResult(ctx.Emit(new { settings = node, path = ctx.SettingsFile.FilePath }, o => o.WriteLine(node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = CliContext.JsonOptions.Encoder }))));
    }
}
