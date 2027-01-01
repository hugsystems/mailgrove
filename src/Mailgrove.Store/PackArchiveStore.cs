using Mailgrove.Localization;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>Points in the flush pipeline where tests can inject failures.</summary>
internal enum StoreStage
{
    /// <summary>After each chunk written to the .zip.tmp on the share.</summary>
    CopyingPack,
    /// <summary>Pack copied and verified, just before the atomic rename.</summary>
    BeforePackRename,
    /// <summary>Journal tmp file written, just before the atomic rename.</summary>
    BeforeJournalRename,
    /// <summary>Verify is about to check a pack (the store gate is not held).</summary>
    VerifyingPack,
}

/// <summary>
/// ZIP packs + append-only journal on an SMB share (format: docs/FORMAT.md).
/// Put() stages locally; FlushAsync() seals packs, copies them to the share (tmp + verify + rename)
/// and only then writes the journal. A message counts as durable only after that.
/// </summary>
public sealed partial class PackArchiveStore : IArchiveStore, IJournalWriter, IConfirmsEvents
{
    public const int DefaultPackCacheSize = 8;
    private const int FormatVersion = 1;
    /// <summary>Value of format.json "format". Unchanged by the product rename (Mailtresor to Mailgrove): the archive format has no content change.</summary>
    private const string FormatName = "mailtresor";
    /// <summary>Also accepted when reading (tolerance, never written).</summary>
    private const string FormatNameAlternative = "mailgrove";
    private const string ManifestName = "manifest.jsonl";
    private const int BufferSize = 128 * 1024;
    private const int CopyBufferSize = 1024 * 1024;
    private const long SeekableInMemoryLimit = 32L * 1024 * 1024;
    private const int MaxProblemsPerPack = 50;
    private const int SmallMailLimit = 4 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Regex PackIdPattern = new(@"^pack-\d{8}-[A-Za-z0-9_.\-]+-\d{4,}$", RegexOptions.Compiled);
    private static readonly Regex EntryNamePattern = new(@"^([0-9a-f]{64})\.(eml|msg)$", RegexOptions.Compiled);

    private readonly string _share;
    private readonly string _machine;
    private readonly long _packTargetBytes;
    private readonly string _tmpDir, _openDir, _sealedDir, _stateDir, _pendingEventsPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // sha -> pack index (>= 0: durable on share) or -1 (staged locally, not yet durable)
    private readonly Dictionary<Sha256Key, int> _known = new();
    private readonly List<string> _packIds = new();
    private readonly Dictionary<string, int> _packIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<Sha256Key, StagedItem> _staged = new();
    private readonly HashSet<string> _seenJournals = new(StringComparer.OrdinalIgnoreCase);

    private readonly PackReaderCache _packReaders;

    private string? _cachedArchiveId;
    /// <summary>
    /// The archive this instance works with, once it was seen or created. From then on a location without it (gone, empty, another archive) is an
    /// outage, never a reason to start a new archive: a run that began with one archive must not end with another one. A location that was
    /// emptied on purpose is empty when the next run starts, and gets its new archive then.
    /// </summary>
    private string? _boundArchiveId;
    private bool _initialized, _disposed;
    /// <summary>
    /// The last look at the journal was complete: this instance has read every journal file that is there to its end (or the location holds no
    /// archive). Only then is what is not known not there. Files that only the local cache vouches for do not count, see <see cref="MissingAsync"/>.
    /// </summary>
    private bool _journalRead;
    /// <summary>Journal files that this instance has read to their end or written itself.</summary>
    private readonly HashSet<string> _readJournals = new(StringComparer.OrdinalIgnoreCase);
    private long? _fullReadTriedAt;

    private string? _openId;
    private long _openBytes;
    private int _openCount;
    private StreamWriter? _openWriter;
    private StreamWriter? _pendingWriter;

    // Pack facts for the share check: length at upload (-1 = unknown, e.g. uploaded by another machine) and the journal file that announced it.
    private sealed record PackInfo(long Length, string? JournalKey);
    private readonly Dictionary<string, PackInfo> _packInfo = new(StringComparer.Ordinal);
    // Packs found missing on a reachable share: never trusted again, their names are never reused.
    private readonly HashSet<string> _invalidPacks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _packVerifiedAt = new(StringComparer.Ordinal);

    private readonly record struct StagedItem(string? SealedId, string File);
    private sealed record UploadedPack(string LocalId, string PackId, IReadOnlyList<ManifestEntry> Entries, long Length);

    // Replication: the staging owner seals packs once; every target (the owner's own share and the mirrors) uploads them from
    // the shared staging folder and records "done" markers per target key. Staging is released when all required targets have them.
    private readonly bool _isMirror;
    private readonly string _batchDir;
    private readonly string _targetKey;
    private IReadOnlySet<string> _requiredKeys;
    private readonly List<PackArchiveStore> _mirrors = new();

    /// <param name="packCacheSize">Number of opened packs (file handle + ZIP directory) kept for OpenAsync; 0 = no caching.</param>
    public PackArchiveStore(string sharePath, string localDataDir, long packTargetBytes, string machineName, int packCacheSize = DefaultPackCacheSize)
        : this(sharePath, localDataDir, packTargetBytes, machineName, packCacheSize, owner: null)
    {
    }

    /// <summary>Mirror target: no staging of its own, it uploads what the owner staged (see <see cref="ReplicatedArchiveStore"/>).</summary>
    internal PackArchiveStore(PackArchiveStore owner, string sharePath, int packCacheSize)
        : this(sharePath, owner._localDataDir, owner._packTargetBytes, owner._machine, packCacheSize, owner)
    {
    }

    private readonly string _localDataDir;

    /// <summary>GoBD mode hook (hash chain in the journal, read-only attribute on finished files). Null = format version 1 as before.</summary>
    public IJournalChain? JournalChain { get; set; }

    private static void TrySetReadOnly(string path)
    {
        try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { /* best effort: some shares refuse attributes */ }
    }

    /// <summary>
    /// Read-only view of one target (copy status, sync planning) that never touches the staging of a running agent: no staging
    /// folders, own cache folder <c>state-view</c>. Reads the journal and the pack list only.
    /// </summary>
    internal static PackArchiveStore CreateInspector(string sharePath, string localDataDir, int packCacheSize = 0) =>
        new(sharePath, localDataDir, 1 << 20, "inspect", packCacheSize, owner: null, inspector: true);

    private readonly bool _inspector;

    private PackArchiveStore(string sharePath, string localDataDir, long packTargetBytes, string machineName, int packCacheSize, PackArchiveStore? owner,
        bool inspector = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sharePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDir);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packTargetBytes);
        _share = sharePath;
        _localDataDir = localDataDir;
        _packTargetBytes = packTargetBytes;
        _machine = SanitizeMachine(machineName);
        _inspector = inspector;
        _isMirror = owner is not null || inspector;

        var staging = Path.Combine(localDataDir, "staging");
        _tmpDir = Path.Combine(staging, "tmp");
        _openDir = Path.Combine(staging, "open");
        _sealedDir = Path.Combine(staging, "sealed");
        _batchDir = Path.Combine(staging, "pending-batches");
        _pendingEventsPath = Path.Combine(staging, "pending-events.jsonl");
        _targetKey = PathKey(sharePath);
        _stateDir = Path.Combine(localDataDir, inspector ? "state-view" : "state", _targetKey);
        _requiredKeys = new HashSet<string>(StringComparer.Ordinal) { _targetKey };
        _packReaders = new PackReaderCache(packCacheSize, BufferSize);
    }

    internal string TargetKey => _targetKey;
    internal string SharePath => _share;

    /// <summary>Which targets must confirm before staging is released (keys, see <see cref="TargetKey"/>). Default: this store alone.</summary>
    internal void ConfigureReplication(IReadOnlyList<PackArchiveStore> mirrors, IReadOnlySet<string> requiredKeys)
    {
        _mirrors.Clear();
        _mirrors.AddRange(mirrors);
        _requiredKeys = requiredKeys;
    }

    /// <summary>Error text of the last FlushAsync, or null if it succeeded (or nothing was to do). Share outages end up here instead of throwing.</summary>
    public string? LastFlushError { get; private set; }

    /// <summary>Test hook for failure injection.</summary>
    internal Action<StoreStage, string>? FaultHook { get; set; }

    /// <summary>Pause before a second look at a pack or journal file that seems to be gone or damaged (see <see cref="LossIsProven"/>).</summary>
    internal TimeSpan LossRecheckDelay { get; set; } = TimeSpan.FromSeconds(2);

    // ------------------------------------------------------------------ Put

    public async Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(rawContent);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            // Small mails are hashed in memory and written once (no tmp file, nothing on disk for duplicates);
            // large ones spill to a local .part file while hashing. Never the whole large file in memory.
            var partPath = Path.Combine(_tmpDir, Guid.NewGuid().ToString("N") + ".part");
            byte[] hash;
            long size = 0;
            var small = new MemoryStream();
            FileStream? part = null;
            try
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[BufferSize];
                int n;
                while ((n = await rawContent.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buf, 0, n);
                    size += n;
                    if (part is null && small.Length + n > SmallMailLimit)
                    {
                        part = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
                        await part.WriteAsync(small.GetBuffer().AsMemory(0, (int)small.Length), ct).ConfigureAwait(false);
                        small.SetLength(0);
                    }
                    if (part is null) small.Write(buf, 0, n);
                    else await part.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                hash = hasher.GetHashAndReset();
                if (part is not null) await part.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                if (part is not null) await part.DisposeAsync().ConfigureAwait(false);
                TryDelete(partPath);
                throw;
            }

            var key = Sha256Key.FromBytes(hash);
            var sha = key.ToHex();
            var now = DateTimeOffset.UtcNow;

            if (_known.TryGetValue(key, out var idx))
            {
                TryDelete(partPath);
                AppendPendingEvent(new JournalEvent
                {
                    Type = JournalEventType.Located,
                    Timestamp = now,
                    Sha256 = sha,
                    Envelope = envelope with { Size = size },
                    PackId = idx >= 0 ? _packIds[idx] : null,
                });
                return new StorePutResult(sha, size, true, idx >= 0 ? _packIds[idx] : "");
            }

            var file = sha + (envelope.Format == MessageFormat.Msg ? ".msg" : ".eml");
            var target = Path.Combine(_openDir, file);
            if (part is null)
            {
                await using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.Asynchronous);
                await dst.WriteAsync(small.GetBuffer().AsMemory(0, (int)small.Length), ct).ConfigureAwait(false);
            }
            else
            {
                File.Move(partPath, target, overwrite: true); // overwrite: orphan from an earlier crash
            }

            _openId ??= NewLocalPackId();
            if (_openCount == 0) File.WriteAllText(Path.Combine(_openDir, "pack.id"), _openId, Utf8NoBom);
            _openWriter ??= new StreamWriter(
                new FileStream(OpenManifestPath, FileMode.Append, FileAccess.Write, FileShare.Read), Utf8NoBom)
            { AutoFlush = true, NewLine = "\n" };
            _openWriter.WriteLine(JsonSerializer.Serialize(ManifestEntry.Create(envelope, sha, size, file, now), StoreJson.Options));

            _known[key] = -1;
            _staged[key] = new StagedItem(null, file);
            _openBytes += size;
            _openCount++;

            if (_openBytes >= _packTargetBytes)
                await Task.Run(SealOpenPack, CancellationToken.None).ConfigureAwait(false);

            return new StorePutResult(sha, size, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Flush

    /// <summary>One line per message: what the last flush did not manage for individual targets (the flush itself succeeded).</summary>
    public IReadOnlyList<string> LastFlushWarnings { get; private set; } = [];

    /// <summary>Per-target outcome of the last flush (the owner's own share first, then the mirrors).</summary>
    internal IReadOnlyList<TargetFlushResult> LastTargetResults { get; private set; } = [];

    internal sealed record TargetFlushResult(string TargetKey, string Path, bool Reachable, string? Error)
    {
        public bool Ok => Reachable && Error is null;
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        if (_isMirror) throw new InvalidOperationException("A mirror target is flushed by the owner of the staging area.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            LastFlushError = null;
            LastFlushWarnings = [];
            await Task.Run(SealOpenPack, CancellationToken.None).ConfigureAwait(false);

            var targets = new List<PackArchiveStore> { this };
            targets.AddRange(_mirrors);
            RotatePendingEvents();
            var sealedIds = ListSealedIds();
            var batches = ListBatches();

            // One archive set id for all copies: an existing one wins, otherwise the set gets a new one with its first copy.
            string? setId;
            try { setId = ResolveSetId(targets); }
            catch (FormatFileMissingException ex)
            {
                // Its set id is not known right now. A new one for the other targets could never be joined with it: nothing is written this time.
                LastFlushError = ex.Message;
                LastTargetResults = targets.Select(t => new TargetFlushResult(t._targetKey, t._share, true, ex.Message)).ToList();
                _needsBackfill = true;
                return;
            }
            foreach (var target in targets) target._othersHoldTheArchive = setId is not null;
            if (targets.Count > 1) setId ??= Guid.NewGuid().ToString("D");

            // Always check every target, also with nothing to upload: a flush before a delete pass must notice an outage.
            var results = new List<TargetFlushResult>();
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(ReferenceEquals(target, this)
                    ? await UploadToTargetCoreAsync(sealedIds, batches, setId, ct).ConfigureAwait(false)
                    : await target.UploadToTargetAsync(sealedIds, batches, setId, ct).ConfigureAwait(false));
            }
            LastTargetResults = results;

            ReleaseStaging(sealedIds, batches, targets);

            // New targets and ones that were down earlier get what they miss from a target that has it.
            var backfillWarnings = new List<string>();
            if (_needsBackfill && results.Count(r => r.Ok) > 1)
                backfillWarnings = await BackfillAllAsync(targets, setId, results, ct).ConfigureAwait(false);
            if (results.Count(r => r.Ok) > 1 && targets.Any(t => t.LacksEvents()))
            {
                var reachable = targets.Where(t => results.Any(r => r.TargetKey == t._targetKey && r.Ok)).ToList();
                backfillWarnings.AddRange(await ReconcileAsync(reachable, _requiredKeys, this, t => t.LacksEvents(), ct).ConfigureAwait(false));
            }
            _needsBackfill = results.Any(r => !r.Ok) || backfillWarnings.Count > 0;

            if (results.All(r => !r.Ok))
                LastFlushError = results[0].Error;
            else
                LastFlushWarnings = results.Where(r => !r.Ok).Select(r => r.Error!).Concat(backfillWarnings).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool _needsBackfill = true;
    /// <summary>Set by the flush: some location held this archive before anything was written.</summary>
    private bool _othersHoldTheArchive;

    /// <summary>Mirror entry point: upload what this target is still missing (called by the owner, which holds its own gate).</summary>
    internal async Task<TargetFlushResult> UploadToTargetAsync(IReadOnlyList<string> sealedIds, IReadOnlyList<string> batches, string? setId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await UploadToTargetCoreAsync(sealedIds, batches, setId, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>Uploads the sealed packs and journal batches this target has not confirmed yet. The caller holds the gate.</summary>
    private async Task<TargetFlushResult> UploadToTargetCoreAsync(IReadOnlyList<string> allSealed, IReadOnlyList<string> allBatches, string? setId, CancellationToken ct)
    {
        EnsureInit();
        if (!Directory.Exists(_share))
            return new TargetFlushResult(_targetKey, _share, false, Loc.Format("Store.TargetUnreachable", _share));

        var sealedIds = allSealed.Where(id => !File.Exists(DoneMarker(id))).ToList();
        var batches = allBatches.Where(b => !File.Exists(BatchDoneMarker(b))).ToList();
        if (sealedIds.Count == 0 && batches.Count == 0)
            return new TargetFlushResult(_targetKey, _share, true, null);

        var pending = new List<JournalEvent>();

        var uploaded = new List<UploadedPack>();
        var events = new List<JournalEvent>();
        Exception? failure = null;
        try
        {
            var archiveId = EnsureShareInitialized(setId);
            SyncJournalCore(archiveId, ct);
            foreach (var localId in sealedIds)
            {
                ct.ThrowIfCancellationRequested();
                var up = await UploadSealedAsync(localId, ct).ConfigureAwait(false);
                uploaded.Add(up);
                events.AddRange(AddedEvents(up));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure = ex;
        }

        // In order, and not past a batch that must wait; this location then counts as behind (LacksEvents) and gets the events after its packs.
        var taken = new List<string>();
        foreach (var b in batches)
        {
            var read = ReadBatch(b);
            if (!HoldsSurvivors(read, uploaded)) break;
            pending.AddRange(read.Select(ev => _isMirror ? ev with { PackId = null } : ev));   // pack ids are per target; the owner's id means nothing here
            taken.Add(b);
        }
        batches = taken;
        var behind = LacksEvents();
        void Delivered()
        {
            if (batches.Count > 0 && !behind) WriteMark(DeliveredMark, batches[^1]);
            foreach (var b in batches) File.WriteAllText(BatchDoneMarker(b), "", Utf8NoBom);
        }

        var includePending = failure is null && pending.Count > 0;
        if (includePending) events.AddRange(pending);

        if (events.Count > 0)
        {
            try
            {
                var journalKey = WriteJournal(events);
                CommitUploaded(uploaded, journalKey);
                foreach (var up in uploaded) File.WriteAllText(DoneMarker(up.LocalId), up.PackId, Utf8NoBom);
                if (includePending) Delivered();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }
        }
        else if (failure is null && batches.Count > 0)
        {
            Delivered();   // batch files without events
        }

        return new TargetFlushResult(_targetKey, _share, true, failure?.Message);
    }

    private static IEnumerable<JournalEvent> AddedEvents(UploadedPack up) =>
        up.Entries.Select(e => new JournalEvent
        {
            Type = JournalEventType.Added,
            Timestamp = e.ArchivedAt,
            Sha256 = e.Sha256,
            Envelope = e.ToEnvelope(),
            PackId = up.PackId,
        });

    private string DoneMarker(string localId, string? key = null) => SealedPath(localId, ".done." + (key ?? _targetKey));
    private string UploadedMarker(string localId) => SealedPath(localId, ".uploaded." + _targetKey);
    private string BatchPath(string batch) => Path.Combine(_batchDir, batch);
    private string BatchDoneMarker(string batch, string? key = null) => BatchPath(batch) + ".done." + (key ?? _targetKey);

    /// <summary>The set id of the first target that says one, or null. Throws when none does and one of them holds an archive without a visible format.json.</summary>
    private static string? ResolveSetId(IEnumerable<PackArchiveStore> targets)
    {
        FormatFileMissingException? hidden = null;
        foreach (var t in targets)
        {
            try
            {
                if (!Directory.Exists(t._share)) continue;
                if (t.ReadFormatFile() is { } fmt) return fmt.EffectiveSetId;
            }
            catch (FormatFileMissingException ex) { hidden ??= ex; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return hidden is null ? null : throw hidden;
    }

    /// <summary>Deletes sealed packs and journal batches that every required target has confirmed (any target, if none is required).</summary>
    private void ReleaseStaging(IReadOnlyList<string> sealedIds, IReadOnlyList<string> batches, IReadOnlyList<PackArchiveStore> targets)
    {
        var keys = targets.Select(t => t._targetKey).ToList();
        var needed = keys.Where(k => _requiredKeys.Contains(k)).ToList();
        bool Complete(Func<string, bool> confirmedBy) => needed.Count > 0 ? needed.All(confirmedBy) : keys.Any(confirmedBy);

        foreach (var id in sealedIds)
        {
            if (!Complete(k => File.Exists(DoneMarker(id, k)))) continue;
            foreach (var e in ReadManifestFile(SealedPath(id, ".manifest.jsonl")))
                if (Sha256Key.TryParse(e.Sha256, out var key) && _staged.TryGetValue(key, out var st) && st.SealedId == id)
                    _staged.Remove(key);
            foreach (var k in keys)
            {
                TryDelete(DoneMarker(id, k));
                TryDelete(SealedPath(id, ".uploaded." + k));
            }
            TryDelete(SealedPath(id, ".zip"));
            TryDelete(SealedPath(id, ".manifest.jsonl"));
        }

        foreach (var b in batches)
        {
            if (!Complete(k => File.Exists(BatchDoneMarker(b, k)))) continue;
            if (string.CompareOrdinal(ReadMark(ReleasedMark) ?? "", b) < 0) WriteMark(ReleasedMark, b);   // first: a location without it is known to be behind
            foreach (var k in keys) TryDelete(BatchDoneMarker(b, k));
            TryDelete(BatchPath(b));
        }
    }

    private async Task<List<string>> BackfillAllAsync(IReadOnlyList<PackArchiveStore> targets, string? setId, IReadOnlyList<TargetFlushResult> results, CancellationToken ct)
    {
        var ok = targets.Where(t => results.Any(r => r.TargetKey == t._targetKey && r.Ok)).ToList();
        var warnings = new List<string>();
        foreach (var dest in ok)
            foreach (var source in ok)
            {
                if (ReferenceEquals(dest, source)) continue;
                ct.ThrowIfCancellationRequested();
                try { await dest.BackfillFromAsync(source, setId, this, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    warnings.Add(Loc.Format("Store.BackfillFailed", dest._share, source._share, ex.Message));
                }
            }
        return warnings;
    }

    /// <summary>
    /// Copies packs this share lacks (messages the source target has but this one does not) from <paramref name="source"/>:
    /// the pack file is copied and read back like an upload, the journal gets the matching Added events.
    /// </summary>
    /// <param name="gateHolder">The store whose gate the caller already holds (the flushing owner); its gate is not taken again.</param>
    internal async Task BackfillFromAsync(PackArchiveStore source, string? setId, PackArchiveStore gateHolder, CancellationToken ct)
    {
        var packs = new List<(string Path, List<Sha256Key> Keys)>();
        var lockSource = !ReferenceEquals(source, gateHolder);
        if (lockSource) await source._gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            source.EnsureInit();
            if (!Directory.Exists(source._share)) return;
            foreach (var group in source._known.Where(kv => kv.Value >= 0).GroupBy(kv => kv.Value))
                packs.Add((source.PackPath(source._packIds[group.Key]), group.Select(kv => kv.Key).ToList()));
        }
        finally
        {
            if (lockSource) source._gate.Release();
        }

        var lockThis = !ReferenceEquals(this, gateHolder);
        if (lockThis) await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            if (!Directory.Exists(_share)) return;
            var missing = packs.Where(p => p.Keys.Any(k => !(_known.TryGetValue(k, out var i) && i >= 0))).ToList();
            if (missing.Count == 0) return;

            var archiveId = EnsureShareInitialized(setId);
            SyncJournalCore(archiveId, ct);
            MarkEventsMissing();   // a pack brings only its Added events
            var uploaded = new List<UploadedPack>();
            var events = new List<JournalEvent>();
            Exception? failure = null;
            try
            {
                foreach (var (path, keys) in missing)
                {
                    ct.ThrowIfCancellationRequested();
                    // Re-check after the journal sync: another machine may have copied it meanwhile.
                    if (keys.All(k => _known.TryGetValue(k, out var i) && i >= 0)) continue;
                    if (!File.Exists(path)) continue;
                    var entries = ReadManifestFromPack(path);
                    var up = await UploadPackFileAsync("", path, entries, null, ct).ConfigureAwait(false);
                    uploaded.Add(up);
                    events.AddRange(AddedEvents(up));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failure = ex;
            }
            if (events.Count > 0) CommitUploaded(uploaded, WriteJournal(events));
            if (failure is not null) throw failure is InvalidDataException ? new InvalidDataException(failure.Message) : new IOException(failure.Message);
        }
        finally
        {
            if (lockThis) _gate.Release();
        }
    }

    private static List<ManifestEntry> ReadManifestFromPack(string packPath)
    {
        using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize, FileOptions.SequentialScan);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException($"{Path.GetFileName(packPath)}: manifest.jsonl fehlt.");
        using var reader = new StreamReader(entry.Open(), Utf8NoBom);
        var list = new List<ManifestEntry>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            try
            {
                var e = JsonSerializer.Deserialize<ManifestEntry>(line, StoreJson.Options);
                if (e is not null) list.Add(e);
            }
            catch (JsonException ex) { throw new InvalidDataException(Loc.Format("Store.ManifestUnreadable", Path.GetFileName(packPath), ex.Message)); }
        }
        return list;
    }

    // ------------------------------------------------------ Inspect / sync

    /// <summary>One pack as the journal and the share show it: the messages it holds, and whether the file is there.</summary>
    internal sealed record PackFacts(string PackId, string Path, long Length, bool Exists, IReadOnlyList<Sha256Key> Keys);

    /// <summary>Quick state of one target: journal and pack list only, no pack is opened.</summary>
    internal sealed record TargetInspection(bool Reachable, string? SetId, string? ArchiveId, string? Error, IReadOnlyList<PackFacts> Packs)
    {
        public bool HasArchive => SetId is not null;
        public static TargetInspection Down { get; } = new(false, null, null, null, []);
    }

    internal async Task<TargetInspection> InspectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            try
            {
                if (!Directory.Exists(_share)) return TargetInspection.Down;
                var fmt = ReadFormatFile();
                SyncJournalCore(null, ct);   // incremental: only journal files not seen before; also drops a cache of a replaced share
                if (fmt is null) return new TargetInspection(true, null, null, null, []);

                var groups = new SortedDictionary<string, List<Sha256Key>>(StringComparer.Ordinal);
                foreach (var (key, idx) in _known)
                {
                    if (idx < 0) continue;
                    var id = _packIds[idx];
                    if (!groups.TryGetValue(id, out var list)) groups[id] = list = new List<Sha256Key>();
                    list.Add(key);
                }
                var packs = new List<PackFacts>(groups.Count);
                foreach (var (packId, keys) in groups)
                {
                    ct.ThrowIfCancellationRequested();
                    string path;
                    try { path = PackPath(packId); }
                    catch (InvalidDataException) { continue; }
                    var info = new FileInfo(path);
                    var exists = info.Exists;
                    var length = exists ? info.Length : 0;
                    // Only the view store learns lengths this way; a real store keeps what it recorded at upload (tamper check).
                    if (_inspector && exists && (!_packInfo.TryGetValue(packId, out var old) || old.Length < 0)) RememberPack(packId, length, null);
                    packs.Add(new PackFacts(packId, path, length, exists, keys));
                }
                return new TargetInspection(true, fmt.EffectiveSetId, fmt.ArchiveId, null, packs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new TargetInspection(Directory.Exists(_share), null, null, ex.Message, []);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The messages this target holds according to its journal (each hash once).</summary>
    internal async Task<IReadOnlyList<Sha256Key>> DurableKeysAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            return _known.Where(kv => kv.Value >= 0).Select(kv => kv.Key).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Copies one pack of another target to this share: copy as tmp, read back, rename, then a journal file for exactly this pack
    /// is written at once. Every pack is therefore complete (or absent) on its own, which makes a sync resumable at any point.
    /// A network error is retried after each of <paramref name="retryDelays"/>; the last error is thrown. Returns the number of messages.
    /// </summary>
    internal async Task<int> CopyPackAsync(PackFacts source, string? setId, IReadOnlyList<TimeSpan> retryDelays, Action<long> onBytes, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            UploadedPack? up = null;
            for (var attempt = 0; up is null; attempt++)
            {
                long counted = 0;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Directory.Exists(_share)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", _share));
                    var archiveId = EnsureShareInitialized(setId);
                    SyncJournalCore(archiveId, ct);
                    MarkEventsMissing();   // a pack brings only its Added events
                    var entries = ReadManifestFromPack(source.Path);
                    up = await UploadPackFileAsync("", source.Path, entries, null, ct, n => { counted += n; onBytes(n); }, cleanupTmpOnFailure: true)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    onBytes(-counted);
                    if (attempt >= retryDelays.Count) throw;
                    await Task.Delay(retryDelays[attempt], ct).ConfigureAwait(false);
                }
            }

            // The pack is on the share: the journal entry must follow even if a cancel arrives now.
            var events = AddedEvents(up).ToList();
            string? journalKey = null;
            for (var attempt = 0; journalKey is null; attempt++)
            {
                try { journalKey = WriteJournal(events); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= retryDelays.Count)
                        throw new IOException(Loc.Format("Store.JournalWriteFailed", up.PackId, ex.Message), ex);
                    await Task.Delay(retryDelays[attempt], CancellationToken.None).ConfigureAwait(false);
                }
            }
            CommitUploaded([up], journalKey);
            return up.Entries.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------- Durable

    public async Task<bool> IsDurableAsync(string sha256, CancellationToken ct)
    {
        if (!Sha256Key.TryParse(sha256, out var key)) return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            return _known.TryGetValue(key, out var idx) && idx >= 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A pack that passed the share check is trusted for this long (one check per pack and run).</summary>
    private const long PackCheckTtlMs = 10 * 60 * 1000;

    public async Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        OpenPack? open = null;
        // The pack is there as recorded, and the entry of this message still hashes to its name.
        async Task<bool> HoldsAsync(Sha256Key key, string packId)
        {
            if (PackIntactOnShare(packId))
            {
                // Existence and length are not enough: the entry itself must still hash to its name (bit rot, truncated
                // copy with the right size). Done once per message and process; a mismatch is handled like a lost pack.
                if (_entryHashVerifiedAt.TryGetValue(key, out var hashedAt) && Environment.TickCount64 - hashedAt < PackCheckTtlMs) return true;
                if (open?.PackId != packId)
                {
                    if (open is not null) await open.DisposeAsync().ConfigureAwait(false);
                    open = null;
                    open = TryOpenPack(packId);
                }
                if (open is not null && await EntryHashMatchesAsync(open.Zip, key, ct).ConfigureAwait(false))
                {
                    _entryHashVerifiedAt[key] = Environment.TickCount64;
                    return true;
                }
                if (open is not null) await open.DisposeAsync().ConfigureAwait(false);
                open = null;
            }
            _packVerifiedAt.Remove(packId);                        // the next look asks the location again
            return false;
        }
        try
        {
            EnsureInit();
            // Pack by pack, so that each one is opened once and not once per message.
            if (sha256.Count > 1) sha256 = sha256.OrderBy(s => Sha256Key.TryParse(s, out var k) && _known.TryGetValue(k, out var i) ? i : -1).ToList();
            try
            {
                if (!Directory.Exists(_share)) return confirmed;
                var fmt = ReadFormatFile();
                if (fmt is null || !string.Equals(fmt.ArchiveId ?? "", _cachedArchiveId, StringComparison.Ordinal))
                {
                    // Share replaced / reset: SyncJournalCore throws the cache away (or re-binds it). Nothing is confirmed in this call.
                    SyncJournalCore(null, ct);
                    return confirmed;
                }

                var doubtful = new Dictionary<string, List<(string Sha, Sha256Key Key)>>(StringComparer.Ordinal);   // pack -> messages, the one that failed first
                foreach (var sha in sha256)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Sha256Key.TryParse(sha, out var key)) continue;
                    if (!_known.TryGetValue(key, out var idx) || idx < 0) continue;
                    var packId = _packIds[idx];
                    if (doubtful.TryGetValue(packId, out var others)) { others.Add((sha, key)); continue; }
                    try
                    {
                        if (await HoldsAsync(key, packId).ConfigureAwait(false)) confirmed.Add(sha);
                        else doubtful[packId] = [(sha, key)];
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Another program keeps this one file open, or a part of it cannot be read: not confirmed and not lost. The other packs are asked as long as the location answers.
                        if (open is not null) await open.DisposeAsync().ConfigureAwait(false);
                        open = null;
                        _packVerifiedAt.Remove(packId);
                        RequireArchive();
                    }
                }
                if (doubtful.Count == 0) return confirmed;

                // One look proves nothing: a network drive can say for a moment that a file is not there. What is discarded is archived again, so
                // look again after a pause (once per call), and discard only what is gone or damaged then as well.
                await Task.Delay(LossRecheckDelay, ct).ConfigureAwait(false);
                RequireArchive();
                var listings = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (packId, messages) in doubtful)
                    for (var i = 0; i < messages.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (await HoldsAsync(messages[i].Key, packId).ConfigureAwait(false)) { confirmed.Add(messages[i].Sha); continue; }
                        if (i > 0) continue;                       // seen for the first time: not confirmed, and the next check decides
                        if (LossIsProven(packId, listings)) InvalidatePack(packId);
                        break;
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Share trouble in the middle of the check: only what was confirmed before counts.
            }
            return confirmed;
        }
        finally
        {
            if (open is not null) await open.DisposeAsync().ConfigureAwait(false);
            _gate.Release();
        }
    }

    /// <summary>When the zip entry of a message was last hashed on the share (same trust window as <see cref="PackCheckTtlMs"/>).</summary>
    private readonly Dictionary<Sha256Key, long> _entryHashVerifiedAt = new();

    private sealed record OpenPack(string PackId, FileStream File, ZipArchive Zip) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Zip.Dispose();
            await File.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The pack on the share, freshly opened. Null: its name or its ZIP directory is damaged. IO errors propagate (the caller treats them as an outage).</summary>
    private OpenPack? TryOpenPack(string packId)
    {
        string path;
        try { path = PackPath(packId); }
        catch (InvalidDataException) { return null; }
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try { return new OpenPack(packId, fs, new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true)); }
        catch (InvalidDataException) { fs.Dispose(); return null; }
        catch { fs.Dispose(); throw; }
    }

    /// <summary>Compares the SHA-256 of the message's entry with its name. False: entry missing or hash differs. IO errors propagate (an outage).</summary>
    private static async Task<bool> EntryHashMatchesAsync(ZipArchive zip, Sha256Key key, CancellationToken ct)
    {
        var hex = key.ToHex();
        try
        {
            var entry = zip.GetEntry(hex + ".eml") ?? zip.GetEntry(hex + ".msg");
            if (entry is null) return false;
            await using var s = entry.Open();
            var hash = await SHA256.HashDataAsync(s, ct).ConfigureAwait(false);
            return Sha256Key.FromBytes(hash) == key;
        }
        catch (InvalidDataException) { return false; }   // damaged directory or deflate stream
    }

    public async Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            HashSet<string> Unknown() => sha256.Where(s => !(Sha256Key.TryParse(s, out var key) && _known.ContainsKey(key))).ToHashSet(StringComparer.Ordinal);
            var missing = Unknown();
            if (missing.Count == 0 || _journalRead) return missing;

            // So far this is only what the local cache and an incomplete look say. Missing mails are archived again, so all journal files that are
            // there must have been read to their end first. Tried once in a while, never per message.
            if (_fullReadTriedAt is null || Environment.TickCount64 - _fullReadTriedAt >= PackCheckTtlMs)
            {
                _fullReadTriedAt = Environment.TickCount64;
                try { SyncJournalCore(null, ct, full: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                missing = Unknown();
            }
            return missing.Count > 0 && !_journalRead ? null : missing;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetArchiveIdAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            try { return Directory.Exists(_share) ? ReadFormatFile()?.ArchiveId : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Set id shared by all copies of the archive (format.json), or null if the share is unreachable or holds no archive yet.</summary>
    internal async Task<string?> GetSetIdAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            try { return Directory.Exists(_share) ? ReadFormatFile()?.EffectiveSetId : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Directory.Exists on a dead UNC path can block for a long time, so it runs with a timeout.</summary>
    internal async Task<bool> ProbeReachableAsync(TimeSpan timeout, CancellationToken ct)
    {
        var probe = Task.Run(() => Directory.Exists(_share), CancellationToken.None);
        var finished = await Task.WhenAny(probe, Task.Delay(timeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return finished == probe && await probe.ConfigureAwait(false);
    }

    /// <summary>Pack file exists with the length recorded at upload and the journal file that announced it exists.</summary>
    private bool PackIntactOnShare(string packId)
    {
        if (_packVerifiedAt.TryGetValue(packId, out var at) && Environment.TickCount64 - at < PackCheckTtlMs) return true;
        string path;
        try { path = PackPath(packId); }
        catch (InvalidDataException) { return false; }
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        if (_packInfo.TryGetValue(packId, out var meta))
        {
            if (meta.Length >= 0 && info.Length != meta.Length) return false;
            if (meta.JournalKey is { } journal && !File.Exists(Path.Combine(_share, "journal", journal))) return false;
        }
        _packVerifiedAt[packId] = Environment.TickCount64;
        return true;
    }

    /// <summary>
    /// After a second look failed as well: is the pack (or its journal file) really gone or damaged? Only when the folders can be listed and the
    /// listing says the same as the question for the single file. A folder that cannot be listed throws (an outage).
    /// </summary>
    private bool LossIsProven(string packId, Dictionary<string, HashSet<string>> listings)
    {
        bool Listed(params string[] parts)
        {
            var dir = _share;
            foreach (var part in parts)
            {
                if (!listings.TryGetValue(dir, out var names))
                    listings[dir] = names = Directory.EnumerateFileSystemEntries(dir).Select(e => Path.GetFileName(e)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!names.Contains(part)) return false;
                dir = Path.Combine(dir, part);
            }
            return true;
        }
        var path = PackPath(packId);
        var there = Listed("packs", Path.GetFileName(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        if (there != File.Exists(path)) return false;
        if (!there) return true;
        return !(_packInfo.TryGetValue(packId, out var meta) && meta.JournalKey is { } journal)
               || Listed(["journal", .. journal.Split('/')]) == File.Exists(Path.Combine(_share, "journal", journal));
    }

    /// <summary>The pack (or its journal) is gone from a reachable share: its messages are no longer durable and get stored again.</summary>
    private void InvalidatePack(string packId)
    {
        if (_packIndex.TryGetValue(packId, out var idx))
            foreach (var k in _known.Where(kv => kv.Value == idx).Select(kv => kv.Key).ToList()) { _known.Remove(k); _entryHashVerifiedAt.Remove(k); }
        _packVerifiedAt.Remove(packId);
        if (_invalidPacks.Add(packId))
        {
            Directory.CreateDirectory(_stateDir);
            File.AppendAllLines(Path.Combine(_stateDir, "invalid-packs.txt"), [packId], Utf8NoBom);
        }
    }

    private void RememberPack(string packId, long length, string? journalKey)
    {
        _packInfo.TryGetValue(packId, out var old);
        var merged = new PackInfo(length >= 0 ? length : old?.Length ?? -1, journalKey ?? old?.JournalKey);
        if (merged == old) return;
        _packInfo[packId] = merged;
        Directory.CreateDirectory(_stateDir);
        File.AppendAllLines(Path.Combine(_stateDir, "packs.txt"), [$"{packId} {merged.Length} {merged.JournalKey ?? "-"}"], Utf8NoBom);
    }

    // ----------------------------------------------------------------- Open

    public async Task<Stream> OpenAsync(string sha256, CancellationToken ct)
    {
        if (!Sha256Key.TryParse(sha256, out var key))
            throw new ArgumentException("Invalid SHA-256 value.", nameof(sha256));
        var sha = key.ToHex();

        // The location can change between lookup and open (seal / flush), so retry once.
        for (var attempt = 0; ; attempt++)
        {
            StagedItem? staged = null;
            string? packId = null;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureInit();
                if (_staged.TryGetValue(key, out var st)) staged = st;
                else if (_known.TryGetValue(key, out var idx) && idx >= 0) packId = _packIds[idx];
                else
                {
                    // maybe archived by another machine meanwhile
                    try { SyncJournalCore(null, ct); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                    if (_known.TryGetValue(key, out idx) && idx >= 0) packId = _packIds[idx];
                }
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                if (staged is { SealedId: null } open)
                    return new FileStream(Path.Combine(_openDir, open.File), FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous);
                if (staged is { SealedId: { } sid })
                    return await ReadEntryFromSealedAsync(SealedPath(sid, ".zip"), sha, ct).ConfigureAwait(false);
                if (packId is not null)
                    return await ReadEntryFromSharePackAsync(PackPath(packId), sha, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && staged is not null && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            throw new FileNotFoundException(Loc.Format("Store.NotInArchive", sha));
        }
    }

    // ------------------------------------------------------------ Tombstone

    public async Task TombstoneAsync(string sha256, string reason, CancellationToken ct)
    {
        if (!Sha256Key.TryParse(sha256, out var key))
            throw new ArgumentException("Invalid SHA-256 value.", nameof(sha256));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            JournalChain?.BeforeTombstone(_share, key.ToHex());   // GoBD mode: refuses before received + retention period
            AppendPendingEvent(new JournalEvent
            {
                Type = JournalEventType.Tombstoned,
                Timestamp = DateTimeOffset.UtcNow,
                Sha256 = key.ToHex(),
                Reason = reason,
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    // -------------------------------------------------------------- Journal

    public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { EnsureInit(); }
        finally { _gate.Release(); }

        if (!Directory.Exists(_share)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", _share));
        var root = Path.Combine(_share, "journal");
        if (!Directory.Exists(root)) yield break;

        foreach (var (path, _) in ListJournalFiles(root))
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(fs, Utf8NoBom);
            string? line;
            var lineNo = 0;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                lineNo++;
                if (line.Length == 0) continue;
                yield return ParseJournalLine(line, path, lineNo);
            }
        }
    }

    /// <summary>
    /// The journal file by file (same order as <see cref="ReadJournalAsync"/>), skipping the files whose key is in
    /// <paramref name="skipKeys"/>. Journal files are never changed once written, so a caller can remember the keys it has processed
    /// (the IMAP storage target does, A3).
    /// </summary>
    internal async IAsyncEnumerable<(string Key, List<JournalEvent> Events)> ReadJournalFilesAsync(IReadOnlySet<string> skipKeys,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { EnsureInit(); }
        finally { _gate.Release(); }

        if (!Directory.Exists(_share)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", _share));
        var root = Path.Combine(_share, "journal");
        if (!Directory.Exists(root)) yield break;

        foreach (var (path, key) in ListJournalFiles(root))
        {
            if (skipKeys.Contains(key)) continue;
            var events = new List<JournalEvent>();
            await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                             BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var reader = new StreamReader(fs, Utf8NoBom))
            {
                string? line;
                var lineNo = 0;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
                {
                    lineNo++;
                    if (line.Length == 0) continue;
                    events.Add(ParseJournalLine(line, path, lineNo));
                }
            }
            yield return (key, events);
        }
    }

    // --------------------------------------------------------------- Verify

    public async Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) =>
        (await VerifyPacksAsync(new PackVerifyOptions { Deep = deep }, ct).ConfigureAwait(false)).Report;

    /// <summary>
    /// Check of all or some packs (W4 P3): a sample, a slice after a cursor, with a time or byte budget and a read throttle.
    /// Without options it is the same check as <see cref="VerifyAsync"/>.
    /// </summary>
    public async Task<PackVerifyResult> VerifyPacksAsync(PackVerifyOptions options, CancellationToken ct)
    {
        var deep = options.Deep;
        var clock = Stopwatch.StartNew();
        var problems = new List<string>();
        var expectedByPack = new Dictionary<string, HashSet<Sha256Key>>(StringComparer.Ordinal); // packId -> hashes the journal says are in it
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);                  // packId -> path

        // The gate is held only for this snapshot of the metadata. Hashing 200 GB takes hours; reading, writing and
        // flushing in the same process must not wait for it.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            if (!Directory.Exists(_share))
                return PackVerifyResult.Failed([Loc.Format("Store.TargetUnreachable", _share)]);

            try { SyncJournalCore(null, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return PackVerifyResult.Failed([Loc.Format("Store.JournalUnreadable", ex.Message)]);
            }

            foreach (var (k, idx) in _known)
            {
                if (idx < 0) continue;
                var id = _packIds[idx];
                if (!expectedByPack.TryGetValue(id, out var set)) expectedByPack[id] = set = new HashSet<Sha256Key>();
                set.Add(k);
            }

            var packsRoot = Path.Combine(_share, "packs");
            if (Directory.Exists(packsRoot))
                foreach (var f in Directory.EnumerateFiles(packsRoot, "*", SearchOption.AllDirectories))
                {
                    if (!f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var id = Path.GetFileNameWithoutExtension(f);
                    if (PackIdPattern.IsMatch(id)) found[id] = f;
                }
        }
        finally
        {
            _gate.Release();
        }

        var damaged = new List<Sha256Key>();
        foreach (var (id, keys) in expectedByPack)
            if (!found.ContainsKey(id))
            {
                problems.Add($"Pack {id} fehlt auf dem Share (laut Journal vorhanden).");
                damaged.AddRange(keys);
            }

        var packs = 0;
        var messages = 0;
        long bytesRead = 0, bytesTotal = 0;
        string? lastPackId = null;
        var completed = true;
        var throttle = options.BytesPerSecond is > 0 ? new ReadThrottle(options.BytesPerSecond.Value) : null;
        var selected = found.Where(kv => (options.OnlyPackIds is null || options.OnlyPackIds.Contains(kv.Key))
                                         && (options.AfterPackId is null || string.CompareOrdinal(kv.Key, options.AfterPackId) > 0)).ToList();
        foreach (var (_, p) in selected) bytesTotal += SafeLength(p);
        foreach (var (packId, path) in selected)
        {
            ct.ThrowIfCancellationRequested();
            // The budget is checked between packs, so a pack that was started is always finished (a cursor never points into a pack).
            if (packs > 0 && (options.Budget is { } budget && clock.Elapsed >= budget || options.MaxBytes is { } max && bytesRead >= max))
            {
                completed = false;
                break;
            }
            packs++;
            FaultHook?.Invoke(StoreStage.VerifyingPack, path);
            HashSet<Sha256Key>? expected = null;
            if (expectedByPack.TryGetValue(packId, out var set)) expected = set;
            else problems.Add(Loc.Format("Store.PackNotInJournal", packId));
            var before = bytesRead;
            messages += await VerifyPackFileAsync(path, packId, expected, exact: false, deep, problems, ct, throttle, n => bytesRead += n, damaged).ConfigureAwait(false);
            lastPackId = packId;
            options.Progress?.Report(new PackVerifyProgress(packs, selected.Count, bytesRead, bytesTotal, packId));
        }

        problems.AddRange(await IntactDuplicatesAsync(damaged, ct).ConfigureAwait(false));
        var report = new VerifyReport(packs, messages, problems);
        // A slice or sample is not "the" check of the share: the status file on the share is only written for a complete check.
        if (options.WriteStatusFile && options.OnlyPackIds is null && options.AfterPackId is null && completed) TryWriteVerifyFile(report, deep);
        return new PackVerifyResult(report, bytesRead, clock.Elapsed, selected.Count, bytesTotal, lastPackId, completed);
    }

    /// <summary>
    /// For damaged messages that stand for hidden duplicates: a duplicate with the same content that is intact here, and the run that shows it again. One line per message.
    /// </summary>
    private async Task<List<string>> IntactDuplicatesAsync(IReadOnlyCollection<Sha256Key> damaged, CancellationToken ct)
    {
        var lines = new List<string>();
        if (damaged.Count == 0) return lines;
        var marks = new Dictionary<string, DuplicateMark>(StringComparer.Ordinal);       // hidden duplicate -> run and the copy that stays
        try
        {
            await foreach (var ev in ReadJournalAsync(ct).ConfigureAwait(false))
                if (ev.Type == JournalEventType.Tombstoned && DuplicateMark.Parse(ev.Reason) is { } mark) marks[ev.Sha256] = mark; else marks.Remove(ev.Sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return lines; }   // the caller has reported the journal
        if (marks.Count == 0) return lines;
        var hidden = marks.ToLookup(m => m.Value.Sha256, m => m.Key, StringComparer.Ordinal);

        async Task<bool> IsIntactAsync(string sha)
        {
            if (!Sha256Key.TryParse(sha, out var key)) return false;
            string? packId;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try { packId = _known.TryGetValue(key, out var idx) && idx >= 0 ? _packIds[idx] : null; }
            finally { _gate.Release(); }
            if (packId is null) return false;
            try
            {
                if (TryOpenPack(packId) is not { } pack) return false;
                await using (pack) return await EntryHashMatchesAsync(pack.Zip, key, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        foreach (var sha in damaged.Select(k => k.ToHex()).Distinct())
        {
            if (marks.ContainsKey(sha)) continue;                                         // hidden itself: the copy that stays is another one
            var open = new Queue<string>(hidden[sha]);
            for (var seen = new HashSet<string>(StringComparer.Ordinal) { sha }; open.TryDequeue(out var copy);)
            {
                if (!seen.Add(copy)) continue;
                if (await IsIntactAsync(copy).ConfigureAwait(false)) { lines.Add(Loc.Format("Store.IntactDuplicate", sha, copy, marks[copy].RunId)); break; }
                foreach (var further in hidden[copy]) open.Enqueue(further);
            }
            if (lines.Count >= MaxProblemsPerPack * 4) { lines.Add(Loc.Get("Store.IntactDuplicatesMore")); break; }
        }
        return lines;
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The packs of this location (id, creation day from the id, size). Cheap: one directory listing, no pack is opened.</summary>
    public Task<IReadOnlyList<PackFileInfo>> ListPacksAsync(CancellationToken ct)
    {
        var list = new List<PackFileInfo>();
        var packsRoot = Path.Combine(_share, "packs");
        if (Directory.Exists(packsRoot))
            foreach (var f in Directory.EnumerateFiles(packsRoot, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (!f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var id = Path.GetFileNameWithoutExtension(f);
                if (!PackIdPattern.IsMatch(id)) continue;
                var created = DateTime.TryParseExact(id.AsSpan(5, 8), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var day)
                    ? new DateTimeOffset(day, TimeSpan.Zero) : DateTimeOffset.MinValue;
                list.Add(new PackFileInfo(id, created, SafeLength(f)));
            }
        list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return Task.FromResult<IReadOnlyList<PackFileInfo>>(list);
    }

    // -------------------------------------------------------------- Dispose

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _openWriter?.Dispose();
            _openWriter = null;
            _pendingWriter?.Dispose();
            _pendingWriter = null;
            _packReaders.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ===================================================================
    // Initialisation and local state
    // ===================================================================

    private string OpenManifestPath => Path.Combine(_openDir, ManifestName);
    private string SealedPath(string id, string suffix) => Path.Combine(_sealedDir, id + suffix);
    private string PackPath(string packId)
    {
        if (!PackIdPattern.IsMatch(packId)) throw new InvalidDataException(Loc.Format("Store.InvalidPackId", packId));
        return Path.Combine(_share, "packs", packId.Substring(5, 4), packId + ".zip");
    }

    private void EnsureInit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;

        if (!_inspector)
        {
            Directory.CreateDirectory(_tmpDir);
            Directory.CreateDirectory(_openDir);
            Directory.CreateDirectory(_sealedDir);
        }
        Directory.CreateDirectory(_stateDir);
        // The staging folders belong to the owner; a mirror only reads them.
        if (!_isMirror) foreach (var f in Directory.EnumerateFiles(_tmpDir)) TryDelete(f);

        LoadCache();
        if (!_isMirror) RestoreStaging();
        _initialized = true;

        // Best effort: learn what is already on the share. An unreachable share is not an error here.
        try { SyncJournalCore(null, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private int PackIndex(string packId)
    {
        if (_packIndex.TryGetValue(packId, out var i)) return i;
        i = _packIds.Count;
        _packIds.Add(packId);
        _packIndex[packId] = i;
        return i;
    }

    private void LoadCache()
    {
        var metaPath = Path.Combine(_stateDir, "meta.json");
        if (File.Exists(metaPath))
        {
            try { _cachedArchiveId = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(metaPath), StoreJson.Options)?.ArchiveId; }
            catch (JsonException) { _cachedArchiveId = null; }
        }

        var invalidPath = Path.Combine(_stateDir, "invalid-packs.txt");
        if (File.Exists(invalidPath))
            foreach (var line in ReadLinesShared(invalidPath))
                if (PackIdPattern.IsMatch(line)) _invalidPacks.Add(line);

        var packsPath = Path.Combine(_stateDir, "packs.txt");
        if (File.Exists(packsPath))
            foreach (var line in ReadLinesShared(packsPath))
            {
                var parts = line.Split(' ');
                if (parts.Length != 3 || !PackIdPattern.IsMatch(parts[0])) continue; // torn or foreign line
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)) continue;
                _packInfo.TryGetValue(parts[0], out var old);
                _packInfo[parts[0]] = new PackInfo(length >= 0 ? length : old?.Length ?? -1, parts[2] == "-" ? old?.JournalKey : parts[2]);
            }

        var lookupPath = Path.Combine(_stateDir, "lookup.txt");
        if (File.Exists(lookupPath))
            foreach (var line in ReadLinesShared(lookupPath))
            {
                if (line.Length < 66 || line[64] != ' ') continue; // torn or foreign line
                if (!Sha256Key.TryParse(line[..64], out var key)) continue;
                var packId = line[65..];
                if (!PackIdPattern.IsMatch(packId) || _invalidPacks.Contains(packId)) continue;
                _known[key] = PackIndex(packId);
            }

        var seenPath = Path.Combine(_stateDir, "journal-seen.txt");
        if (File.Exists(seenPath))
            foreach (var line in ReadLinesShared(seenPath))
                if (line.Length > 0) _seenJournals.Add(line);
    }

    private void ResetCache()
    {
        foreach (var k in _known.Where(kv => kv.Value >= 0).Select(kv => kv.Key).ToList()) _known.Remove(k);
        _seenJournals.Clear();
        _readJournals.Clear();
        _packInfo.Clear();
        _invalidPacks.Clear();
        _packVerifiedAt.Clear();
        TryDelete(Path.Combine(_stateDir, "lookup.txt"));
        TryDelete(Path.Combine(_stateDir, "journal-seen.txt"));
        TryDelete(Path.Combine(_stateDir, "packs.txt"));
        TryDelete(Path.Combine(_stateDir, "invalid-packs.txt"));
    }

    private void RestoreStaging()
    {
        foreach (var f in Directory.EnumerateFiles(_sealedDir))
            if (f.EndsWith(".building", StringComparison.OrdinalIgnoreCase)) TryDelete(f);

        var sealedZips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var zip in Directory.EnumerateFiles(_sealedDir, "*", SearchOption.TopDirectoryOnly)
                     .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            var id = Path.GetFileNameWithoutExtension(zip);
            var sidecar = SealedPath(id, ".manifest.jsonl");
            if (!File.Exists(sidecar)) continue;
            sealedZips.Add(id);
            foreach (var e in ReadManifestFile(sidecar))
                if (Sha256Key.TryParse(e.Sha256, out var key))
                {
                    _known.TryAdd(key, -1);
                    _staged[key] = new StagedItem(id, e.File);
                }
        }
        // sidecar without zip: sealing was interrupted; the open dir (if still there) will be sealed again
        foreach (var f in Directory.EnumerateFiles(_sealedDir, "*.manifest.jsonl"))
        {
            var id = Path.GetFileName(f)[..^".manifest.jsonl".Length];
            if (!sealedZips.Contains(id)) TryDelete(f);
        }

        var idPath = Path.Combine(_openDir, "pack.id");
        var openId = File.Exists(idPath) ? File.ReadAllText(idPath).Trim() : null;
        if (openId is not null && sealedZips.Contains(openId))
        {
            // sealed fine, but cleanup of the open dir did not finish
            ClearOpenDir();
            return;
        }

        var valid = new List<ManifestEntry>();
        var rawLines = 0;
        if (File.Exists(OpenManifestPath))
            foreach (var line in ReadLinesShared(OpenManifestPath))
            {
                if (line.Length == 0) continue;
                rawLines++;
                ManifestEntry? e;
                try { e = JsonSerializer.Deserialize<ManifestEntry>(line, StoreJson.Options); }
                catch (JsonException) { continue; }
                if (e is null || !Sha256Key.TryParse(e.Sha256, out _)) continue;
                var p = Path.Combine(_openDir, e.File);
                if (!File.Exists(p) || new FileInfo(p).Length != e.Size) continue;
                valid.Add(e);
            }

        var keep = new HashSet<string>(valid.Select(v => v.File), StringComparer.OrdinalIgnoreCase)
            { ManifestName, "pack.id" };
        foreach (var f in Directory.EnumerateFiles(_openDir))
            if (!keep.Contains(Path.GetFileName(f))) TryDelete(f);

        if (valid.Count == 0)
        {
            ClearOpenDir();
            return;
        }
        if (valid.Count != rawLines)
        {
            var tmp = OpenManifestPath + ".tmp";
            File.WriteAllLines(tmp, valid.Select(v => JsonSerializer.Serialize(v, StoreJson.Options)), Utf8NoBom);
            File.Move(tmp, OpenManifestPath, overwrite: true);
        }

        _openId = openId ?? NewLocalPackId();
        File.WriteAllText(idPath, _openId, Utf8NoBom);
        _openCount = valid.Count;
        _openBytes = valid.Sum(v => v.Size);
        foreach (var e in valid)
        {
            Sha256Key.TryParse(e.Sha256, out var key);
            _known.TryAdd(key, -1);
            _staged[key] = new StagedItem(null, e.File);
        }
    }

    private void ClearOpenDir()
    {
        foreach (var f in Directory.EnumerateFiles(_openDir)) TryDelete(f);
        _openId = null;
        _openCount = 0;
        _openBytes = 0;
    }

    private static string NewLocalPackId() =>
        DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];

    private IReadOnlyList<string> ListSealedIds() =>
        Directory.EnumerateFiles(_sealedDir)
            .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(id => File.Exists(SealedPath(id, ".manifest.jsonl")))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

    // ----- pending events (Located / Tombstoned), appended locally until the next flush

    private void AppendPendingEvent(JournalEvent ev)
    {
        _pendingWriter ??= new StreamWriter(
            new FileStream(_pendingEventsPath, FileMode.Append, FileAccess.Write, FileShare.Read), Utf8NoBom)
        { AutoFlush = true, NewLine = "\n" };
        _pendingWriter.WriteLine(JsonSerializer.Serialize(ev, StoreJson.Options));
    }

    /// <summary>
    /// Moves the live pending-events file into an immutable batch file. Every target writes a batch into its own journal once
    /// (marker per target); the batch is deleted when all required targets have done so.
    /// </summary>
    private void RotatePendingEvents()
    {
        _pendingWriter?.Dispose();
        _pendingWriter = null;
        if (!File.Exists(_pendingEventsPath)) return;
        if (new FileInfo(_pendingEventsPath).Length == 0) { TryDelete(_pendingEventsPath); return; }
        Directory.CreateDirectory(_batchDir);
        File.Move(_pendingEventsPath, BatchPath(NextBatchName()));
    }

    private IReadOnlyList<string> ListBatches() =>
        !Directory.Exists(_batchDir)
            ? []
            : Directory.EnumerateFiles(_batchDir, "pending-*.jsonl")
                .Select(Path.GetFileName).OfType<string>()
                .OrderBy(n => n, StringComparer.Ordinal).ToList();

    private List<JournalEvent> ReadBatch(string batch)
    {
        var list = new List<JournalEvent>();
        foreach (var line in ReadLinesShared(BatchPath(batch)))
        {
            if (line.Length == 0) continue;
            try
            {
                var ev = JsonSerializer.Deserialize<JournalEvent>(line, StoreJson.Options);
                if (ev is not null) list.Add(ev);
            }
            catch (JsonException) { /* torn last line after a crash: skip */ }
        }
        return list;
    }

    // ===================================================================
    // Sealing
    // ===================================================================

    private void SealOpenPack()
    {
        if (_openCount == 0 || _openId is null) return;
        _openWriter?.Dispose();
        _openWriter = null;

        var id = _openId;
        var entries = ReadManifestFile(OpenManifestPath);
        var sidecar = SealedPath(id, ".manifest.jsonl");
        var sidecarTmp = sidecar + ".tmp";
        File.Copy(OpenManifestPath, sidecarTmp, overwrite: true);
        File.Move(sidecarTmp, sidecar, overwrite: true);

        var building = SealedPath(id, ".zip.building");
        var zipPath = SealedPath(id, ".zip");
        using (var fs = new FileStream(building, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize))
        {
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var e in entries)
                {
                    var ze = zip.CreateEntry(e.File, CompressionLevel.Fastest);
                    ze.LastWriteTime = EntryTime(e);
                    using var src = new FileStream(Path.Combine(_openDir, e.File), FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
                    using var dst = ze.Open();
                    src.CopyTo(dst, BufferSize);
                }
                var me = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                me.LastWriteTime = DateTimeOffset.Now;
                using (var ms = new FileStream(OpenManifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var md = me.Open())
                    ms.CopyTo(md, BufferSize);
            }
            fs.Flush(true);   // on disk before the rename: a crash must not leave a sealed pack name on a half-written file
        }
        File.Move(building, zipPath);

        foreach (var e in entries)
            if (Sha256Key.TryParse(e.Sha256, out var key))
                _staged[key] = new StagedItem(id, e.File);

        ClearOpenDir();
    }

    private static DateTimeOffset EntryTime(ManifestEntry e)
    {
        var t = e.Date ?? e.ArchivedAt;
        // ZIP stores DOS time: 1980..2107 only
        return t.Year is < 1980 or > 2106 ? e.ArchivedAt : t;
    }

    // ===================================================================
    // Share: init, upload, journal
    // ===================================================================

    /// <summary>Creates folders, README.txt and format.json on first use. Returns the archive id.</summary>
    private string? EnsureShareInitialized(string? setId = null)
    {
        // A share that belongs to another archive (other set id) is never mixed in: nothing is created or written there.
        var existing = ReadFormatFile();
        if (_boundArchiveId is not null) RequireArchive(existing);
        if (existing is not null && setId is not null && !string.Equals(existing.EffectiveSetId, setId, StringComparison.Ordinal))
            throw new InvalidDataException(Loc.Format("Store.ForeignArchive", _share));

        StorageFolder.CreateBelow(_share, "packs");
        StorageFolder.CreateBelow(_share, "journal");
        StorageFolder.CreateBelow(_share, "verify");

        var fmt = existing;
        if (fmt is null)
        {
            var archiveId = Guid.NewGuid().ToString("D");
            fmt = new FormatInfo { Format = FormatName, Version = FormatVersion, ArchiveId = archiveId, ArchiveSetId = setId ?? archiveId, Created = DateTimeOffset.UtcNow };
            try { WriteNewFile(Path.Combine(_share, "format.json"), new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(fmt, StoreJson.IndentedOptions) + "\n")); }
            catch (IOException) when (File.Exists(Path.Combine(_share, "format.json")))
            {
                fmt = ReadFormatFile() ?? fmt; // another machine was faster
            }
            // A new copy of an archive that is there already: it can get an email from the source before the pack from the other copy, and then it lacks no pack, but the places from before.
            if (_othersHoldTheArchive) MarkEventsMissing();
        }

        var readme = Path.Combine(_share, "README.txt");
        if (!File.Exists(readme))
        {
            try { WriteNewFile(readme, new UTF8Encoding(true).GetBytes(Loc.Get("Store.Readme").ReplaceLineEndings("\r\n"))); }
            catch (IOException) when (File.Exists(readme)) { }
        }
        _boundArchiveId = fmt.ArchiveId ?? "";
        return fmt.ArchiveId;
    }

    /// <summary>
    /// Before anything is created in the location (once per pack and per journal file, never per message): the location is there and holds the
    /// archive this instance works with. Otherwise it is an outage: what is staged stays staged and nothing is confirmed.
    /// </summary>
    private void RequireArchive() => RequireArchive(ReadFormatFile());

    private void RequireArchive(FormatInfo? found)
    {
        if (found is not null && string.Equals(found.ArchiveId ?? "", _boundArchiveId, StringComparison.Ordinal)) return;
        throw new DirectoryNotFoundException(Loc.Format(Directory.Exists(_share) ? "Store.ArchiveGone" : "Store.TargetUnreachable", _share));
    }

    /// <summary>
    /// This PC has already worked with an archive in this folder. When the folder is missing now, it was moved, renamed or is offline, and must
    /// not be created again. False after the folder was found empty (the archive was given up).
    /// </summary>
    public static bool KnowsArchive(string sharePath, string localDataDir)
    {
        var meta = Path.Combine(localDataDir, "state", PathKey(sharePath), "meta.json");
        try { return File.Exists(meta) && !string.IsNullOrEmpty(JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(meta), StoreJson.Options)?.ArchiveId); }
        catch (JsonException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }   // in use right now: rather not create anything
    }

    private static void WriteNewFile(string path, byte[] content)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(content);
            fs.Flush(true);
        }
        File.Move(tmp, path); // never overwrites
    }

    /// <summary>The location holds packs or journal files, but its format.json is not there or cannot be seen right now.</summary>
    private sealed class FormatFileMissingException(string message) : IOException(message);

    /// <summary>
    /// format.json of the location, or null when there is no archive (yet). It is written before the first pack and journal file, so without it none
    /// of them can be there: if there are any, the archive is only not completely visible and must not be taken for an empty folder (throws).
    /// </summary>
    private FormatInfo? ReadFormatFile()
    {
        var path = Path.Combine(_share, "format.json");
        if (!File.Exists(path))
            return HasFiles("journal", ".jsonl") || HasFiles("packs", ".zip") ? throw new FormatFileMissingException(Loc.Format("Store.FormatMissing", _share)) : null;
        FormatInfo? fmt;
        try { fmt = JsonSerializer.Deserialize<FormatInfo>(File.ReadAllText(path), StoreJson.Options); }
        catch (JsonException ex) { throw new InvalidDataException(Loc.Format("Store.FormatUnreadable", ex.Message)); }
        if (fmt is null || !(string.Equals(fmt.Format, FormatName, StringComparison.Ordinal) || string.Equals(fmt.Format, FormatNameAlternative, StringComparison.Ordinal)))
            throw new InvalidDataException(Loc.Get("Store.FormatUnknown"));
        if (fmt.Version < 1 || fmt.Version > FormatVersion)
            throw new InvalidDataException(Loc.Format("Store.FormatVersion", fmt.Version));
        return fmt;
    }

    private bool HasFiles(string folder, string extension)
    {
        var dir = Path.Combine(_share, folder);
        return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(f => f.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reads journal files we have not seen yet and records sha -> pack. Throws IOException if the share is unreachable.
    /// <paramref name="archiveIdHint"/> is only used to skip a second read of format.json.
    /// <paramref name="full"/>: also reads the files that only the local cache knows as read.
    /// </summary>
    private void SyncJournalCore(string? archiveIdHint, CancellationToken ct, bool full = false)
    {
        _journalRead = false;
        if (!Directory.Exists(_share)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", _share));

        var archiveId = archiveIdHint;
        var fmt = archiveIdHint is null ? ReadFormatFile() : null;
        if (archiveIdHint is null)
        {
            if (fmt is null)
            {
                // Share exists but holds no archive (yet): a cached "durable" state would be a lie.
                if (_known.Values.Any(v => v >= 0) || _seenJournals.Count > 0) ResetCache();
                SetCachedArchiveId(null);
                _journalRead = true;
                return;
            }
            archiveId = fmt.ArchiveId ?? "";
        }
        _boundArchiveId ??= archiveId;

        if (!string.Equals(_cachedArchiveId, archiveId, StringComparison.Ordinal))
        {
            // Different archive than the one the cache was built for (share replaced / re-created).
            if (_known.Values.Any(v => v >= 0) || _seenJournals.Count > 0) ResetCache();
            SetCachedArchiveId(archiveId);
        }

        var root = Path.Combine(_share, "journal");
        if (!Directory.Exists(root)) return;

        var files = ForgetLostJournals(root, ListJournalFiles(root));
        foreach (var (path, key) in files)
        {
            var seen = _seenJournals.Contains(key);
            if (seen && (!full || _readJournals.Contains(key))) continue;
            ct.ThrowIfCancellationRequested();

            var cacheLines = new List<string>();
            var lineNo = 0;
            foreach (var line in ReadLinesShared(path))
            {
                lineNo++;
                if (line.Length == 0) continue;
                var ev = ParseJournalLine(line, path, lineNo);
                if (ev.Type != JournalEventType.Added || ev.PackId is null) continue;
                if (!Sha256Key.TryParse(ev.Sha256, out var sk)) throw new InvalidDataException(Loc.Format("Store.JournalBadHash", key, lineNo));
                if (!PackIdPattern.IsMatch(ev.PackId)) throw new InvalidDataException(Loc.Format("Store.JournalBadPackId", key, lineNo));
                if (_invalidPacks.Contains(ev.PackId)) continue;     // found missing earlier: do not trust the journal for it
                if (seen && _known.TryGetValue(sk, out var held) && held >= 0) continue;
                _known[sk] = PackIndex(ev.PackId);
                cacheLines.Add(sk.ToHex() + " " + ev.PackId);
                RememberPack(ev.PackId, -1, key);
            }
            // Every journal file ends with a line end. Without one it was cut off, and nobody knows what is missing: use what it says, but look again.
            if (!EndsWithLineEnd(path)) continue;
            if (!seen || cacheLines.Count > 0) MarkJournalSeen(key, cacheLines);
            _readJournals.Add(key);
        }
        _journalRead = files.All(f => _readJournals.Contains(f.Key));
    }

    private static bool EndsWithLineEnd(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        if (fs.Length == 0) return false;
        fs.Seek(-1, SeekOrigin.End);
        return fs.ReadByte() == '\n';
    }

    /// <summary>
    /// Journal files are never deleted. One that was read before and is gone means that the location was restored from an older state: the packs it
    /// announced do not count any more, exactly like a pack that <see cref="VerifyDurableOnShareAsync"/> finds missing, and like there one look is
    /// not enough. Uses the listing that the caller has made anyway; returns it, or the newer one of the second look.
    /// </summary>
    private List<(string Path, string Key)> ForgetLostJournals(string root, List<(string Path, string Key)> files)
    {
        HashSet<string> Lost()
        {
            var present = files.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _seenJournals.Where(k => !present.Contains(k) && !File.Exists(Path.Combine(root, k.Replace('/', '\\')))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        if (_seenJournals.Count == 0 || Lost().Count == 0) return files;
        Thread.Sleep(LossRecheckDelay);
        RequireArchive();
        files = ListJournalFiles(root);
        var lost = Lost();
        if (lost.Count == 0) return files;
        foreach (var pack in _packInfo.Where(p => p.Value.JournalKey is { } j && lost.Contains(j)).Select(p => p.Key).ToList()) InvalidatePack(pack);
        _seenJournals.ExceptWith(lost);
        if (!_inspector) MarkEventsMissing();
        File.WriteAllLines(Path.Combine(_stateDir, "journal-seen.txt"), _seenJournals, Utf8NoBom);
        return files;
    }

    private void SetCachedArchiveId(string? id)
    {
        _cachedArchiveId = id;
        Directory.CreateDirectory(_stateDir);
        File.WriteAllText(Path.Combine(_stateDir, "meta.json"), JsonSerializer.Serialize(new CacheMeta(id), StoreJson.Options), Utf8NoBom);
    }

    private void MarkJournalSeen(string key, IReadOnlyCollection<string> lookupLines)
    {
        Directory.CreateDirectory(_stateDir);
        if (lookupLines.Count > 0) File.AppendAllLines(Path.Combine(_stateDir, "lookup.txt"), lookupLines, Utf8NoBom);
        if (_seenJournals.Add(key)) File.AppendAllLines(Path.Combine(_stateDir, "journal-seen.txt"), [key], Utf8NoBom);
    }

    private static JournalEvent ParseJournalLine(string line, string path, int lineNo)
    {
        try
        {
            return JsonSerializer.Deserialize<JournalEvent>(line, StoreJson.Options)
                   ?? throw new InvalidDataException($"{path} Zeile {lineNo}: leer.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Loc.Format("Store.JournalInvalid", path, lineNo, ex.Message));
        }
    }

    /// <summary>Journal files in chronological order (UTC timestamp in the file name, then name).</summary>
    private static List<(string Path, string Key)> ListJournalFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: f, Key: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(x => JournalOrderKey(x.Path), StringComparer.Ordinal)
            .ToList();

    private static string JournalOrderKey(string path)
    {
        // <machine>-<yyyyMMddTHHmmssZ>-<seq>.jsonl ; machine may contain '-'
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('-');
        var stamp = parts.Length >= 3 ? parts[^2] : "";
        return stamp + "|" + name;
    }

    /// <summary>
    /// Time stamp of the next journal file: <c>max(now, newest stamp in the journal + 1 s)</c>. A clock that was set back (or a second PC with a
    /// slow clock) must never sort a new file before the one it chains to: that would look like a broken chain although nobody tampered.
    /// </summary>
    internal static DateTimeOffset NextJournalTime(string share)
    {
        var now = DateTimeOffset.UtcNow;
        now = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var tail = NewestJournalStamp(share);
        return tail is { } t && t.AddSeconds(1) > now ? t.AddSeconds(1) : now;
    }

    private static DateTimeOffset? NewestJournalStamp(string share)
    {
        var root = Path.Combine(share, "journal");
        if (!Directory.Exists(root)) return null;
        // Month folders sort by name; the newest stamp is in the newest folder that holds a file (a stamp is also sortable as text).
        foreach (var dir in Directory.EnumerateDirectories(root).OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal))
        {
            string? best = null;
            foreach (var f in Directory.EnumerateFiles(dir, "*.jsonl"))
            {
                var key = JournalOrderKey(f);
                var stamp = key[..key.IndexOf('|')];
                if (stamp.Length > 0 && (best is null || string.CompareOrdinal(stamp, best) > 0)) best = stamp;
            }
            if (best is not null && DateTimeOffset.TryParseExact(best, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return parsed;
        }
        return null;
    }

    private string WriteJournal(IReadOnlyList<JournalEvent> events)
    {
        RequireArchive();
        var now = NextJournalTime(_share);
        var month = now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var dir = StorageFolder.CreateBelow(_share, "journal", month);
        var stamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string name, final;
        var seq = 1;
        do
        {
            name = $"{_machine}-{stamp}-{seq:D4}.jsonl";
            final = Path.Combine(dir, name);
            seq++;
        } while (File.Exists(final));

        var tmp = final + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
        {
            using (var sw = new StreamWriter(fs, Utf8NoBom, BufferSize, leaveOpen: true) { NewLine = "\n" })
            {
                // GoBD mode: every line carries the hash of the previous line (see docs/FORMAT.md, "Hash chain").
                var prev = JournalChain?.NextPrev(_share);
                foreach (var ev in events)
                {
                    var line = JsonSerializer.Serialize(prev is null ? ev : ev with { Prev = prev }, StoreJson.Options);
                    sw.WriteLine(line);
                    if (prev is not null) prev = JournalChainHash.OfLine(line);
                }
            }
            fs.Flush(true);
        }
        FaultHook?.Invoke(StoreStage.BeforeJournalRename, tmp);
        File.Move(tmp, final);
        if (JournalChain is { ProtectFinishedFiles: true }) TrySetReadOnly(final);
        return month + "/" + name;
    }

    private void CommitUploaded(IReadOnlyList<UploadedPack> uploaded, string journalKey)
    {
        var lookupLines = new List<string>();
        foreach (var up in uploaded)
        {
            var idx = PackIndex(up.PackId);
            RememberPack(up.PackId, up.Length, journalKey);
            foreach (var e in up.Entries)
            {
                if (!Sha256Key.TryParse(e.Sha256, out var key)) continue;
                _known[key] = idx;
                lookupLines.Add(key.ToHex() + " " + up.PackId);
            }
        }
        // Our own journal is already reflected in memory; remember it so it is not re-read.
        MarkJournalSeen(journalKey, lookupLines);
        _readJournals.Add(journalKey);
        // Local files of the sealed packs stay until every required target has them (ReleaseStaging).
    }

    private Task<UploadedPack> UploadSealedAsync(string localId, CancellationToken ct) =>
        UploadPackFileAsync(localId, SealedPath(localId, ".zip"), ReadManifestFile(SealedPath(localId, ".manifest.jsonl")),
            UploadedMarker(localId), ct);

    /// <summary>Copies a pack file to this share as tmp, reads it back (all hashes), renames it. <paramref name="markerPath"/> remembers a finished rename across crashes.</summary>
    private async Task<UploadedPack> UploadPackFileAsync(string localId, string zipPath, IReadOnlyList<ManifestEntry> entries, string? markerPath, CancellationToken ct,
        Action<long>? onBytes = null, bool cleanupTmpOnFailure = false)
    {
        var localLength = new FileInfo(zipPath).Length;

        // Crash between rename and journal: the pack is already on the share, do not upload it twice.
        if (markerPath is not null && File.Exists(markerPath))
        {
            var pid = File.ReadAllText(markerPath).Trim();
            if (PackIdPattern.IsMatch(pid))
            {
                var existing = PackPath(pid);
                if (File.Exists(existing) && new FileInfo(existing).Length == localLength)
                    return new UploadedPack(localId, pid, entries, localLength);
            }
        }

        RequireArchive();
        var (packId, final) = ChooseNewPackId();
        var tmp = final + ".tmp";
        StorageFolder.CreateBelow(_share, "packs", Path.GetFileName(Path.GetDirectoryName(final)!));

        try
        {
            await CopyToShareAsync(zipPath, tmp, ct, onBytes).ConfigureAwait(false);

            if (new FileInfo(tmp).Length != localLength)
                throw new IOException(Loc.Format("Store.CopyWrongSize", packId));
            var expected = new HashSet<Sha256Key>();
            foreach (var e in entries) if (Sha256Key.TryParse(e.Sha256, out var k)) expected.Add(k);
            var problems = new List<string>();
            await VerifyPackFileAsync(tmp, packId, expected, exact: true, deep: true, problems, ct).ConfigureAwait(false);
            if (problems.Count > 0)
                throw new InvalidDataException(Loc.Format("Store.ReadBackFailed", problems[0]));

            FaultHook?.Invoke(StoreStage.BeforePackRename, tmp);
        }
        catch when (cleanupTmpOnFailure)
        {
            // Sync: a half copy must not stay behind (it is our own tmp file; the next attempt starts a new one).
            TryDelete(tmp);
            throw;
        }
        File.Move(tmp, final); // atomic, fails if the name exists
        if (JournalChain is { ProtectFinishedFiles: true }) TrySetReadOnly(final);
        if (markerPath is not null) File.WriteAllText(markerPath, packId, Utf8NoBom);
        return new UploadedPack(localId, packId, entries, localLength);
    }

    private (string PackId, string Path) ChooseNewPackId()
    {
        var now = DateTime.UtcNow;
        var year = now.ToString("yyyy", CultureInfo.InvariantCulture);
        var day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var dir = Path.Combine(_share, "packs", year);
        var prefix = $"pack-{day}-{_machine}-";
        var max = 0;
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir, prefix + "*"))
            {
                var n = Path.GetFileName(f);
                if (!n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var rest = n[prefix.Length..^".zip".Length];
                if (int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) && seq > max) max = seq;
            }
        // Never reuse a name the journal (or a dropped pack) already knows: after a share rollback an old journal could
        // still announce messages for that name.
        var next = max;
        string id;
        do { id = $"{prefix}{++next:D4}"; } while (_packIndex.ContainsKey(id) || _invalidPacks.Contains(id));
        return (id, Path.Combine(dir, id + ".zip"));
    }

    private async Task CopyToShareAsync(string source, string tmp, CancellationToken ct, Action<long>? onBytes = null)
    {
        await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize,
            FileOptions.Asynchronous);
        var buf = new byte[CopyBufferSize];
        int n;
        while ((n = await src.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            onBytes?.Invoke(n);
            FaultHook?.Invoke(StoreStage.CopyingPack, tmp);
        }
        await dst.FlushAsync(ct).ConfigureAwait(false);
        dst.Flush(true);
    }

    // ===================================================================
    // Reading packs
    // ===================================================================

    /// <summary>Local sealed pack (deleted after the upload): opened fresh, never cached.</summary>
    private async Task<Stream> ReadEntryFromSealedAsync(string zipPath, string sha, CancellationToken ct)
    {
        await using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            BufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        return await ReadEntrySeekableAsync(zip, zipPath, sha, ct).ConfigureAwait(false);
    }

    /// <summary>Pack on the share: file handle and ZIP directory come from the LRU cache.</summary>
    private async Task<Stream> ReadEntryFromSharePackAsync(string zipPath, string sha, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await _packReaders.UseAsync(zipPath, zip => ReadEntrySeekableAsync(zip, zipPath, sha, ct)).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && ex is IOException or InvalidDataException && ex is not FileNotFoundException)
            {
                // The cached handle went stale (share reconnected): UseAsync dropped it, try once with a fresh one.
            }
        }
    }

    private async Task<Stream> ReadEntrySeekableAsync(ZipArchive zip, string zipPath, string sha, CancellationToken ct)
    {
        var entry = zip.GetEntry(sha + ".eml") ?? zip.GetEntry(sha + ".msg")
            ?? throw new FileNotFoundException($"Mail {sha} fehlt im Pack {Path.GetFileName(zipPath)}.");
        await using var src = entry.Open();

        // Deflate streams are not seekable; parsers (MsgReader) need seeking. Small mails: memory, large: temp file.
        if (entry.Length <= SeekableInMemoryLimit)
        {
            var ms = new MemoryStream((int)entry.Length);
            await src.CopyToAsync(ms, ct).ConfigureAwait(false);
            ms.Position = 0;
            return ms;
        }
        Directory.CreateDirectory(_tmpDir);   // a read-only view has made no staging folders
        var tmpPath = Path.Combine(_tmpDir, Guid.NewGuid().ToString("N") + ".open");
        var tmp = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, BufferSize,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await src.CopyToAsync(tmp, BufferSize, ct).ConfigureAwait(false);
            tmp.Position = 0;
            return tmp;
        }
        catch
        {
            await tmp.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Checks a pack file. Flat: ZIP directory readable, manifest.jsonl present, expected entries present.
    /// Deep: additionally hashes every entry and compares the manifest with the entries.
    /// Returns the number of messages in the pack. Problems are appended (German texts for the UI).
    /// </summary>
    private static async Task<int> VerifyPackFileAsync(string path, string label, IReadOnlySet<Sha256Key>? expected, bool exact,
        bool deep, List<string> problems, CancellationToken ct, ReadThrottle? throttle = null, Action<long>? onBytes = null, List<Sha256Key>? damaged = null)
    {
        var start = problems.Count;
        void Add(string msg)
        {
            var added = problems.Count - start;
            if (added < MaxProblemsPerPack) problems.Add($"{label}: {msg}");
            else if (added == MaxProblemsPerPack) problems.Add(Loc.Format("Store.MoreProblems", label));
        }

        FileStream fs;
        ZipArchive zip;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                Stream zipSource = throttle is null && onBytes is null ? fs : new CountingReadStream(fs, throttle, onBytes);
                zip = new ZipArchive(zipSource, ZipArchiveMode.Read); _ = zip.Entries.Count;
            }
            catch { await fs.DisposeAsync().ConfigureAwait(false); throw; }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Add(Loc.Format("Store.PackUnreadable", ex.Message));
            if (expected is not null) damaged?.AddRange(expected);
            return 0;
        }

        await using var fsOwner = fs;
        using var zipOwner = zip;

        var found = new HashSet<Sha256Key>();
        var hasManifest = false;
        var count = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.FullName == ManifestName) { hasManifest = true; continue; }
            var m = EntryNamePattern.Match(entry.FullName);
            if (!m.Success || !Sha256Key.TryParse(m.Groups[1].Value, out var key))
            {
                Add($"unerwarteter Eintrag '{entry.FullName}'");
                continue;
            }
            count++;
            found.Add(key);
            if (!deep) continue;
            try
            {
                await using var s = entry.Open();
                var hash = await SHA256.HashDataAsync(s, ct).ConfigureAwait(false);
                if (Sha256Key.FromBytes(hash) != key) { Add(Loc.Format("Store.HashMismatch", entry.FullName)); damaged?.Add(key); }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Add(Loc.Format("Store.EntryUnreadable", entry.FullName, ex.Message));
                damaged?.Add(key);
            }
        }

        if (!hasManifest) Add("manifest.jsonl fehlt");
        else if (deep)
        {
            try
            {
                var inManifest = new HashSet<Sha256Key>();
                await using var ms = zip.GetEntry(ManifestName)!.Open();
                using var reader = new StreamReader(ms, Utf8NoBom);
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
                {
                    if (line.Length == 0) continue;
                    var me = JsonSerializer.Deserialize<ManifestEntry>(line, StoreJson.Options);
                    if (me is not null && Sha256Key.TryParse(me.Sha256, out var mk)) inManifest.Add(mk);
                }
                if (!inManifest.SetEquals(found)) Add(Loc.Get("Store.ManifestMismatch"));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
            {
                Add(Loc.Format("Store.ManifestUnreadable2", ex.Message));
            }
        }

        if (expected is not null)
        {
            foreach (var k in expected)
                if (!found.Contains(k)) { Add($"Mail {k.ToHex()} fehlt im Pack"); damaged?.Add(k); }
            if (exact)
                foreach (var k in found)
                    if (!expected.Contains(k)) Add($"unerwartete Mail {k.ToHex()} im Pack");
        }
        return count;
    }

    private void TryWriteVerifyFile(VerifyReport report, bool deep)
    {
        try
        {
            if (_boundArchiveId is not null) RequireArchive();
            var dir = StorageFolder.CreateBelow(_share, "verify");
            var obj = new
            {
                timestamp = DateTimeOffset.UtcNow,
                machine = _machine,
                deep,
                packsChecked = report.PacksChecked,
                messagesChecked = report.MessagesChecked,
                ok = report.Ok,
                problems = report.Problems.Take(200).ToList(),
            };
            var path = Path.Combine(dir, "last-verify.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(obj, StoreJson.IndentedOptions) + "\n", Utf8NoBom);
            File.Move(tmp, path, overwrite: true); // the only file on the share that is replaced
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Verify result is still returned to the caller; the status file is best effort.
        }
    }

    // ===================================================================
    // Helpers
    // ===================================================================

    private static List<ManifestEntry> ReadManifestFile(string path)
    {
        var list = new List<ManifestEntry>();
        foreach (var line in ReadLinesShared(path))
        {
            if (line.Length == 0) continue;
            try
            {
                var e = JsonSerializer.Deserialize<ManifestEntry>(line, StoreJson.Options);
                if (e is not null) list.Add(e);
            }
            catch (JsonException) { /* torn line */ }
        }
        return list;
    }

    private static IEnumerable<string> ReadLinesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            BufferSize, FileOptions.SequentialScan);
        using var reader = new StreamReader(fs, Utf8NoBom);
        string? line;
        while ((line = reader.ReadLine()) is not null) yield return line;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string SanitizeMachine(string? name)
    {
        var s = Regex.Replace(name ?? "", @"[^A-Za-z0-9_.\-]", "_").Trim('-', '.');
        return s.Length == 0 ? "unknown" : s;
    }

    private static string PathKey(string sharePath)
    {
        var norm = sharePath.Trim().TrimEnd('\\', '/').ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..12].ToLowerInvariant();
    }
}
