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
    /// <summary>The same for emails that are read again first (Outlook). Smaller, because what was read and not deleted yet is read once more after a run that was stopped.</summary>
    public int ReadBatchSize { get; init; } = 25;
    /// <summary>
    /// Emails that an earlier version took for duplicates without a look at their content are read again: at most so many, so many bytes and so long per account and run. The next run goes on.
    /// (An import of a PST file has no limit: somebody started it for that.)
    /// </summary>
    public int RecheckItemsPerRun { get; init; } = 2000;
    public long RecheckBytesPerRun { get; init; } = 512L * 1024 * 1024;
    public TimeSpan RecheckTimePerRun { get; init; } = TimeSpan.FromMinutes(10);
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

/// <summary>An import that does not run by itself, and how many of its emails may be missing (<see cref="ArchiveRunner"/>, <c>RecheckAsync</c>). Both names as in the source map file.</summary>
public sealed record OpenImport(string Key, string Account, long Emails);

public sealed record RunReport(RunSummary Summary, long WouldDelete, bool Cancelled, IReadOnlyList<AccountRunResult> Accounts)
{
    /// <summary>Imports of PST files that should be repeated. Each one is reported once, and again when the number changes.</summary>
    public IReadOnlyList<OpenImport> OpenImports { get; init; } = [];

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
        ForgetFacts();
        await ArchiveDeduplicator.FinishStoppedAsync(_localDataDir, _store, _index, _parser, _log, ct);
        foreach (var account in accounts.Where(a => a.Enabled))
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            var result = await RunOneAsync(account,
                new AccountRunOptions { DryRunDelete = dryRunDelete, AllowDelete = allowDelete, RequiredLocations = requiredLocations }, progress, ct);
            results.Add(result);
            if (result.Cancelled) { cancelled = true; break; }
        }
        var openImports = cancelled ? [] : await FindOpenImportsAsync(ct);
        ForgetFacts();
        // RC1: refresh the configuration backup and the cursor hints on the storage locations (best effort, never throws).
        if (!cancelled) await ConfigBackup.AfterRunAsync(_localDataDir, accounts.Where(a => a.Enabled), _log, _clock, CancellationToken.None);

        var errors = runErrors.Concat(results.SelectMany(r => r.Errors.Select(e => $"{r.AccountId}: {e}"))).ToList();
        var summary = new RunSummary(started, _clock.GetUtcNow(),
            results.Sum(r => r.Added), results.Sum(r => r.Duplicates), results.Sum(r => r.Deleted), errors,
            results.Sum(r => r.WouldDelete));
        return new RunReport(summary, summary.WouldDelete, cancelled, results) { OpenImports = openImports };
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
    public async Task<AccountRunResult> RunAccountAsync(AccountSettings account, AccountRunOptions options,
        IProgress<RunProgress>? progress, CancellationToken ct)
    {
        ForgetFacts();
        try { return await RunOneAsync(account, options, progress, ct); }
        finally { ForgetFacts(); }
    }

    private Task<AccountRunResult> RunOneAsync(AccountSettings account, AccountRunOptions options, IProgress<RunProgress>? progress, CancellationToken ct) =>
        new AccountRun(this, account, options, progress).ExecuteAsync(ct);

    // What the journal says, read at most once per run and only when a local file does not know it (after an update, or when dedup.db is new).
    private JournalFacts? _facts;
    private bool _factsRead;

    private void ForgetFacts() => (_facts, _factsRead) = (null, false);

    private async Task<JournalFacts?> FactsAsync(CancellationToken ct)
    {
        if (!_factsRead) (_facts, _factsRead) = (await JournalFacts.ReadAsync(_store, _log, ct), true);
        return _facts;
    }

    /// <summary>
    /// Compares the entries that an earlier version wrote with the journal. Every email that was stored, and every place of one, has a line there with the item it is about. Up to 1.3.0
    /// an email that was only taken for a duplicate got none. False: the journal cannot be read now, so nobody knows.
    /// </summary>
    private async Task<bool> TestAsync(SourceMap map, string key, CancellationToken ct)
    {
        if (!map.HasUntested) return true;
        if (await FactsAsync(ct) is not { } facts) return false;
        var account = SourceMap.AccountOf(SourceMap.FileNameOf(key));
        map.Test((folder, id, sha) => facts.Names(account, folder, id, sha), ct);
        _log.Info($"Source map '{key}': {map.Rechecks.Open} entries of an earlier version have no line in the journal and are read again");
        return true;
    }

    /// <summary>Completed imports do not run again by themselves. Never throws: this is only a hint.</summary>
    private async Task<IReadOnlyList<OpenImport>> FindOpenImportsAsync(CancellationToken ct)
    {
        var found = new List<OpenImport>();
        foreach (var (key, account) in SourceMap.Imports(_localDataDir))
        {
            try
            {
                using var map = new SourceMap(_localDataDir, key);
                if (!await TestAsync(map, key, ct)) return found;
                var open = map.Rechecks.Open;
                if (open == map.RecheckReported) continue;
                map.RecheckReported = open;
                if (open > 0) found.Add(new OpenImport(key, account, open));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _log.Warn($"Source map '{key}' not checked ({ex.GetType().Name}): {ex.Message}");
            }
        }
        return found;
    }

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
        private readonly List<(string Sha, MessageEnvelope Envelope, MailMarks Marks)> _notes = [];   // marks that were noted and are not in the index yet
        private MarksLedger? _ledger;                                                          // from the delete pass on: what the journals say about marks
        private bool _deleting;
        private readonly List<SourceMapRecord> _mapNew = [];
        private readonly List<SourceMapRecord> _mapRead = [];                                  // those of _mapNew whose content was read in this run (Outlook: the id is unique in the whole source)
        private readonly Dictionary<string, string> _readNow = new(StringComparer.Ordinal);       // item id -> hash of the records in _mapNew whose content was read in this run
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
                if (_map.IsNew && !File.Exists(r._cursors.PathFor(_cursorKey))) _map.CaughtUp = true;   // a new account
                _quarantine = await r._quarantine.OpenAsync(_cursorKey, ct);
                _dedup = RunDedup.TryOpen(r._localDataDir, r._index, r._store, r._parser, r._log);
                await CheckArchiveAsync(ct);
                if (_dedup is not null) await _dedup.PrepareAsync(() => r.FactsAsync(ct));
                await TestMapsAsync(ct);
                await ArchiveAsync(ct);
                CollectSourceNotes();   // now: the delete pass enumerates the same source again, which starts its notes afresh
                await DeleteStepAsync(ct);
                await RecheckAsync(ct);   // last: the delete pass asks the source for what the archive pass had on its list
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
                ReportRechecks();
                foreach (var damage in _dedup?.Damages ?? []) _errors.Add(RunNotice.Make(damage));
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
                        && await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { IsProven: true } imported && await IsInArchiveAsync(_map, envelope, imported.Sha256, ct))
                    {
                        _processed++;
                        Report("Enumerate", envelope.FolderPath);
                        continue;
                    }
                    // The archive lost some mails and the source is read again: what the map still knows was checked at the start of this run.
                    if (rereading && !message.IsRetry && envelope.Source is SourceKind.OutlookStore or SourceKind.Imap
                        && await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { IsProven: true })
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
                        RecordInMap(envelope, there, contentRead: false);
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
            await using (content) return await StoreAsync(message, content, ct);
        }

        /// <summary>Archives a message whose content is here: under the hash of a copy with the same content, or by itself. The source map gets a proven entry.</summary>
        private async Task<string> StoreAsync(SourceMessage message, Stream content, CancellationToken ct)
        {
            var envelope = message.Envelope;
            {
                var entry = await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct);
                var knownAs = entry?.Sha256;
                // An item of the list of the source that was archived in another folder: compared with that copy first, because a new export has other bytes and there may be no Message-ID.
                var compareWith = knownAs ?? (message.IsRetry && envelope.Source == SourceKind.OutlookStore && await _map.FindInAnyFolderAsync(envelope.SourceItemId, ct) is { IsProven: true } moved ? moved.Sha256 : null);
                // A mail from the trash is archived only if the archive does not hold it yet (deleted before Mailgrove saw it): when it is
                // known by its bytes or by its Message-ID it is skipped completely, with no extra location and not counted as a duplicate
                // (every mail the retention pass moved to the trash would otherwise raise the duplicates).
                if (message.FromTrash && entry is not { IsProven: false } && await KnownToTheArchiveAsync(content, envelope, compareWith, ct) is { } known && await IsTrustedAsync(message, known, ct)
                    && (_dedup is null || _batchShas.Contains(known) || await _dedup.IsShownInAsync(known, account.Id, ct))   // only another account has it: shown here too
                    && !await HasNewMarksAsync(known, envelope, ct)                                                           // marked, and deleted before the next run: only here it can be seen
                    && !(await DeliveredToAsync(known, envelope, ct)).MustBeNoted)                                            // delivered to another address, and only this copy says so
                {
                    _trashSkipped++;
                    return known;
                }

                // RC1 secondary dedup: new bytes, but the archive already holds this message (e.g. an Outlook .msg exported again).
                if (_dedup is not null && await _dedup.TryResolveAsync(content, envelope, _batchShas, ct, compareWith) is { } existing && await IsTrustedAsync(message, existing, ct))
                {
                    _duplicates++;
                    _dirty = true;
                    // Into the journal as well, or a rebuilt index would not know this place. Once: Outlook hands out the newest item in every run.
                    var marks = await MarksToNoteAsync(existing, envelope, ct);
                    var (place, mustBeNoted) = await DeliveredToAsync(existing, envelope, ct);
                    if (knownAs != existing || entry is { IsProven: false } || marks is not null || mustBeNoted) await LocateAsync(existing, place, marks, ct);
                    _locations.Add((existing, place));
                    _dedup.Placed(existing, envelope);
                    RecordInMap(envelope, existing, contentRead: true);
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
                _dedup?.Placed(sha, envelope);
                var needsDocument = true;
                if (put.WasDuplicate)
                {
                    _duplicates++;
                    if (_batchShas.Contains(sha) || await r._index.ContainsAsync(sha, ct))
                    {
                        _locations.Add((sha, envelope));
                        needsDocument = false;
                    }
                    // The very bytes are known, and with them the marks in the file. Something else can be noted for this place.
                    if (await MarksToNoteAsync(sha, envelope, ct) is { } marks) await LocateAsync(sha, envelope, marks, ct);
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
                RecordInMap(envelope, sha, contentRead: true);
                return sha;
            }
        }

        /// <summary>A further line in the journal for this place. It holds the marks as well when they must be noted.</summary>
        private async Task LocateAsync(string sha, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct)
        {
            await r._store.LocateAsync(sha, envelope with { Size = null }, marks, ct);
            _dirty = true;
            if (marks is not null) _notes.Add((sha, envelope, marks));
            _ledger?.Written(sha, envelope, marks);
        }

        /// <summary>
        /// The place of an item that the archive holds as another copy, with the addresses that only this copy names: its headers are stored nowhere. <c>MustBeNoted</c>: no line about a folder of this account says
        /// one of them yet. When nothing else is to be written, a line is written for that alone, and only once.
        /// </summary>
        private async Task<(MessageEnvelope Place, bool MustBeNoted)> DeliveredToAsync(string sha, MessageEnvelope envelope, CancellationToken ct)
        {
            if (_dedup is null || await _dedup.FurtherAddressesAsync(sha, envelope, ct) is not { } further) return (envelope, false);
            var place = envelope with { DeliveredTo = further };
            if (_deleting) return (place, (await LedgerAsync(ct)).LacksAddress(sha, envelope.AccountId, further));
            var noted = r._index is IMarksIndex index ? await index.GetDeliveredToAsync(sha, envelope.AccountId, ct) : [];
            var waiting = _locations.Where(l => l.Sha == sha && l.Envelope.AccountId == envelope.AccountId).SelectMany(l => l.Envelope.DeliveredTo ?? []);
            return (place, DeliveryAddresses.Without(further, noted, waiting) is not null);
        }

        /// <summary>
        /// The marks of the item that was just read, when the archive does not know them for this place: neither the file nor a note says the same. Null: nothing to do. The file in the archive
        /// never changes, so this is all that is written when an email was only flagged or got a category.
        /// </summary>
        private async Task<MailMarks?> MarksToNoteAsync(string sha, MessageEnvelope envelope, CancellationToken ct)
        {
            if (_dedup is not { CanCompare: true } || envelope.Format != MessageFormat.Msg) return null;
            var inFile = await _dedup.MarksInFileAsync(sha, envelope.Format, ct);
            if ((_dedup.MarksOf(envelope) ?? inFile) is not { } now) return null;
            var noted = _deleting ? (await LedgerAsync(ct)).NotesOf(sha) : await NotedAsync(sha, ct);
            MailMarks? NewState(bool otherCopies) => _deleting ? _ledger!.NewState(sha, envelope.AccountId, now, inFile, otherCopies) : MailMarks.NewState(now, inFile, envelope.AccountId, noted, otherCopies);
            var (alone, together) = (NewState(false), NewState(true));
            // Only when it makes a difference the source is asked.
            var next = alone?.Key == together?.Key ? alone : await HasOtherCopiesAsync(sha, envelope, ct) ? together : alone;
            return next?.SeenAfter(r._clock.GetUtcNow(), noted);
        }

        /// <summary>
        /// Has this account another item with the same email, or had it one that Mailgrove has deleted? An item of which only the old entry is left was moved and is this one: in a PST file it gets a new id.
        /// (An item that keeps its id is the same one anyway.) When the source cannot say, there is another one: then no mark gets lost.
        /// </summary>
        private async Task<bool> HasOtherCopiesAsync(string sha, MessageEnvelope envelope, CancellationToken ct)
        {
            var readNow = _mapNew.Where(m => m.Sha256 == sha && m.ItemId != envelope.SourceItemId).Select(m => (m.ItemId, false));    // not in the map yet
            foreach (var (id, deleted) in _map.OtherItemsOf(sha, envelope.SourceItemId).Concat(readNow))
                if (deleted || _source is not IChangingSource source || await source.ExistsAsync(id, ct) != false) return true;
            return false;
        }

        /// <summary>What is noted for this message, as far as this PC knows it, with what waits for the next flush. Good enough while nothing is deleted: at worst a line is written twice.</summary>
        private async Task<IReadOnlyList<PlacedMarks>> NotedAsync(string sha, CancellationToken ct)
        {
            var places = r._index is IMarksIndex index ? (await index.GetMarksAsync(sha, ct)).ToList() : [];
            foreach (var (_, e, marks) in _notes.Where(n => n.Sha == sha))
            {
                places.RemoveAll(p => p.AccountId == e.AccountId && p.FolderPath == e.FolderPath);
                places.Add(new PlacedMarks(e.AccountId, e.FolderPath, marks));
            }
            return places;
        }

        /// <summary>An email in the trash has other marks than the archive knows for this account. One that the delete pass has moved there never has: it noted them before.</summary>
        private async Task<bool> HasNewMarksAsync(string sha, MessageEnvelope envelope, CancellationToken ct) =>
            _dedup?.MarksOf(envelope) is not null && await MarksToNoteAsync(sha, envelope, ct) is not null;

        private async Task<MarksLedger> LedgerAsync(CancellationToken ct) => _ledger ??= await MarksLedger.LoadAsync(r._store, ct);

        /// <param name="contentRead">The content of the item was opened just now and is in the archive under this hash. Only then other entries of the item are settled at the next checkpoint.</param>
        private void RecordInMap(MessageEnvelope envelope, string sha, bool contentRead)
        {
            var record = new SourceMapRecord(envelope.FolderPath, envelope.SourceItemId, sha, envelope.Date);
            _mapNew.Add(record);
            if (contentRead && envelope.Source == SourceKind.OutlookStore) _mapRead.Add(record);
            if (contentRead) _readNow[envelope.SourceItemId] = sha;
        }

        /// <summary>
        /// Is this item of the source's list (<see cref="SourceMessage.IsRetry"/>) archived already? Only when its content was read in this run, or in the folder it is in now. What an earlier run
        /// knows about it in another folder is no answer, nor what was entered in this run without reading it: the user can have changed it since. It is read then, and compared with that first (see <see cref="StoreAsync"/>).
        /// </summary>
        private async Task<bool> IsRetryArchivedAsync(MessageEnvelope envelope, CancellationToken ct)
        {
            if (_readNow.TryGetValue(envelope.SourceItemId, out var pending)) return await ArchiveHasAsync(pending, ct);
            return await _map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { IsProven: true } here && await ArchiveHasAsync(here.Sha256, ct);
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
                if (await map.TryGetAsync(envelope.FolderPath, envelope.SourceItemId, ct) is { IsProven: true } entry && await IsInArchiveAsync(map, envelope, entry.Sha256, ct))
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
        private async Task<string?> KnownToTheArchiveAsync(Stream content, MessageEnvelope envelope, string? knownAs, CancellationToken ct)
        {
            if (_dedup is not null && await _dedup.TryResolveAsync(content, envelope, _batchShas, ct, knownAs) is { } existing) return existing;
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
                return new IndexDocument(archived, parsed.TextBody, AttachmentIndexText.Combine(names, text)) { DeliveredTo = parsed.DeliveredTo };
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
        /// <param name="recheckKey">The source is read by <see cref="RecheckAsync"/>: its cursor goes under this key, and the one of the account stays as it is.</param>
        private async Task CheckpointAsync(bool saveCursor, CancellationToken ct, bool itemInHand = false, string? recheckKey = null)
        {
            Report("Flush", null);
            var recheckCursor = recheckKey is null ? null : _source!.CurrentCursor;
            var cursor = saveCursor ? _source!.CurrentCursor : null;
            if (cursor is not null && options.ContinuesAfterCancel) cursor = cursor with { Processed = itemInHand ? _processed - 1 : _processed };
            await r._store.FlushAsync(ct);

            await WriteDocumentsAsync(ct);
            foreach (var (sha, envelope) in _locations)
                await r._index.AddLocationAsync(sha, envelope, ct);
            if (r._index is IMarksIndex marked)
                foreach (var (sha, envelope, marks) in _notes)
                    await marked.SetMarksAsync(sha, envelope.AccountId, envelope.FolderPath, marks, ct);

            await CheckArchiveBindingAsync(ct);
            await _map.SetBatchAsync(_mapNew, ct);
            _map.SettleMoved(_mapRead);
            if (cursor is not null && !_cursorBlocked)
                await r._cursors.SaveAsync(_cursorKey, cursor, ct);
            if (recheckCursor is not null)
            {
                _map.SaveForSure();
                await r._cursors.SaveAsync(recheckKey!, recheckCursor with { Processed = _map.RecheckPass }, ct);
            }

            _docs.Clear();
            _locations.Clear();
            _notes.Clear();
            _mapNew.Clear();
            _mapRead.Clear();
            _readNow.Clear();
            _batchShas.Clear();
            _dedup?.Indexed();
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
        private sealed record Candidate(string Folder, string? FolderId, string ItemId, SourceKind Source, string Sha, DateTimeOffset? Date = null, bool Read = true, MessageFormat Format = MessageFormat.Msg);

        /// <summary>
        /// Delete pass. Enumerates the source with OlderThan = now - DeleteOlderThanDays from the start (envelopes only;
        /// known messages are never opened here), archives what has no mapping yet, and deletes in batches only what the
        /// store reports as durable after a flush. Candidates are spooled to a temp file so nothing is deleted while the
        /// source enumerates (COM/IMAP enumerations are not safe against concurrent removal) and memory stays flat.
        /// Emails in Outlook are read again batch by batch after that, right before they are deleted (<see cref="ReadBatchAsync"/>): a run that is stopped keeps what it has done.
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
            _deleting = true;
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
                await SaveReadAgainAsync();
                throw;
            }
            catch (Exception ex)
            {
                await SaveReadAgainAsync();
                _deletePassFailed = true;
                _errors.Add(Loc.Format("Run.DeleteAborted", ex.Message));
                r._log.Error($"Account '{account.Id}': deleting failed", ex);
            }
            finally
            {
                AtomicFile.TryDelete(spill);
                _deleting = false;
                _ledger = null;
            }
            if (_changedBefore > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.ChangedArchived", _changedBefore)));
            if (_notReadBefore > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.NotReadBeforeDelete", _notReadBefore)));
            if (_changedMeanwhile > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.ChangedWhileDeleting", _changedMeanwhile)));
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
                // An earlier version took this email for a copy of another one without comparing them. It is read again first: from then on it has an entry of its own, or one
                // that was compared, and is deleted like any other. What cannot be read, or is too much for this run, stays in the mailbox.
                // The same when it has met the item in another folder: what is proven for this one can be about an older content.
                var givenUp = false;
                var read = false;
                if (known is { IsProven: false } || known is not null && envelope.Source == SourceKind.OutlookStore && _map.OldFolderOf(envelope.SourceItemId, envelope.FolderPath, out givenUp) is not null)
                {
                    if (message.IsRetry || givenUp || _map.IsGivenUp(envelope.FolderPath, envelope.SourceItemId) || IsRecheckOver() || await ReadAgainAsync(message, known, ct, deleting: true) is null) continue;
                    known = _mapNew.LastOrDefault(m => m.Folder == envelope.FolderPath && m.ItemId == envelope.SourceItemId) is { IsProven: true } now
                        ? new SourceMapEntry(now.Sha256, now.Date) : null;
                    if (known is null) continue;
                    read = true;
                }
                // Still on the list of the source and not archived: the archive pass takes care of it. Tried here as well, it would count twice,
                // go into the quarantine, and many of them would end the pass.
                if (known is null && message.IsRetry) continue;
                // (A dry run only counts: what has changed would be archived and deleted as well.)
                var sha = known?.Sha256 ?? await ProcessAsync(message, ct);
                if (sha is null) continue;

                await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(
                    new Candidate(envelope.FolderPath, envelope.SourceFolderId, envelope.SourceItemId, envelope.Source, sha, known is null ? envelope.Date : known.Date,
                        Read: known is null || read || envelope.Source != SourceKind.OutlookStore || options.DryRunDelete, envelope.Format),
                    SettingsService.CompactJsonOptions));
                Report("Delete", envelope.FolderPath);

                var due = _bytes >= r._options.FlushEveryBytes
                          || r._clock.GetUtcNow() - _lastFlush >= r._options.FlushEveryInterval;
                if (_dirty && due) await CheckpointAsync(saveCursor: false, ct);
            }
            CountRecheckStreak();   // the mailbox was listed to its end, so the connection was there and these emails really cannot be read
        }

        private long _changedBefore, _notReadBefore, _changedMeanwhile;
        private int _unreadInARow, _unreadInArchive;
        private bool _deletableAsked;

        /// <summary>
        /// Reads the emails of a batch that were not read in this pass. Returns those that the archive holds as they are now, under the hash of what was read. The enumeration of the source is over.
        /// </summary>
        private async Task<List<Candidate>> ReadBatchAsync(List<Candidate> batch, CancellationToken ct)
        {
            var held = new List<Candidate>();
            _map.MarkPresent(batch.Where(c => !c.Read).Select(c => (c.Folder, c.ItemId)));            // listed just now: a deletion that failed earlier had marked them
            foreach (var c in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (c.Read) held.Add(c);
                else if (await ReadBeforeDeletingAsync(c, ct) is { } read) held.Add(read);
            }
            // Content, notes and the search index first: what is deleted next must be there.
            if (_dirty) await CheckpointAsync(saveCursor: false, ct);
            return held;
        }

        /// <summary>
        /// Outlook: an email can have been changed since it was archived, in the same folder and under the same id, and nothing says so. So each one is read and compared with what the archive holds.
        /// A changed one is archived first, and its flag and categories are noted. Returns the candidate with the hash of what was read, or null: it stays in the mailbox, because it cannot be read or nobody
        /// can say that the archive holds it as it is now. (The source looks once more right before it deletes, see <see cref="IChangingSource"/>.)
        /// </summary>
        private async Task<Candidate?> ReadBeforeDeletingAsync(Candidate c, CancellationToken ct)
        {
            var archivedAs = c.Sha;
            Candidate? Stays(string why)
            {
                _notReadBefore++;
                r._log.Warn($"Account '{account.Id}': item {c.ItemId} is not deleted, {why}");
                return null;
            }
            if (_source is not IChangingSource source) return Stays("the source cannot read it again");
            if (_unreadInARow >= MaxConsecutiveFailures) return Stays("too many items in a row could not be read");
            if (_dedup is { CanCompare: true })
            {
                // The archived copy first. Outlook is not asked for an email that cannot be compared, and an archive that does not answer is not asked for every single one.
                if (_unreadInArchive >= MaxConsecutiveFailures || !await _dedup.CanReadArchivedAsync(archivedAs, c.Format, ct))
                {
                    _unreadInArchive++;
                    return Stays("the archived copy cannot be read");
                }
                _unreadInArchive = 0;
            }

            SourceMessage? found;
            try
            {
                found = await source.FindAsync(new MessageEnvelope
                    { AccountId = account.Id, FolderPath = c.Folder, SourceFolderId = c.FolderId, SourceItemId = c.ItemId, Source = c.Source, Format = c.Format }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SourceUnavailableException)
            {
                _unreadInARow++;
                return Stays($"it could not be opened ({ex.GetType().Name})");
            }
            if (found is not { } message) return null;                                       // the user has moved or deleted it since it was listed
            var envelope = message.Envelope;
            Candidate As(string sha) => c with { Sha = sha, Read = true, Date = sha == archivedAs ? c.Date : envelope.Date };

            Stream content;
            try { content = await Spool.CopyAsync(message.OpenContent, Path.Combine(r._localDataDir, "tmp"), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException and not SourceUnavailableException)
            {
                _unreadInARow++;
                return Stays($"it could not be read ({ex.GetType().Name})");
            }
            _unreadInARow = 0;
            await using (content)
            {
                if (_dedup is not { CanCompare: true })
                {
                    var sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(content, ct)).ToLowerInvariant();
                    return sha == archivedAs ? As(sha) : Stays("its content cannot be compared");
                }
                var (verdict, archived) = await _dedup.CompareItemAsync(content, envelope, archivedAs, ct);
                if (verdict == RunDedup.SameItem.Unknown) return Stays("it cannot be compared with the archived copy");
                if (verdict == RunDedup.SameItem.Unchanged)
                {
                    var marks = await MarksToNoteAsync(archived, envelope, ct);
                    var (place, mustBeNoted) = await DeliveredToAsync(archived, envelope, ct);
                    if (marks is not null || mustBeNoted) await LocateAsync(archived, place, marks, ct);
                    if (mustBeNoted) _locations.Add((archived, place));
                    return As(archived);
                }
                var duplicates = _duplicates;
                var stored = await StoreAsync(message, content, ct);
                _duplicates = duplicates;                                                        // counted when it was archived first
                _changedBefore++;
                r._log.Info($"Account '{account.Id}': item {envelope.SourceItemId} was changed since it was archived, its content is stored under {stored}");
                return As(stored);
            }
        }

        // ------------------------------------------------------------------ what an earlier version did not compare

        private const string RecheckCursor = ".recheck";
        private const int MaxStuckRuns = 5;
        /// <summary>So many looks at most for a trash that could not be opened: three in a row, then one a week.</summary>
        private const int MaxTrashPasses = 8;
        /// <summary>
        /// The one-time look at a whole Outlook mailbox for emails without an entry ends at the latest when it has used up this many points: eight passes in which something could not be opened, or as many
        /// runs in which the mailbox broke off. A complete pass that took several runs is repeated once, because emails can be moved between two runs; usually nothing is left to read then.
        /// </summary>
        private const int CatchUpPoints = 32, PointsOfPass = 4, PointsOfLongPass = 16, PointsBeforeWaiting = 3 * PointsOfPass;
        /// <summary>A mailbox that fails at the same place in every run is asked once a day, an email that cannot be read once a week. Nothing is given up for good.</summary>
        private static readonly TimeSpan StuckPause = TimeSpan.FromDays(1), UnreadablePause = TimeSpan.FromDays(7);
        /// <summary>The delete pass and the pass below share what a run may spend.</summary>
        private long _recheckRead, _unknownRead, _recheckAdded, _recheckBytes, _recheckFailed;
        private DateTimeOffset? _recheckStarted;
        private readonly List<(string Folder, string Id, string? Sha)> _recheckStreak = [];   // failed one after the other
        private bool _mapsTested = true, _recheckTold, _recheckPaused;

        private bool IsRecheckOver() =>
            _recheckPaused || !options.ContinuesAfterCancel && (_recheckRead + _recheckFailed >= r._options.RecheckItemsPerRun || _recheckBytes >= r._options.RecheckBytesPerRun
                                              || r._clock.GetUtcNow() - (_recheckStarted ??= r._clock.GetUtcNow()) >= r._options.RecheckTimePerRun);

        private bool IsLeftOut(string folder) => account.ExcludedFolders.Any(e =>
            folder.Equals(e, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(e.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));

        /// <summary>Which entries of an earlier version does the journal confirm? When it cannot be read, nothing is deleted in this run.</summary>
        private async Task TestMapsAsync(CancellationToken ct)
        {
            _mapsTested = await r.TestAsync(_map, _cursorKey, ct);
            if (options.ContinuesAfterCancel)
            {
                // The maps of the other time ranges are opened for reading only, so they are looked at first.
                foreach (var other in SourceMap.OpenOtherRanges(r._localDataDir, _cursorKey, r._log))
                {
                    var key = Path.GetFileNameWithoutExtension(other.FilePath);
                    other.Dispose();
                    using var map = new SourceMap(r._localDataDir, key);
                    await r.TestAsync(map, key, ct);
                }
                _otherRanges = SourceMap.OpenOtherRanges(r._localDataDir, _cursorKey, r._log);
            }
            if (_mapsTested)
            {
                _map.SortRechecks(IsLeftOut);
                // Somebody who imports a file again wants everything to be tried.
                // A pause without a date: the process ended between the two.
                // Given up without a date: a version before 1.3.2 did not always set one.
                if (options.ContinuesAfterCancel || r._clock.GetUtcNow() >= _map.RecheckNextAt || _map.RecheckNextAt is null && (_map.RecheckStuck >= MaxStuckRuns || _map.Rechecks.Unreadable > 0))
                {
                    _map.RecheckNextAt = null;
                    _map.ReopenUnreadable();
                    if (_map.RecheckStuck >= MaxStuckRuns) _map.RecheckStuck = MaxStuckRuns - 1;
                }
                return;
            }
            _deleteSuspended = true;
            _errors.Add(RunNotice.Make(Loc.Get("Run.JournalUnclear")));
        }

        /// <summary>The delete pass ends early: what it has stored is saved. Outlook writes other bytes the next time, and the email would be stored once more. Never throws.</summary>
        private async Task SaveReadAgainAsync()
        {
            if (!_dirty) return;
            try { await CheckpointAsync(saveCursor: false, CancellationToken.None); }
            catch (Exception ex) { r._log.Warn($"Account '{account.Id}': what the delete pass has stored could not be saved ({ex.GetType().Name}); the next run repeats it"); }
        }

        /// <summary>
        /// Reads an item again and archives it under its own content. Null: it cannot be read now; after some runs it is left alone for a week. Not a duplicate of this run: the earlier version counted it.
        /// </summary>
        /// <param name="deleting">
        /// In the delete pass. Many failures in a row then only end the reading again in this pass: what is archived without doubt goes on, because a lost connection shows by itself (the next part of
        /// the list or the deletion fails, and each one asks the server).
        /// </param>
        private async Task<string?> ReadAgainAsync(SourceMessage message, SourceMapEntry? entry, CancellationToken ct, bool deleting = false)
        {
            var envelope = message.Envelope;
            var (folder, sha) = (envelope.FolderPath, entry?.Sha256);
            // An Outlook item that was moved since has its entry under the old folder.
            if (entry is not { IsProven: false } && envelope.Source == SourceKind.OutlookStore && _map.OldFolderOf(envelope.SourceItemId, envelope.FolderPath, out _) is { } old) (folder, sha) = (old, null);
            if (!deleting) _map.NoteRecheckMet(folder, envelope.SourceItemId, sha);
            Stream content;
            try { content = await Spool.CopyAsync(message.OpenContent, Path.Combine(r._localDataDir, "tmp"), ct); }
            catch (SourceUnavailableException)
            {
                _map.NoteRecheckFailed(folder, envelope.SourceItemId, sha, RetryAt);   // or it would end every run
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _recheckFailed++;
                _recheckStreak.Add((folder, envelope.SourceItemId, sha));
                r._log.Warn($"Account '{account.Id}': item {envelope.SourceItemId} could not be read again ({ex.GetType().Name})");
                if (_recheckStreak.Count < MaxConsecutiveFailures) return null;
                if (deleting) { _recheckPaused = true; return null; }
                // Probably a lost connection, not so many broken emails: no attempt is counted for them now. The pass has met them, so they do not count as gone, and its end counts one.
                _recheckStreak.Clear();
                throw new SourceUnavailableException(Loc.Format("Run.TooManyUnreadable", MaxConsecutiveFailures), ex);
            }
            CountRecheckStreak();
            await using (content)
            {
                var (added, duplicates, skipped) = (_added, _duplicates, _trashSkipped);
                _recheckBytes += content.Length;
                var stored = await StoreAsync(message, content, ct);
                _recheckRead++;
                if (entry is null && folder == envelope.FolderPath && envelope.Source == SourceKind.OutlookStore) _unknownRead++;
                _recheckAdded += _added - added;
                if (_trashSkipped > skipped && !deleting)
                {
                    if (folder == envelope.FolderPath) _map.SettleWithoutEntry(folder, envelope.SourceItemId);
                    else RecordInMap(envelope, stored, contentRead: true);                   // moved to the trash: its old entry is settled by this one
                }
                (_duplicates, _trashSkipped) = (duplicates, skipped);
                return stored;
            }
        }

        private DateTimeOffset RetryAt => r._clock.GetUtcNow() + UnreadablePause;

        private void CountRecheckStreak()
        {
            foreach (var (folder, id, sha) in _recheckStreak) _map.NoteRecheckFailed(folder, id, sha, RetryAt);
            _recheckStreak.Clear();
        }

        /// <summary>
        /// The date filter of earlier versions could skip emails in Outlook without a trace. So every Outlook account that they have read is looked through once, also when no entry is open. Imports are not:
        /// they read the file from its start.
        /// </summary>
        private bool HasToCatchUp => _source!.Kind == SourceKind.OutlookStore && !options.ContinuesAfterCancel && !account.OneTimeImport && !_map.CaughtUp;

        /// <summary>It did not succeed this time. True: that was the last time.</summary>
        private bool CountCatchUp(int points)
        {
            var tries = _map.CatchUpTries + points;
            if (tries >= CatchUpPoints) _map.CaughtUp = true;
            else _map.CatchUpTries = tries;
            return _map.CaughtUp;
        }

        /// <summary>
        /// Adds what an earlier version did not store although the cursor is past it: reads the source once more from the start, with a cursor of its own, and opens only
        /// the items whose entry is not proven, and once what lies in the trash without an entry (what looked known there left no trace). Goes on in the next run when the limits
        /// are reached. An error of the source ends this pass, not the run: everything else is archived by now.
        /// </summary>
        private async Task RecheckAsync(CancellationToken ct)
        {
            _recheckStreak.Clear();                                                          // of a delete pass that ended early
            _recheckPaused = false;
            if (!_mapsTested || _map.RecheckStuck >= MaxStuckRuns) return;
            var trash = account.IncludeTrash && _source!.Kind != SourceKind.PstFile;
            var key = _cursorKey + RecheckCursor;
            // Entries in folders that are left out: an Outlook item can be in another folder by now. The one look at the mailbox is made for them too.
            var moved = _source!.Kind == SourceKind.OutlookStore && _map.HasLeftOut;
            // Only what has no entry is still to be looked for, and it is not time yet. A pass that is on its way goes on: the date can stand for a single email that could not be read.
            if (_map.Rechecks.Open == 0 && _map.RecheckState is not null && _map.RecheckNextAt is not null && !File.Exists(r._cursors.PathFor(key))) return;
            var catchUp = HasToCatchUp;
            if (_map.Rechecks.Open == 0 && !catchUp && (_map.RecheckState == SourceMap.RecheckDone || !trash && !moved))
            {
                if (_map.RecheckState != SourceMap.RecheckDone) EndRecheck(key, resumed: false);
                return;
            }
            if (_map.RecheckState is null or SourceMap.RecheckDone)
            {
                // Done and still something open: an older version ran in between. The trash is read once only.
                _map.BeginRecheckPass();
                AtomicFile.TryDelete(r._cursors.PathFor(key));
                _map.RecheckState = _map.RecheckState is null ? SourceMap.RecheckRunning : SourceMap.RecheckRetrying;
            }
            // In a PST file an item gets a new id when it is moved. An entry that is still to be checked does not lead to it then, and the archive pass is past its date: it is among the items without an entry.
            // Not in an import: that file is only read.
            var unknown = _source.Kind == SourceKind.OutlookStore && !options.ContinuesAfterCancel && (catchUp || _map.Rechecks.Open > 0 || _map.HasLeftOut);
            trash &= unknown || _map.RecheckState == SourceMap.RecheckRunning;

            var cursor = await r._cursors.LoadAsync(key, ct);
            if (cursor?.Processed != _map.RecheckPass) cursor = null;
            // No age limit: an email that was archived once is checked at any age. Those without an entry keep to it, see NeedsReadingAgainAsync.
            // The trash is always listed: an entry can be there from a time when it was included. What has no entry there is only read when the user wants the trash.
            // Without the trash when the user does not want it and the last run did not get on: a server that cannot open it would never let us see the folders behind it.
            var filter = new SourceFilter { ExcludedFolders = account.ExcludedFolders, IncludeTrash = account.IncludeTrash || _map.RecheckStuck == 0 };
            if (!filter.IncludeTrash) _map.RecheckIncomplete = true;
            var (finished, seen, failure) = (false, 0L, (Exception?)null);
            _recheckStarted ??= r._clock.GetUtcNow();
            Report("Enumerate", null);
            try
            {
                var items = _source!.EnumerateAsync(cursor, filter, ct).GetAsyncEnumerator(ct);
                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        try { if (!await items.MoveNextAsync()) { finished = true; break; } }
                        catch (Exception ex) when (ex is not OperationCanceledException) { failure = ex; break; }
                        var message = items.Current;
                        // Some are always looked at, so that every run gets on.
                        if (++seen > 200 && IsRecheckOver()) break;
                        // On the list of the source, which takes care of it; it can also be that only this look had put it there. Without an entry it was not read yet.
                        if (catchUp && message.IsRetry && await _map.TryGetAsync(message.Envelope.FolderPath, message.Envelope.SourceItemId, ct) is null) _map.RecheckIncomplete = true;
                        if (!await NeedsReadingAgainAsync(message, message.FromTrash ? trash : unknown, ct)) continue;
                        if (IsRecheckOver()) break;
                        try { await ReadAgainAsync(message, await _map.TryGetAsync(message.Envelope.FolderPath, message.Envelope.SourceItemId, ct), ct); }
                        catch (SourceUnavailableException ex) { failure = ex; break; }
                        Report("Enumerate", message.Envelope.FolderPath);
                        if (_dirty && (_bytes >= r._options.FlushEveryBytes || r._clock.GetUtcNow() - _lastFlush >= r._options.FlushEveryInterval))
                            await CheckpointAsync(saveCursor: false, ct, recheckKey: key);
                    }
                }
                finally
                {
                    try { await items.DisposeAsync(); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { r._log.Warn($"Account '{account.Id}': source not closed cleanly ({ex.GetType().Name})"); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // What was read again is saved, or it would be read, and without a Message-ID stored, once more.
                try
                {
                    if (_source is ISourceCoverage { SawEverything: false }) _map.RecheckIncomplete = true;
                    await CheckpointAsync(saveCursor: false, CancellationToken.None, recheckKey: key);
                }
                catch (Exception ex) { r._log.Warn($"Account '{account.Id}': progress could not be saved ({ex.GetType().Name}); the next run repeats it"); }
                throw;
            }

            if (failure is null) CountRecheckStreak();
            var before = cursor?.State;
            var reached = _source!.CurrentCursor.State;
            if (_source is ISourceCoverage { SawEverything: false }) _map.RecheckIncomplete = true;
            await CheckpointAsync(saveCursor: false, CancellationToken.None, recheckKey: key);   // also when the user stops it now
            if (failure is not null)
            {
                r._log.Warn($"Account '{account.Id}': reading older emails again stopped ({failure.GetType().Name}): {failure.Message}");
                // The source fails at the same place in every run: no run waits for it any more for a while.
                // With a trash that the user does not want in the list, every failure counts: new mail in a folder before it would look like progress in every run.
                _map.RecheckStuck = reached == before && _recheckRead == 0 || filter.IncludeTrash && !account.IncludeTrash ? _map.RecheckStuck + 1 : 0;
                if (_map.RecheckStuck >= MaxStuckRuns) _map.RecheckNextAt = r._clock.GetUtcNow() + StuckPause;
                if (catchUp && _recheckRead == 0 && CountCatchUp(1) && _map.Rechecks.Open == 0)
                {
                    // Given up, and there is nothing else to look for.
                    AtomicFile.TryDelete(r._cursors.PathFor(key));
                    (_map.RecheckState, _map.RecheckStuck, _map.RecheckNextAt) = (SourceMap.RecheckDone, 0, null);
                }
                return;
            }
            if (!finished) return;
            EndRecheck(key, resumed: cursor is not null);
            // At once, or the notice about emails that are gone would only come with the next run.
            if (_map.OnlyMissedOnce && !IsRecheckOver()) await RecheckAsync(ct);
        }

        /// <param name="resumed">The pass has gone on where another run had stopped.</param>
        private void EndRecheck(string key, bool resumed)
        {
            // Outlook: an item that was moved in between to a folder that was read before is older than the mark of that folder, and the pass has not met it.
            var canMove = _source!.Kind == SourceKind.OutlookStore;
            // The first pass looks for what left no trace in the trash. When something could not be opened, that may have been the trash.
            var trash = _map is { RecheckState: SourceMap.RecheckRunning, RecheckIncomplete: true, RecheckPass: < MaxTrashPasses } && account.IncludeTrash && _source.Kind != SourceKind.PstFile;
            var often = _map.RecheckPass >= SourceMap.MaxRecheckAttempts;
            var waits = false;
            if (HasToCatchUp)
            {
                // One that took several runs is repeated, so it does not matter whether a build before had begun it, which did not look for them.
                if (!_map.RecheckIncomplete && !resumed) _map.CaughtUp = true;
                else waits = !CountCatchUp(_map.RecheckIncomplete ? PointsOfPass : PointsOfLongPass) && _map.RecheckIncomplete && _map.CatchUpTries >= PointsBeforeWaiting;
            }
            var open = _map.FinishRechecks(IsLeftOut, complete: !_map.RecheckIncomplete && !(resumed && canMove), canMove, RetryAt);
            _map.RecheckStuck = 0;
            AtomicFile.TryDelete(r._cursors.PathFor(key));
            if (_map.Rechecks.Unreadable > 0 || trash && often || waits) _map.RecheckNextAt = r._clock.GetUtcNow() + UnreadablePause;
            _map.RecheckState = trash ? SourceMap.RecheckRunning : open > 0 ? SourceMap.RecheckRetrying : SourceMap.RecheckDone;   // last: when the process ends before, the end is repeated
            _recheckTold = open == 0;                                                       // what cannot be checked is said once, at the end
        }

        /// <param name="unknown">Also an item that has no entry at all.</param>
        private async Task<bool> NeedsReadingAgainAsync(SourceMessage message, bool unknown, CancellationToken ct)
        {
            var e = message.Envelope;
            if (_map.IsGivenUp(e.FolderPath, e.SourceItemId)) return false;
            // Also when the entry of this folder is proven: that can be about an older content.
            if (e.Source == SourceKind.OutlookStore && !message.IsRetry && _map.OldFolderOf(e.SourceItemId, e.FolderPath, out var givenUp) is not null && !givenUp) return true;
            if (await _map.TryGetAsync(e.FolderPath, e.SourceItemId, ct) is { } entry)
                // The id of an item in a file that is read without Outlook is only its place. Another email can be there now.
                return !entry.IsProven || e.Source == SourceKind.PstFile && entry.Date?.ToUnixTimeSeconds() != e.Date?.ToUnixTimeSeconds();
            if (message.IsRetry) return false;                                               // the list of the source takes care of it
            var limit = options.IgnoreRetention || account.Retention.ArchiveOlderThanDays <= 0 ? (DateTimeOffset?)null : r._clock.GetUtcNow().AddDays(-account.Retention.ArchiveOlderThanDays);
            if (_map.IsOpen(e.FolderPath, e.SourceItemId)) return true;                       // without an entry, and it could not be read last time
            return unknown && (limit is null || e.Date < limit) && !_quarantine.IsQuarantined(e.FolderPath, e.SourceItemId);
        }

        /// <summary>What a run says about it: how many were read and added, and at the end what can no longer be checked. Numbers only.</summary>
        private void ReportRechecks()
        {
            try
            {
                if (_map is null || _recheckRead + _recheckFailed == 0 && !_recheckTold) return;
                var (counts, unknown) = (_map.Rechecks, _map.UnknownRechecks);
                if (_recheckRead > _unknownRead) _errors.Add(RunNotice.Make(Loc.Plural("Run.RecheckRead", _recheckRead - _unknownRead)));
                if (_unknownRead > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.CatchUpRead", _unknownRead)));
                if (_recheckAdded > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.RecheckAdded", _recheckAdded)));
                if (counts.Open > 0 && !_recheckTold) _errors.Add(RunNotice.Make(Loc.Plural("Run.RecheckOpen", counts.Open)));
                if (_recheckRead > 0 && counts.Open == 0 && HasToCatchUp) _errors.Add(RunNotice.Make(Loc.Get("Run.CatchUpMore")));
                if (!_recheckTold) return;
                if (counts.Gone > unknown.Gone) _errors.Add(RunNotice.Make(Loc.Plural("Run.RecheckGone", counts.Gone - unknown.Gone)));
                if (unknown.Gone > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.CatchUpGone", unknown.Gone)));
                if (counts.Unreadable > unknown.Unreadable) _errors.Add(RunNotice.Make(Loc.Plural("Run.RecheckUnreadable", counts.Unreadable - unknown.Unreadable)));
                if (unknown.Unreadable > 0) _errors.Add(RunNotice.Make(Loc.Plural("Run.CatchUpUnreadable", unknown.Unreadable)));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
            {
                r._log.Warn($"Account '{account.Id}': older entries not counted ({ex.GetType().Name})");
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
                if (batch.Count < Math.Max(1, batch.Any(c => !c.Read) ? Math.Min(r._options.ReadBatchSize, r._options.DeleteBatchSize) : r._options.DeleteBatchSize)) continue;
                if (!await DeleteBatchAsync(batch, deletable, ct)) return;
                batch.Clear();
            }
            if (batch.Count > 0) await DeleteBatchAsync(batch, deletable, ct);
        }

        /// <summary>So long the pass goes on asking while the locations confirm nothing at all.</summary>
        private static readonly TimeSpan NothingConfirmedLimit = TimeSpan.FromMinutes(2);
        private DateTimeOffset? _nothingConfirmedSince;

        /// <summary>
        /// One email that a location does not confirm stays, and the pass goes on with the others: the next run would meet it again at the same place. A batch of which nothing is confirmed is not read. When that
        /// goes on for a while, the location does not answer at all, and the pass stops.
        /// </summary>
        private bool GoesOn(bool nothingConfirmed)
        {
            if (!nothingConfirmed) { _nothingConfirmedSince = null; return true; }
            var now = r._clock.GetUtcNow();
            return now - (_nothingConfirmedSince ??= now) < NothingConfirmedLimit;
        }

        /// <summary>Returns false when the pass must stop.</summary>
        private async Task<bool> DeleteBatchAsync(List<Candidate> batch, IDeletableSource deletable, CancellationToken ct)
        {
            // A failing flush (share gone) aborts the whole step: durability cannot be established.
            await r._store.FlushAsync(ct);
            if (_deleteSuspended) return false;                    // the archive was replaced while candidates were collected
            var reads = batch.Any(c => !c.Read);
            if (!await AreNotesConfirmedAsync(batch, always: reads, ct)) return false;

            var (confirmed, outage) = await ConfirmAsync(batch, ct);
            if (reads)
            {
                // First the question whether anything can be deleted now: emails are not read for nothing. It also finds what the archive has lost.
                if (confirmed.Count == 0) return GoesOn(outage);
                if (!_deletableAsked && _source is IChangingSource asked) await asked.EnsureDeletableAsync(ct);
                _deletableAsked = true;
                confirmed = await ReadBatchAsync(confirmed, ct);
                if (_deleteSuspended || !await AreNotesConfirmedAsync(confirmed, always: false, ct)) return false;
                var read = confirmed.Count;
                (confirmed, outage) = await ConfirmAsync(confirmed, ct);                      // also what was stored just now
                // It answered before the batch was read and does not any more. What was stored in it is known in the next run, and not read again before it is confirmed.
                if (outage && confirmed.Count == 0 && read > 0) return false;
            }
            var ids = new List<MessageEnvelope>();
            foreach (var c in confirmed)
            {
                // The source compares this envelope with the message it is about to delete (content check), so it is
                // rebuilt from the index. Without it nothing can be compared: the mail stays and is retried in a later run.
                if (await HydrateAsync(c, ct) is { } envelope) ids.Add(envelope);
                else
                {
                    _unverifiable++;
                    r._log.Warn($"Account '{account.Id}': item {c.ItemId} is not in the search index, not deleted this time");
                }
            }
            var goesOn = GoesOn(outage && confirmed.Count == 0);
            if (ids.Count == 0) return goesOn;

            if (options.DryRunDelete)
            {
                _wouldDelete += ids.Count;
                Report("Delete", null);
                return goesOn;
            }

            try
            {
                // Before, not after: when the process ends in between, a copy that is gone must not look like one that was moved (HasOtherCopiesAsync).
                if (_source is IChangingSource) await _map.MarkGoneAsync(ids.Select(e => (e.FolderPath, e.SourceItemId)).ToList(), ct);
                await deletable.DeleteAsync(ids, _permanent, ct);
                if (_source is IChangingSource { LeftAlone: { Count: > 0 } left })
                {
                    _map.MarkPresent(ids.Where(e => left.Contains(e.SourceItemId)).Select(e => (e.FolderPath, e.SourceItemId)));
                    _changedMeanwhile += ids.RemoveAll(e => left.Contains(e.SourceItemId));
                    r._log.Info($"Account '{account.Id}': {left.Count} items were changed since they were read and stay in the mailbox");
                }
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
                await MarkWhatIsStillThereAsync(ids);
                throw;
            }
            catch (Exception ex)
            {
                // Isolated per batch: the items stay in the source and are found again by the next run.
                if (++_deleteBatchFailures <= MaxReportedDeleteErrors)
                    _errors.Add(Loc.Format("Run.DeleteBatchFailed", ids.Count, ex.Message));
                r._log.Error($"Account '{account.Id}': delete batch failed", ex);
                if (ex is not SourceUnavailableException) await MarkWhatIsStillThereAsync(ids);
            }
            return goesOn;
        }

        private static readonly TimeSpan StillThereLimit = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Deleting failed or was stopped, and all of these are marked as deleted. Those that are still in their folder are not. When the source does not answer, or not soon, the mark stays: then no flag or category
        /// gets lost, and it is taken back when the next delete pass reads the item. Never throws, so that the first error is the one that is told.
        /// </summary>
        private async Task MarkWhatIsStillThereAsync(List<MessageEnvelope> ids)
        {
            if (_source is not IChangingSource source) return;
            using var limit = new CancellationTokenSource(StillThereLimit);
            var there = new List<(string Folder, string ItemId)>();
            try
            {
                foreach (var e in ids)
                {
                    try { if (await source.FindAsync(e, limit.Token).WaitAsync(limit.Token) is not null) there.Add((e.FolderPath, e.SourceItemId)); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not SourceUnavailableException) { /* it cannot say: this mark stays */ }
                }
            }
            catch (Exception ex) { r._log.Warn($"Account '{account.Id}': not asked for every item whether it is still there ({ex.GetType().Name})"); }
            try { _map.MarkPresent(there); }
            catch (Exception ex) { r._log.Warn($"Account '{account.Id}': items that are still there not marked in the source map ({ex.GetType().Name})"); }
        }

        /// <summary>
        /// Flags and categories, and the address a copy was delivered to that is not stored, are only in the journal. As long as one required location lacks a line, nothing is deleted. One of the archive pass or
        /// of an earlier run can still wait, so a store that can say it is always asked. <paramref name="always"/>: a store that cannot say it counts as one that lacks a line.
        /// </summary>
        private async Task<bool> AreNotesConfirmedAsync(List<Candidate> batch, bool always, CancellationToken ct)
        {
            if (_ledger is not { HasUnconfirmed: true } && !always && r._store is not IConfirmsEvents) return true;
            if (r._store is not IConfirmsEvents store || !await store.AreEventsConfirmedAsync(ct))
            {
                _unconfirmed += batch.Count;
                return false;
            }
            _ledger?.Confirmed();
            return true;
        }

        /// <summary>
        /// Which of these the archive really holds, asked at the locations. What it has lost is forgotten in the source map, so that the next delete pass archives it again. <c>Outage</c>: a location does not answer.
        /// </summary>
        private async Task<(List<Candidate> Held, bool Outage)> ConfirmAsync(List<Candidate> batch, CancellationToken ct)
        {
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
            var held = new List<Candidate>();
            foreach (var c in claimed)
            {
                if (confirmed.Contains(c.Sha)) { held.Add(c); continue; }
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
            return (held, outage);
        }

        /// <summary>The envelope for the source's content check: location from the candidate, subject/date/Message-ID/size from the index.</summary>
        private async Task<MessageEnvelope?> HydrateAsync(Candidate c, CancellationToken ct)
        {
            var archived = await r._index.GetAsync(c.Sha, ct);
            if (archived is null) return null;
            var copy = archived.Envelope;
            if (copy.AccountId != account.Id || copy.FolderPath != c.Folder || copy.SourceItemId != c.ItemId)
            {
                // The archive holds this mail as the copy of another item, which arrived at another time and may have another size. The source must
                // compare its item with what was recorded for that very item: the date in the source map. Without a Message-ID an IMAP server is
                // asked for the size, and for a hidden duplicate that is not known: such a mail stays in the source.
                if (c.Date is null || copy.MessageIdHeader is null && c.Source == SourceKind.Imap && _dedup?.StandsForOthers(c.Sha) == true) return null;
                copy = copy with { Date = c.Date };
                if (c.Source == SourceKind.Imap && copy.MessageIdHeader is not null) copy = copy with { MessageIdHeader = "<" + copy.MessageIdHeader.Trim().Trim('<', '>') + ">" };
            }
            return copy with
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
