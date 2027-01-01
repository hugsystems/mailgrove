using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>
/// <see cref="ReplicatedArchiveStore.FlushAsync"/> keeps data in the local staging when no storage target is reachable and only
/// reports the reason in <c>LastFlushError</c> (it never throws). The engine, however, must not move the source cursor or delete
/// anything after a flush that reached no target at all. This decorator turns a failed flush into an <see cref="IOException"/>: the
/// account run ends with an error, the cursor stays, and the staged data is uploaded by the next run. A flush that reached at least
/// one target succeeds (the missing targets are caught up later; deleting from the source still needs all required targets,
/// see <see cref="ReplicatedArchiveStore.VerifyDurableOnShareAsync"/>). It also owns the storage connections and retries
/// targets that could not be connected earlier.
/// </summary>
public sealed class FlushReportingArchiveStore(ReplicatedArchiveStore inner, StorageConnections? connections = null, Action<string>? warn = null,
    string? localDataDir = null) : IArchiveStore, IReplicaStore, IJournalWriter, IConfirmsEvents
{
    public ReplicatedArchiveStore Inner => inner;

    // ---- IReplicaStore: copy status, sync and per-target verify (a sync confirms the targets it filled like a flush does)

    public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.GetCopyStatesAsync(ct);
    }

    public async Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        connections?.RetryFailed();
        var report = await inner.SyncAsync(options, progress, ct).ConfigureAwait(false);
        if (localDataDir is not null && !report.DryRun)
            StorageStatusFile.Update(localDataDir, report.Targets.Where(t => !t.Cancelled)
                .Select(t => new TargetFlushInfo(t.Target, t.Ok, t.Error ?? t.Failed.FirstOrDefault())));
        return report;
    }

    public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.VerifyPerTargetAsync(deep, ct);
    }

    public IReadOnlyList<StoreTarget> PackTargets => inner.PackTargets;

    public Task<IReadOnlyList<PackFileInfo>?> ListPacksAsync(string targetId, CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.ListPacksAsync(targetId, ct);
    }

    public Task<TargetPackVerify> VerifyTargetPacksAsync(string targetId, PackVerifyOptions options, CancellationToken ct) =>
        inner.VerifyTargetPacksAsync(targetId, options, ct);

    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct) => inner.PutAsync(envelope, rawContent, ct);

    public async Task FlushAsync(CancellationToken ct)
    {
        connections?.RetryFailed();
        await inner.FlushAsync(ct).ConfigureAwait(false);
        if (localDataDir is not null) StorageStatusFile.Update(localDataDir, inner.LastFlushTargets);
        if (inner.LastFlushError is { } error)
            throw new IOException(Loc.Format("Store.FlushFailed", error));
        foreach (var w in inner.LastFlushWarnings) warn?.Invoke(w);
    }

    public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct) => inner.MissingAsync(sha256, ct);

    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct) => inner.IsDurableAsync(sha256, ct);

    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.VerifyDurableOnShareAsync(sha256, ct);
    }

    public Task<string?> GetArchiveIdAsync(CancellationToken ct) => inner.GetArchiveIdAsync(ct);

    public Task<Stream> OpenAsync(string sha256, CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.OpenAsync(sha256, ct);
    }

    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => inner.LocateAsync(sha256, envelope, marks, ct);

    // ---- IConfirmsEvents: without it the delete pass deletes nothing in Outlook

    public Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadRequiredJournalsAsync(CancellationToken ct)
    {
        connections?.RetryFailed();
        return inner.ReadRequiredJournalsAsync(ct);
    }

    public Task<bool> AreEventsConfirmedAsync(CancellationToken ct) => inner.AreEventsConfirmedAsync(ct);

    public async Task CommitEventsAsync(IReadOnlyList<JournalEvent> events, CancellationToken ct)
    {
        connections?.RetryFailed();
        await inner.CommitEventsAsync(events, ct).ConfigureAwait(false);
        foreach (var w in inner.LastFlushWarnings) warn?.Invoke(w);
    }

    public Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadJournalsAsync(CancellationToken ct) => inner.ReadJournalsAsync(ct);

    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => inner.TombstoneAsync(sha256, reason, ct);
    public IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct) => inner.ReadJournalAsync(ct);
    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => inner.VerifyAsync(deep, ct);

    public async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        connections?.Dispose();
    }
}
