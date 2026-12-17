using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Asks a running agent (run, sync, index rebuild) to stop, the way the app's Cancel button does: it writes cancel.request.</summary>
public sealed class CancelCommand : CliCommand
{
    public override string Path => "cancel";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var running = new RunStatusStore(ctx.Settings.LocalDataDir).Read() is { State: RunState.Running };
        CancelRequest.Request(ctx.Settings.LocalDataDir);
        return Task.FromResult(ctx.Emit(new { requested = true, running }, o => o.WriteLine(Loc.Get(running ? "Cli2.CancelRequested" : "Cli2.CancelNothingRunning"))));
    }
}
