using Mailgrove.Agent.Cli;

namespace Mailgrove.Agent.Commands;

/// <summary>Writes an archived message (.msg or .eml, unchanged) to a file. Always prints one JSON object with the path and format (the Outlook add-in reads it).</summary>
public sealed class ExtractCliCommand : CliCommand
{
    public override string Path => "extract";
    public override string PositionalHint => "<sha256>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("out", "file")];

    public override Task<int> RunAsync(CliContext ctx) =>
        JsonCommands.ExtractAsync(ctx.Invocation.ToParsed("extract"), () => ctx.Root.CreateStore(ctx.Settings), () => ctx.Root.AnyStorageReachable(ctx.Settings), ctx.Out, ctx.Ct);
}
