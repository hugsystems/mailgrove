using Mailgrove.Localization;
using System.Runtime.CompilerServices;
using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>
/// One storage target as the store sees it: a folder (local or UNC, already connected) holding one copy of the archive, or, with
/// <paramref name="Imap"/> set, an IMAP server that gets the mails unchanged (A3, <c>Path</c> is then only a display text).
/// </summary>
public sealed record StoreTarget(string Id, string DisplayName, string Path, bool Required, ImapStoreOptions? Imap = null)
{
    public bool IsImap => Imap is not null;
}

/// <summary>What the last flush did with one target.</summary>
public sealed record TargetFlushInfo(StoreTarget Target, bool Ok, string? Error);

/// <summary>
/// The archive on several storage targets. Every target holds a complete, independently readable copy (own archiveId,
/// shared archiveSetId, see FORMAT.md). New messages are staged and sealed into packs once on the local disk, then copied to
/// every target and read back there. The staging keeps a pack until all <b>required</b> targets have confirmed it, so a
/// target that is down gets its packs at the next run. A message is durable only if it is confirmed on all required targets.
/// The first target is the one preferred for reading (the caller puts local folders first).
///
/// IMAP targets (A3, <see cref="StoreTarget.Imap"/>) are not copies of the archive but mirrors: after every flush the mails the journal
/// names are appended unchanged to the server (<see cref="ImapMirror"/>), each one read back and checked before it counts. They take part in
/// the copy status, sync, verify and in the durability decision like the others (required or optional), are never read from, and can
/// never be the only target: at least one local folder or SMB share is mandatory.
/// </summary>
public sealed class ReplicatedArchiveStore : IArchiveStore, IReplicaStore, IJournalWriter, IConfirmsEvents
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    /// <summary>After a failed delivery the IMAP server is left alone for this long during flushes (an explicit sync always tries).</summary>
    private static readonly TimeSpan ImapBackoff = TimeSpan.FromMinutes(5);
    private static readonly IReadOnlyList<TimeSpan> ImapFlushRetries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    // Pack targets first (aligned with _stores), then the IMAP targets (aligned with _imap).
    private readonly IReadOnlyList<StoreTarget> _targets;
    private readonly List<PackArchiveStore> _stores = new();
    private readonly List<ImapMirror> _imap = new();
    private readonly ImapExpectations _expectations = new();
    private readonly SemaphoreSlim _expectGate = new(1, 1);
    private readonly PackArchiveStore _owner;
    private readonly bool _viewOnly;
    private List<TargetFlushInfo> _imapFlush = new();
    private List<string> _imapWarnings = new();
    private readonly Dictionary<string, DateTime> _imapDownUntil = new(StringComparer.Ordinal);

    /// <summary>GoBD mode (W4/P4): the hook is handed to every pack target; each one chains its own journal. Null = off.</summary>
    public IJournalChain? JournalChain
    {
        get => _stores.Count > 0 ? _stores[0].JournalChain : null;
        set { foreach (var s in _stores) s.JournalChain = value; }
    }

    private static (List<StoreTarget> Pack, List<StoreTarget> Imap) Split(IReadOnlyList<StoreTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var pack = targets.Where(t => !t.IsImap).ToList();
        var imap = targets.Where(t => t.IsImap).ToList();
        if (pack.Count == 0)
            throw new ArgumentException(imap.Count > 0
                ? "An IMAP-only archive does not exist: at least one local folder or network share is needed."
                : "At least one storage target is needed.", nameof(targets));
        return (pack, imap);
    }

    /// <summary>
    /// Read-only view for copy status and planning: no staging, no writes to any target, its own cache folder. Safe to use while
    /// an agent run is writing the same archive. Put, Flush and Sync are not available on it. <paramref name="packCacheSize"/>: packs kept open, for a
    /// reader that goes through many messages.
    /// </summary>
    public static ReplicatedArchiveStore CreateView(IReadOnlyList<StoreTarget> targets, string localDataDir, Func<string, string>? accountNames = null, int packCacheSize = 0) =>
        new(targets, localDataDir, accountNames, packCacheSize);

    private ReplicatedArchiveStore(IReadOnlyList<StoreTarget> targets, string localDataDir, Func<string, string>? accountNames, int packCacheSize)
    {
        var (pack, imap) = Split(targets);
        _targets = pack.Concat(imap).ToList();
        _viewOnly = true;
        foreach (var t in pack) _stores.Add(PackArchiveStore.CreateInspector(t.Path, localDataDir, packCacheSize));
        foreach (var t in imap) _imap.Add(new ImapMirror(t, localDataDir, accountNames, readOnly: true));
        _owner = _stores[0];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in _stores)
            if (!keys.Add(s.TargetKey))
                throw new ArgumentException("Two storage targets point to the same folder.", nameof(targets));
        CheckImapKeys();
    }

    /// <param name="accountNames">Folder name on IMAP targets for an account id (the account's display name); null = the id itself.</param>
    public ReplicatedArchiveStore(IReadOnlyList<StoreTarget> targets, string localDataDir, long packTargetBytes, string machineName,
        int packCacheSize = PackArchiveStore.DefaultPackCacheSize, Func<string, string>? accountNames = null)
    {
        var (pack, imap) = Split(targets);
        _targets = pack.Concat(imap).ToList();

        _owner = new PackArchiveStore(pack[0].Path, localDataDir, packTargetBytes, machineName, packCacheSize);
        _stores.Add(_owner);
        foreach (var t in pack.Skip(1)) _stores.Add(new PackArchiveStore(_owner, t.Path, packCacheSize));
        foreach (var t in imap) _imap.Add(new ImapMirror(t, localDataDir, accountNames, readOnly: false));

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in _stores)
            if (!keys.Add(s.TargetKey))
                throw new ArgumentException("Two storage targets point to the same folder.", nameof(targets));
        CheckImapKeys();
        var required = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < pack.Count; i++)
            if (pack[i].Required) required.Add(_stores[i].TargetKey);
        _owner.ConfigureReplication(_stores.Skip(1).ToList(), required);
    }

    private void CheckImapKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _imap)
            if (!keys.Add(m.TargetKey))
                throw new ArgumentException("Two storage targets point to the same IMAP folder.");
    }

    /// <summary>All targets: the pack targets in the order given, then the IMAP targets.</summary>
    public IReadOnlyList<StoreTarget> Targets => _targets;

    /// <summary>Test access to the store of one target (failure injection).</summary>
    internal PackArchiveStore StoreAt(int index) => _stores[index];

    /// <summary>Test access to the mirror of one IMAP target.</summary>
    internal ImapMirror ImapAt(int index) => _imap[index];

    /// <summary>At least one required <b>pack</b> target exists; without one nothing counts as durable and deleting from the source stays blocked.</summary>
    public bool HasRequiredTarget => _targets.Any(t => t.Required && !t.IsImap);

    /// <summary>Error text of the last flush, or null. Only set when <b>no</b> target could be written (single targets down are warnings).</summary>
    public string? LastFlushError => _owner.LastFlushError;

    /// <summary>Targets the last flush could not serve (e.g. unreachable) and what the catch-up copy could not do. The flush itself succeeded.</summary>
    public IReadOnlyList<string> LastFlushWarnings => _owner.LastFlushWarnings.Concat(_imapWarnings).ToList();

    /// <summary>Outcome per target of the last flush (empty before the first flush).</summary>
    public IReadOnlyList<TargetFlushInfo> LastFlushTargets
    {
        get
        {
            var results = _owner.LastTargetResults;
            var list = new List<TargetFlushInfo>();
            for (var i = 0; i < _stores.Count; i++)
            {
                var r = results.FirstOrDefault(x => x.TargetKey == _stores[i].TargetKey);
                if (r is not null) list.Add(new TargetFlushInfo(_targets[i], r.Ok, r.Error));
            }
            list.AddRange(_imapFlush);
            return list;
        }
    }

    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct)
    {
        EnsureWritable();
        return _owner.PutAsync(envelope, rawContent, ct);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        EnsureWritable();
        await _owner.FlushAsync(ct).ConfigureAwait(false);
        await FlushImapAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// After the pack targets: append what the journal names and the IMAP targets lack (read back, then recorded). A failure here never fails the
    /// flush (the pack targets hold the data); it is a warning, and a required IMAP target that did not confirm keeps the mails undeletable.
    /// </summary>
    private async Task FlushImapAsync(CancellationToken ct)
    {
        _imapFlush = new List<TargetFlushInfo>();
        _imapWarnings = new List<string>();
        if (_imap.Count == 0) return;
        if (_owner.LastFlushError is not null) return;   // nothing reached a pack target: the journal does not have the new mails yet

        IReadOnlyList<ImapDelivery>? expected = null;
        foreach (var m in _imap)
        {
            ct.ThrowIfCancellationRequested();
            var name = m.Target.DisplayName;
            if (_imapDownUntil.TryGetValue(m.TargetKey, out var until) && DateTime.UtcNow < until)
            {
                var text = Loc.Format("Replica.ImapSkipped", name);
                _imapFlush.Add(new TargetFlushInfo(m.Target, false, text));
                _imapWarnings.Add(text);
                continue;
            }
            try
            {
                expected ??= await ExpectedAsync(ct).ConfigureAwait(false);
                var missing = m.MissingOf(expected);
                if (missing.Count == 0) { _imapFlush.Add(new TargetFlushInfo(m.Target, true, null)); continue; }
                var result = await m.DeliverAsync(missing, ReadOriginalAsync, ImapFlushRetries, null, TimeSpan.Zero, ct).ConfigureAwait(false);
                if (result.Cancelled) ct.ThrowIfCancellationRequested();
                var problem = result.Error ?? result.Failed.FirstOrDefault();
                if (problem is null) { _imapDownUntil.Remove(m.TargetKey); _imapFlush.Add(new TargetFlushInfo(m.Target, true, null)); continue; }
                if (result.Error is not null) _imapDownUntil[m.TargetKey] = DateTime.UtcNow + ImapBackoff;
                var warning = Loc.Format("Replica.ImapPartial", name, result.Delivered, missing.Count, problem) +
                              (result.Failed.Count > 1 ? " " + Loc.Format("Replica.ImapMoreErrors", result.Failed.Count - 1) : "");
                _imapFlush.Add(new TargetFlushInfo(m.Target, false, warning));
                _imapWarnings.Add(warning);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _imapDownUntil[m.TargetKey] = DateTime.UtcNow + ImapBackoff;
                var warning = Loc.Format("Replica.ImapError", name, ex.Message);
                _imapFlush.Add(new TargetFlushInfo(m.Target, false, warning));
                _imapWarnings.Add(warning);
            }
        }
    }

    /// <summary>The (hash, account, folder) the journal of the first readable pack target names. Read incrementally.</summary>
    private async Task<IReadOnlyList<ImapDelivery>> ExpectedAsync(CancellationToken ct)
    {
        var source = await FirstReadableAsync(ct).ConfigureAwait(false)
                     ?? throw new DirectoryNotFoundException(Loc.Format("Replica.NoPackTarget", string.Join(", ", _targets.Where(t => !t.IsImap).Select(t => t.Path))));
        await _expectGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await _expectations.RefreshAsync(source, ct).ConfigureAwait(false); }
        finally { _expectGate.Release(); }
    }

    private async Task<byte[]> ReadOriginalAsync(ImapDelivery d, CancellationToken ct)
    {
        await using var stream = await OpenAsync(d.Sha256, ct).ConfigureAwait(false);
        using var ms = new MemoryStream(d.Size is > 0 and < int.MaxValue ? (int)d.Size.Value : 0);
        await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private void EnsureWritable()
    {
        if (_viewOnly) throw new InvalidOperationException("This view of the storage locations is read-only.");
    }

    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => _owner.TombstoneAsync(sha256, reason, ct);

    public Task LocateAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => LocateAsync(sha256, envelope, null, ct);

    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct)
    {
        EnsureWritable();
        return _owner.LocateAsync(sha256, envelope, marks, ct);
    }

    public async Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadRequiredJournalsAsync(CancellationToken ct)
    {
        var journals = new List<IAsyncEnumerable<JournalEvent>>();
        foreach (var s in RequiredStores())
        {
            if (!await s.ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", s.SharePath));
            journals.Add(s.ReadJournalAsync(ct));
        }
        return journals;
    }

    /// <summary>For the required pack locations. An IMAP location holds emails, no journal.</summary>
    public Task<bool> AreEventsConfirmedAsync(CancellationToken ct) => _owner.AreEventsConfirmedAsync(ct);

    public async Task CommitEventsAsync(IReadOnlyList<JournalEvent> events, CancellationToken ct)
    {
        EnsureWritable();
        if (events.Count == 0) return;
        await _owner.StageEventsAsync(events, ct).ConfigureAwait(false);
        await FlushAsync(ct).ConfigureAwait(false);
        if (LastFlushTargets.FirstOrDefault(t => t is { Ok: false, Target: { Required: true, IsImap: false } }) is { } open) throw new IOException(open.Error);
        if (LastFlushError is { } error) throw new IOException(error);
    }

    /// <summary>Durable = confirmed on all required targets (not only in this process's cache, see <see cref="VerifyDurableOnShareAsync"/>).</summary>
    public async Task<bool> IsDurableAsync(string sha256, CancellationToken ct)
    {
        var required = RequiredStores();
        if (required.Count == 0) return false;
        foreach (var s in required)
            if (!await s.IsDurableAsync(sha256, ct).ConfigureAwait(false)) return false;
        foreach (var m in _imap)
            if (m.Target.Required && !m.IsDelivered(sha256)) return false;
        return true;
    }

    /// <summary>Only hashes that every required target confirms right now. A required target that is unreachable confirms nothing.</summary>
    public async Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct)
    {
        var required = RequiredStores();
        if (required.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? result = null;
        foreach (var s in required)
        {
            var confirmed = await s.VerifyDurableOnShareAsync(sha256, ct).ConfigureAwait(false);
            if (result is null) result = new HashSet<string>(confirmed, StringComparer.Ordinal);
            else result.IntersectWith(confirmed);
            if (result.Count == 0) break;
        }
        result ??= new HashSet<string>(StringComparer.Ordinal);
        // A required IMAP target must still hold the mail right now (same check against the server, not the local map).
        foreach (var m in _imap.Where(m => m.Target.Required))
        {
            if (result.Count == 0) break;
            result.IntersectWith(await m.ConfirmOnServerAsync(result.ToList(), ct).ConfigureAwait(false));
        }
        return result;
    }

    /// <summary>Missing = no pack target holds it. A copy that was replaced alone is filled from the others, so its messages are not missing.</summary>
    public async Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct)
    {
        IReadOnlyCollection<string> open = sha256;
        var unknown = false;
        foreach (var s in _stores)
        {
            if (open.Count == 0) break;
            if (await s.MissingAsync(open, ct).ConfigureAwait(false) is { } missing) open = missing;
            else unknown = true;
        }
        return open.Count > 0 && unknown ? null : open.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The archive set id (shared by all copies) of the first target that holds an archive, or null.</summary>
    public async Task<string?> GetArchiveIdAsync(CancellationToken ct)
    {
        foreach (var s in _stores)
        {
            if (!await s.ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false)) continue;
            if (await s.GetSetIdAsync(ct).ConfigureAwait(false) is { } id) return id;
        }
        return null;
    }

    /// <summary>Staging first, then the targets in order; a target that is down or lacks the message hands over to the next.</summary>
    public async Task<Stream> OpenAsync(string sha256, CancellationToken ct)
    {
        Exception? first = null;
        foreach (var s in _stores)
        {
            try { return await s.OpenAsync(sha256, ct).ConfigureAwait(false); }
            catch (ArgumentException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // FileNotFoundException/DirectoryNotFoundException are IOExceptions: this copy does not have it (or is not there).
                if (first is null || first is FileNotFoundException && ex is not FileNotFoundException) first = ex;
            }
        }
        throw first ?? new FileNotFoundException(Loc.Format("Store.NotInArchive", sha256));
    }

    /// <summary>The journal of the first reachable target that holds an archive (local preferred).</summary>
    public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var source = await FirstReadableAsync(ct).ConfigureAwait(false)
                     ?? throw new DirectoryNotFoundException(Loc.Format("Run.NoStorageReachable", string.Join(", ", _targets.Select(t => t.Path))));
        await foreach (var ev in source.ReadJournalAsync(ct).ConfigureAwait(false))
            yield return ev;
    }

    public async Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadJournalsAsync(CancellationToken ct)
    {
        var journals = new List<IAsyncEnumerable<JournalEvent>>();
        foreach (var s in _stores.Where(s => !s.LacksEvents()))
            if (await s.ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false) && await s.GetSetIdAsync(ct).ConfigureAwait(false) is not null) journals.Add(s.ReadJournalAsync(ct));
        return journals;
    }

    /// <summary>Checks every target; problems of a copy are prefixed with its name (with one target the text is unchanged).</summary>
    public async Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct)
    {
        if (_targets.Count == 1) return await _owner.VerifyAsync(deep, ct).ConfigureAwait(false);
        var problems = new List<string>();
        int packs = 0, messages = 0;
        for (var i = 0; i < _stores.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var name = _targets[i].DisplayName;
            if (!await _stores[i].ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false))
            {
                problems.Add(Loc.Format("Replica.Unreachable", name, _targets[i].Path));
                continue;
            }
            var r = await _stores[i].VerifyAsync(deep, ct).ConfigureAwait(false);
            packs += r.PacksChecked;
            messages += r.MessagesChecked;
            problems.AddRange(r.Problems.Select(p => $"[{name}] {p}"));
        }
        foreach (var m in _imap)
        {
            ct.ThrowIfCancellationRequested();
            var r = await VerifyImapAsync(m, deep, ct).ConfigureAwait(false);
            problems.AddRange(r.Problems.Select(p => $"[{m.Target.DisplayName}] {p}"));
        }
        return new VerifyReport(packs, messages, problems);
    }

    private async Task<ImapVerifyResult> VerifyImapAsync(ImapMirror m, bool deep, CancellationToken ct)
    {
        IReadOnlyList<ImapDelivery> expected;
        try { expected = await ExpectedAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new ImapVerifyResult(false, 0, 0, 0, [Loc.Format("Replica.ArchiveUnreadable", ex.Message)]);
        }
        return await m.VerifyAsync(deep, expected, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------- Copy status, sync, per-target verify

    private sealed record Plan(int Dest, bool Foreign, List<(int Source, PackArchiveStore.PackFacts Pack)> Packs, int MissingMessages, long MissingBytes);

    /// <summary>Quick state of every target (journal and pack list, nothing is opened) and what each one lacks compared with the others.</summary>
    public async Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct)
    {
        var (inspections, setId) = await InspectAllAsync(ct).ConfigureAwait(false);
        var states = new List<TargetCopyState>();
        var union = UnionOfKeys(inspections, setId);
        for (var i = 0; i < _stores.Count; i++)
        {
            var insp = inspections[i];
            var plan = PlanFor(i, inspections, setId, null);
            var present = insp.Packs.Where(p => p.Exists).ToList();
            var messages = present.SelectMany(p => p.Keys).Distinct().Count();
            var bytes = present.Sum(p => p.Length);
            states.Add(new TargetCopyState(_targets[i], insp.Reachable, insp.Error, plan.Foreign, insp.HasArchive,
                messages, present.Count, bytes,
                plan.Foreign ? messages : Math.Max(union.Count, messages), present.Count + plan.Packs.Count, bytes + plan.MissingBytes,
                plan.MissingMessages, plan.Packs.Count, plan.MissingBytes));
        }
        foreach (var m in _imap) states.Add(await ImapCopyStateAsync(m, ct).ConfigureAwait(false));
        return states;
    }

    /// <summary>
    /// State of an IMAP target in the terms of <see cref="TargetCopyState"/>: <b>Packs count mail copies</b> (one mail in two folders is two),
    /// Messages count different mails; missing = what the journal names and the server does not hold yet.
    /// </summary>
    private async Task<TargetCopyState> ImapCopyStateAsync(ImapMirror m, CancellationToken ct)
    {
        IReadOnlyList<ImapDelivery> expected;
        try { expected = await ExpectedAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new TargetCopyState(m.Target, false, ex.Message, false, false, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        var s = await m.GetStateAsync(expected, ct, ProbeTimeout).ConfigureAwait(false);
        // Not reachable: the reason (login, certificate, connection) is in Error.
        return new TargetCopyState(m.Target, s.Reachable, s.Reachable ? null : s.Error, false, s.Mapped > 0, s.MappedMessages, s.Mapped, 0,
            s.ExpectedMessages, s.Expected, s.MissingBytes, s.MissingMessages, s.Missing, s.MissingBytes);
    }

    /// <summary>
    /// Fills targets with the packs they lack, copied from a target that has them. Every pack is copied to a tmp file, read back,
    /// renamed and journaled on its own, so a cancel or a crash loses at most the pack in flight and the next sync copies only the rest.
    /// Nothing is ever deleted or overwritten on a target. A pack that still fails after the retries stays "missing" (listed in the result).
    /// A cancel does not throw: the result says <see cref="SyncReport.Cancelled"/>.
    /// </summary>
    public async Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureWritable();
        // Pack targets first, then the IMAP targets: the latter are filled from what the journal names.
        var destinations = Enumerable.Range(0, _targets.Count).ToList();
        if (options.TargetId is not null)
        {
            destinations = destinations.Where(i => _targets[i].Id == options.TargetId).ToList();
            if (destinations.Count == 0) throw new ArgumentException($"Storage location '{options.TargetId}' does not exist.", nameof(options));
        }
        int? onlySource = null;
        if (options.SourceId is not null)
        {
            var idx = _targets.Select((t, i) => (t, i)).FirstOrDefault(x => x.t.Id == options.SourceId);
            if (idx.t is null) throw new ArgumentException($"Source storage location '{options.SourceId}' does not exist.", nameof(options));
            if (idx.t.IsImap) throw new ArgumentException($"Nothing is read from the IMAP storage location '{options.SourceId}'.", nameof(options));
            onlySource = idx.i;
        }

        var results = new List<TargetSyncResult>();
        var cancelled = false;
        try
        {
            var (inspections, setId) = await InspectAllAsync(ct).ConfigureAwait(false);
            foreach (var dest in destinations)
            {
                ct.ThrowIfCancellationRequested();
                var result = dest < _stores.Count
                    ? await SyncOneAsync(dest, inspections, setId, onlySource, options, progress, ct).ConfigureAwait(false)
                    : await SyncImapAsync(_imap[dest - _stores.Count], options, progress, ct).ConfigureAwait(false);
                results.Add(result);
                if (result.Cancelled) { cancelled = true; break; }
            }
            // The packs bring only their Added events: further places and tombstones follow, also for a location that lacked no pack.
            if (!cancelled && !options.DryRun)
            {
                var ours = Enumerable.Range(0, _stores.Count).Where(i => inspections[i] is { Reachable: true, Error: null } x && (x.SetId == setId || x.SetId is null && results.Any(r => r.Target.Id == _targets[i].Id && r.PacksCopied > 0)))
                    .Select(i => _stores[i]).ToList();
                var required = RequiredStores().Select(s => s.TargetKey).ToHashSet(StringComparer.Ordinal);
                var chosen = destinations.Where(i => i < _stores.Count).Select(i => _stores[i]).ToHashSet();
                foreach (var problem in await PackArchiveStore.ReconcileAsync(ours, required, null, chosen.Contains, ct).ConfigureAwait(false))
                    results[^1] = results[^1] with { Failed = [.. results[^1].Failed, problem] };
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        return new SyncReport(results, cancelled, options.DryRun);
    }

    private async Task<TargetSyncResult> SyncOneAsync(int dest, IReadOnlyList<PackArchiveStore.TargetInspection> inspections, string? setId, int? onlySource,
        SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var target = _targets[dest];
        var insp = inspections[dest];
        TargetSyncResult Skip(string error, bool unreachable = false) => new(target, 0, 0, 0, 0, 0, 0, [], error, false, [], unreachable);

        if (!insp.Reachable) return Skip(Loc.Format("Store.TargetUnreachable", target.Path), unreachable: true);
        if (insp.Error is not null) return Skip(Loc.Format("Replica.TargetUnreadable", insp.Error));
        var plan = PlanFor(dest, inspections, setId, onlySource);
        if (plan.Foreign) return Skip(Loc.Get("Replica.TargetForeign"));

        var planned = plan.Packs.Select(p => $"{_targets[p.Source].DisplayName}: {p.Pack.PackId}").ToList();
        if (plan.Packs.Count == 0 || options.DryRun)
            return new TargetSyncResult(target, plan.Packs.Count, plan.MissingMessages, plan.MissingBytes, 0, 0, 0, [], null, false, planned);

        var failed = new List<string>();
        int packsDone = 0, messagesDone = 0;
        long bytesDone = 0, bytesCopied = 0;
        string? error = null;
        var cancelled = false;
        void Report(string? current) =>
            progress?.Report(new SyncProgress(target.Id, target.DisplayName, packsDone, plan.Packs.Count, Math.Max(0, Interlocked.Read(ref bytesDone)),
                plan.MissingBytes, messagesDone, current));

        Report(null);
        foreach (var (source, pack) in plan.Packs)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            var packBytes = 0L;
            try
            {
                var copied = await _stores[dest].CopyPackAsync(pack, setId, options.RetryDelays, n =>
                {
                    Interlocked.Add(ref bytesDone, n);
                    Interlocked.Add(ref packBytes, n);
                    Report(pack.PackId);
                }, ct).ConfigureAwait(false);
                packsDone++;
                messagesDone += copied;
                bytesCopied += pack.Length;
                Report(pack.PackId);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Add(ref bytesDone, -Interlocked.Read(ref packBytes));
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failed.Add(Loc.Format("Replica.PackCopyFailed", pack.PackId, _targets[source].DisplayName, ex.Message));
                if (!await _stores[dest].ProbeReachableAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false))
                {
                    error = Loc.Format("Replica.TargetGone", target.Path);
                    break;
                }
            }
            if (options.PackDelay > TimeSpan.Zero)
            {
                try { await Task.Delay(options.PackDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { cancelled = true; break; }
            }
        }
        return new TargetSyncResult(target, plan.Packs.Count, plan.MissingMessages, plan.MissingBytes, packsDone, messagesDone, bytesCopied,
            failed, error, cancelled, planned);
    }

    /// <summary>
    /// Fills an IMAP target with the mails the journal names and the server lacks (A3). Resumable: every mail is recorded after its read-back, so a
    /// cancel or a crash loses at most the mail in flight and the next sync continues with the rest. "Packs" in the result count mail copies.
    /// </summary>
    private async Task<TargetSyncResult> SyncImapAsync(ImapMirror m, SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var target = m.Target;
        TargetSyncResult Skip(string error, bool unreachable = false) => new(target, 0, 0, 0, 0, 0, 0, [], error, false, [], unreachable);

        IReadOnlyList<ImapDelivery> expected;
        try { expected = await ExpectedAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Skip(Loc.Format("Replica.ArchiveUnreadable", ex.Message));
        }

        var probe = await m.ProbeAsync(ProbeTimeout, ct).ConfigureAwait(false);
        if (!probe.Reachable) return Skip(probe.Error ?? Loc.Format("Store.TargetUnreachable", target.Path), unreachable: true);

        var missing = m.MissingOf(expected);
        var messages = missing.Select(d => d.Sha256).Distinct(StringComparer.Ordinal).Count();
        var totalBytes = missing.Sum(d => d.Size ?? 0);
        var planned = missing.GroupBy(m.FolderKeyOf, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}: {g.Count()} Mails").ToList();
        if (missing.Count == 0 || options.DryRun)
            return new TargetSyncResult(target, missing.Count, messages, totalBytes, 0, 0, 0, [], null, false, planned);

        long bytesDone = 0;
        progress?.Report(new SyncProgress(target.Id, target.DisplayName, 0, missing.Count, 0, totalBytes, 0, null));
        _imapDownUntil.Remove(m.TargetKey);
        var result = await m.DeliverAsync(missing, ReadOriginalAsync, options.RetryDelays, (d, done, _) =>
        {
            bytesDone += d.Size ?? 0;
            progress?.Report(new SyncProgress(target.Id, target.DisplayName, done, missing.Count, bytesDone, totalBytes, done, m.FolderKeyOf(d)));
        }, options.PackDelay, ct).ConfigureAwait(false);
        return new TargetSyncResult(target, missing.Count, messages, totalBytes, result.Delivered, result.Delivered, result.Bytes,
            result.Failed, result.Error, result.Cancelled, planned);
    }

    /// <summary>Check of every copy by itself. <see cref="ReplicaVerifyReport.UniqueMessages"/> is the number of different messages over all copies.</summary>
    public async Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct)
    {
        var results = new List<TargetVerifyResult>();
        var union = new HashSet<Sha256Key>();
        for (var i = 0; i < _stores.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await _stores[i].ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false))
            {
                results.Add(new TargetVerifyResult(_targets[i], false, 0, 0, 0, [Loc.Format("Replica.Unreachable2", _targets[i].Path)]));
                continue;
            }
            var r = await _stores[i].VerifyAsync(deep, ct).ConfigureAwait(false);
            var keys = await _stores[i].DurableKeysAsync(ct).ConfigureAwait(false);
            union.UnionWith(keys);
            results.Add(new TargetVerifyResult(_targets[i], true, r.PacksChecked, r.MessagesChecked, keys.Count, r.Problems));
        }
        // IMAP targets: "Packs" are the folders checked, "Messages" the mail copies checked, unique = different mails on the server.
        foreach (var m in _imap)
        {
            ct.ThrowIfCancellationRequested();
            var r = await VerifyImapAsync(m, deep, ct).ConfigureAwait(false);
            if (!r.Reachable)
            {
                results.Add(new TargetVerifyResult(m.Target, false, 0, 0, 0, r.Problems.Count > 0 ? r.Problems : [Loc.Format("Replica.Unreachable2", m.Target.Path)]));
                continue;
            }
            foreach (var e in m.Map.Snapshot())
                if (Sha256Key.TryParse(e.Sha, out var key)) union.Add(key);
            results.Add(new TargetVerifyResult(m.Target, true, r.Folders, r.Mails, r.Messages, r.Problems));
        }
        return new ReplicaVerifyReport(results, union.Count);
    }

    public IReadOnlyList<StoreTarget> PackTargets => _targets.Where(t => !t.IsImap).ToList();

    private int PackIndex(string targetId)
    {
        var i = _targets.ToList().FindIndex(t => t.Id == targetId);
        if (i < 0 || i >= _stores.Count) throw new ArgumentException($"Unknown pack target '{targetId}'.", nameof(targetId));
        return i;
    }

    public async Task<IReadOnlyList<PackFileInfo>?> ListPacksAsync(string targetId, CancellationToken ct)
    {
        var i = PackIndex(targetId);
        if (!await _stores[i].ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false)) return null;
        return await _stores[i].ListPacksAsync(ct).ConfigureAwait(false);
    }

    public async Task<TargetPackVerify> VerifyTargetPacksAsync(string targetId, PackVerifyOptions options, CancellationToken ct)
    {
        var i = PackIndex(targetId);
        var target = _targets[i];
        if (!await _stores[i].ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false))
            return new TargetPackVerify(new TargetVerifyResult(target, false, 0, 0, 0, [Loc.Format("Replica.Unreachable2", target.Path)]), null);
        var r = await _stores[i].VerifyPacksAsync(options, ct).ConfigureAwait(false);
        return new TargetPackVerify(new TargetVerifyResult(target, true, r.Report.PacksChecked, r.Report.MessagesChecked, 0, r.Report.Problems), r);
    }

    private async Task<(IReadOnlyList<PackArchiveStore.TargetInspection> Inspections, string? SetId)> InspectAllAsync(CancellationToken ct)
    {
        var list = new List<PackArchiveStore.TargetInspection>();
        foreach (var s in _stores)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(await s.ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false)
                ? await s.InspectAsync(ct).ConfigureAwait(false)
                : PackArchiveStore.TargetInspection.Down);
        }
        // The first target that holds an archive decides which archive "ours" is (same rule as FlushAsync).
        return (list, list.FirstOrDefault(i => i.SetId is not null)?.SetId);
    }

    private static HashSet<Sha256Key> UnionOfKeys(IReadOnlyList<PackArchiveStore.TargetInspection> inspections, string? setId)
    {
        var union = new HashSet<Sha256Key>();
        foreach (var insp in inspections)
        {
            if (insp.SetId is null || insp.SetId != setId) continue;
            foreach (var p in insp.Packs.Where(p => p.Exists)) union.UnionWith(p.Keys);
        }
        return union;
    }

    /// <summary>Packs of the other copies that hold at least one message <paramref name="dest"/> lacks (a pack is copied as a whole).</summary>
    private Plan PlanFor(int dest, IReadOnlyList<PackArchiveStore.TargetInspection> inspections, string? setId, int? onlySource)
    {
        var insp = inspections[dest];
        var foreign = insp.SetId is not null && setId is not null && insp.SetId != setId;
        var packs = new List<(int, PackArchiveStore.PackFacts)>();
        if (foreign || !insp.Reachable || insp.Error is not null) return new Plan(dest, foreign, packs, 0, 0);

        var have = new HashSet<Sha256Key>();
        foreach (var p in insp.Packs.Where(p => p.Exists)) have.UnionWith(p.Keys);
        var missingMessages = 0;
        long missingBytes = 0;
        for (var s = 0; s < inspections.Count; s++)
        {
            if (s == dest || (onlySource is { } only && only != s)) continue;
            var src = inspections[s];
            if (!src.Reachable || src.Error is not null || src.SetId is null || src.SetId != setId) continue;
            foreach (var pack in src.Packs.Where(p => p.Exists))
            {
                var fresh = pack.Keys.Count(k => !have.Contains(k));
                if (fresh == 0) continue;
                have.UnionWith(pack.Keys);
                missingMessages += fresh;
                missingBytes += pack.Length;
                packs.Add((s, pack));
            }
        }
        return new Plan(dest, false, packs, missingMessages, missingBytes);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _stores.AsEnumerable().Reverse()) await s.DisposeAsync().ConfigureAwait(false);
    }

    private List<PackArchiveStore> RequiredStores()
    {
        var list = new List<PackArchiveStore>();
        for (var i = 0; i < _stores.Count; i++)
            if (_targets[i].Required) list.Add(_stores[i]);
        return list;
    }

    private async Task<PackArchiveStore?> FirstReadableAsync(CancellationToken ct)
    {
        PackArchiveStore? reachableEmpty = null;
        // A location that was away for a while may lack tombstones and places until the next flush: another one knows better.
        foreach (var s in _stores.Count > 1 ? _stores.OrderBy(s => s.LacksEvents()) : (IEnumerable<PackArchiveStore>)_stores)
        {
            if (!await s.ProbeReachableAsync(ProbeTimeout, ct).ConfigureAwait(false)) continue;
            if (await s.GetSetIdAsync(ct).ConfigureAwait(false) is not null) return s;
            reachableEmpty ??= s;
        }
        return reachableEmpty;
    }
}
