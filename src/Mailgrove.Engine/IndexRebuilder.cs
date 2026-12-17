using Mailgrove.Localization;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public sealed record RebuildResult(long Added, long Located, long Tombstoned, IReadOnlyList<string> Errors);

/// <summary>
/// Clears the local index and replays the store journal (Added / Located / Tombstoned), parsing each
/// message from the store. Streams the journal; memory is bounded by one index batch.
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
                    var doc = await TryBuildAsync(ev, errors, ct);
                    if (doc is null) break;
                    tombstonedNow.Remove(ev.Sha256);   // an Added after a Tombstone revives the message
                    docs.Add(doc);
                    batchShas.Add(ev.Sha256);
                    added++;
                    if (docs.Count >= _batchSize) await FlushBatchAsync();
                    break;

                case JournalEventType.Located:
                    if (ev.Envelope is null) break;
                    if (batchShas.Contains(ev.Sha256)) await FlushBatchAsync();
                    if (!await _index.ContainsAsync(ev.Sha256, ct))
                    {
                        // Tombstoned earlier and seen again: revived, exactly like the live run (which indexes the message
                        // again with the newly seen location). Otherwise the message could not be indexed (already reported).
                        if (!tombstonedNow.Remove(ev.Sha256)) break;
                        var revived = await TryBuildAsync(ev, errors, ct);
                        if (revived is null) break;
                        docs.Add(revived);
                        batchShas.Add(ev.Sha256);
                        located++;
                        if (docs.Count >= _batchSize) await FlushBatchAsync();
                        break;
                    }
                    await _index.AddLocationAsync(ev.Sha256, ev.Envelope, ct);
                    located++;
                    break;

                case JournalEventType.Tombstoned:
                    if (batchShas.Contains(ev.Sha256)) await FlushBatchAsync();
                    await _index.RemoveAsync(ev.Sha256, ct);
                    tombstonedNow.Add(ev.Sha256);
                    tombstoned++;
                    break;
            }
            processed++;
            progress?.Report(new RunProgress("", "RebuildIndex", processed, null, null));
        }
        await FlushBatchAsync();
        return new RebuildResult(added, located, tombstoned, errors);
    }

    private async Task<IndexDocument?> TryBuildAsync(JournalEvent ev, List<string> errors, CancellationToken ct)
    {
        var envelope = ev.Envelope!;
        Stream stream;
        try
        {
            stream = await _store.OpenAsync(ev.Sha256, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(Loc.Format("Index.NotReadable", ev.Sha256, ex.Message));
            _log.Warn($"Index: {ev.Sha256} not readable ({ex.GetType().Name})");
            return null;
        }

        await using (stream)
        {
            var size = stream.CanSeek ? stream.Length : 0;
            var archived = new ArchivedMessage(ev.Sha256, size, envelope, ev.PackId ?? "");
            try
            {
                var parsed = _parser.Parse(stream, envelope.Format, envelope);
                var names = string.Join(' ', parsed.Attachments.Select(a => a.FileName));
                var text = await AttachmentIndexText.ExtractAsync(_parser, stream, envelope.Format, _log, ev.Sha256, ct);
                return new IndexDocument(archived, parsed.TextBody, AttachmentIndexText.Combine(names, text));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add(Loc.Format("Index.NotParsable", ev.Sha256, ex.Message));
                return new IndexDocument(archived, "", "");
            }
        }
    }
}
