using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class IndexStatusCommand : CliCommand
{
    public override string Path => "index status";

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var path = RealBackend.IndexPath(ctx.Settings.LocalDataDir);
        if (!File.Exists(path)) return ctx.Emit(new { exists = false, path, sizeBytes = 0L, messages = 0L, accounts = 0 }, o => o.WriteLine(Loc.Get("Cli.IndexMissing")));
        using var index = ctx.Root.CreateIndex(ctx.Settings);
        var tree = await index.GetFolderTreeAsync(ctx.Ct);
        var size = new FileInfo(path).Length;
        var messages = tree.Sum(n => (long)n.MessageCount);
        return ctx.Emit(new { exists = true, path, sizeBytes = size, messages, accounts = tree.Count }, o => o.WriteLine(Loc.Format("Cli2.IndexStatus", messages, tree.Count, AgentProgram.ByteText(size))));
    }
}
