using Mailgrove.Store;
using Mailgrove.Engine;
using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Copies the archive files a location lacks from a location that has them (formerly "sync"). Resumable.</summary>
public sealed class StorageRefillCommand : CliCommand
{
    public override string Path => "storage refill";
    public override string PositionalHint => "[<id>]";
    public override int MaxPositionals => 1;
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var cmd = ctx.Invocation.ToParsed("sync");
        if (ctx.Invocation.Positionals.Count == 1)
            cmd = cmd with { Positional = null, Options = new Dictionary<string, string?>(cmd.Options, StringComparer.OrdinalIgnoreCase) { ["storage"] = ctx.Positional(0) } };
        return Run(ctx, cmd);
    }

    internal static async Task<int> Run(CliContext ctx, ParsedCommand cmd)
    {
        if (!ctx.Json) return await AgentProgram.SyncMain(cmd, ctx.Settings, ctx.Root, ctx.Log, ctx.Ct);
        if (AgentProgram.SyncArgumentError(cmd, ctx.Settings) is { } problem) return ctx.Fail("not-found", problem);
        await using var store = ctx.Root.CreateStore(ctx.Settings);
        SyncReport? report = null;
        using var text = new StringWriter();
        var exit = await AgentProgram.SyncCommand(cmd, ctx.Settings, store as IReplicaStore, ctx.Log, ctx.Ct, text, new StringWriter(), onReport: r => report = r);
        var targets = report?.Targets.Select(t => new
        {
            id = t.Target.Id, name = t.Target.DisplayName, packsMissing = t.PacksMissing, packsCopied = t.PacksCopied, bytesMissing = t.BytesMissing,
            bytesCopied = t.BytesCopied, messagesMissing = t.MessagesMissing, messagesCopied = t.MessagesCopied, cancelled = t.Cancelled,
            error = t.Error, failed = t.Failed, planned = t.Planned,
        }).ToList();
        return ctx.Emit(new { ok = exit == 0, dryRun = cmd.Flag("dry-run"), exitCode = exit, targets }, _ => { }, exit);
    }
}

/// <summary>The old flat name "sync", unchanged for scripts.</summary>
public sealed class LegacySyncCommand : CliCommand
{
    public override string Path => "sync";
    public override bool Hidden => true;
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("storage", "id"), new("dry-run")];
    public override Task<int> RunAsync(CliContext ctx) => StorageRefillCommand.Run(ctx, ctx.Invocation.ToParsed("sync"));
}
