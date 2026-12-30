using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public sealed record ImportWorkerOptions
{
    /// <summary>How often a running import looks at the queue file and the yield request.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How long the worker waits before it asks for the run lock again (an archive run or a blocking import holds it).</summary>
    public TimeSpan LockRetry { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Progress is written to the queue file at most this often (the last value of a run is always written).</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>How long the worker goes on trying when the queue file cannot be read or written (a virus scanner or a backup holds it).</summary>
    public TimeSpan FileGiveUp { get; init; } = TimeSpan.FromMinutes(10);
}

public sealed record ImportWorkerResult(bool AlreadyRunning, int Completed, int Parked);

/// <summary>
/// U6: runs the import queue. One worker per data folder (<see cref="ImportWorkerLock"/>), one import at a time, in the order of the queue.
/// The import itself (<c>runItem</c>) is <see cref="RunCoordinator.RunImportAsync"/>, which takes the run lock, so an import can never run
/// together with an archive run or another import. An archive run that wants the lock asks the import to step aside (<see cref="IImportYield"/>):
/// the import stops where it is, goes back to waiting at its place, and continues when the archive run is over.
/// </summary>
public sealed class ImportQueueWorker(
    ImportQueueStore store,
    IImportYield yield,
    Func<ImportQueueEntry, IProgress<RunProgress>, CancellationToken, Task<CoordinatorResult>> runItem,
    ILog? log = null,
    ImportWorkerOptions? options = null)
{
    private readonly ImportWorkerOptions _o = options ?? new();
    private readonly ILog _log = log ?? NullLog.Instance;

    /// <summary>Why a running import was told to stop: taken out of the queue or paused there, an archive run goes first, or a general cancel request.</summary>
    private enum Stop { None, Removed, Yield, CancelRequest }
    private enum ItemEnd { Completed, Parked, Back }

    public async Task<ImportWorkerResult> RunAsync(CancellationToken ct)
    {
        var worker = ImportWorkerLock.TryAcquire(store.Dir);
        if (worker is null) return new ImportWorkerResult(true, 0, 0);
        int completed = 0, parked = 0;
        try
        {
            while (true)
            {
                await QueueAsync(() => { store.RecoverAfterRestart(); return true; }, ct);
                if (store.TryRead(out var found) && found.DamagedCopy is { } copy) _log.Warn($"The import queue was damaged; the old file is kept as '{copy}'.");
                while (!ct.IsCancellationRequested && await QueueAsync(store.NextRunnable, ct) is { } next)
                {
                    // An archive run asked for the lock: stay out of its way until it has it and is done.
                    if (yield.YieldRequested) { await DelayAsync(_o.Poll, ct); continue; }
                    if (await QueueAsync(() => store.Start(next.ImportId), ct) is not { } entry) continue;
                    switch (await RunOneAsync(entry, ct))
                    {
                        case ItemEnd.Completed: completed++; break;
                        case ItemEnd.Parked: parked++; break;
                    }
                }
                // Release the worker lock, then look once more: a resume that came in right now finds no worker and would start none.
                worker.Dispose();
                worker = null;
                if (ct.IsCancellationRequested || !await QueueAsync(() => store.HasWorkForNewWorker, ct)) break;
                worker = ImportWorkerLock.TryAcquire(store.Dir);
                if (worker is null) break;   // someone else took over
            }
        }
        finally { worker?.Dispose(); }
        return new ImportWorkerResult(false, completed, parked);
    }

    private async Task<ItemEnd> RunOneAsync(ImportQueueEntry entry, CancellationToken ct)
    {
        using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var ended = new CancellationTokenSource();
        var stop = Stop.None;
        var startedUtc = DateTime.UtcNow;
        var progress = new ThrottledProgress(store, entry.ImportId, _o.ProgressInterval);
        var watcher = Task.Run(async () =>
        {
            while (!ended.IsCancellationRequested)
            {
                try
                {
                    var yieldAsked = yield.YieldRequested;
                    // The archive run that waits must be able to tell "still saving" from "hangs".
                    if (yieldAsked && progress.IsSaving) yield.ReportSaving();
                    if (stop == Stop.None)
                    {
                        // A queue file that cannot be read right now says nothing: the next look decides, so no pause and no cancel is lost.
                        if (store.TryRead(out var queue) && (queue.Find(entry.ImportId) is not { } current || current.State == ImportQueueState.Paused)) stop = Stop.Removed;
                        // Only once the import really runs: before that, the run that holds the lock is meant.
                        else if (progress.HasStarted && CancelRequest.TryTake(store.Dir, startedUtc)) stop = Stop.CancelRequest;
                        else if (yieldAsked) stop = Stop.Yield;
                        if (stop != Stop.None) itemCts.Cancel();
                    }
                }
                catch (Exception ex) when (ImportQueueStore.IsBusy(ex)) { /* one of the request files is locked: look again */ }
                try { await Task.Delay(_o.Poll, ended.Token); } catch (OperationCanceledException) { return; }
            }
        });

        CoordinatorResult result;
        try { result = await runItem(entry, progress, itemCts.Token); }
        catch (OperationCanceledException) { result = new CoordinatorResult(CoordinatorOutcome.Cancelled, null); }
        catch (Exception ex)
        {
            _log.Error("Import from the queue failed", ex);
            result = new CoordinatorResult(CoordinatorOutcome.Failed, null, ex.Message);
        }
        progress.Flush();
        ended.Cancel();
        await watcher;

        // Ended by an error before the end of the file (Outlook closed, storage gone): not finished, the rest is still to be imported.
        if (result.Report?.Accounts.FirstOrDefault(a => a.Aborted) is { } aborted)
        {
            await QueueAsync(() => store.Park(entry.ImportId, aborted.Errors.LastOrDefault(e => !RunNotice.IsNotice(e)) ?? result.Outcome.ToString()), ct);
            return ItemEnd.Parked;
        }

        switch (result.Outcome)
        {
            case CoordinatorOutcome.Completed:
            case CoordinatorOutcome.CompletedWithErrors:   // skipped mails are in the run history with their reasons
            case CoordinatorOutcome.Skipped:
                await QueueAsync(() => store.Complete(entry.ImportId), ct);
                return ItemEnd.Completed;
            case CoordinatorOutcome.Cancelled:
                // Removed or paused by the user: the queue already says so. Yielded or the worker was stopped: wait again at the same place.
                // A general cancel ("mailgrove cancel", the Cancel button) pauses the import: it stops for good, and nothing has to be added again.
                if (stop == Stop.CancelRequest) await QueueAsync(() => store.Pause(entry.ImportId), ct);
                else if (stop != Stop.Removed) await QueueAsync(() => store.Requeue(entry.ImportId), ct);
                return ItemEnd.Back;
            case CoordinatorOutcome.AlreadyRunning:
                await QueueAsync(() => store.Requeue(entry.ImportId), ct);
                await DelayAsync(_o.LockRetry, ct);
                return ItemEnd.Back;
            default:   // failed, storage not reachable
                await QueueAsync(() => store.Park(entry.ImportId, result.Message ?? result.Outcome.ToString()), ct);
                return ItemEnd.Parked;
        }
    }

    /// <summary>
    /// A look at the queue or a change of it, repeated until the file is free. When the worker itself is stopped meanwhile, it gives up: the entry
    /// stays "running", and the next worker takes it up again.
    /// </summary>
    private async Task<T?> QueueAsync<T>(Func<T> access, CancellationToken ct)
    {
        var giveUp = DateTime.UtcNow + _o.FileGiveUp;
        for (var tries = 1; ; tries++)
        {
            try { return access(); }
            catch (Exception ex) when (ImportQueueStore.IsBusy(ex) && (ct.IsCancellationRequested || DateTime.UtcNow < giveUp))
            {
                if (tries == 1) _log.Warn($"The import queue is locked by another program, trying again: {ex.Message}");
                if (ct.IsCancellationRequested) return default;
            }
            await DelayAsync(_o.Poll, ct);
        }
    }

    private static async Task DelayAsync(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct); } catch (OperationCanceledException) { }
    }

    private sealed class ThrottledProgress(ImportQueueStore store, string id, TimeSpan interval) : IProgress<RunProgress>
    {
        private readonly object _gate = new();
        private DateTime _last = DateTime.MinValue;
        private RunProgress? _pending;
        private volatile string? _phase;

        /// <summary>The import holds the run lock and works.</summary>
        public bool HasStarted => _phase is not null;
        /// <summary>It writes to the storage locations right now.</summary>
        public bool IsSaving => _phase == "Flush";

        public void Report(RunProgress value)
        {
            _phase = value.Phase;
            lock (_gate)
            {
                _pending = value;
                if (DateTime.UtcNow - _last < interval) return;
                _last = DateTime.UtcNow;
                Write();
            }
        }

        public void Flush() { lock (_gate) if (_pending is not null) Write(); }

        private void Write()
        {
            var p = _pending!;
            try { store.ReportProgress(id, p.Processed, p.Total); _pending = null; }
            catch (Exception ex) when (ImportQueueStore.IsBusy(ex)) { /* the next report writes it again */ }
        }
    }
}
