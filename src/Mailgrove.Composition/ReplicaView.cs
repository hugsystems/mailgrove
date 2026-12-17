using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Read-only <see cref="IReplicaStore"/> that also owns the storage connections it needed (see <see cref="RealBackend.CreateView"/>).</summary>
public sealed class ReplicaView(ReplicatedArchiveStore inner, StorageConnections connections) : IReplicaStore
{
    public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct)
    {
        connections.RetryFailed();
        return inner.GetCopyStatesAsync(ct);
    }

    public Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct) =>
        inner.SyncAsync(options, progress, ct);

    public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => inner.VerifyPerTargetAsync(deep, ct);

    public async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        connections.Dispose();
    }
}
