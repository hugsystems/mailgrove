using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// Asks a running agent (run, sync, index rebuild) to stop, the way the app's Cancel button does: it writes cancel.request. An import from the
/// queue listens to it, too, and is paused: it stops now, and the text says how to go on with it or take it out of the queue.
/// </summary>
public sealed class CancelCommand : CliCommand
{
    public override string Path => "cancel";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var dir = ctx.Settings.LocalDataDir;
        var status = new RunStatusStore(dir).Read();
        var running = status is { State: RunState.Running };
        // The import of the queue is what runs, unless the status names something else (an archive run that the import waits for).
        var import = running && ImportWorkerLock.IsHeld(dir) && new ImportQueueStore(dir).TryRead(out var queue) && queue.Running is { } r
                     && (status!.CurrentAccountId is null || status.CurrentAccountId.Equals(r.ImportId, StringComparison.OrdinalIgnoreCase)) ? r : null;
        CancelRequest.Request(dir);
        return Task.FromResult(ctx.Emit(new { requested = true, running, import = import?.ImportId }, o => o.WriteLine(
            import is not null ? Loc.Format("Cli2.CancelImport", import.DisplayName, import.ImportId) : Loc.Get(running ? "Cli2.CancelRequested" : "Cli2.CancelNothingRunning"))));
    }
}
