using Mailgrove.Agent.Cli;
using Mailgrove.Composition;

namespace Mailgrove.Agent.Commands;

public sealed class ConfigGetCommand : CliCommand
{
    public override string Path => "config get";
    public override string PositionalHint => "<key>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var value = ConfigurationFile.Get(ctx.Settings, ctx.Positional(0));
        return Task.FromResult(ctx.Emit(new { key = ctx.Positional(0), value }, o =>
            o.WriteLine(value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) ? text : value?.ToJsonString(CliContext.JsonOptions) ?? "null")));
    }
}
