using Mailgrove.Localization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Classic Outlook through COM (see <see cref="OutlookComSession"/>). Exports each item as Unicode .msg.
/// Cursor = JSON { folderPath: lastReceivedUtcTicks } plus the id keys described below (docs/FORMAT.md). Items are read ascending by ReceivedTime, so the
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

    /// <summary>
    /// Items without any receive date (old PST imports) are archived with their sent date and remembered by EntryID:
    /// key = folder + <c>\u0002undated\u0002</c> + EntryID, value = the date used (UTC ticks). A different separator than
    /// <see cref="IdKeySeparator"/>, so the pruning of the high-water-mark ids never touches them; older versions ignore the keys.
    /// </summary>
    private const string UndatedKeyMiddle = "\u0002undated\u0002";

    private readonly List<(string Folder, int Count)> _drafts = new();
    private readonly List<(string Folder, int Count)> _unreadable = new();
    private readonly Dictionary<string, int> _skipReasons = new(StringComparer.Ordinal);   // "ExceptionType: message" → count
    private readonly List<(string Folder, int Count)> _leftOutClasses = new();   // "Folder" here is the item class name
    private IReadOnlyList<string> _unreadableFolders = [];
    private readonly AccountSettings _account;
    private readonly Func<IOutlookSession> _sessionFactory;
    private readonly Func<bool> _outlookRunning;
    private readonly string _tempDir;
    private readonly object _lock = new();
    private Dictionary<string, long> _state = new(StringComparer.Ordinal);
    private IOutlookSession? _session;
    private OutlookStoreInfo? _store;
    private bool _reconnected;

    /// <summary>Uses real Outlook COM.</summary>
    public OutlookComMailSource(AccountSettings account)
        : this(account, () => new OutlookComSession(), null)
    {
    }

    internal OutlookComMailSource(AccountSettings account, Func<IOutlookSession> sessionFactory, string? tempDir, Func<bool>? outlookRunning = null)
    {
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _sessionFactory = sessionFactory;
        _outlookRunning = outlookRunning ?? OutlookRpc.IsOutlookRunning;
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

    /// <summary>Drafts (not archived) and items that could not be read (skipped), see <see cref="ISourceNotes"/>.</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            lock (_lock)
            {
                var notes = new List<string>();
                if (_drafts.Count > 0)
                    notes.Add(Loc.Plural("Source.Drafts", _drafts.Sum(u => u.Count), string.Join(", ", _drafts.Select(u => $"{u.Folder} ({u.Count})"))));
                if (_unreadable.Count > 0)
                    notes.Add(Loc.Plural("Source.Skipped", _unreadable.Sum(u => u.Count), string.Join(", ", _unreadable.Select(u => $"{u.Folder} ({u.Count})"))));
                if (_skipReasons.Count > 0)
                    notes.Add(Loc.Format("Source.SkipReasons", string.Join("; ", _skipReasons.OrderByDescending(r => r.Value).Take(5).Select(r => $"{r.Key} ({r.Value})"))));
                if (_unreadableFolders.Count > 0)
                    notes.Add(Loc.Plural("Source.FoldersUnreadable", _unreadableFolders.Count, string.Join(", ", _unreadableFolders)));
                if (_leftOutClasses.Count > 0)
                    notes.Add(Loc.Plural("Source.ClassesLeftOut", _leftOutClasses.Sum(u => u.Count), string.Join(", ", _leftOutClasses.Select(u => $"{u.Folder} ({u.Count})"))));
                return notes;
            }
        }
    }

    /// <summary>
    /// Runs the enumeration. When Outlook goes away mid-run (RPC server unavailable) the dead session is dropped and, only if an Outlook
    /// process is running again, a new session is opened once and the enumeration goes on from the state reached so far (never starts Outlook).
    /// Otherwise it ends with a <see cref="SourceUnavailableException"/>; the cursor then covers everything handed out before.
    /// </summary>
    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(
        SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_lock)
        {
            _drafts.Clear();
            _unreadable.Clear();
            _skipReasons.Clear();
            _leftOutClasses.Clear();
            _unreadableFolders = [];
            _reconnected = false;
            _state = string.IsNullOrWhiteSpace(cursor?.State)
                ? new Dictionary<string, long>(StringComparer.Ordinal)
                : new Dictionary<string, long>(
                    JsonSerializer.Deserialize<Dictionary<string, long>>(cursor!.State) ?? [], StringComparer.Ordinal);
        }

        while (true)
        {
            var lost = false;
            Exception? cause = null;
            await using (var inner = EnumerateCore(filter, ct).GetAsyncEnumerator(ct))
            {
                while (true)
                {
                    var has = false;
                    try { has = await inner.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (OutlookRpc.IsServerGone(ex)) { lost = true; cause = ex; }
                    if (lost || !has) break;
                    yield return inner.Current;
                }
            }
            if (!lost) yield break;

            DropSession();
            bool again;
            lock (_lock)
            {
                again = !_reconnected;
                _reconnected = true;
            }
            if (again && _outlookRunning()) continue;     // one new session; the state kept so far is the cursor
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), cause);
        }
    }

    /// <summary>Drops a session whose Outlook is gone. Never throws.</summary>
    private void DropSession()
    {
        IOutlookSession? dead;
        lock (_lock)
        {
            dead = _session;
            _session = null;
            _store = null;
        }
        try { dead?.Dispose(); }
        catch (Exception) { /* the server is gone, there is nothing left to release */ }
    }

    private async IAsyncEnumerable<SourceMessage> EnumerateCore(SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        var session = await Task.Run(GetOrCreateSession, ct).ConfigureAwait(false);
        var store = _store!;
        var folders = await Task.Run(() => session.GetMailFolders(store), ct).ConfigureAwait(false);
        lock (_lock) _unreadableFolders = session.UnreadableFolders.ToList();   // replaced, not added, after a reconnect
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

            // Pass 1: items with a receive date, ascending, the cursor is the high-water mark of this pass.
            using (var items = await Task.Run(() => session.GetItems(store, folder, from, filter.OlderThan), ct).ConfigureAwait(false))
            {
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
            NoteCount(_unreadable, folder.Path, items.Skipped);
            lock (_lock) foreach (var (reason, count) in items.SkipReasons) _skipReasons[reason] = _skipReasons.GetValueOrDefault(reason) + count;
            foreach (var (className, count) in items.LeftOutClasses)
                NoteCount(_leftOutClasses, className, count, add: true);
            }

            // Pass 2: items without any receive date (invisible to the Restrict above, they would also push the cursor to year 4501).
            // Archived with their sent date, each once: the EntryID is kept in the cursor. Real drafts (never sent) are counted, not archived.
            var draftCount = 0;
            using (var undated = await Task.Run(() => session.GetUndatedItems(store, folder), ct).ConfigureAwait(false))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = await Task.Run(undated.Next, ct).ConfigureAwait(false);
                    if (item is null) break;
                    if (item.IsDraft) { draftCount++; continue; }

                    var key = folder.Path + UndatedKeyMiddle + item.EntryId;
                    lock (_lock)
                        if (_state.ContainsKey(key)) continue;
                    if (filter.OlderThan is { } limit && item.Received >= limit) continue;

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

                    lock (_lock) _state[key] = item.Received.UtcTicks;
                }
                NoteCount(_unreadable, folder.Path, undated.Skipped, add: true);
                lock (_lock) foreach (var (reason, count) in undated.SkipReasons) _skipReasons[reason] = _skipReasons.GetValueOrDefault(reason) + count;
            }
            NoteCount(_drafts, folder.Path, draftCount);
        }
    }

    /// <summary>Remembers a per-folder count for a notice. A folder that is read again after a reconnect replaces its count.</summary>
    private void NoteCount(List<(string Folder, int Count)> list, string folder, int count, bool add = false)
    {
        lock (_lock)
        {
            var at = list.FindIndex(e => e.Folder == folder);
            var previous = at >= 0 ? list[at].Count : 0;
            if (at >= 0) list.RemoveAt(at);
            var total = add ? previous + count : count;
            if (total > 0) list.Add((folder, total));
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
        try
        {
            await Task.Run(() => session.Delete(store, targets, permanent), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (OutlookRpc.IsServerGone(ex))
        {
            DropSession();
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), ex);
        }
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
        try
        {
            await Task.Run(() => session.ExportMsg(store, entryId, path), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (OutlookRpc.IsServerGone(ex))
        {
            // Outlook went away while exporting. This item is not archived and not blamed (no quarantine); the run ends here and the
            // cursor stays at the last archived item.
            DropSession();
            TryDelete(path);
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), ex);
        }
        catch (Exception)
        {
            // This one item cannot be exported (IRM-protected, corrupt, class without .msg). The exception goes on to the engine, which
            // quarantines the item and carries on with the rest; only a partial file must not stay behind.
            TryDelete(path);
            throw;
        }
        // Deleted when the consumer disposes the stream.
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan | FileOptions.Asynchronous);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* temp file, cleaned up with the temp dir */ }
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
