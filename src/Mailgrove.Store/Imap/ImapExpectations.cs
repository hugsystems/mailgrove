using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>
/// What the IMAP targets must hold: every (hash, account, folder) the journal of a pack target names with an <c>added</c> or
/// <c>located</c> event (except the places a deduplication moves: the server already holds the hidden copy there). Read incrementally: journal files never change once written, so a file is read once per process
/// and the result is kept. A <c>tombstoned</c> event changes nothing here (the archive never deletes from an IMAP target).
/// </summary>
internal sealed class ImapExpectations
{
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly List<ImapDelivery> _deliveries = new();
    private string? _sourceKey;

    public async Task<IReadOnlyList<ImapDelivery>> RefreshAsync(PackArchiveStore source, CancellationToken ct)
    {
        if (_sourceKey != source.TargetKey)
        {
            _files.Clear();
            _keys.Clear();
            _deliveries.Clear();
            _sourceKey = source.TargetKey;
        }
        await foreach (var (key, events) in source.ReadJournalFilesAsync(_files, ct).ConfigureAwait(false))
        {
            foreach (var ev in events)
            {
                if (ev.Type == JournalEventType.Tombstoned || ev.Envelope is not { } env) continue;
                if (DuplicateMark.Parse(ev.Reason) is { } mark && _keys.Contains(mark.Sha256 + "\n" + env.AccountId + "\n" + env.FolderPath)) continue;
                if (!_keys.Add(ev.Sha256 + "\n" + env.AccountId + "\n" + env.FolderPath)) continue;
                _deliveries.Add(new ImapDelivery(ev.Sha256, env.AccountId, env.FolderPath, env.Date, env.Size, env.Format == MessageFormat.Msg, env.Subject));
            }
            _files.Add(key);
        }
        return _deliveries.ToArray();
    }
}
