using Mailgrove.Localization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Classic Outlook through COM (see <see cref="OutlookComSession"/>). Exports each item as Unicode .msg.
/// Cursor = JSON { folderPath: lastReceivedUtcTicks }. Items are read ascending by ReceivedTime, so the
/// cursor is a true high-water mark even with the OlderThan filter. The Restrict literal has minute resolution, so Outlook
/// hands back mails of the cursor's minute again; they are skipped via the EntryIDs kept in the cursor (a re-exported .msg is
/// not byte-identical, so the store's hash de-duplication would NOT catch them).
/// Deleting: <see cref="IDeletableSource"/> (Deleted Items, or permanently).
/// </summary>
public sealed class OutlookComMailSource : IMailSource, IDeletableSource, ISourceNotes, IDisposable
{
    /// <summary>Outlook's "no date" is 4501-01-01; anything from this year on is not a real receive date.</summary>
    private const int UndatedFromYear = 4000;

    /// <summary>
    /// The cursor stays a flat { key: ticks } map (older cursors and tests read it as such). Key "folder" = high-water mark of the
    /// folder; key "folder" + separator + EntryID = a mail that was handled at exactly that mark (equal timestamps).
    /// </summary>
    private const char IdKeySeparator = '\u0001';

    private readonly List<(string Folder, int Count)> _undated = new();
    private readonly AccountSettings _account;
    private readonly Func<IOutlookSession> _sessionFactory;
    private readonly string _tempDir;
    private readonly object _lock = new();
    private Dictionary<string, long> _state = new(StringComparer.Ordinal);
    private IOutlookSession? _session;
    private OutlookStoreInfo? _store;

    /// <summary>Uses real Outlook COM.</summary>
    public OutlookComMailSource(AccountSettings account)
        : this(account, () => new OutlookComSession(), null)
    {
    }

    internal OutlookComMailSource(AccountSettings account, Func<IOutlookSession> sessionFactory, string? tempDir)
    {
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _sessionFactory = sessionFactory;
        _tempDir = tempDir ?? Path.Combine(Launcher.MailTempFiles.DefaultRoot, "outlook-export");
    }

    public SourceKind Kind => SourceKind.OutlookStore;

    public SourceCursor CurrentCursor
    {
        get
        {
            lock (_lock)
                return new SourceCursor(_account.Id, JsonSerializer.Serialize(_state));
        }
    }

    /// <summary>Items skipped because Outlook has no receive date for them (see <see cref="ISourceNotes"/>).</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            lock (_lock)
            {
                if (_undated.Count == 0) return [];
                var total = _undated.Sum(u => u.Count);
                var folders = string.Join(", ", _undated.Select(u => $"{u.Folder} ({u.Count})"));
                return [Loc.Plural("Source.Undated", total, folders)];
            }
        }
    }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(
        SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_lock)
        {
            _undated.Clear();
            _state = string.IsNullOrWhiteSpace(cursor?.State)
                ? new Dictionary<string, long>(StringComparer.Ordinal)
                : new Dictionary<string, long>(
                    JsonSerializer.Deserialize<Dictionary<string, long>>(cursor!.State) ?? [], StringComparer.Ordinal);
        }

        var session = await Task.Run(GetOrCreateSession, ct).ConfigureAwait(false);
        var store = _store!;
        var folders = await Task.Run(() => session.GetMailFolders(store), ct).ConfigureAwait(false);
        Directory.CreateDirectory(_tempDir);

        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            // Deleted Items is read only when asked for (account option "Include trash"; the delete pass never asks). A message that a
            // delete pass moved there is found by the archive's secondary de-duplication (an exported .msg is not byte-identical).
            if ((folder.IsDeletedItems && !filter.IncludeTrash) || IsExcluded(folder.Path, filter.ExcludedFolders))
                continue;

            DateTimeOffset? from = null;
            long? mark = null;
            HashSet<string> seenAtMark = new(StringComparer.Ordinal);
            lock (_lock)
            {
                if (_state.TryGetValue(folder.Path, out var ticks))
                {
                    from = new DateTimeOffset(ticks, TimeSpan.Zero);
                    mark = ticks;
                    var prefix = folder.Path + IdKeySeparator;
                    foreach (var (key, value) in _state)
                        if (value == ticks && key.StartsWith(prefix, StringComparison.Ordinal))
                            seenAtMark.Add(key[prefix.Length..]);
                }
            }

            // Items without a receive date (year 4501) never match a Restrict on a real date, and with an open upper bound they
            // would push the cursor to year 4501 and hide every later mail. Count them for a notice instead.
            var undated = await Task.Run(() => session.CountUndatedItems(store, folder), ct).ConfigureAwait(false);
            if (undated > 0)
                lock (_lock) _undated.Add((folder.Path, undated));

            using var items = await Task.Run(() => session.GetItems(store, folder, from, filter.OlderThan), ct).ConfigureAwait(false);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var item = await Task.Run(items.Next, ct).ConfigureAwait(false);
                if (item is null) break;
                if (item.Received.Year >= UndatedFromYear) continue;

                // The Restrict literal is floored to the minute, so Outlook hands back mails the previous run already archived.
                // A re-exported .msg is NOT byte-identical (measured), so the archive's hash de-duplication would keep a duplicate
                // every night. Skip what the cursor says was done: older than the high-water mark, or exactly at it and seen.
                if (mark is { } m && (item.Received.UtcTicks < m || (item.Received.UtcTicks == m && seenAtMark.Contains(item.EntryId))))
                    continue;

                var envelope = new MessageEnvelope
                {
                    AccountId = _account.Id,
                    FolderPath = folder.Path,
                    Source = SourceKind.OutlookStore,
                    SourceItemId = item.EntryId,
                    Format = MessageFormat.Msg,
                    Date = item.Received,
                    Subject = item.Subject,
                    From = item.From,
                    To = item.To,
                    Cc = item.Cc,
                    MessageIdHeader = item.MessageId,
                    HasAttachments = item.HasAttachments,
                    Size = item.Size,
                };
                var entryId = item.EntryId;
                yield return new SourceMessage(envelope, token => ExportAsync(session, store, entryId, token), folder.IsDeletedItems);

                var receivedTicks = item.Received.UtcTicks;
                lock (_lock)
                {
                    if (mark is not { } current || receivedTicks > current)
                    {
                        // New high-water mark: the ids remembered for the old one no longer matter.
                        foreach (var stale in _state.Keys.Where(k => k.StartsWith(folder.Path + IdKeySeparator, StringComparison.Ordinal)).ToList())
                            _state.Remove(stale);
                        seenAtMark.Clear();
                        mark = receivedTicks;
                    }
                    _state[folder.Path] = receivedTicks;
                    _state[folder.Path + IdKeySeparator + item.EntryId] = receivedTicks;
                    seenAtMark.Add(item.EntryId);
                }
            }
        }
    }

    public async Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        if (items.Count == 0) return;
        if (items.Any(i => i.Source != SourceKind.OutlookStore))
            throw new InvalidOperationException(Loc.Get("Source.OnlyOutlookItems"));
        var session = await Task.Run(GetOrCreateSession, ct).ConfigureAwait(false);
        var store = _store!;
        // Store safety, by StoreID as well as by path: the store that was opened must be the one the account names, and it must be
        // a PST. OST (IMAP) and Exchange stores stay locked until deleting there is tested live.
        var idMatches = !string.IsNullOrWhiteSpace(_account.OutlookStoreId) && string.Equals(store.StoreId, _account.OutlookStoreId, StringComparison.Ordinal);
        var pathMatches = !string.IsNullOrWhiteSpace(_account.OutlookStoreFilePath) && store.FilePath is not null
                          && OutlookComSession.SamePath(store.FilePath, _account.OutlookStoreFilePath!);
        if (!idMatches && !pathMatches && (!string.IsNullOrWhiteSpace(_account.OutlookStoreId) || !string.IsNullOrWhiteSpace(_account.OutlookStoreFilePath)))
            throw new InvalidOperationException(Loc.Get("Source.WrongStore"));
        if (store.Type != OutlookStoreType.Pst)
            throw new InvalidOperationException(OutlookDeleteHint.Text + ". " + Loc.Get("Source.NothingDeleted"));
        // Whatever sits in "Deleted Items" (or below it) is never touched: Outlook's Delete() on such an item would remove it for good.
        // The delete pass does not offer them; this is the second lock in case a caller does.
        var trashPaths = (await Task.Run(() => session.GetMailFolders(store), ct).ConfigureAwait(false))
            .Where(f => f.IsDeletedItems).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var targets = items.Where(i => !trashPaths.Contains(i.FolderPath))
            .Select(i => new OutlookDeleteTarget(i.SourceItemId, i.Date, i.Subject, i.MessageIdHeader)).ToList();
        if (targets.Count == 0) return;
        await Task.Run(() => session.Delete(store, targets, permanent), ct).ConfigureAwait(false);
    }

    private IOutlookSession GetOrCreateSession()
    {
        lock (_lock)
        {
            if (_session is null)
            {
                _session = _sessionFactory();
                _store = _session.OpenStore(_account.OutlookStoreFilePath, _account.OutlookStoreDisplayName, _account.OutlookMountTemporarily, _account.OutlookStoreId);
            }
            return _session;
        }
    }

    private async Task<Stream> ExportAsync(IOutlookSession session, OutlookStoreInfo store, string entryId, CancellationToken ct)
    {
        var path = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".msg");
        await Task.Run(() => session.ExportMsg(store, entryId, path), ct).ConfigureAwait(false);
        // Deleted when the consumer disposes the stream.
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan | FileOptions.Asynchronous);
    }

    /// <summary>Releases the Outlook session (COM objects and STA thread). Call when the run is over.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _session?.Dispose();
            _session = null;
            _store = null;
        }
    }

    private static bool IsExcluded(string path, IReadOnlyList<string> excluded) =>
        excluded.Any(e =>
            path.Equals(e, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(e.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
}
