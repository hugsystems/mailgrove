using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Agent.Commands;

/// <summary>What each storage location holds and lacks (reads the pack list only; never opens a pack).</summary>
public sealed class StorageStatusCommand : CliCommand
{
    public override string Path => "storage status";

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var states = await StatusCliCommand.CopyStatesAsync(ctx);
        return ctx.Emit(new { storages = states.Select(StatusCliCommand.CopyView).ToList() }, o =>
        {
            if (states.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoStorages")); return; }
            foreach (var s in states) o.WriteLine(AgentProgram.CopyStateText(s));
        });
    }
}
