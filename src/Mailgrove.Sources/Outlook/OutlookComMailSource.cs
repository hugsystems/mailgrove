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
public sealed class OutlookComMailSource : IMailSource, IDeletableSource, IChangingSource, ISourceNotes, ISourceCoverage, IDisposable
{
    /// <summary>Outlook's "no date" is 4501-01-01; anything from this year on is not a real receive date.</summary>
    private const int UndatedFromYear = 4000;

    /// <summary>
    /// The saved cursor stays a flat { key: number } map (older versions read it as such). Key "folder" = high-water mark of the
    /// folder (UTC ticks); key "folder" + separator + EntryID = a mail that was handled at exactly that mark (equal timestamps).
    /// In memory it is kept per folder (<see cref="FolderCursor"/>), so a new mark never searches the keys of all folders.
    /// </summary>
    private const char IdKeySeparator = '\u0001';

    /// <summary>
    /// Items without any receive date (old PST imports) are archived with their sent date and remembered by EntryID:
    /// key = folder + <c>\u0002undated\u0002</c> + EntryID, value = the date used (UTC ticks). A different separator than
    /// <see cref="IdKeySeparator"/>, so the high-water-mark ids are never mixed up with them; older versions ignore the keys.
    /// </summary>
    private const string UndatedKeyMiddle = "\u0002undated\u0002";

    /// <summary>How often an item that the cursor skipped is read again (once per run) before it is given up. It then stays in the notice.</summary>
    internal const int MaxRetryAttempts = 5;

    /// <summary>At most this many skipped items are remembered per folder; the oldest entries are dropped (and named in a notice).</summary>
    internal const int MaxRetriesPerFolder = 5000;

    /// <summary>
    /// Skipped items (the cursor could not read them) are remembered by EntryID and read again at the end of every run, after the new mail of
    /// all folders, because the high-water mark moves past them. An entry goes only when the item is archived, provably gone, of a class that
    /// is not archived, or dropped by <see cref="MaxRetriesPerFolder"/>. Key: folder + <c>\u0002retry\u0002</c> + EntryID, value =
    /// order × 1,000,000 + number of the reason × 10 + failed retries so far (order: rising, the oldest entry is dropped first when the list is full).
    /// </summary>
    private const string RetryKeyMiddle = "\u0002retry\u0002";

    /// <summary>Every reason is stored once: key = <c>\u0002reason\u0002</c> + text ("ExceptionType: message", no mail content), value = its number.</summary>
    private const string ReasonKeyPrefix = "\u0002reason\u0002";

    /// <summary>
    /// Items the retry archived although the mark of their folder is still before their date: key = folder + <c>\u0002done\u0002</c> + EntryID,
    /// value = the receive date (UTC ticks). The retry must not move the mark (mail with an older date may have arrived since the pass over
    /// the folder), so the pass skips these ids instead. They go when the mark is past the date.
    /// </summary>
    private const string DoneKeyMiddle = "\u0002done\u0002";

    private const string NoUsableDate = "The receive date is not usable";
    private const long OrderFactor = 1_000_000;
    private const int MaxReasons = 99_999;

    private sealed class RetryEntry(string id, string folder, long order)
    {
        public string Id { get; } = id;
        public string Folder { get; } = folder;   // where the item was when it was skipped
        public long Order { get; } = order;
        public int Attempts { get; set; }
        public string Reason { get; set; } = "";
    }

    /// <summary>What the cursor knows about one folder.</summary>
    private sealed class FolderCursor
    {
        public long? Mark;
        public HashSet<string> AtMark { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Undated { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RetryEntry> Retries { get; } = new(StringComparer.Ordinal);

        /// <summary>See <see cref="DoneKeyMiddle"/>; the queue has the same ids by date, so dropping them never searches the others.</summary>
        public Dictionary<string, long> Done { get; } = new(StringComparer.Ordinal);
        private readonly PriorityQueue<string, long> _doneByDate = new();

        /// <summary>
        /// Items the dated pass met without a usable date and the undated pass has not seen yet. Saved like entries of the retry list: the mark
        /// may be past them when the run ends before the undated pass.
        /// </summary>
        public HashSet<string> WithoutDate { get; } = new(StringComparer.Ordinal);

        /// <summary>An item with this date was archived by the pass over the folder: moves the mark up (the ids of the old mark no longer matter), never down.</summary>
        public void Archived(string id, long ticks)
        {
            if (Mark is { } m && ticks < m) return;
            if (Mark != ticks) { Mark = ticks; AtMark.Clear(); DropDone(); }
            AtMark.Add(id);
        }

        /// <summary>An item with this date was archived by the retry: the mark stays where it is.</summary>
        public void ArchivedByRetry(string id, long ticks)
        {
            if (Mark is { } m && ticks < m) return;
            if (Mark == ticks) AtMark.Add(id);
            else if (Done.TryAdd(id, ticks)) _doneByDate.Enqueue(id, ticks);
        }

        /// <summary>Drops the ids the mark is past. One at exactly the mark stays: the pass still reads that date.</summary>
        private void DropDone()
        {
            while (_doneByDate.TryPeek(out var id, out var ticks) && ticks < Mark)
            {
                _doneByDate.Dequeue();
                Done.Remove(id);
            }
        }

        /// <summary>The cursor has this item as archived.</summary>
        public bool Knows(string id) => AtMark.Contains(id) || Done.ContainsKey(id) || Undated.ContainsKey(id);
    }

    /// <summary>What one hand-over of an item led to; set while the consumer opens the content.</summary>
    private sealed class HandOver(bool isRetry)
    {
        public bool IsRetry { get; } = isRetry;
        public string? ExportFailure;

        /// <summary>An item of the list whose export failed is not archived. (For every other item the engine keeps the cursor back.)</summary>
        public bool NotArchived => IsRetry && ExportFailure is not null;
    }

    /// <summary>Skipped items of a folder that are not on the list (no readable EntryID, or skipped by the undated pass, which reads them again anyway).</summary>
    private sealed class CountedSkips
    {
        public int Count;
        public Dictionary<string, int> Reasons { get; } = new(StringComparer.Ordinal);
    }

    private Dictionary<string, FolderCursor> _folders = new(StringComparer.Ordinal);
    private Dictionary<string, RetryEntry> _retries = new(StringComparer.Ordinal);      // EntryID → entry, over all folders
    private Dictionary<string, long> _otherKeys = new(StringComparer.Ordinal);          // keys of newer versions, kept as they are
    private long _retryOrder;
    private readonly HashSet<string> _retriedThisRun = new(StringComparer.Ordinal);     // one retry per item and run, also after a reconnect
    private readonly HashSet<string> _failedThisRun = new(StringComparer.Ordinal);      // a failed attempt was counted in this run (once per item)
    private HashSet<string> _listedBefore = new(StringComparer.Ordinal);                // the list of the pass before a pass without a cursor (delete pass)
    private readonly HashSet<string> _notUnreadable = new(StringComparer.Ordinal);      // on the list, but read fine in this run (not due yet, folder left out)
    private readonly List<string> _visited = new();                                     // folders this run looked at, for the notices
    private readonly Dictionary<string, CountedSkips> _counted = new(StringComparer.Ordinal);
    private readonly List<(string Folder, int Count)> _retryDropped = new();
    private readonly List<(string Folder, int Count)> _notFound = new();

    private readonly List<(string Folder, int Count)> _drafts = new();
    private readonly List<(string Folder, int Count)> _leftOutClasses = new();   // "Folder" here is the item class name
    private IReadOnlyList<string> _unreadableFolders = [];
    private readonly AccountSettings _account;
    private readonly Func<IOutlookSession> _sessionFactory;
    private readonly Func<bool> _outlookRunning;
    private readonly string _tempDir;
    private readonly object _lock = new();
    private IOutlookSession? _session;
    private OutlookStoreInfo? _store;
    private bool _reconnected;
    /// <summary>What the items looked like that this enumeration has exported. Only these can be deleted, and only while they still look like that.</summary>
    private readonly Dictionary<string, OutlookStamp> _read = new(StringComparer.Ordinal);
    private HashSet<string> _leftAlone = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public IReadOnlySet<string> LeftAlone { get { lock (_lock) return _leftAlone; } }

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
                return new SourceCursor(_account.Id, JsonSerializer.Serialize(SaveState()));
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
                var unreadable = new List<(string Folder, int Count)>();
                var gaveUp = new List<(string Folder, int Count)>();
                var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var folder in _visited)
                {
                    var entries = _folders.TryGetValue(folder, out var known) ? known.Retries.Values.Where(e => !_notUnreadable.Contains(e.Id)).ToList() : [];
                    foreach (var entry in entries) AddCount(reasons, entry.Reason.Length > 0 ? entry.Reason : "unknown", 1);
                    var counted = _counted.GetValueOrDefault(folder);
                    foreach (var (reason, count) in counted?.Reasons ?? []) AddCount(reasons, reason, count);
                    var total = entries.Count + (counted?.Count ?? 0);
                    if (total > 0) unreadable.Add((folder, total));
                    var given = entries.Count(e => e.Attempts >= MaxRetryAttempts);
                    if (given > 0) gaveUp.Add((folder, given));
                }

                if (_drafts.Count > 0)
                    notes.Add(Loc.Plural("Source.Drafts", _drafts.Sum(u => u.Count), PerFolder(_drafts)));
                if (unreadable.Count > 0)
                    notes.Add(Loc.Plural("Source.Skipped", unreadable.Sum(u => u.Count), PerFolder(unreadable)));
                if (reasons.Count > 0)
                    notes.Add(Loc.Format("Source.SkipReasons", string.Join("; ", reasons.OrderByDescending(r => r.Value).Take(5).Select(r => $"{r.Key} ({r.Value})"))));
                if (gaveUp.Count > 0)
                    notes.Add(Loc.Plural("Source.RetryGaveUp", gaveUp.Sum(u => u.Count), MaxRetryAttempts, PerFolder(gaveUp)));
                if (_notFound.Count > 0)
                    notes.Add(Loc.Plural("Source.RetryNotFound", _notFound.Sum(u => u.Count), PerFolder(_notFound)));
                if (_retryDropped.Count > 0)
                    notes.Add(Loc.Format("Source.RetryDropped", _retryDropped.Sum(u => u.Count), string.Join(", ", _retryDropped.Select(u => u.Folder)), MaxRetriesPerFolder));
                if (_unreadableFolders.Count > 0)
                    notes.Add(Loc.Plural("Source.FoldersUnreadable", _unreadableFolders.Count, string.Join(", ", _unreadableFolders)));
                if (_leftOutClasses.Count > 0)
                    notes.Add(Loc.Plural("Source.ClassesLeftOut", _leftOutClasses.Sum(u => u.Count), PerFolder(_leftOutClasses)));
                return notes;
            }
        }
    }

    /// <summary>False with a folder that could not be opened, or an item that could not be looked at (on the list of the cursor, dropped from it, or only counted).</summary>
    public bool SawEverything
    {
        get { lock (_lock) return _unreadableFolders.Count == 0 && _retries.Count == 0 && _retryDropped.Count == 0 && _counted.Values.All(c => c.Count <= 0); }
    }

    private static string PerFolder(List<(string Folder, int Count)> list) => string.Join(", ", list.Select(u => $"{u.Folder} ({u.Count})"));

    private static void AddCount(Dictionary<string, int> counts, string key, int delta)
    {
        var total = counts.GetValueOrDefault(key) + delta;
        if (total > 0) counts[key] = total; else counts.Remove(key);
    }

    /// <summary>
    /// Runs the enumeration. When Outlook goes away mid-run (RPC server unavailable) the dead session is dropped and, only if an Outlook
    /// process is running again, a new session is opened once and the enumeration goes on from the state reached so far (never starts Outlook).
    /// Otherwise, and when a call runs into its time limit, it ends with a <see cref="SourceUnavailableException"/>; the cursor then covers
    /// everything handed out before.
    /// </summary>
    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(
        SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_lock)
        {
            _drafts.Clear();
            _leftOutClasses.Clear();
            _visited.Clear();
            _counted.Clear();
            _retryDropped.Clear();
            _notFound.Clear();
            _retriedThisRun.Clear();
            _failedThisRun.Clear();
            _notUnreadable.Clear();
            _read.Clear();
            // The delete pass reads everything again from the start, without the cursor. What is on the list then is still marked as such.
            _listedBefore = cursor is null ? _retries.Keys.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            _unreadableFolders = [];
            _reconnected = false;
            LoadState(string.IsNullOrWhiteSpace(cursor?.State) ? [] : JsonSerializer.Deserialize<Dictionary<string, long>>(cursor!.State) ?? []);
        }

        while (true)
        {
            Exception? lost = null;
            TimeoutException? timeout = null;
            await using (var inner = EnumerateCore(filter, ct).GetAsyncEnumerator(ct))
            {
                while (true)
                {
                    var has = false;
                    try { has = await inner.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (OutlookRpc.IsServerGone(ex)) { lost = ex; }
                    catch (TimeoutException ex) { timeout = ex; }
                    if (!has) break;
                    yield return inner.Current;
                }
            }
            if (lost is null && timeout is null) yield break;

            DropSession();
            if (timeout is not null) throw new SourceUnavailableException(timeout.Message, timeout);   // the message names the step that hung
            bool again;
            lock (_lock)
            {
                again = !_reconnected;
                _reconnected = true;
            }
            if (again && _outlookRunning()) continue;     // one new session; the state kept so far is the cursor
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), lost);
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
        lock (_lock) (_unreadableFolders, _allFolders) = (session.UnreadableFolders.ToList(), folders);   // replaced, not added, after a reconnect
        Directory.CreateDirectory(_tempDir);

        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (IsLeftOut(folder, filter)) continue;

            FolderCursor state;
            DateTimeOffset? from;
            lock (_lock)
            {
                state = StateOf(folder.Path);
                from = state.Mark is { } ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
                Visit(folder.Path);
                _counted.Remove(folder.Path);
            }

            // Pass 1: items with a receive date, ascending, the cursor is the high-water mark of this pass.
            using (var items = await Task.Run(() => session.GetItems(store, folder, from, filter.OlderThan), ct).ConfigureAwait(false))
            {
                int registered = 0, withoutDate = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = await Task.Run(items.Next, ct).ConfigureAwait(false);
                    // Skipped items found on the way are on the retry list before the item behind them is handed out (and the mark moves).
                    registered = RegisterSkipped(folder.Path, items, registered);
                    withoutDate = NoteWithoutDate(state, items, withoutDate);
                    if (item is null) break;
                    if (item.Received.Year >= UndatedFromYear) continue;
                    // Usually Outlook has left these out already (see OutlookRestrictFilter).
                    if (filter.OlderThan is { } youngest && item.Received >= youngest) { ReadFine(item.EntryId); continue; }

                    // The Restrict literal is floored to the minute, so Outlook hands back mails the previous run already archived.
                    // A re-exported .msg is NOT byte-identical (measured), so the archive's hash de-duplication would keep a duplicate
                    // every night. Skip what the cursor says was done: exactly at the high-water mark and seen, or older than it and not
                    // on the list of unreadable items (those the mark has passed without archiving them).
                    var receivedTicks = item.Received.UtcTicks;
                    HandOver over;
                    lock (_lock)
                    {
                        if ((receivedTicks == state.Mark && state.AtMark.Contains(item.EntryId)) || state.Done.ContainsKey(item.EntryId))
                        {
                            Forget(item.EntryId);
                            continue;
                        }
                        var listed = _retries.TryGetValue(item.EntryId, out var entry);
                        if (receivedTicks < state.Mark && (!listed || _retriedThisRun.Contains(item.EntryId))) continue;
                        if (listed && IsOver(entry!)) continue;
                        over = new HandOver(listed);
                    }

                    yield return MessageOf(session, store, folder, item, over);

                    lock (_lock)
                    {
                        if (!over.NotArchived) state.Archived(item.EntryId, receivedTicks);
                        HandedOut(item.EntryId, over);
                    }
                }
                CountSkips(folder.Path, items, dated: true);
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
                    HandOver over;
                    lock (_lock)
                    {
                        state.WithoutDate.Remove(item.EntryId);
                        // A draft is not archived, and what is noted here already was: neither needs the list of unreadable items.
                        if (item.IsDraft || state.Undated.ContainsKey(item.EntryId))
                        {
                            Forget(item.EntryId);
                            if (item.IsDraft) draftCount++;
                            continue;
                        }
                        var listed = _retries.TryGetValue(item.EntryId, out var entry);
                        if (listed && IsOver(entry!)) continue;
                        over = new HandOver(listed);
                    }
                    if (filter.OlderThan is { } limit && item.Received >= limit) { ReadFine(item.EntryId); continue; }

                    yield return MessageOf(session, store, folder, item, over);

                    lock (_lock)
                    {
                        if (!over.NotArchived) state.Undated[item.EntryId] = item.Received.UtcTicks;
                        HandedOut(item.EntryId, over);
                    }
                }
                CountSkips(folder.Path, undated, dated: false);
                ListWithoutDate(folder.Path, state, undated);
            }
            TrimRetries(folder.Path);
            NoteCount(_drafts, folder.Path, draftCount);
        }

        await foreach (var message in RetryAsync(session, store, folders, filter, ct).ConfigureAwait(false))
            yield return message;
    }

    /// <summary>
    /// Reads the remembered items again by EntryID, after the new mail of every folder: an item Outlook hangs on ends the run, and by then
    /// everything else is archived. The least tried entries come first, so one that hangs does not hold up the others in the next run.
    /// The item is archived under the folder it is in now; excluded folders and the trash stay left out (it is then kept on the list).
    /// </summary>
    private async IAsyncEnumerable<SourceMessage> RetryAsync(IOutlookSession session, OutlookStoreInfo store,
        IReadOnlyList<OutlookFolderInfo> folders, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        var leftOut = folders.Where(f => IsLeftOut(f, filter)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        List<RetryEntry> entries;
        lock (_lock)
            entries = _retries.Values.Where(e => !leftOut.Contains(e.Folder) && !IsExcluded(e.Folder, filter.ExcludedFolders))
                .OrderBy(e => e.Attempts).ThenBy(e => e.Order).ToList();

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                Visit(entry.Folder);                       // also a folder that no longer exists: its entries belong into the notice
                if (entry.Attempts >= MaxRetryAttempts || !_retriedThisRun.Add(entry.Id)) continue;
            }

            OutlookRetriedItem? retried = null;
            string? failure = null;
            var gone = false;
            try { retried = await Task.Run(() => session.GetItemById(store, entry.Id), ct).ConfigureAwait(false); }
            catch (OutlookItemNotFoundException) { gone = true; }
            catch (Exception ex) when (IsItemReadFailure(ex)) { failure = OutlookSkipReasons.Of(ex); }
            catch (Exception ex) when (ex is TimeoutException || OutlookRpc.IsServerGone(ex))
            {
                RecordRetryFailure(entry, OutlookSkipReasons.Of(ex));    // counts as an attempt, or the item would stop every run
                throw;
            }

            if (failure is not null) { RecordRetryFailure(entry, failure); continue; }
            if (gone)
            {
                Forget(entry.Id);
                NoteCount(_notFound, entry.Folder, 1, add: true);
                continue;
            }
            if (retried is null || retried.Item.IsDraft) { Forget(entry.Id); continue; }   // not a kind of item that is archived

            var item = retried.Item;
            var folder = folders.FirstOrDefault(f => string.Equals(f.FolderId, retried.FolderId, StringComparison.Ordinal))
                         ?? folders.FirstOrDefault(f => string.Equals(f.Path, retried.FolderPath, StringComparison.Ordinal));
            if (folder is null) { RecordRetryFailure(entry, "The folder of the item is not among the mail folders that could be read"); continue; }
            if (IsLeftOut(folder, filter) || (filter.OlderThan is { } limit && item.Received >= limit)) { ReadFine(entry.Id); continue; }

            FolderCursor state;
            var ticks = item.Received.UtcTicks;
            lock (_lock)
            {
                state = StateOf(folder.Path);
                if (retried.Undated ? state.Undated.ContainsKey(item.EntryId)
                        : state.Done.ContainsKey(item.EntryId) || (state.Mark == ticks && state.AtMark.Contains(item.EntryId)))
                {
                    Forget(entry.Id);                      // the cursor has it as archived
                    continue;
                }
            }

            var over = new HandOver(isRetry: true);
            yield return MessageOf(session, store, folder, item, over);

            lock (_lock)
            {
                // The mark stays: mail with an older date may have arrived since the pass over this folder. The next runs skip the item by its id.
                if (!over.NotArchived)
                {
                    if (retried.Undated) state.Undated[item.EntryId] = ticks;
                    else state.ArchivedByRetry(item.EntryId, ticks);
                }
                HandedOut(entry.Id, over);
            }
        }
    }

    /// <summary>
    /// Deleted Items is read only when asked for (account option "Include trash"; the delete pass never asks). A message that a
    /// delete pass moved there is found by the archive's secondary de-duplication (an exported .msg is not byte-identical).
    /// </summary>
    private static bool IsLeftOut(OutlookFolderInfo folder, SourceFilter filter) =>
        (folder.IsDeletedItems && !filter.IncludeTrash) || IsExcluded(folder.Path, filter.ExcludedFolders);

    private SourceMessage MessageOf(IOutlookSession session, OutlookStoreInfo store, OutlookFolderInfo folder, OutlookItemInfo item, HandOver over)
    {
        var entryId = item.EntryId;
        bool isRetry;
        lock (_lock) isRetry = over.IsRetry || _listedBefore.Contains(entryId);
        return new SourceMessage(EnvelopeOf(folder.Path, item), token => ExportAsync(session, store, entryId, over, token), folder.IsDeletedItems, isRetry);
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

    private MessageEnvelope EnvelopeOf(string folderPath, OutlookItemInfo item) => new()
    {
        AccountId = _account.Id,
        FolderPath = folderPath,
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

    // ---- the cursor (see the key constants) ---------------------------------------------------------

    private FolderCursor StateOf(string folder)   // caller holds _lock
    {
        if (!_folders.TryGetValue(folder, out var state)) _folders[folder] = state = new FolderCursor();
        return state;
    }

    private void LoadState(Dictionary<string, long> saved)   // caller holds _lock
    {
        _folders = new Dictionary<string, FolderCursor>(StringComparer.Ordinal);
        _retries = new Dictionary<string, RetryEntry>(StringComparer.Ordinal);
        _otherKeys = new Dictionary<string, long>(StringComparer.Ordinal);
        _retryOrder = 0;

        var reasons = new Dictionary<long, string>();
        var ids = new List<(string Folder, string Id, long Ticks)>();
        var done = new List<(string Folder, string Id, long Ticks)>();
        foreach (var (key, value) in saved)
            if (key.StartsWith(ReasonKeyPrefix, StringComparison.Ordinal)) reasons[value] = key[ReasonKeyPrefix.Length..];
        foreach (var (key, value) in saved)
        {
            if (key.StartsWith(ReasonKeyPrefix, StringComparison.Ordinal)) continue;
            var at = key.AsSpan().IndexOfAny(IdKeySeparator, '\u0002');
            if (at < 0) StateOf(key).Mark = value;
            else if (key[at] == IdKeySeparator) ids.Add((key[..at], key[(at + 1)..], value));
            else if (string.CompareOrdinal(key, at, UndatedKeyMiddle, 0, UndatedKeyMiddle.Length) == 0)
                StateOf(key[..at]).Undated[key[(at + UndatedKeyMiddle.Length)..]] = value;
            else if (string.CompareOrdinal(key, at, DoneKeyMiddle, 0, DoneKeyMiddle.Length) == 0)
                done.Add((key[..at], key[(at + DoneKeyMiddle.Length)..], value));
            else if (string.CompareOrdinal(key, at, RetryKeyMiddle, 0, RetryKeyMiddle.Length) == 0 && value >= 0)
            {
                var entry = new RetryEntry(key[(at + RetryKeyMiddle.Length)..], key[..at], value / OrderFactor)
                {
                    Attempts = (int)(value % 10),
                    Reason = reasons.GetValueOrDefault(value % OrderFactor / 10) ?? "",
                };
                if (entry.Id.Length == 0 || !_retries.TryAdd(entry.Id, entry)) continue;
                StateOf(entry.Folder).Retries[entry.Id] = entry;
                _retryOrder = Math.Max(_retryOrder, entry.Order);
            }
            else _otherKeys[key] = value;
        }
        foreach (var (folder, id, ticks) in ids)
            if (StateOf(folder) is var state && state.Mark == ticks) state.AtMark.Add(id);
        foreach (var (folder, id, ticks) in done) StateOf(folder).ArchivedByRetry(id, ticks);   // drops those the mark is past (1.2.5 may have moved it)
    }

    private Dictionary<string, long> SaveState()   // caller holds _lock
    {
        var saved = new Dictionary<string, long>(_otherKeys, StringComparer.Ordinal);
        var reasons = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (folder, state) in _folders)
        {
            if (state.Mark is { } mark)
            {
                saved[folder] = mark;
                foreach (var id in state.AtMark) saved[folder + IdKeySeparator + id] = mark;
            }
            foreach (var (id, ticks) in state.Undated) saved[folder + UndatedKeyMiddle + id] = ticks;
            foreach (var (id, ticks) in state.Done) saved[folder + DoneKeyMiddle + id] = ticks;
            foreach (var entry in state.Retries.Values)
                saved[folder + RetryKeyMiddle + entry.Id] = entry.Order * OrderFactor + NumberOf(entry.Reason) * 10 + Math.Min(entry.Attempts, 9);
            foreach (var id in state.WithoutDate)
                saved[folder + RetryKeyMiddle + id] = (_retryOrder + 1) * OrderFactor + NumberOf(NoUsableDate) * 10;
        }
        return saved;

        long NumberOf(string reason)   // 0 = no reason
        {
            if (reason.Length == 0) return 0;
            if (reasons.TryGetValue(reason, out var number)) return number;
            if (reasons.Count >= MaxReasons) return 0;
            return saved[ReasonKeyPrefix + reason] = reasons[reason] = reasons.Count + 1;
        }
    }

    // ---- retry list (see RetryKeyMiddle) ----------------------------------------------------------

    /// <summary>The same failures the cursor skips an item on; "Outlook is gone" is not the item's fault and propagates.</summary>
    private static bool IsItemReadFailure(Exception ex) =>
        !OutlookRpc.IsServerGone(ex)
        && ex is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or FormatException;

    private void Visit(string folder)   // caller holds _lock
    {
        if (_visited.Count == 0 || (_visited[^1] != folder && !_visited.Contains(folder))) _visited.Add(folder);
    }

    /// <summary>Takes an item off the list, whatever folder it was remembered for.</summary>
    private void Forget(string id)
    {
        lock (_lock)
            if (_retries.Remove(id, out var entry)) _folders[entry.Folder].Retries.Remove(id);
    }

    /// <summary>The item can be read but is not archived now (too new, folder left out): it stays on the list and is not called unreadable.</summary>
    private void ReadFine(string id)
    {
        lock (_lock) _notUnreadable.Add(id);
    }

    /// <summary>After an item was handed out: it leaves the list, except when its export failed (then it is not archived).</summary>
    private void HandedOut(string id, HandOver over)   // caller holds _lock
    {
        if (!_retries.TryGetValue(id, out var entry)) return;
        _retriedThisRun.Add(id);
        if (over.ExportFailure is { } reason) RecordRetryFailure(entry, reason);
        else Forget(id);
    }

    private void RecordRetryFailure(RetryEntry entry, string reason)
    {
        lock (_lock)
        {
            entry.Reason = reason;
            if (_failedThisRun.Add(entry.Id)) entry.Attempts++;
        }
    }

    /// <summary>Not to be handed out by a pass over a folder: it failed in this run already, or was given up (an export that hangs would end every run).</summary>
    private bool IsOver(RetryEntry entry) => entry.Attempts >= MaxRetryAttempts || _failedThisRun.Contains(entry.Id);   // caller holds _lock

    private bool AddEntry(FolderCursor state, string folder, string id, string reason)   // caller holds _lock
    {
        var entry = new RetryEntry(id, folder, _retryOrder + 1) { Reason = reason };
        if (!_retries.TryAdd(id, entry)) return false;
        state.Retries[id] = entry;
        _retryOrder++;
        return true;
    }

    /// <summary>Remembers the items the dated pass met without a usable date since the last call, until the undated pass has seen them. Returns how many are done.</summary>
    private int NoteWithoutDate(FolderCursor state, IOutlookItemCursor items, int noted)
    {
        var ids = items.WithoutDate;
        if (noted >= ids.Count) return noted;
        lock (_lock)
            for (; noted < ids.Count; noted++)
                if (!state.Undated.ContainsKey(ids[noted]) && !_retries.ContainsKey(ids[noted])) state.WithoutDate.Add(ids[noted]);
        return noted;
    }

    /// <summary>
    /// Items without a usable date that the undated pass did not see either (the date is there, but it is one like 1601): they go on the list, and
    /// the retry archives them in this run with their sent date.
    /// </summary>
    private void ListWithoutDate(string folder, FolderCursor state, IOutlookItemCursor undated)
    {
        lock (_lock)
        {
            foreach (var skipped in undated.SkippedItems) state.WithoutDate.Remove(skipped.EntryId);   // seen, and read again by the next undated pass
            foreach (var id in state.WithoutDate) AddEntry(state, folder, id, NoUsableDate);
            state.WithoutDate.Clear();
        }
    }

    /// <summary>
    /// Puts the skipped items the cursor reported since the last call on the list (one that is on it stays as it is, one the cursor knows as
    /// archived is not needed). Returns how many are done.
    /// </summary>
    private int RegisterSkipped(string folder, IOutlookItemCursor items, int registered)
    {
        var skipped = items.SkippedItems;
        if (registered >= skipped.Count) return registered;
        lock (_lock)
        {
            var state = StateOf(folder);
            for (; registered < skipped.Count; registered++)
            {
                var (id, reason) = skipped[registered];
                if (state.Knows(id)) continue;                                              // archived: nothing to read again
                if (AddEntry(state, folder, id, reason)) _retriedThisRun.Add(id);           // it was just read: the first retry is in the next run
            }
            if (state.Retries.Count > MaxRetriesPerFolder * 2) TrimRetries(folder);   // a huge backlog: do not let the list grow without limit meanwhile
        }
        return registered;
    }

    /// <summary>Counts the skipped items that are not on the list, for the notice. Those on the list are counted from there.</summary>
    private void CountSkips(string folder, IOutlookItemCursor items, bool dated)
    {
        lock (_lock)
        {
            if (!_counted.TryGetValue(folder, out var counted)) _counted[folder] = counted = new CountedSkips();
            counted.Count += items.Skipped;
            foreach (var (reason, count) in items.SkipReasons) AddCount(counted.Reasons, reason, count);
            foreach (var skipped in items.SkippedItems)
            {
                if (!dated && !_retries.ContainsKey(skipped.EntryId)) continue;
                counted.Count--;
                AddCount(counted.Reasons, skipped.Reason, -1);
            }
        }
    }

    /// <summary>Drops the oldest entries of a folder beyond <see cref="MaxRetriesPerFolder"/> and says so in the notice.</summary>
    private void TrimRetries(string folder)
    {
        lock (_lock)
        {
            var entries = StateOf(folder).Retries;
            if (entries.Count <= MaxRetriesPerFolder) return;
            var drop = entries.Values.OrderBy(e => e.Order).Take(entries.Count - MaxRetriesPerFolder).ToList();
            foreach (var entry in drop) Forget(entry.Id);
            NoteCount(_retryDropped, folder, drop.Count, add: true);
        }
    }

    private IReadOnlyList<OutlookFolderInfo> _allFolders = [];

    /// <inheritdoc />
    public async Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct)
    {
        var session = await Task.Run(GetOrCreateSession, ct).ConfigureAwait(false);
        var store = _store!;
        OutlookRetriedItem? found;
        try { found = await Task.Run(() => session.GetItemById(store, item.SourceItemId), ct).ConfigureAwait(false); }
        catch (OutlookItemNotFoundException) { return null; }
        catch (Exception ex) when (OutlookRpc.IsServerGone(ex)) { DropSession(); throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), ex); }
        catch (TimeoutException ex) { DropSession(); throw new SourceUnavailableException(ex.Message, ex); }
        if (found is null) return null;
        OutlookFolderInfo? folder;
        lock (_lock)
            folder = _allFolders.FirstOrDefault(f => string.Equals(f.FolderId, found.FolderId, StringComparison.Ordinal)) ?? _allFolders.FirstOrDefault(f => string.Equals(f.Path, found.FolderPath, StringComparison.Ordinal));
        // Moved since it was listed: the next run finds it where it is now.
        return folder is null || folder.IsDeletedItems || folder.Path != item.FolderPath ? null : MessageOf(session, store, folder, found.Item, new HandOver(isRetry: false));
    }

    /// <inheritdoc />
    public async Task<bool?> ExistsAsync(string sourceItemId, CancellationToken ct)
    {
        var session = await Task.Run(GetOrCreateSession, ct).ConfigureAwait(false);
        var store = _store!;
        try { await Task.Run(() => session.GetItemById(store, sourceItemId), ct).ConfigureAwait(false); return true; }
        catch (OutlookItemNotFoundException) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }                    // when Outlook is gone, the next call says so
    }

    /// <inheritdoc />
    public Task EnsureDeletableAsync(CancellationToken ct) => OpenForDeletingAsync(ct);

    private async Task<(IOutlookSession Session, OutlookStoreInfo Store)> OpenForDeletingAsync(CancellationToken ct)
    {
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
        return (session, store);
    }

    public async Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        lock (_lock) _leftAlone = new HashSet<string>(StringComparer.Ordinal);
        if (items.Count == 0) return;
        if (items.Any(i => i.Source != SourceKind.OutlookStore))
            throw new InvalidOperationException(Loc.Get("Source.OnlyOutlookItems"));
        var (session, store) = await OpenForDeletingAsync(ct).ConfigureAwait(false);
        // Whatever sits in "Deleted Items" (or below it) is never touched: Outlook's Delete() on such an item would remove it for good.
        // The delete pass does not offer them; this is the second lock in case a caller does.
        var trashPaths = (await Task.Run(() => session.GetMailFolders(store), ct).ConfigureAwait(false))
            .Where(f => f.IsDeletedItems).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        List<OutlookDeleteTarget> targets;
        lock (_lock)
        {
            targets = items.Where(i => !trashPaths.Contains(i.FolderPath))
                .Select(i => new OutlookDeleteTarget(i.SourceItemId, i.Date, i.Subject, i.MessageIdHeader, _read.GetValueOrDefault(i.SourceItemId))).ToList();
            // Never read by this source: whatever the caller knows about it, it can have been changed since.
            _leftAlone.UnionWith(targets.Where(t => t.Stamp is null).Select(t => t.EntryId));
            targets.RemoveAll(t => t.Stamp is null);
        }
        if (targets.Count == 0) return;
        try
        {
            var changed = await Task.Run(() => session.Delete(store, targets, permanent), ct).ConfigureAwait(false);
            lock (_lock) _leftAlone.UnionWith(changed);
        }
        catch (Exception ex) when (OutlookRpc.IsServerGone(ex))
        {
            DropSession();
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), ex);
        }
        catch (TimeoutException ex)
        {
            // The session is kept: it is faulted, so the next batch fails at once instead of waiting for the time limit again.
            throw new SourceUnavailableException(ex.Message, ex);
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

    private async Task<Stream> ExportAsync(IOutlookSession session, OutlookStoreInfo store, string entryId, HandOver over, CancellationToken ct)
    {
        var path = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".msg");
        try
        {
            lock (_lock) _read.Remove(entryId);
            var stamp = await Task.Run(() => session.ExportMsg(store, entryId, path), ct).ConfigureAwait(false);
            lock (_lock) _read[entryId] = stamp;
            // Deleted when the consumer disposes the stream. Opened in here: a file that cannot be opened (a virus scanner took it) is a failed export.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan | FileOptions.Asynchronous);
        }
        catch (Exception ex) when (OutlookRpc.IsServerGone(ex))
        {
            // Outlook went away while exporting. This item is not archived and not blamed (no quarantine); the run ends here and the
            // cursor stays at the last archived item. For a remembered item it counts as an attempt, or the item would be first in every run.
            RecordExportOutage(entryId, ex);
            DropSession();
            TryDelete(path);
            throw new SourceUnavailableException(Loc.Get("Source.OutlookLost"), ex);
        }
        catch (TimeoutException ex)
        {
            // Outlook stopped answering while exporting (the session is faulted, every further call fails at once). Not the item's fault:
            // no quarantine, the run ends with the message that names the step, the cursor stays at the last archived item. For a remembered
            // item it counts as an attempt, or it would end every run.
            RecordExportOutage(entryId, ex);
            DropSession();
            TryDelete(path);
            throw new SourceUnavailableException(ex.Message, ex);
        }
        catch (Exception ex)
        {
            over.ExportFailure = OutlookSkipReasons.Of(ex);
            // This one item cannot be exported (IRM-protected, corrupt, class without .msg). The exception goes on to the engine, which
            // quarantines the item and carries on with the rest; only a partial file must not stay behind. For a remembered item the exception
            // says that this source knows of the failure: the list counts it, not the quarantine.
            TryDelete(path);
            if (over.IsRetry && ex is not OperationCanceledException) throw new SourceExportException(ex.Message, ex);
            throw;
        }
    }

    private void RecordExportOutage(string entryId, Exception ex)
    {
        lock (_lock)
            if (_retries.TryGetValue(entryId, out var entry)) RecordRetryFailure(entry, OutlookSkipReasons.Of(ex));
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
