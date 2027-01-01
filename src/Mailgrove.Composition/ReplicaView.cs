using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Read-only <see cref="IReplicaStore"/> that also owns the storage connections it needed (see <see cref="RealBackend.CreateView"/>).</summary>
public sealed class ReplicaView(ReplicatedArchiveStore inner, StorageConnections connections) : IReplicaStore
{
    /// <summary>The archive for reading (journal, messages, checks). Writing calls fail.</summary>
    internal IArchiveStore Archive => new ReadOnlyArchiveStore(inner, this);

    public Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct)
    {
        connections.RetryFailed();
        return inner.GetCopyStatesAsync(ct);
    }

    public Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct) =>
        inner.SyncAsync(options, progress, ct);

    public Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct) => inner.VerifyPerTargetAsync(deep, ct);

    public IReadOnlyList<StoreTarget> PackTargets => inner.PackTargets;

    public Task<IReadOnlyList<PackFileInfo>?> ListPacksAsync(string targetId, CancellationToken ct) => inner.ListPacksAsync(targetId, ct);

    public Task<TargetPackVerify> VerifyTargetPacksAsync(string targetId, PackVerifyOptions options, CancellationToken ct) =>
        inner.VerifyTargetPacksAsync(targetId, options, ct);

    public async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        connections.Dispose();
    }
}

/// <summary>An archive that can only be read: for commands that promise to change nothing. Its own cache folder, no staging, no folders created.</summary>
internal sealed class ReadOnlyArchiveStore(ReplicatedArchiveStore inner, ReplicaView owner) : IArchiveStore
{
    private static InvalidOperationException Refuse() => new("This view of the storage locations is read-only.");

    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct) => throw Refuse();
    public Task FlushAsync(CancellationToken ct) => throw Refuse();
    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => throw Refuse();
    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => throw Refuse();
    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct) => inner.IsDurableAsync(sha256, ct);
    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct) => inner.VerifyDurableOnShareAsync(sha256, ct);
    public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct) => inner.MissingAsync(sha256, ct);
    public Task<string?> GetArchiveIdAsync(CancellationToken ct) => inner.GetArchiveIdAsync(ct);
    public Task<Stream> OpenAsync(string sha256, CancellationToken ct) => inner.OpenAsync(sha256, ct);
    public IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct) => inner.ReadJournalAsync(ct);
    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => throw Refuse();
    public ValueTask DisposeAsync() => owner.DisposeAsync();
}
