using System.Globalization;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Store;

// Journal events without a pack: further places of a message and tombstones. A location that was away when they were written, or that got its packs
// from another one, lacks them; ReconcileFromAsync brings it to the state of a location that has them all (docs/FORMAT.md, section 5.1).
public sealed partial class PackArchiveStore
{
    private const int EventsPerJournalFile = 5000;

    // Marks of this PC. "released": the newest event batch that was cleaned up in the staging. "delivered": the newest one a location took.
    private string ReleasedMark => Path.Combine(_localDataDir, "staging", "released-batch.txt");
    private string DeliveredMark => Path.Combine(_localDataDir, "state", _targetKey, "delivered-batch.txt");
    private string EventsMissingMark => Path.Combine(_localDataDir, "state", _targetKey, "events-missing.txt");

    /// <summary>As far as this PC knows, the journal of this location lacks events that other locations have.</summary>
    internal bool LacksEvents()
    {
        if (File.Exists(EventsMissingMark)) return true;
        return ReadMark(ReleasedMark) is { } released && string.CompareOrdinal(ReadMark(DeliveredMark) ?? "", released) < 0;
    }

    private static string? ReadMark(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void WriteMark(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", text, Utf8NoBom);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private void MarkEventsMissing() => WriteMark(EventsMissingMark, "");

    private void MarkEventsComplete()
    {
        if (ReadMark(ReleasedMark) is { } released && string.CompareOrdinal(ReadMark(DeliveredMark) ?? "", released) < 0) WriteMark(DeliveredMark, released);
        TryDelete(EventsMissingMark);
    }

    /// <summary>Records a further place of a message that is known under other bytes than the ones that were read.</summary>
    public async Task LocateAsync(string sha256, MessageEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!Sha256Key.TryParse(sha256, out var key)) throw new ArgumentException("Invalid SHA-256 value.", nameof(sha256));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            AppendPendingEvent(new JournalEvent
            {
                Type = JournalEventType.Located,
                Timestamp = DateTimeOffset.UtcNow,
                Sha256 = key.ToHex(),
                Envelope = envelope,
                PackId = _known.TryGetValue(key, out var idx) && idx >= 0 ? _packIds[idx] : null,
            });
        }
        finally { _gate.Release(); }
    }

    public async Task CommitEventsAsync(IReadOnlyList<JournalEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return;
        await StageEventsAsync(events, ct).ConfigureAwait(false);
        await FlushAsync(ct).ConfigureAwait(false);
        if (LastFlushError is { } error) throw new IOException(error);
    }

    /// <summary>One batch file for exactly these events, written completely or not at all. What was pending before keeps its place in front of it.</summary>
    internal async Task StageEventsAsync(IReadOnlyList<JournalEvent> events, CancellationToken ct)
    {
        if (_isMirror) throw new InvalidOperationException("A mirror target is written by the owner of the staging area.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            // The retention is asked on every location: one of them may know about GoBD mode when this PC does not.
            if (events.Where(e => e.Type == JournalEventType.Tombstoned).Select(e => e.Sha256).ToList() is { Count: > 0 } hidden)
                foreach (var target in _mirrors.Prepend(this).Where(t => Directory.Exists(t._share)))
                    JournalChain?.BeforeTombstones(target._share, hidden);
            RotatePendingEvents();
            Directory.CreateDirectory(_batchDir);
            var path = BatchPath(NextBatchName());
            using (var fs = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
            {
                using (var sw = new StreamWriter(fs, Utf8NoBom, BufferSize, leaveOpen: true) { NewLine = "\n" })
                    foreach (var ev in events)
                        sw.WriteLine(JsonSerializer.Serialize(
                            Sha256Key.TryParse(ev.Sha256, out var key) && ev.Type == JournalEventType.Located && _known.TryGetValue(key, out var idx) && idx >= 0
                                ? ev with { PackId = _packIds[idx] } : ev, StoreJson.Options));
                fs.Flush(true);
            }
            File.Move(path + ".tmp", path);
        }
        finally { _gate.Release(); }
    }

    /// <summary>The batches are written in the order of their names. A clock that was set back must not put a new one before an older one.</summary>
    private string NextBatchName()
    {
        const string format = "yyyyMMddHHmmssfff";
        var stamp = DateTime.UtcNow;
        var newest = ListBatches().Append(ReadMark(ReleasedMark) ?? "").Max(StringComparer.Ordinal)!;
        if (newest.Length > 25 && DateTime.TryParseExact(newest.AsSpan(8, 17), format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var last)
            && stamp <= last.AddMilliseconds(1)) stamp = last.AddMilliseconds(1);
        return $"pending-{stamp.ToString(format, CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}.jsonl";
    }

    /// <summary>A duplicate is hidden in this location only while the copy that stays is here as well (a location that is behind gets it first).</summary>
    private bool HoldsSurvivors(IEnumerable<JournalEvent> events, IReadOnlyList<UploadedPack> uploaded) =>
        events.Where(e => e.Type == JournalEventType.Tombstoned).Select(e => DuplicateMark.Parse(e.Reason)?.Sha256).OfType<string>()
            .All(s => Sha256Key.TryParse(s, out var key) && (_known.TryGetValue(key, out var i) && i >= 0 || uploaded.Any(u => u.Entries.Any(e => e.Sha256 == s))));

    /// <summary>After a flush or sync: locations that lack events get them from one that has them all.</summary>
    /// <returns>What did not work, one line per location.</returns>
    internal static async Task<List<string>> ReconcileAsync(IReadOnlyList<PackArchiveStore> targets, IReadOnlySet<string> requiredKeys, PackArchiveStore? gateHolder,
        Func<PackArchiveStore, bool> wanted, CancellationToken ct)
    {
        var warnings = new List<string>();
        var behind = targets.Where(t => t.LacksEvents()).ToList();
        if (targets.Count < 2 || !targets.Any(wanted)) return warnings;

        async Task<bool> TryAsync(PackArchiveStore dest, PackArchiveStore source, bool sourceIsComplete)
        {
            try { return await dest.ReconcileFromAsync(source, sourceIsComplete, gateHolder, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warnings.Add(Loc.Format("Store.EventsFailed", dest._share, source._share, ex.Message));
                return false;
            }
        }

        var complete = targets.FirstOrDefault(t => !behind.Contains(t));
        if (complete is null)
        {
            // Nobody is known to have them all (the local state was lost): collect them in one location, by the time of the events.
            complete = targets.FirstOrDefault(t => requiredKeys.Contains(t._targetKey)) ?? targets[0];
            var all = true;
            foreach (var other in targets.Where(t => t != complete)) all &= await TryAsync(complete, other, sourceIsComplete: false).ConfigureAwait(false);
            if (!all) return warnings;
            complete.MarkEventsComplete();
        }
        foreach (var dest in targets.Where(t => t != complete && wanted(t)))
            if (await TryAsync(dest, complete, sourceIsComplete: true).ConfigureAwait(false)) dest.MarkEventsComplete();
        return warnings;
    }

    /// <summary>
    /// Appends what this location lacks to have every message in the state of <paramref name="source"/>: first further places and messages that are shown
    /// again, then what is hidden. Only messages this location holds. A message with a newer event here than any
    /// there stays visible. The order of the lines decides inside a journal; times are only compared between two journals.
    /// False: something is still open (the copy that stays is not here yet), so the location still counts as behind.
    /// </summary>
    private async Task<bool> ReconcileFromAsync(PackArchiveStore source, bool sourceIsComplete, PackArchiveStore? gateHolder, CancellationToken ct)
    {
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        JournalStates StatesOf(PackArchiveStore s) =>
            JournalStates.Load(ListJournalFiles(Path.Combine(s._share, "journal")).Select(f => f.Path), places, ParseJournalLine, ct);

        var locked = !ReferenceEquals(this, gateHolder);
        if (locked) await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInit();
            if (_boundArchiveId is null || !Directory.Exists(Path.Combine(source._share, "journal"))) return false;
            RequireArchive();
            SyncJournalCore(null, ct);
            var there = StatesOf(source);
            var here = StatesOf(this);
            var complete = true;
            var events = new List<JournalEvent>();
            void Write(bool all)
            {
                if (events.Count == 0 || !all && events.Count < EventsPerJournalFile) return;
                MarkJournalSeen(WriteJournalAndRemember(events), []);
                events.Clear();
            }

            var toHide = new List<JournalStates.State>();
            foreach (var (key, s) in there.Messages)
            {
                if (!_known.TryGetValue(key, out var idx) || idx < 0 || !here.Messages.TryGetValue(key, out var d)) continue;
                if (s.Hidden)
                {
                    if (d.Hidden || d.LastAt > s.LastAt) continue;   // an event the other one does not know: newer
                    if (s.Survivor is null || Sha256Key.TryParse(s.Survivor, out var survivor) && _known.TryGetValue(survivor, out var held) && held >= 0) toHide.Add(s);
                    else complete = false;
                    continue;
                }
                IEnumerable<JournalStates.LineRef> missing;
                if (d.Hidden) missing = sourceIsComplete || s.LastAt > d.LastAt ? s.Places : [];
                else if (s.HiddenAt > d.HiddenAt && d.Places.Any(p => s.Places.All(q => q.Place != p.Place)) && d.Places.All(p => p.Ticks <= s.LastAt))
                {
                    // Places were taken back there (tombstone and located again, when a deduplication was undone). One journal file, so never half of it.
                    events.Add(there.Read(s.Tombstone));
                    missing = s.Places;
                }
                else missing = s.Places.Where(p => (sourceIsComplete || p.Ticks > d.HiddenAt) && d.Places.All(q => q.Place != p.Place));
                events.AddRange(missing.Select(p => there.Read(p) with { Type = JournalEventType.Located, PackId = _packIds[idx] }));
                Write(all: false);
            }
            Write(all: true);
            foreach (var s in toHide)
            {
                ct.ThrowIfCancellationRequested();
                events.Add(there.Read(s.Tombstone));
                Write(all: false);
            }
            Write(all: true);
            return complete;
        }
        finally { if (locked) _gate.Release(); }
    }

    private string WriteJournalAndRemember(IReadOnlyList<JournalEvent> events)
    {
        var key = WriteJournal(events);
        _readJournals.Add(key);
        return key;
    }
}
