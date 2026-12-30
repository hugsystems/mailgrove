using System.Security.Cryptography;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>
/// The secondary dedup as <see cref="ArchiveRunner"/> uses it (one instance per account run): decides whether an item whose bytes are
/// new is nevertheless a message the archive already holds, and remembers the fingerprints of everything that is archived.
/// </summary>
internal sealed class RunDedup : IDisposable
{
    private readonly SecondaryDedup _db;
    private readonly ISearchIndex _index;

    private readonly string _localDataDir;
    private readonly ILog _log;
    private readonly IArchiveStore _store;
    private MessageEnvelope? _outdated;   // the last message whose fingerprint led to a hash that the archive does not hold

    private RunDedup(SecondaryDedup db, ISearchIndex index, IArchiveStore store, string localDataDir, ILog log)
    {
        _store = store;
        _db = db;
        _index = index;
        _localDataDir = localDataDir;
        _log = log;
    }

    /// <summary>Null when the dedup file cannot be opened: the run then simply goes without it (the hash dedup still works).</summary>
    public static RunDedup? TryOpen(string localDataDir, ISearchIndex index, IArchiveStore store, ILog log)
    {
        try { return new RunDedup(new SecondaryDedup(localDataDir) { WaitsForArchiveId = true }, index, store, localDataDir, log); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            log.Warn($"Secondary dedup not available ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The hash the archive already holds this message under, or null. Only when the hash of <paramref name="content"/> itself is
    /// unknown (otherwise the store's own hash dedup handles it), and only when that hash is still in the index and in the archive that is there now
    /// (the index outlives a replaced archive).
    /// The stream is read from the start and left at position 0.
    /// </summary>
    public async Task<string?> TryResolveAsync(Stream content, MessageEnvelope envelope, ISet<string> pendingShas, CancellationToken ct)
    {
        if (!_db.HasKeys) return null;
        var size = content.Length;
        string sha;
        content.Position = 0;
        try { sha = Convert.ToHexString(await SHA256.HashDataAsync(content, ct)).ToLowerInvariant(); }
        finally { content.Position = 0; }
        if (pendingShas.Contains(sha) || await _index.ContainsAsync(sha, ct)) return null;   // known bytes: the hash dedup decides

        var candidates = _db.FindAll(envelope, size);
        if (candidates.Count == 0)
        {
            // No Message-ID: the headers alone cannot prove identity. Keep both copies and list the pair.
            if (_db.FindWeak(envelope, size) is { } candidate && candidate != sha
                && (pendingShas.Contains(candidate) || await _index.ContainsAsync(candidate, ct)))
                ReportUncertain(envelope, candidate, sha);
            return null;
        }
        foreach (var existing in candidates)
        {
            if (!pendingShas.Contains(existing) && !(await _index.ContainsAsync(existing, ct) && await IsHeldAsync(_store, existing, ct))) continue;
            _db.Record(envelope, size, existing);
            return existing;
        }
        _outdated = envelope;   // gone, tombstoned or only in an old archive: store it again
        return null;
    }

    /// <summary>The archive that is there now holds this message, as far as its journal says (no access to the location). When nobody can say, the index is believed.</summary>
    public static async Task<bool> IsHeldAsync(IArchiveStore store, string sha, CancellationToken ct) => await store.MissingAsync([sha], ct) is not { Count: > 0 };

    /// <summary>Which archive the run writes to (known at the start, or after the first flush has created it).</summary>
    public void SetArchive(string archiveId) => _db.ArchiveId = archiveId;

    private void ReportUncertain(MessageEnvelope e, string existingSha, string newSha)
    {
        try
        {
            UncertainDuplicates.Append(_localDataDir, new UncertainPair(
                DateTimeOffset.UtcNow, e.AccountId, e.FolderPath, e.SourceItemId, e.Subject, e.Date, existingSha, newSha));
            _log.Warn($"Account '{e.AccountId}': '{e.Subject}' looks like an archived message but has no Message-ID and other bytes. Both copies are kept.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Uncertain duplicate list not written ({ex.GetType().Name}): {ex.Message}");
        }
    }

    public void Record(MessageEnvelope envelope, long size, string sha) => _db.Record(envelope, size, sha, replace: ReferenceEquals(envelope, _outdated));

    public void Dispose()
    {
        try { _db.Dispose(); }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException) { /* a cache */ }
    }
}
