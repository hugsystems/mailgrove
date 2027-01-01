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

    // Comparison by content. Null when the parser cannot compare: then only the keys of the same account count, as up to 1.3.0.
    private readonly IMessageComparer? _comparer;
    private readonly PrintCache? _prints;
    // Not in the index yet: hashes by what makes messages similar, and the item that put a message into a folder.
    private readonly Dictionary<string, List<string>> _pendingSimilar = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Sha, string Account, string Folder), string> _pendingPlaces = [];
    private (MessageEnvelope Envelope, ContentPrint Print)? _last;                                   // of the message that is being archived

    private RunDedup(SecondaryDedup db, ISearchIndex index, IArchiveStore store, IMessageComparer? comparer, PrintCache? prints, string localDataDir, ILog log)
    {
        _comparer = comparer;
        _prints = prints;
        _store = store;
        _db = db;
        _index = index;
        _localDataDir = localDataDir;
        _log = log;
    }

    private bool _hiddenUnknown;

    /// <summary>
    /// A new dedup.db (also after a damaged one) does not know which emails are hidden: the journal does. When it cannot be read, nothing is deleted on the strength of a copy that may stand
    /// for others, and a hidden duplicate that is read again may be shown again until the next deduplication.
    /// </summary>
    public async Task PrepareAsync(Func<Task<JournalFacts?>> journal)
    {
        if (_db.KnowsHidden) return;
        if (await journal() is { } facts) _db.ReplaceHidden(facts.Hidden.Select(h => (h.Key, (string?)h.Value)));
        else _hiddenUnknown = true;
    }

    /// <summary>Damaged files that were put aside: a text for each one.</summary>
    public IEnumerable<string> Damages =>
        new[] { _db.DamagedCopy, _prints?.DamagedCopy }.OfType<string>().Select(name => Localization.Loc.Format("Run.CacheDamaged", name));

    /// <summary>Null when the dedup file cannot be opened: the run then simply goes without it (the hash dedup still works).</summary>
    public static RunDedup? TryOpen(string localDataDir, ISearchIndex index, IArchiveStore store, IMessageParser parser, ILog log)
    {
        SecondaryDedup? db = null;
        try
        {
            db = new SecondaryDedup(localDataDir) { WaitsForArchiveId = true };
            var comparer = parser as IMessageComparer;
            return new RunDedup(db, index, store, comparer, comparer is null ? null : new PrintCache(localDataDir), localDataDir, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            db?.Dispose();
            log.Warn($"Secondary dedup not available ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The hash the archive already holds this message under, or null. Only when the hash of <paramref name="content"/> itself is
    /// unknown (otherwise the store's own hash dedup handles it), and only when that hash is still in the index and in the archive that is there now
    /// (the index outlives a replaced archive).
    /// A copy under another account counts as well. The Message-ID, or without one the second and the subject, only leads to candidates: the content must be the same (<see cref="ContentPrint"/>).
    /// If one of the two cannot be read, or anything differs, the answer is null and both copies stay.
    /// The stream is read from the start and left at position 0. <paramref name="knownAs"/>: what the source map says about this very item.
    /// </summary>
    public async Task<string?> TryResolveAsync(Stream content, MessageEnvelope envelope, ISet<string> pendingShas, CancellationToken ct, string? knownAs = null)
    {
        _last = null;
        if (_comparer is null && !_db.HasKeys) return null;
        var size = content.Length;
        string sha;
        content.Position = 0;
        try { sha = Convert.ToHexString(await SHA256.HashDataAsync(content, ct)).ToLowerInvariant(); }
        finally { content.Position = 0; }
        // These bytes are a duplicate that was hidden: archiving them again would show it again.
        if (_db.SurvivorOf(sha) is { } survivor && await IsUsableAsync(survivor)) return survivor;
        if (pendingShas.Contains(sha) || await _index.ContainsAsync(sha, ct)) return null;   // known bytes: the hash dedup decides

        async Task<bool> IsUsableAsync(string s) => pendingShas.Contains(s) || await _index.ContainsAsync(s, ct) && await IsHeldAsync(_store, s, ct);

        var candidates = _db.FindAll(envelope, size).Select(c => _db.SurvivorOf(c) ?? c).Distinct(StringComparer.Ordinal).ToList();
        var hasId = !string.IsNullOrWhiteSpace(envelope.MessageIdHeader);
        if (_comparer is not null)
        {
            var outdated = candidates.Count > 0;
            // The very item that is read again comes first, then what looks like it: every candidate is compared, not only the first one.
            if (knownAs is not null) candidates.Insert(0, _db.SurvivorOf(knownAs) ?? knownAs);
            if (_index is IDuplicateLookup lookup)
                candidates.AddRange((await lookup.FindSimilarAsync(envelope.MessageIdHeader, envelope.Date, envelope.Subject, size, ct)).Select(c => _db.SurvivorOf(c) ?? c));
            if (SimilarKey(envelope) is { } key && _pendingSimilar.TryGetValue(key, out var pending)) candidates.AddRange(pending);
            candidates = candidates.Distinct(StringComparer.Ordinal).Where(c => c != sha).ToList();
            var print = _comparer.Print(content, envelope.Format);
            content.Position = 0;
            _last = (envelope, print);
            // Without a Message-ID an IMAP item is only merged by its bytes: before it is deleted there, the server is asked for its size, and a copy
            // with other bytes has another one.
            var mayMerge = hasId || envelope.Source != SourceKind.Imap;
            foreach (var existing in candidates)
            {
                if (!await IsUsableAsync(existing)) continue;
                outdated = false;
                if (!mayMerge || !print.IsValid || await PrintOfAsync(existing, envelope.Format, ct) is not { } other || !print.IsSameAs(other)) continue;
                if (!hasId && existing != knownAs && await IsTakenAsync(existing, envelope, ct)) continue;
                _db.Record(envelope, size, existing);
                return existing;
            }
            if (outdated) _outdated = envelope;
            if (hasId) return null;
            candidates = [];
        }
        if (candidates.Count == 0)
        {
            // No Message-ID and no copy with the same content: the headers alone cannot prove identity. Keep both copies and list the pair.
            if (_db.FindWeak(envelope, size) is { } candidate && candidate != sha
                && (pendingShas.Contains(candidate) || await _index.ContainsAsync(candidate, ct)))
                ReportUncertain(envelope, candidate, sha);
            return null;
        }
        foreach (var existing in candidates)
        {
            if (!await IsUsableAsync(existing)) continue;
            _db.Record(envelope, size, existing);
            return existing;
        }
        _outdated = envelope;   // gone, tombstoned or only in an old archive: store it again
        return null;
    }

    /// <summary>
    /// Without a Message-ID, two items with the same content in one folder are two messages (a notice that was sent twice in one second). The stored copy
    /// already stands for another item of this folder, so this one needs a copy of its own: the next candidate, or a new one.
    /// </summary>
    private async Task<bool> IsTakenAsync(string sha, MessageEnvelope e, CancellationToken ct)
    {
        if (!_pendingPlaces.TryGetValue((sha, e.AccountId, e.FolderPath), out var item) && _index is IDuplicateLookup lookup)
            item = await lookup.GetItemIdAsync(sha, e.AccountId, e.FolderPath, ct);
        return item is not null && item != e.SourceItemId;
    }

    /// <summary>Messages that may be the same: by the Message-ID, or by second and subject.</summary>
    private static string? SimilarKey(MessageEnvelope e) =>
        e.MessageIdHeader?.Trim().Trim('<', '>').Trim() is { Length: > 0 } id ? id : e.Date is { } d ? "\n" + d.ToUnixTimeSeconds() + "\n" + e.Subject : null;

    /// <summary>This message is shown in this place from now on.</summary>
    public void Placed(string sha, MessageEnvelope e) => _pendingPlaces.TryAdd((sha, e.AccountId, e.FolderPath), e.SourceItemId);

    /// <summary>The fingerprint of an archived message. Null when it cannot be compared, also when the archive does not answer: then both copies stay.</summary>
    private async Task<ContentPrint?> PrintOfAsync(string sha, MessageFormat format, CancellationToken ct)
    {
        try { return await _prints!.GetOrReadAsync(_store, _comparer!, sha, format, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Archived message {sha} not readable, so it is not compared ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    /// <summary>What a second look at an item says about the copy that the archive holds of it. <see cref="Unknown"/>: one of the two cannot be read now, or not completely.</summary>
    public enum SameItem { Unchanged, Changed, Unknown }

    public bool CanCompare => _comparer is not null;

    /// <summary>
    /// Is this item, which is archived under <paramref name="sha"/>, still what it was? Not whether the archive holds the message under another hash. The stream is left at position 0.
    /// </summary>
    public async Task<(SameItem Verdict, string Sha256)> CompareItemAsync(Stream content, MessageEnvelope envelope, string sha, CancellationToken ct)
    {
        sha = _db.SurvivorOf(sha) ?? sha;
        content.Position = 0;
        var print = _comparer!.Print(content, envelope.Format);
        content.Position = 0;
        _last = (envelope, print);
        if (print.Hash.Length == 0 || await PrintOfAsync(sha, envelope.Format, ct) is not { } archived) return (SameItem.Unknown, sha);
        return (print.IsSameAs(archived) || print.IsUnchangedFrom(archived) ? SameItem.Unchanged : SameItem.Changed, sha);
    }

    /// <summary>The archived copy can be read now, or its fingerprint is known already.</summary>
    public async Task<bool> CanReadArchivedAsync(string sha, MessageFormat format, CancellationToken ct) => await PrintOfAsync(_db.SurvivorOf(sha) ?? sha, format, ct) is not null;

    /// <summary>The marks in the archived file. Null: not known now.</summary>
    public async Task<MailMarks?> MarksInFileAsync(string sha, MessageFormat format, CancellationToken ct) =>
        await PrintOfAsync(sha, format, ct) is { } print ? print.Marks ?? MailMarks.None : null;

    /// <summary>The marks of the item that is being archived. Null: it was not compared, because the archive has its very bytes.</summary>
    public MailMarks? MarksOf(MessageEnvelope envelope) => _last is { } last && ReferenceEquals(last.Envelope, envelope) ? last.Print.Marks ?? MailMarks.None : null;

    /// <summary>The addresses this item was delivered to that the archived file does not name. Null: none, or the item was not compared, because the archive has its very bytes. When the file cannot be read now, all of them.</summary>
    public async Task<IReadOnlyList<string>?> FurtherAddressesAsync(string sha, MessageEnvelope envelope, CancellationToken ct) =>
        _last is { Print.DeliveredTo: { Count: > 0 } here } last && ReferenceEquals(last.Envelope, envelope) ? DeliveryAddresses.Without(here, (await PrintOfAsync(sha, envelope.Format, ct))?.DeliveredTo) : null;

    /// <summary>The message is already shown under this account (or the index cannot say).</summary>
    public async Task<bool> IsShownInAsync(string sha, string accountId, CancellationToken ct) =>
        _comparer is null || _index is not IDuplicateLookup lookup || await lookup.IsLocatedInAsync(sha, accountId, ct);

    /// <inheritdoc cref="SecondaryDedup.StandsForOthers"/>
    public bool StandsForOthers(string sha) => _hiddenUnknown || _db.StandsForOthers(sha);

    /// <summary>What was archived is in the index now, so it is found there.</summary>
    public void Indexed()
    {
        _pendingSimilar.Clear();
        _pendingPlaces.Clear();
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

    /// <summary>Remembers a message that was archived under <paramref name="sha"/>.</summary>
    public void Record(MessageEnvelope envelope, long size, string sha)
    {
        _db.Record(envelope, size, sha, replace: ReferenceEquals(envelope, _outdated));
        if (_db.SurvivorOf(sha) is not null) _db.SetHidden([(sha, null)]);   // the copy that stood for it is gone: it is shown again
        if (_last is not { } last || !ReferenceEquals(last.Envelope, envelope)) return;
        _prints!.Set(sha, last.Print);
        if (SimilarKey(envelope) is not { } key) return;
        if (!_pendingSimilar.TryGetValue(key, out var list)) _pendingSimilar[key] = list = [];
        if (!list.Contains(sha)) list.Add(sha);
    }

    public void Dispose()
    {
        _prints?.Dispose();
        try { _db.Dispose(); }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException) { /* a cache */ }
    }
}
