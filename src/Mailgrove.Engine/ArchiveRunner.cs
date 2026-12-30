using Mailgrove.Localization;
using System.Buffers;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>Creates the concrete <see cref="IMailSource"/> for an account (IMAP, Outlook store, PST). Wired by the integrator.</summary>
public interface IMailSourceFactory
{
    IMailSource Create(AccountSettings account);
}

public sealed class DelegateMailSourceFactory(Func<AccountSettings, IMailSource> create) : IMailSourceFactory
{
    public IMailSource Create(AccountSettings account) => create(account);
}

public sealed record RunnerOptions
{
    /// <summary>Flush (seal packs, copy to share) after this many raw bytes. Flushing seals packs, so keep it near the pack size.</summary>
    public long FlushEveryBytes { get; init; } = 512L * 1024 * 1024;
    public TimeSpan FlushEveryInterval { get; init; } = TimeSpan.FromMinutes(30);
    public int IndexBatchSize { get; init; } = 500;
    /// <summary>
    /// Index documents are handed to the index (an upsert, so repeating is safe) as soon as this many are pending, even before the
    /// next store flush. Keeps the full text of a whole 512 MB pack out of memory.
    /// </summary>
    public int MaxPendingIndexDocuments { get; init; } = 2000;
    /// <summary>Same, by text size: characters of body text and attachment names (about 2 bytes each; 32 M = 64 MB).</summary>
    public long MaxPendingIndexTextChars { get; init; } = 32_000_000;
    public int DeleteBatchSize { get; init; } = 100;
}

public sealed record AccountRunOptions
{
    /// <summary>Cursor file key; defaults to the account id. A PST import uses its own key so it never touches the live cursor.</summary>
    public string? CursorKey { get; init; }
    /// <summary>Ignore Retention.ArchiveOlderThanDays (one-off imports archive everything).</summary>
    public bool IgnoreRetention { get; init; }
    public bool AllowDelete { get; init; } = true;
    /// <summary>Only count what would be deleted.</summary>
    public bool DryRunDelete { get; init; }
    /// <summary>
    /// Number of enabled required storage locations (copies that must confirm before anything is deleted). Permanent delete needs at
    /// least 2: with fewer, the run moves to the trash instead. Null = not known (no limit applied, e.g. tests).
    /// </summary>
    public int? RequiredLocations { get; init; }
    /// <summary>
    /// U6: import only mails with an email date from this instant (inclusive). Null = no lower limit. Mails without a date are left out as soon as one limit is set.
    /// </summary>
    public DateTimeOffset? OnlyFrom { get; init; }
    /// <summary>U6: only mails before this instant (exclusive). Null = no upper limit.</summary>
    public DateTimeOffset? OnlyBefore { get; init; }
    /// <summary>
    /// U6: an import runs in parts (it is paused, or an archive run goes first). A cancelled part saves what it did, so the next one goes on
    /// there: Outlook exports a mail with other bytes every time, and without a Message-ID a repeated mail would be archived twice.
    /// </summary>
    public bool ContinuesAfterCancel { get; init; }
}

/// <param name="DeletePassRan">The delete pass of this account started (deleting on, source can delete, not held back).</param>
/// <param name="DeletePassFailed">The pass did not complete cleanly (error, failed batch, unconfirmed or unverifiable mails).</param>
/// <param name="TrashSkipped">
/// Items read from the trash folder that the archive already held (same bytes, or the same message by its Message-ID): skipped completely.
/// They are never counted as <paramref name="Duplicates"/> and get no extra location.
/// </param>
/// <param name="Aborted">An error ended the account before the end of the source (Outlook closed, storage gone): the rest was not read.</param>
public sealed record AccountRunResult(string AccountId, long Added, long Duplicates, long Deleted, long WouldDelete,
    IReadOnlyList<string> Errors, bool Cancelled, bool DeletePassRan = false, bool DeletePassFailed = false, long TrashSkipped = 0, bool Aborted = false);

public sealed record RunReport(RunSummary Summary, long WouldDelete, bool Cancelled, IReadOnlyList<AccountRunResult> Accounts)
{
    /// <summary>At least one account ran its delete pass and none of them had delete errors (the "once a day" clock may start).</summary>
    public bool DeletePassCompleted => Accounts.Any(a => a.DeletePassRan) && !Accounts.Any(a => a.DeletePassFailed);
}

/// <summary>
/// Archives all active accounts: source -> store -> index, flushes regularly, persists the cursor only after a
/// successful flush, and (optionally) deletes archived mail from the source when it is old enough and durable.
/// </summary>
public sealed class ArchiveRunner
{
    private readonly IArchiveStore _store;
    private readonly ISearchIndex _index;
    private readonly IMessageParser _parser;
    private readonly IMailSourceFactory _sources;
    private readonly string _localDataDir;
    private readonly RunnerOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILog _log;
    private readonly CursorStore _cursors;
    private readonly QuarantineStore _quarantine;

    public ArchiveRunner(IArchiveStore store, ISearchIndex index, IMessageParser parser, IMailSourceFactory sources,
        string localDataDir, RunnerOptions? options = null, TimeProvider? clock = null, ILog? log = null)
    {
        _store = store;
        _index = index;
        _parser = parser;
        _sources = sources;
        _localDataDir = localDataDir;
        _options = options ?? new RunnerOptions();
        _clock = clock ?? TimeProvider.System;
        _log = log ?? NullLog.Instance;
        _cursors = new CursorStore(localDataDir, _log);
        _quarantine = new QuarantineStore(localDataDir);
    }

    /// <param name="allowDelete">false: archive only, no deleting from the sources in this run (the coordinator limits deleting to once a day).</param>
    /// <param name="requiredLocations">Number of enabled required storage locations, see <see cref="AccountRunOptions.RequiredLocations"/>.</param>
    public async Task<RunReport> RunAsync(IReadOnlyList<AccountSettings> accounts, bool dryRunDelete = false,
        IProgress<RunProgress>? progress = null, CancellationToken ct = default, bool allowDelete = true, int? requiredLocations = null)
    {
        var started = _clock.GetUtcNow();
        var results = new List<AccountRunResult>();
        var cancelled = false;
        CleanupStaleTempFiles(_localDataDir, _clock.GetUtcNow(), _log);
        var runErrors = new List<string>();
        await RecoverIndexAsync(runErrors, progress, ct);
        foreach (var account in accounts.Where(a => a.Enabled))
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            var result = await RunAccountAsync(account,
                new AccountRunOptions { DryRunDelete = dryRunDelete, AllowDelete = allowDelete, RequiredLocations = requiredLocations }, progress, ct);
            results.Add(result);
            if (result.Cancelled) { cancelled = true; break; }
        }
        // RC1: refresh the configuration backup and the cursor hints on the storage locations (best effort, never throws).
        if (!cancelled) await ConfigBackup.AfterRunAsync(_localDataDir, accounts.Where(a => a.Enabled), _log, _clock, CancellationToken.None);

        var errors = runErrors.Concat(results.SelectMany(r => r.Errors.Select(e => $"{r.AccountId}: {e}"))).ToList();
        var summary = new RunSummary(started, _clock.GetUtcNow(),
            results.Sum(r => r.Added), results.Sum(r => r.Duplicates), results.Sum(r => r.Deleted), errors,
            results.Sum(r => r.WouldDelete));
        return new RunReport(summary, summary.WouldDelete, cancelled, results);
    }

    /// <summary>
    /// A damaged index file was moved aside when the index was opened (see <see cref="IIndexRecovery"/>): rebuild it from the
    /// journal before archiving, and report the run as failed with a plain message. A failed rebuild leaves the flag set, so the next
    /// run tries again.
    /// </summary>
    private async Task RecoverIndexAsync(List<string> runErrors, IProgress<RunProgress>? progress, CancellationToken ct)
    {
        if (_index is not IIndexRecovery { RecoveredFromCorruption: true } recovery) return;
        _log.Warn($"The search index was damaged and was replaced (damaged file kept as '{recovery.CorruptCopyPath}'). Rebuilding it from the journal.");
        runErrors.Add(Loc.Get("Run.IndexDamaged"));
        try
        {
            var rebuilt = await new IndexRebuilder(_store, _index, _parser, _options.IndexBatchSize, _log).RebuildAsync(progress, ct);
            foreach (var e in rebuilt.Errors.Take(5)) _log.Warn("Index rebuild: " + e);
            recovery.AcknowledgeRecovery();
            ArchiveChangeNotice.Clear(_localDataDir);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("The search index could not be rebuilt", ex);
        }
    }

    /// <summary>
    /// Removes what a crashed run left in <c>tmp</c>: delete candidate lists and spool files older than one day (they are only ever
    /// needed during one run). Never throws.
    /// </summary>
    public static void CleanupStaleTempFiles(string localDataDir, DateTimeOffset now, ILog? log = null)
    {
        try
        {
            var dir = Path.Combine(localDataDir, "tmp");
            if (!Directory.Exists(dir)) return;
            foreach (var pattern in new[] { "delete-*.jsonl", "*.tmp" })
                foreach (var file in Directory.EnumerateFiles(dir, pattern))
                {
                    try
                    {
                        if (now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(1)) File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use or locked: next time */ }
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"Temp folder not cleaned ({ex.GetType().Name})");
        }
    }

    /// <summary>Runs one account; errors are isolated and returned in the result instead of being thrown; cancellation is reported via the result.</summary>
    public Task<AccountRunResult> RunAccountAsync(AccountSettings account, AccountRunOptions options,
        IProgress<RunProgress>? progress, CancellationToken ct) =>
        new AccountRun(this, account, options, progress).ExecuteAsync(ct);

    private sealed class AccountRun(ArchiveRunner r, AccountSettings account, AccountRunOptions options, IProgress<RunProgress>? progress)
    {
        /// <summary>This many consecutive unreadable items look like a lost connection, not like broken mails.</summary>
        private const int MaxConsecutiveFailures = 20;
        /// <summary>So many failed exports of retried items are named one by one; the notice of the source counts all of them.</summary>
        private const int MaxReportedRetryErrors = 20;
        private const int MaxReportedDeleteErrors = 5;
        private const int MinDeleteOlderThanDays = 1;
        private const int MinCopiesForPermanentDelete = 2;

        private bool _permanent;
        private long _unverifiable;
        private readonly List<string> _errors = [];
        private readonly List<IndexDocument> _docs = [];
        private readonly List<(string Sha, MessageEnvelope Envelope)> _locations = [];
        private readonly List<SourceMapRecord> _mapNew = [];
        private readonly Dictionary<string, string> _mapNewById = new(StringComparer.Ordinal);   // item id -> hash of the records in _mapNew
        private readonly HashSet<string> _batchShas = [];
        private readonly string _cursorKey = options.CursorKey ?? account.Id;
        private long _added, _duplicates, _deleted, _wouldDelete, _processed, _bytes, _deleteBatchFailures, _docChars, _unconfirmed, _trashSkipped;
        private int _consecutiveFailures, _streakStart, _retryFailures;
        private bool _notesCollected;
        private bool _cursorBlocked, _dirty, _canDelete, _deleteSuspended, _deletePassRan, _deletePassFailed;
        private DateTimeOffset _lastFlush;
        private IMailSource? _source;
        private SourceMap _map = null!;
        private QuarantineTracker _quarantine = null!;
        private RunDedup? _dedup;   // RC1: secondary dedup (Engine/Dedup)
        private IReadOnlyList<SourceMap> _otherRanges = [];   // the same PST file imported with other time ranges
        private readonly HashSet<string> _asked = new(StringComparer.Ordinal), _confirmed = new(StringComparer.Ordinal);   // see IsInArchiveAsync
        /// <summary>So many entries of a source map are checked in the archive at once: one look at the location for all of them, every pack opened once.</summary>
        private const int ConfirmBatch = 500;

        public async Task<AccountRunResult> ExecuteAsync(CancellationToken ct)
        {
            bool cancelled = false, aborted = false;
            try
            {
                // One source instance for enumerating, archiving and deleting: ImapMailSource remembers
                // id -> folder per instance and refuses to delete ids it did not enumerate itself.
                if (account.Kind == SourceKind.Imap && !account.ImapSsl)
                    r._log.Warn($"Account '{account.Id}': IMAP without SSL/TLS, the login and all mail travel unencrypted over the network.");
                _source = r._sources.Create(account);
                _map = new SourceMap(r._localDataDir, _cursorKey);
                _quarantine = await r._quarantine.OpenAsync(_cursorKey, ct);
                _dedup = RunDedup.TryOpen(r._localDataDir, r._index, r._store, r._log);
                if (options.ContinuesAfterCancel) _otherRanges = SourceMap.OpenOtherRanges(r._localDataDir, _cursorKey, r._log);
                await CheckArchiveAsync(ct);
                await ArchiveAsync(ct);
                CollectSourceNotes();   // now: the delete pass enumerates the same source again, which starts its notes afresh
                await DeleteStepAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                aborted = true;
                _errors.Add(ex.Message);
                r._log.Error($"Account '{account.Id}' failed", ex);
            }
            finally
            {
                CollectSourceNotes();
                await FinishAsync();
            }
            return new AccountRunResult(account.Id, _added, _duplicates, _deleted, _wouldDelete, _errors, cancelled, _deletePassRan, _deletePassFailed, _trashSkipped, aborted);
        }

        /// <summary>What the source skipped on purpose (e.g. Outlook items without a date) becomes notices of the run. Once: those of the archive pass.</summary>
        private void CollectSourceNotes()
        {
            if (_notesCollected || _source is not ISourceNotes withNotes) return;
            _notesCollected = true;
            try
            {
                foreach (var note in withNotes.Notes) _errors.Add(RunNotice.Make(note));
            }
            catch (Exception ex)
            {
                r._log.Warn($"Account '{account.Id}': source notes not readable ({ex.GetType().Name})");
            }
        }

        private async Task<string?> ReadArchiveIdAsync(CancellationToken ct)
        {
            string? id = null;
            try { id = await r._store.GetArchiveIdAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                r._log.Warn($"Account '{account.Id}': archive ID not readable ({ex.GetType().Name})");
            }
            if (id is not null) _dedup?.SetArchive(id);
            return id;
        }

        /// <summary>
        /// At the start of a run: does the archive still hold what the source map says? It may have been replaced by an empty folder (with or without
        /// a new archive in it) or restored from an older state. Then the lost mails are forgotten, and the cursor with them, so that the source is
        /// read from the start; what the archive still holds is not opened again (<see cref="SourceMap.Rereading"/>). Nothing is deleted in this
        /// run: first archive, delete in a later one. A location that is unreachable or not completely readable has lost nothing. Asks the store's own
        /// knowledge, not the location.
        /// A map without an archive id (older version) is adopted.
        /// </summary>
        private async Task CheckArchiveAsync(CancellationToken ct)
        {
            var id = await ReadArchiveIdAsync(ct);
            if (_map.ArchiveId is null) { if (id is not null) await _map.SetArchiveIdAsync(id, ct); return; }

            var lost = new HashSet<string>(StringComparer.Ordinal);
            foreach (var portion in _map.ReadHashes())
            {
                ct.ThrowIfCancellationRequested();
                if (await r._store.MissingAsync(portion, ct) is not { } missing)
                {
                    // Nobody can say, so nothing is forgotten and nothing is read again, also when the archive id is another one: a later run decides.
                    r._log.Warn($"Account '{account.Id}': the storage locations did not say completely what they hold (offline, or a journal file is not readable). " +
                                "Whether the archive was replaced is checked again in the next run.");
                    await CheckArchiveBindingAsync(ct);
                    return;
                }
                lost.UnionWith(missing);
            }
            var replaced = id is not null && !string.Equals(_map.ArchiveId, id, StringComparison.Ordinal);
            if (lost.Count == 0 && !replaced) return;

            r._log.Warn($"Account '{account.Id}': the archive in the storage location {(replaced || id is null ? "was replaced" : "was restored from an older state")}, " +
                        $"{lost.Count} known messages are not in it. The source is read again from the start.");
            // In this order: stopped in between, the next run finds the same loss again.
            AtomicFile.TryDelete(r._cursors.PathFor(_cursorKey));
            _map.Rereading = true;
            await _map.ForgetAsync(lost, id, ct);
            _deleteSuspended = true;
            if (lost.Count == 0) return;
            _errors.Add(Loc.Format("Run.ArchiveLost", lost.Count));
            ArchiveChangeNotice.Write(r._localDataDir, r._clock.GetUtcNow(), r._log);
        }

        /// <summary>
        /// The source map is only valid for the archive it was recorded for; a map without id (older version, or a new archive) is adopted. Another
        /// archive id here means that the start of the run could not tell, or that the location changed since. Which mails that archive lacks is not
        /// known, so nothing is forgotten: this run deletes nothing and keeps the old id, and the next one compares (<see cref="CheckArchiveAsync"/>).
        /// The cursor is saved as usual: a loss is found by the map, and this can last for many runs (an offline copy), in each of which new mail
        /// without a Message-ID would be archived again.
        /// </summary>
        private async Task CheckArchiveBindingAsync(CancellationToken ct)
        {
            var id = await ReadArchiveIdAsync(ct);
            if (id is null) return;                                // share unreachable or still without an archive
            if (_map.ArchiveId is null) { await _map.SetArchiveIdAsync(id, ct); return; }
            if (string.Equals(_map.ArchiveId, id, StringComparison.Ordinal)) return;

            if (!_deleteSuspended)
            {
                r._log.Warn($"Account '{account.Id}': the archive in the storage location differs from the last run. Nothing is deleted in this run; the next one checks what is missing.");
                _errors.Add(RunNotice.Make(Loc.Get("Run.ArchiveUnclear")));
            }
            _deleteSuspended = true;
        }

        /// <summary>Persists failure counters / quarantine and releases the map and the source (never throws).</summary>
        private async Task FinishAsync()
        {
            try
            {
                if (_quarantine is not null)
                    foreach (var q in await _quarantine.CommitAsync(r._clock.GetUtcNow(), CancellationToken.None))
                    {
                        _errors.Add(Loc.Format("Run.Quarantine", q.Folder, q.SourceItemId, q.FailedRuns, q.LastError));
                        r._log.Warn($"Account '{account.Id}': item {q.SourceItemId} quarantined");
                    }
            }
            catch (Exception ex)
            {
                r._log.Warn($"Account '{account.Id}': quarantine not saved ({ex.GetType().Name})");
            }

            try { _map?.Dispose(); }
            catch (Exception ex) { r._log.Warn($"Account '{account.Id}': source map not closed ({ex.GetType().Name})"); }
            _dedup?.Dispose();
            foreach (var m in _otherRanges) m.Dispose();

            try
            {
                if (_source is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else if (_source is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception ex)
            {
                r._log.Warn($"Account '{account.Id}': source not closed cleanly ({ex.GetType().Name})");
            }
        }

        private async Task ArchiveAsync(CancellationToken ct)
        {
            var source = _source!;
            var retention = account.Retention;
            var cursor = await r._cursors.LoadAsync(_cursorKey, ct);
            if (options.ContinuesAfterCancel) _processed = cursor?.Processed ?? 0;   // a later part of an import goes on counting
            var filter = new SourceFilter
            {
                OlderThan = !options.IgnoreRetention && retention.ArchiveOlderThanDays > 0
                    ? r._clock.GetUtcNow().AddDays(-retention.ArchiveOlderThanDays)
                    : null,
                ExcludedFolders = account.ExcludedFolders,
                // Account option "Include trash": mail the user deleted before the next run is archived too. Only here: the delete pass
                // (CollectCandidatesAsync) builds its own filter without it, so nothing in the trash is ever a candidate.
                IncludeTrash = account.IncludeTrash,
            };
            // A PST that is archived continuously is deleted from after the retention like any other account, but only when its
            // source can do it (read through Outlook; the rebuild without Outlook cannot). "Alte PST einmalig importieren"
            // (OneTimeImport) and the import-pst command (AllowDelete = false) never delete from the file.
            var allowDelete = options.AllowDelete && !account.OneTimeImport;
            // RC1: after a restore nothing is deleted until the user turned deleting back on (marker file, see DeletePause).
            var restorePaused = allowDelete && retention.DeleteFromSourceAfterArchive && DeletePause.IsActive(r._localDataDir);
            if (restorePaused) r._log.Warn($"Account '{account.Id}': deleting is paused because the archive was restored. Nothing is deleted from the source.");
            _canDelete = allowDelete && retention.DeleteFromSourceAfterArchive && source is IDeletableSource && !_deleteSuspended && !restorePaused;
            if (allowDelete && retention.DeleteFromSourceAfterArchive && source is not IDeletableSource)
                r._log.Warn($"Account '{account.Id}': deleting is on but the source does not support it. Nothing is deleted.");
            if (_deleteSuspended && options.AllowDelete && retention.DeleteFromSourceAfterArchive)
                r._log.Warn($"Account '{account.Id}': the archive was replaced, nothing is deleted from the source in this run (archive again first).");

            var rereading = _map.Rereading;
            _lastFlush = r._clock.GetUtcNow();
            Report("Enumerate", null);
            try
            {
                await foreach (var message in source.EnumerateAsync(cursor, filter, ct).WithCancellation(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    var envelope = message.Envelope;
                    // An item from the list of the source: it may be archived already. Then it is not opened, and the source takes it off the list.
                    // The quarantine does not apply to it: skipping it here would take it off the list as well.
                    if (message.IsRetry && await IsRetryArchivedAsync(envelope, ct))
                    {
                        r._log.Info($"Account '{account.Id}': item {envelope.SourceItemId} is archived already, skipped");
                        continue;
                    }
                    // A later part of an import: the cursor of the last part may be behind (an unreadable mail held it back, or the part ended while
                    // it was saved). What the source map has is not exported again. Only Outlook ids: they name the mail, not its place in the file.
                    if (options.ContinuesAfterCancel && !message.IsRetry && envelope.Source == SourceKind.OutlookStore
                        && await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { } imported && await IsInArchiveAsync(_map, envelope, imported.Sha256, ct))
                    {
                        _processed++;
                        Report("Enumerate", envelope.FolderPath);
                        continue;
                    }
                    // The archive lost some mails and the source is read again: what the map still knows was checked at the start of this run.
                    if (rereading && !message.IsRetry && envelope.Source is SourceKind.OutlookStore or SourceKind.Imap
                        && await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is not null)
                    {
                        _processed++;
                        Report("Enumerate", envelope.FolderPath);
                        continue;
                    }
                    if (!message.IsRetry && _quarantine.IsQuarantined(envelope.FolderPath, envelope.SourceItemId))
                    {
                        r._log.Info($"Account '{account.Id}': item {envelope.SourceItemId} is quarantined, skipped");
                        continue;
                    }

                    // U6: a time range for an import. Mails outside it are read past (the progress counts them) but not archived.
                    if ((options.OnlyFrom is not null || options.OnlyBefore is not null)
                        && !(envelope.Date is { } day && (options.OnlyFrom is null || day >= options.OnlyFrom) && (options.OnlyBefore is null || day < options.OnlyBefore)))
                    {
                        _processed++;
                        Report("Enumerate", envelope.FolderPath);
                        continue;
                    }

                    // The same file was imported with another time range (or as a whole) before: that import has a source map of its own.
                    if (envelope.Source == SourceKind.OutlookStore && await FindInOtherRangeAsync(envelope, ct) is { } there)
                    {
                        RecordInMap(envelope, there);
                        _dirty = true;
                        _duplicates++;
                        _processed++;
                        Report("Enumerate", envelope.FolderPath);
                        continue;
                    }

                    // Source cursors (package C): an item counts as done only after the next MoveNextAsync, and an IMAP
                    // item's content must be opened before it. ProcessAsync opens the content inside this loop body.
                    await ProcessAsync(message, ct);
                    _processed++;
                    Report("Enumerate", envelope.FolderPath);

                    var due = _bytes >= r._options.FlushEveryBytes
                              || r._clock.GetUtcNow() - _lastFlush >= r._options.FlushEveryInterval;
                    if (_dirty && due) await CheckpointAsync(saveCursor: true, ct, itemInHand: true);
                }
                ct.ThrowIfCancellationRequested();
                await CheckpointAsync(saveCursor: true, ct);
                if (rereading && !_cursorBlocked) _map.Rereading = false;
            }
            catch (SourceUnavailableException ex)
            {
                // The source went away (Outlook closed) or stopped answering (a COM call ran into its time limit; its message names the step).
                // What was archived so far stays: flush and save the cursor, which
                // covers exactly the items that were handed over and finished (the failing one is not in it). The next run continues there.
                // Also when only the cursor changed: it counts the failed attempts of an item that Outlook hangs on.
                await SaveProgressAsync(source, cursor, "the source failure");
                r._log.Warn($"Account '{account.Id}': source became unavailable ({ex.InnerException?.GetType().Name ?? ex.GetType().Name}): {ex.Message}");
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && options.ContinuesAfterCancel)
            {
                await SaveProgressAsync(source, cursor, "the pause");
                throw;
            }
        }

        /// <summary>Flushes and saves the cursor when a run ends early. Never throws: what could not be saved is repeated by the next run.</summary>
        private async Task SaveProgressAsync(IMailSource source, SourceCursor? before, string reason)
        {
            if (!_dirty && source.CurrentCursor.State == before?.State) return;
            try { await CheckpointAsync(saveCursor: true, CancellationToken.None); }
            catch (Exception ex)
            {
                r._log.Warn($"Account '{account.Id}': progress before {reason} could not be saved ({ex.GetType().Name}); the next run repeats it");
            }
        }

        /// <summary>Archives one message (content is opened exactly once). Returns its hash, or null if it could not be read.</summary>
        private async Task<string?> ProcessAsync(SourceMessage message, CancellationToken ct)
        {
            var envelope = message.Envelope;
            Stream content;
            try
            {
                content = await Spool.CopyAsync(message.OpenContent, Path.Combine(r._localDataDir, "tmp"), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SourceUnavailableException)
            {
                // (A source that is gone is not the item's fault: it ends the account, see ArchiveAsync.)
                if (message.IsRetry && ex is SourceExportException)
                {
                    // The source knows that this item is not archived and counts the attempt in its cursor: the cursor is saved, no quarantine, and
                    // many of them are no sign of a lost connection.
                    if (++_retryFailures <= MaxReportedRetryErrors) _errors.Add($"{envelope.FolderPath} [{envelope.SourceItemId}]: {ex.Message}");
                    r._log.Warn($"Account '{account.Id}': retried item {envelope.SourceItemId} not readable ({ex.InnerException?.GetType().Name})");
                    return null;
                }
                // Do not advance the cursor past an item we could not read; keep archiving the rest.
                if (_consecutiveFailures == 0) _streakStart = _quarantine.PendingFailureCount;
                // A failure that reaches the limit in this run does not block the cursor: the item is skipped from now on.
                // A retried item always blocks it: its export worked, so the source takes it for archived.
                if (message.IsRetry || !_quarantine.RecordFailure(envelope.FolderPath, envelope.SourceItemId, ex.Message))
                    _cursorBlocked = true;
                _errors.Add($"{envelope.FolderPath} [{envelope.SourceItemId}]: {ex.Message}");
                r._log.Warn($"Account '{account.Id}': item {envelope.SourceItemId} not readable ({ex.GetType().Name})");
                if (++_consecutiveFailures >= MaxConsecutiveFailures)
                {
                    _cursorBlocked = true;
                    _quarantine.DiscardFailuresFrom(_streakStart);
                    throw new IOException(Loc.Format("Run.TooManyUnreadable", MaxConsecutiveFailures));
                }
                return null;
            }

            _consecutiveFailures = 0;
            _quarantine.RecordSuccess(envelope.FolderPath, envelope.SourceItemId);
            await using (content)
            {
                // A mail from the trash is archived only if the archive does not hold it yet (deleted before Mailgrove saw it): when it is
                // known by its bytes or by its Message-ID it is skipped completely, with no extra location and not counted as a duplicate
                // (every mail the retention pass moved to the trash would otherwise raise the duplicates).
                if (message.FromTrash && await KnownToTheArchiveAsync(content, envelope, ct) is { } known && await IsTrustedAsync(message, known, ct))
                {
                    _trashSkipped++;
                    return known;
                }

                // RC1 secondary dedup: new bytes, but the archive already holds this message (e.g. an Outlook .msg exported again).
                if (_dedup is not null && await _dedup.TryResolveAsync(content, envelope, _batchShas, ct) is { } existing && await IsTrustedAsync(message, existing, ct))
                {
                    _duplicates++;
                    _dirty = true;
                    _locations.Add((existing, envelope));
                    RecordInMap(envelope, existing);
                    return existing;
                }

                var put = await r._store.PutAsync(envelope, content, ct);
                // The store has the mail now: a part of an import finishes it, or the next part would not know it and archive it again.
                if (options.ContinuesAfterCancel) ct = CancellationToken.None;
                content.Position = 0;
                _dirty = true;
                _bytes += put.Size;

                var sha = put.Sha256;
                _dedup?.Record(envelope, put.Size, sha);
                var needsDocument = true;
                if (put.WasDuplicate)
                {
                    _duplicates++;
                    if (_batchShas.Contains(sha) || await r._index.ContainsAsync(sha, ct))
                    {
                        _locations.Add((sha, envelope));
                        needsDocument = false;
                    }
                }
                else
                {
                    _added++;
                }

                if (needsDocument)
                {
                    var doc = await BuildDocumentAsync(content, new ArchivedMessage(sha, put.Size, envelope, put.PackId), envelope, ct);
                    _docs.Add(doc);
                    _docChars += doc.BodyText.Length + doc.AttachmentNamesAndText.Length;
                    _batchShas.Add(sha);
                    if (_docs.Count >= r._options.MaxPendingIndexDocuments || _docChars >= r._options.MaxPendingIndexTextChars)
                        await WriteDocumentsAsync(ct);
                }
                // Recorded for every archived message (also duplicates, also when deletion is off): the user may enable it later.
                RecordInMap(envelope, sha);
                return sha;
            }
        }

        private void RecordInMap(MessageEnvelope envelope, string sha)
        {
            _mapNew.Add(new SourceMapRecord(envelope.FolderPath, envelope.SourceItemId, sha, envelope.Date));
            _mapNewById[envelope.SourceItemId] = sha;
        }

        /// <summary>
        /// Is this item of the source's list (<see cref="SourceMessage.IsRetry"/>) archived already? By its id, also under another folder and also
        /// when it was archived in this run: a new export has other bytes, so neither the hash nor (without a Message-ID) the secondary dedup
        /// would recognise it.
        /// </summary>
        private async Task<bool> IsRetryArchivedAsync(MessageEnvelope envelope, CancellationToken ct)
        {
            if (_mapNewById.TryGetValue(envelope.SourceItemId, out var pending)) return await ArchiveHasAsync(pending, ct);
            if (await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { } here) return await ArchiveHasAsync(here.Sha256, ct);
            if (await _map.FindInAnyFolderAsync(envelope.SourceItemId, ct) is not { } moved || !await ArchiveHasAsync(moved.Sha256, ct)) return false;
            RecordInMap(envelope, moved.Sha256);   // the delete pass looks it up under the folder it is in now
            return true;
        }

        /// <summary>For a retried item, what the index knows is no proof either (the archive may have been rolled back); for all others as before.</summary>
        private async Task<bool> IsTrustedAsync(SourceMessage message, string sha, CancellationToken ct) =>
            !message.IsRetry || await ArchiveHasAsync(sha, ct);

        /// <summary>
        /// Does the archive really hold this message? The source map and the index are only claims: the location may have been replaced or restored
        /// from an older state. Any copy counts, also when another required location does not have it yet. When no location can answer, the item is
        /// neither archived twice nor taken for archived: true, but the cursor is not saved.
        /// </summary>
        private async Task<bool> ArchiveHasAsync(string sha, CancellationToken ct)
        {
            if (_batchShas.Contains(sha)) return true;                       // stored in this run, the cursor is saved only after the flush
            try
            {
                if ((await r._store.VerifyDurableOnShareAsync([sha], ct)).Contains(sha)) return true;
                await using var copy = await r._store.OpenAsync(sha, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex is FileNotFoundException && await r._store.GetArchiveIdAsync(ct) is not null
                    && await r._store.MissingAsync([sha], ct) is { Count: > 0 }) return false;     // null: not all journal files could be read
                r._log.Warn($"Account '{account.Id}': the archive did not say whether it holds {sha} ({ex.GetType().Name}); the cursor is not saved");
                _cursorBlocked = true;
                return true;
            }
        }

        /// <summary>
        /// The hash under which another import of the same file has archived this mail, or null. Outlook exports a mail with other bytes every
        /// time, so without a Message-ID nothing else would recognise it. One local lookup per map; the archive is asked in batches.
        /// </summary>
        private async Task<string?> FindInOtherRangeAsync(MessageEnvelope envelope, CancellationToken ct)
        {
            foreach (var map in _otherRanges)
                if (await map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { } entry && await IsInArchiveAsync(map, envelope, entry.Sha256, ct))
                    return entry.Sha256;
            return null;
        }

        /// <summary>
        /// <see cref="ArchiveHasAsync"/> for an entry of a source map, together with the entries that follow it: a large file has many, and one
        /// question per mail would open the location and a pack every time.
        /// </summary>
        private async Task<bool> IsInArchiveAsync(SourceMap map, MessageEnvelope envelope, string sha, CancellationToken ct)
        {
            if (_confirmed.Contains(sha)) return true;
            if (!_asked.Contains(sha))
            {
                var page = map.PageFrom(envelope.FolderPath, envelope.SourceItemId, ConfirmBatch).Where(_asked.Add).ToList();
                if (page.Count > 0) _confirmed.UnionWith(await r._store.VerifyDurableOnShareAsync(page, ct));
                if (_confirmed.Contains(sha)) return true;
            }
            return await ArchiveHasAsync(sha, ct);
        }

        /// <summary>The hash under which the archive already holds this message (same bytes, or the same message by the secondary dedup), or null.</summary>
        private async Task<string?> KnownToTheArchiveAsync(Stream content, MessageEnvelope envelope, CancellationToken ct)
        {
            if (_dedup is not null && await _dedup.TryResolveAsync(content, envelope, _batchShas, ct) is { } existing) return existing;
            content.Position = 0;
            string sha;
            try { sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(content, ct)).ToLowerInvariant(); }
            finally { content.Position = 0; }
            return _batchShas.Contains(sha) || await r._index.ContainsAsync(sha, ct) && await RunDedup.IsHeldAsync(r._store, sha, ct) ? sha : null;
        }

        private async Task<IndexDocument> BuildDocumentAsync(Stream content, ArchivedMessage archived, MessageEnvelope envelope, CancellationToken ct)
        {
            try
            {
                var parsed = r._parser.Parse(content, envelope.Format, envelope);
                var names = string.Join(' ', parsed.Attachments.Select(a => a.FileName));
                var text = await AttachmentIndexText.ExtractAsync(r._parser, content, envelope.Format, r._log, $"Account '{account.Id}': item {envelope.SourceItemId}", ct);
                return new IndexDocument(archived, parsed.TextBody, AttachmentIndexText.Combine(names, text));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Still searchable by header data; the raw message is archived regardless.
                r._log.Warn($"Account '{account.Id}': item {envelope.SourceItemId} not parsable ({ex.GetType().Name})");
                return new IndexDocument(archived, "", "");
            }
        }

        /// <summary>
        /// Flush the store, apply the index batch, record the source map, and only then persist the cursor
        /// (not in the delete pass: it enumerates from the start and must not touch the live cursor).
        /// </summary>
        /// <param name="itemInHand">Called between two items: the cursor of the source does not cover the last one yet, so it does not count either.</param>
        private async Task CheckpointAsync(bool saveCursor, CancellationToken ct, bool itemInHand = false)
        {
            Report("Flush", null);
            var cursor = saveCursor ? _source!.CurrentCursor : null;
            if (cursor is not null && options.ContinuesAfterCancel) cursor = cursor with { Processed = itemInHand ? _processed - 1 : _processed };
            await r._store.FlushAsync(ct);

            await WriteDocumentsAsync(ct);
            foreach (var (sha, envelope) in _locations)
                await r._index.AddLocationAsync(sha, envelope, ct);

            await CheckArchiveBindingAsync(ct);
            await _map.SetBatchAsync(_mapNew, ct);
            if (cursor is not null && !_cursorBlocked)
                await r._cursors.SaveAsync(_cursorKey, cursor, ct);

            _docs.Clear();
            _locations.Clear();
            _mapNew.Clear();
            _mapNewById.Clear();
            _batchShas.Clear();
            _bytes = 0;
            _dirty = false;
            _lastFlush = r._clock.GetUtcNow();
        }

        /// <summary>Hands the pending documents to the index in batches and drops them from memory.</summary>
        private async Task WriteDocumentsAsync(CancellationToken ct)
        {
            var size = Math.Max(1, r._options.IndexBatchSize);
            for (var i = 0; i < _docs.Count; i += size)
                await r._index.AddAsync(_docs.GetRange(i, Math.Min(size, _docs.Count - i)), ct);
            _docs.Clear();
            _docChars = 0;
        }

        /// <summary>
        /// A message to delete, as written to the temp file: where it is (folder, item id, source folder name) and its archive hash.
        /// No subject, sender or recipients: the temp file must not hold readable mail data if a run crashes. The envelope the source
        /// checks against is rebuilt from the index just before deleting (see <see cref="HydrateAsync"/>).
        /// </summary>
        private sealed record Candidate(string Folder, string? FolderId, string ItemId, SourceKind Source, string Sha);

        /// <summary>
        /// Delete pass. Enumerates the source with OlderThan = now - DeleteOlderThanDays from the start (envelopes only;
        /// known messages are never opened), archives what has no mapping yet, and deletes in batches only what the
        /// store reports as durable after a flush. Candidates are spooled to a temp file so nothing is deleted while the
        /// source enumerates (COM/IMAP enumerations are not safe against concurrent removal) and memory stays flat.
        /// </summary>
        private async Task DeleteStepAsync(CancellationToken ct)
        {
            if (!_canDelete || _deleteSuspended) return;
            var deletable = (IDeletableSource)_source!;
            // Never below one day: 0 (or less) would delete everything archived, including yesterday's mail.
            var days = Math.Max(MinDeleteOlderThanDays, account.Retention.DeleteOlderThanDays);
            var threshold = r._clock.GetUtcNow().AddDays(-days);
            var spill = Path.Combine(r._localDataDir, "tmp", $"delete-{Guid.NewGuid():N}.jsonl");
            // Permanent delete leaves no second chance in the source, so it needs at least two required copies of the archive.
            _permanent = account.Retention.PermanentDelete;
            if (_permanent && options.RequiredLocations is < MinCopiesForPermanentDelete)
            {
                _permanent = false;
                _errors.Add(RunNotice.Make(Loc.Format("Run.PermanentNeedsTwoCopies", options.RequiredLocations)));
                r._log.Warn($"Account '{account.Id}': permanent delete needs at least {MinCopiesForPermanentDelete} required storage locations, moving to the trash instead.");
            }
            _deletePassRan = true;
            Report("Delete", null);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(spill)!);
                await CollectCandidatesAsync(spill, threshold, ct);
                if (_dirty) await CheckpointAsync(saveCursor: false, ct);
                await DeleteCandidatesAsync(spill, deletable, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _deletePassFailed = true;
                _errors.Add(Loc.Format("Run.DeleteAborted", ex.Message));
                r._log.Error($"Account '{account.Id}': deleting failed", ex);
            }
            finally
            {
                AtomicFile.TryDelete(spill);
            }
            if (_deleteBatchFailures > 0 || _unconfirmed > 0 || _unverifiable > 0) _deletePassFailed = true;
            if (_unconfirmed > 0)
                _errors.Add(Loc.Format("Run.Unconfirmed", _unconfirmed));
            if (_deleteBatchFailures > MaxReportedDeleteErrors)
                _errors.Add(Loc.Format("Run.DeleteBatchesMore", _deleteBatchFailures - MaxReportedDeleteErrors));
        }

        private async Task CollectCandidatesAsync(string spill, DateTimeOffset threshold, CancellationToken ct)
        {
            // IncludeTrash stays false on purpose: the trash is never a delete candidate (nothing there is deleted or moved).
            var filter = new SourceFilter { OlderThan = threshold, ExcludedFolders = account.ExcludedFolders, IncludeTrash = false };
            await using var writer = new StreamWriter(spill, false, new System.Text.UTF8Encoding(false));
            await foreach (var message in _source!.EnumerateAsync(null, filter, ct).WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();
                var envelope = message.Envelope;
                // The source filter is advisory; never delete something without a date or younger than the limit.
                if (envelope.Date is not { } date || date >= threshold) continue;
                if (_quarantine.IsQuarantined(envelope.FolderPath, envelope.SourceItemId)) continue;

                var known = await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct);
                // Still on the list of the source and not archived: the archive pass takes care of it. Tried here as well, it would count twice,
                // go into the quarantine, and many of them would end the pass.
                if (known is null && message.IsRetry) continue;
                var sha = known?.Sha256 ?? await ProcessAsync(message, ct);
                if (sha is null) continue;

                await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(
                    new Candidate(envelope.FolderPath, envelope.SourceFolderId, envelope.SourceItemId, envelope.Source, sha),
                    SettingsService.CompactJsonOptions));
                Report("Delete", envelope.FolderPath);

                var due = _bytes >= r._options.FlushEveryBytes
                          || r._clock.GetUtcNow() - _lastFlush >= r._options.FlushEveryInterval;
                if (_dirty && due) await CheckpointAsync(saveCursor: false, ct);
            }
        }

        private async Task DeleteCandidatesAsync(string spill, IDeletableSource deletable, CancellationToken ct)
        {
            using var reader = new StreamReader(spill);
            var batch = new List<Candidate>();
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                var candidate = System.Text.Json.JsonSerializer.Deserialize<Candidate>(line, SettingsService.JsonOptions);
                if (candidate is null) continue;
                batch.Add(candidate);
                if (batch.Count < r._options.DeleteBatchSize) continue;
                if (!await DeleteBatchAsync(batch, deletable, ct)) return;
                batch.Clear();
            }
            if (batch.Count > 0) await DeleteBatchAsync(batch, deletable, ct);
        }

        /// <summary>Returns false when the share could not confirm the batch (outage): the pass must stop.</summary>
        private async Task<bool> DeleteBatchAsync(List<Candidate> batch, IDeletableSource deletable, CancellationToken ct)
        {
            // A failing flush (share gone) aborts the whole step: durability cannot be established.
            await r._store.FlushAsync(ct);
            if (_deleteSuspended) return false;                    // the archive was replaced while candidates were collected

            // The local cache is only a claim. Every batch is re-checked against the share itself (share reachable, same
            // archive, pack and journal present); only confirmed hashes are deleted.
            var claimed = new List<Candidate>();
            var stale = new List<Candidate>();     // the store does not know them as durable: the mapping may be stale
            foreach (var c in batch)
            {
                if (await r._store.IsDurableAsync(c.Sha, ct)) claimed.Add(c);
                else { stale.Add(c); _unconfirmed++; }
            }
            var confirmed = claimed.Count == 0
                ? new HashSet<string>()
                : await r._store.VerifyDurableOnShareAsync(claimed.Select(c => c.Sha).ToList(), ct);

            var outage = false;
            var ids = new List<MessageEnvelope>();
            foreach (var c in claimed)
            {
                if (confirmed.Contains(c.Sha))
                {
                    // The source compares this envelope with the message it is about to delete (content check), so it is
                    // rebuilt from the index. Without it nothing can be compared: the mail stays and is retried in a later run.
                    if (await HydrateAsync(c, ct) is { } envelope) ids.Add(envelope);
                    else
                    {
                        _unverifiable++;
                        r._log.Warn($"Account '{account.Id}': item {c.ItemId} is not in the search index, not deleted this time");
                    }
                    continue;
                }
                _unconfirmed++;
                // Dropped by the store during the check (pack/journal gone, share reset): stale mapping. Still claimed: an outage.
                if (await r._store.IsDurableAsync(c.Sha, ct)) outage = true;
                else stale.Add(c);
            }
            // Forget the mappings of what the archive has lost, so the next delete pass archives these mails from the source again. Not confirmed alone
            // is no loss: a journal file may be unreadable right now, or only one of several copies lacks the mail (it is filled from the others).
            if (stale.Count > 0 && await r._store.MissingAsync(stale.Select(c => c.Sha).ToHashSet(StringComparer.Ordinal), ct) is { Count: > 0 } lost)
                foreach (var c in stale.Where(c => lost.Contains(c.Sha)))
                    await _map.RemoveAsync(c.Folder, c.ItemId, ct);
            if (outage) _deletePassFailed = true;

            if (ids.Count == 0) return !outage;

            if (options.DryRunDelete)
            {
                _wouldDelete += ids.Count;
                Report("Delete", null);
                return !outage;
            }

            try
            {
                await deletable.DeleteAsync(ids, _permanent, ct);
                _deleted += ids.Count;
                Report("Delete", null);
                // They are no longer in the mailbox folders they were in (a mail moved to the trash is read again there as a new item).
                try { await _map.MarkGoneAsync(ids.Select(e => (e.FolderPath, e.SourceItemId)).ToList(), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    r._log.Warn($"Account '{account.Id}': deleted items not marked in the source map ({ex.GetType().Name})");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Isolated per batch: the items stay in the source and are found again by the next run.
                if (++_deleteBatchFailures <= MaxReportedDeleteErrors)
                    _errors.Add(Loc.Format("Run.DeleteBatchFailed", ids.Count, ex.Message));
                r._log.Error($"Account '{account.Id}': delete batch failed", ex);
            }
            return !outage;
        }

        /// <summary>The envelope for the source's content check: location from the candidate, subject/date/Message-ID/size from the index.</summary>
        private async Task<MessageEnvelope?> HydrateAsync(Candidate c, CancellationToken ct)
        {
            var archived = await r._index.GetAsync(c.Sha, ct);
            if (archived is null) return null;
            return archived.Envelope with
            {
                AccountId = account.Id,
                FolderPath = c.Folder,
                SourceFolderId = c.FolderId,
                SourceItemId = c.ItemId,
                Source = c.Source,
            };
        }

        private void Report(string phase, string? item) =>
            progress?.Report(new RunProgress(account.Id, phase, phase == "Delete" ? _deleted + _wouldDelete : _processed, null, item));
    }
}

/// <summary>Copies a source stream to a seekable buffer: memory up to 8 MB, otherwise a self-deleting temp file.</summary>
internal static class Spool
{
    private const int MemoryLimit = 8 * 1024 * 1024;

    public static async Task<Stream> CopyAsync(Func<CancellationToken, Task<Stream>> open, string tempDir, CancellationToken ct)
    {
        await using var source = await open(ct);
        var memory = new MemoryStream();
        Stream target = memory;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (ReferenceEquals(target, memory) && memory.Length + read > MemoryLimit)
                {
                    Directory.CreateDirectory(tempDir);
                    var file = new FileStream(Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".tmp"),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                        FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                    memory.Position = 0;
                    await memory.CopyToAsync(file, ct);
                    await memory.DisposeAsync();
                    target = file;
                }
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            target.Position = 0;
            return target;
        }
        catch
        {
            await target.DisposeAsync();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
