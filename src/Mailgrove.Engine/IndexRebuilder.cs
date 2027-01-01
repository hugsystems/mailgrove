using Mailgrove.Localization;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public sealed record RebuildResult(long Added, long Located, long Tombstoned, IReadOnlyList<string> Errors);

/// <summary>
/// Clears the local index and replays the store journal (Added / Located / Tombstoned), parsing each
/// message from the store. Streams the journal; memory is bounded by one index batch and the hashes of hidden duplicates.
/// A message whose content is damaged or gone does not vanish: an intact duplicate that a deduplication has hidden takes its place. Without one, a damaged message is shown with what the
/// journal knows; one that is not in the archive at all is only reported.
/// </summary>
public sealed class IndexRebuilder
{
    private readonly IArchiveStore _store;
    private readonly ISearchIndex _index;
    private readonly IMessageParser _parser;
    private readonly int _batchSize;
    private readonly ILog _log;

    public IndexRebuilder(IArchiveStore store, ISearchIndex index, IMessageParser parser, int batchSize = 500, ILog? log = null)
    {
        _store = store;
        _index = index;
        _parser = parser;
        _batchSize = batchSize;
        _log = log ?? NullLog.Instance;
    }

    public async Task<RebuildResult> RebuildAsync(IProgress<RunProgress>? progress, CancellationToken ct)
    {
        await _index.ClearAsync(ct);
        var docs = new List<IndexDocument>();
        var batchShas = new HashSet<string>();
        var tombstonedNow = new HashSet<string>();   // hashes whose latest event so far is a Tombstone
        var errors = new List<string>();
        long added = 0, located = 0, tombstoned = 0, processed = 0;
        var unreadable = new Dictionary<string, Unreadable>(StringComparer.Ordinal);   // shown by the journal, but not in the index
        var stands = new Dictionary<string, string>(StringComparer.Ordinal);           // hidden duplicate -> the copy that stays

        void NotReadable(JournalEvent ev)
        {
            tombstonedNow.Remove(ev.Sha256);
            unreadable[ev.Sha256] = new Unreadable(ev.PackId ?? "", _lastIsMissing, [ev.Envelope!], ev.Marks is { } marks ? [(ev.Envelope!, marks)] : []);
        }

        // The last note of a place counts, and the journal has them in order.
        async Task NoteAsync(JournalEvent ev)
        {
            if (ev.Marks is not { } marks || _index is not IMarksIndex marked) return;
            if (batchShas.Contains(ev.Sha256)) await FlushBatchAsync();
            await marked.SetMarksAsync(ev.Sha256, ev.Envelope!.AccountId, ev.Envelope.FolderPath, marks, ct);
        }

        async Task FlushBatchAsync()
        {
            if (docs.Count > 0) await _index.AddAsync(docs.ToList(), ct);
            docs.Clear();
            batchShas.Clear();
        }

        await foreach (var ev in _store.ReadJournalAsync(ct).WithCancellation(ct))
        {
            switch (ev.Type)
            {
                case JournalEventType.Added:
                    if (ev.Envelope is null)
                    {
                        errors.Add(Loc.Format("Index.NoMetadata", ev.Sha256));
                        break;
                    }
                    stands.Remove(ev.Sha256);
                    var doc = await TryBuildAsync(ev, errors, ct);
                    if (doc is null)
                    {
                        if (!await _index.ContainsAsync(ev.Sha256, ct)) NotReadable(ev);
                        break;
                    }
                    unreadable.Remove(ev.Sha256);
                    tombstonedNow.Remove(ev.Sha256);   // an Added after a Tombstone revives the message
                    docs.Add(doc);
                    batchShas.Add(ev.Sha256);
                    added++;
                    if (docs.Count >= _batchSize) await FlushBatchAsync();
                    break;

                case JournalEventType.Located:
                    if (ev.Envelope is null) break;
                    stands.Remove(ev.Sha256);
                    if (unreadable.TryGetValue(ev.Sha256, out var waiting))
                    {
                        waiting.Places.Add(ev.Envelope);
                        if (ev.Marks is { } waits) waiting.Marks.Add((ev.Envelope, waits));
                        break;
                    }
                    if (batchShas.Contains(ev.Sha256)) await FlushBatchAsync();
                    if (!await _index.ContainsAsync(ev.Sha256, ct))
                    {
                        // Tombstoned earlier and seen again: revived, exactly like the live run (which indexes the message
                        // again with the newly seen location). Otherwise the message could not be indexed (already reported).
                        if (!tombstonedNow.Remove(ev.Sha256)) break;
                        var revived = await TryBuildAsync(ev, errors, ct);
                        if (revived is null) { NotReadable(ev); break; }
                        docs.Add(revived);
                        batchShas.Add(ev.Sha256);
                        located++;
                        if (docs.Count >= _batchSize) await FlushBatchAsync();
                        await NoteAsync(ev);
                        break;
                    }
                    await _index.AddLocationAsync(ev.Sha256, ev.Envelope, ct);
                    await NoteAsync(ev);
                    located++;
                    break;

                case JournalEventType.Tombstoned:
                    if (batchShas.Contains(ev.Sha256)) await FlushBatchAsync();
                    await _index.RemoveAsync(ev.Sha256, ct);
                    unreadable.Remove(ev.Sha256);
                    if (DuplicateMark.Parse(ev.Reason) is { } mark) stands[ev.Sha256] = mark.Sha256; else stands.Remove(ev.Sha256);
                    tombstonedNow.Add(ev.Sha256);
                    tombstoned++;
                    break;
            }
            processed++;
            progress?.Report(new RunProgress("", "RebuildIndex", processed, null, null));
        }
        await FlushBatchAsync();
        await ShowUnreadableAsync(unreadable, stands, errors, ct);
        return new RebuildResult(added, located, tombstoned, errors);
    }

    private sealed record Unreadable(string PackId, bool IsMissing, List<MessageEnvelope> Places, List<(MessageEnvelope Place, MailMarks Marks)> Marks);
    private bool _lastIsMissing;   // why TryBuildAsync returned null

    private async Task ShowUnreadableAsync(Dictionary<string, Unreadable> unreadable, Dictionary<string, string> stands, List<string> errors, CancellationToken ct)
    {
        if (unreadable.Count == 0) return;
        var hidden = stands.ToLookup(s => s.Value, s => s.Key, StringComparer.Ordinal);
        foreach (var (sha, message) in unreadable)
        {
            IndexDocument? doc = null;
            // Also a duplicate of a duplicate: they all have the same content.
            var open = new Queue<string>(hidden[sha]);
            for (var seen = new HashSet<string>(StringComparer.Ordinal) { sha }; doc is null && open.TryDequeue(out var copy);)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(copy)) continue;
                foreach (var further in hidden[copy]) open.Enqueue(further);
                try { doc = await IndexDocuments.BuildAsync(_store, _parser, copy, message.Places[0], "", _log, null, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.Warn($"Index: duplicate {copy} not readable either ({ex.GetType().Name})"); }
            }
            if (doc is not null) errors.Add(Loc.Format("Index.DuplicateUsed", sha, doc.Message.Sha256));
            else if (message.IsMissing) continue;
            doc ??= IndexDocuments.HeaderOnly(sha, message.Places[0], message.PackId);
            await _index.AddAsync([doc], ct);
            foreach (var place in message.Places.Skip(1)) await _index.AddLocationAsync(doc.Message.Sha256, place, ct);
            if (_index is IMarksIndex marked)
                foreach (var (place, marks) in message.Marks) await marked.SetMarksAsync(doc.Message.Sha256, place.AccountId, place.FolderPath, marks, ct);
        }
    }

    private async Task<IndexDocument?> TryBuildAsync(JournalEvent ev, List<string> errors, CancellationToken ct)
    {
        try
        {
            return await IndexDocuments.BuildAsync(_store, _parser, ev.Sha256, ev.Envelope!, ev.PackId ?? "", _log,
                ex => errors.Add(Loc.Format("Index.NotParsable", ev.Sha256, ex.Message)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastIsMissing = ex is FileNotFoundException or DirectoryNotFoundException;
            errors.Add(Loc.Format("Index.NotReadable", ev.Sha256, ex.Message));
            _log.Warn($"Index: {ev.Sha256} not readable ({ex.GetType().Name})");
            return null;
        }
    }
}
