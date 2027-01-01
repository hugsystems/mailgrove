using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Engine;

public sealed record DedupRequest
{
    /// <summary>False: only look and count. Nothing in the archive, the index, the source maps or the settings changes.</summary>
    public bool Apply { get; init; }
    /// <summary>Only compare messages of these sources (account or import ids) with each other. Empty = all.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];
    /// <summary>Writes every pair and every unclear case to this file (CSV).</summary>
    public string? ReportPath { get; init; }
    /// <summary>Duplicates that are hidden in one step; a cancel waits for the end of the step at most.</summary>
    public int BatchSize { get; init; } = 500;
}

public enum DedupOutcome { Completed, CompletedWithErrors, AlreadyRunning, StorageUnreachable, Refused, Cancelled, Failed }

/// <param name="Phase">"read" (journal; no total), "compare", "apply" or "undo".</param>
/// <param name="Done">Bytes for "compare" and "apply", messages otherwise.</param>
public sealed record DedupProgress(string Phase, long Done, long Total, long Messages, double? SecondsRemaining);

/// <param name="Messages">Visible messages in the archive (all sources).</param>
/// <param name="Duplicates">Messages that are the same as an older one: one pair each.</param>
/// <param name="Different">Same Message-ID, but not the same content: both stay.</param>
/// <param name="Unclear">
/// Cannot be decided, so both stay: not readable, another format, only a property differs whose meaning is not known, or no Message-ID and not the same content
/// (or the same content twice in one folder).
/// </param>
/// <param name="Hidden">Duplicates that were hidden by this run (or shown again when a run was undone).</param>
/// <param name="NotConfirmed">Pairs left alone because the copy that stays was not confirmed on every required location.</param>
public sealed record DedupReport(string? RunId, long Messages, long Duplicates, long DuplicateBytes, long Different, long Unclear,
    IReadOnlyList<DedupSourceCount> Sources, long Hidden = 0, long NotConfirmed = 0, string? ReportPath = null)
{
    /// <summary>What keeps messages apart, most frequent first. No content: only parts and names of properties. One message can count for several.</summary>
    public IReadOnlyList<DedupKind> Kinds { get; init; } = [];
}

/// <param name="Result">"different" or "unclear".</param>
/// <param name="Reason">
/// A part of the message (<see cref="ContentPrint.PartNames"/>), "property &lt;name&gt;", why it cannot be read (<see cref="ContentPrint.Problem"/>), "format" or "sameFolder".
/// </param>
public sealed record DedupKind(string Result, string Reason, long Count);

public sealed record DedupSourceCount(string Source, long Duplicates, long Bytes);

public sealed record DedupResult(DedupOutcome Outcome, DedupReport? Report, string? Message = null);

/// <summary>A deduplication that still hides messages. <paramref name="RunId"/> begins with its UTC time.</summary>
public sealed record DedupRun(string RunId, long Hidden, long Bytes);

/// <summary>
/// Hides duplicates that are already in the archive: messages with the same content from several accounts or PST files, stored more than once because
/// their bytes differ. The copy that was archived first (the time in the archive, then the hash: the same on every PC and in every location) stays and gets the places of the others; then
/// the others get a tombstone. No pack changes, so this frees no space, and <see cref="UndoAsync"/> can take it back.
/// <para>
/// Order of one step, so that a stop anywhere loses nothing and hides nothing that is not shown elsewhere: (1) the copy that stays is read and hashed on
/// every required location; (2) its new places are in the journal of every required location; (3) index, dedup.db and source maps name the copy that
/// stays; (4) tombstones; (5) the duplicates leave the index. A new start reads the journal, finds what is left, and repairs (3) and (5) from it.
/// </para>
/// <para>
/// Another PC has its own lock and can do the same at the same time. So after the last step the journal of every location is read once more, and every email without a visible copy is
/// shown again (<see cref="SettleAsync"/>). Whoever writes last sees what both have written. A process that ends before that leaves a mark, and the next archive run does it.
/// </para>
/// </summary>
public sealed class ArchiveDeduplicator(AppSettings settings, IArchiveStore store, ISearchIndex index, IMessageParser parser, Func<IDisposable?> acquireLock,
    TimeProvider? clock = null, ILog? log = null)
{
    private const int CompareThreads = 4;
    private const int MaxStatusErrors = 50;
    private const int EventsPerStep = 5000;
    /// <summary>In larger groups, what keeps an email apart is only looked for among so many others.</summary>
    private const int MaxCompared = 50;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILog _log = log ?? NullLog.Instance;
    private readonly string _local = settings.LocalDataDir;
    private readonly List<Func<string?>> _damaged = [];   // local files that were damaged and put aside

    /// <summary>For tests: how often the last run looked for what keeps two emails apart.</summary>
    internal long Compared { get; private set; }

    /// <summary>Test hook: called after every step with its name; throwing there is a crash at that point.</summary>
    internal Action<string>? Step { get; set; }

    // ------------------------------------------------------------------ entry points

    public Task<DedupResult> RunAsync(DedupRequest request, IProgress<DedupProgress>? progress, CancellationToken ct) =>
        GuardedAsync("dedup", request.Apply, progress, (plan, report, token) => FindAndHideAsync(plan, request, report, token), ct);

    /// <summary>Shows the messages again that the run hid, each where it was, as long as its bytes are intact on every required location.</summary>
    public Task<DedupResult> UndoAsync(string runId, IProgress<DedupProgress>? progress, CancellationToken ct) =>
        GuardedAsync("dedup-undo", true, progress, (plan, report, token) => ShowAgainAsync(plan, runId, report, token), ct);

    /// <summary>The runs that can be undone, oldest first. Null while something else works with the archive.</summary>
    public async Task<IReadOnlyList<DedupRun>?> ListRunsAsync(CancellationToken ct)
    {
        using var gate = acquireLock();
        if (gate is null) return null;
        using var plan = new DedupPlan(_local);
        await ReadJournalAsync(plan, new Reporter(null, _clock, null), ct);
        return plan.Runs().Select(r => new DedupRun(r.RunId, r.Count, r.Bytes)).ToList();
    }

    /// <summary>Lock, status.json, run history and the translation of errors, the same for both directions.</summary>
    private async Task<DedupResult> GuardedAsync(string kind, bool writes, IProgress<DedupProgress>? progress, Func<DedupPlan, Reporter, CancellationToken, Task<DedupResult>> work, CancellationToken ct)
    {
        using var gate = acquireLock();
        if (gate is null) return new DedupResult(DedupOutcome.AlreadyRunning, null, Loc.Get("Dedup.AlreadyRunning"));
        if (writes && store is not IJournalWriter) throw new NotSupportedException("This store cannot write journal events.");

        var started = _clock.GetUtcNow();
        var status = new RunStatusStore(_local, _log);
        var before = status.Read();
        var running = new RunStatus
        {
            State = RunState.Running, StartedAt = started, LastSuccessAt = before?.LastSuccessAt, LastDeletePassAt = before?.LastDeletePassAt, NextRunAt = before?.NextRunAt,
            ShareReachable = true, Phase = kind,
        };
        if (writes) status.Write(running);
        var reporter = new Reporter(progress, _clock, writes ? p => status.Write(running with { Processed = p.Done, Total = p.Total, CurrentItem = p.Phase }) : null);

        DedupResult result;
        try
        {
            using var plan = new DedupPlan(_local);
            result = await work(plan, reporter, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { result = new DedupResult(DedupOutcome.Cancelled, reporter.Report, Loc.Get("Dedup.Cancelled")); }
        catch (ArchiveLockedException ex) { result = new DedupResult(DedupOutcome.Refused, reporter.Report, ex.Message); }
        catch (DirectoryNotFoundException ex) { result = new DedupResult(DedupOutcome.StorageUnreachable, reporter.Report, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            _log.Error("Deduplication stopped", ex);
            var gone = false;
            try { gone = await store.GetArchiveIdAsync(CancellationToken.None) is null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            result = new DedupResult(gone ? DedupOutcome.StorageUnreachable : DedupOutcome.Failed, reporter.Report, ex.Message);
        }

        // What was wrong with a local file changes nothing about the outcome.
        if (_damaged.Select(d => d()).OfType<string>().Distinct().Select(name => Loc.Format("Run.CacheDamaged", name)).ToList() is { Count: > 0 } damages)
            result = result with { Message = string.Join(" ", damages.Prepend(result.Message).OfType<string>()) };
        _damaged.Clear();
        if (!writes) return result;
        var state = result.Outcome switch { DedupOutcome.Completed => RunState.Succeeded, DedupOutcome.Cancelled => RunState.Cancelled, _ => RunState.Failed };
        var errors = result.Message is { } m ? new List<string> { m } : [];
        var hidden = result.Report?.Hidden ?? 0;
        status.Write(running with { State = state, FinishedAt = _clock.GetUtcNow(), Phase = null, Duplicates = hidden, Errors = errors.Take(MaxStatusErrors).ToList() });
        await new RunHistory(_local).AppendAsync(new RunHistoryEntry(started, _clock.GetUtcNow(), state, 0, hidden, 0, 0, errors, Scheduled: false, Kind: kind), CancellationToken.None);
        if (result.Report?.RunId is { } run && result.Outcome != DedupOutcome.Refused)
            Audit(kind == "dedup" ? AuditEvents.Dedup : AuditEvents.DedupUndo, new { run, state = state.ToString(), messages = hidden, notConfirmed = result.Report.NotConfirmed });
        _log.Info($"{kind} finished: {state}, {hidden} message(s), run {result.Report?.RunId ?? "-"}{(result.Message is null ? "" : ", " + result.Message)}");
        return result;
    }

    /// <summary>Into every audit log that is there, also when GoBD mode is off by now.</summary>
    private void Audit(string name, object details)
    {
        foreach (var path in GobdService.Locations(settings))
            if (settings.GobdMode.LockActive || File.Exists(AuditLog.PathIn(path))) AuditLog.TryAppend(path, name, details);
    }

    /// <summary>
    /// Before the first change: an entry at the end would be missing when the process is ended in between. In GoBD mode nothing is hidden without it (one location is enough, the others get
    /// the entry at the end).
    /// </summary>
    private bool AuditStart(string action, string run, long messages)
    {
        var written = 0;
        foreach (var path in GobdService.Locations(settings))
            if ((settings.GobdMode.LockActive || File.Exists(AuditLog.PathIn(path))) && AuditLog.TryAppend(path, AuditEvents.DedupStart, new { run, action, messages })) written++;
        return written > 0 || !settings.GobdMode.LockActive;
    }

    /// <summary>Progress at most once a second, with the time that is left at the speed of the last seconds.</summary>
    private sealed class Reporter(IProgress<DedupProgress>? progress, TimeProvider clock, Action<DedupProgress>? alsoTo)
    {
        private readonly object _gate = new();
        private SyncRateMeter _meter = new(clock);
        private string? _phase;
        private DateTimeOffset _last = DateTimeOffset.MinValue;

        /// <summary>What is known so far, for a run that ends early.</summary>
        public DedupReport? Report { get; set; }

        public void Tell(string phase, long done, long total, long messages, bool now = false)
        {
            lock (_gate)
            {
                if (_phase != phase) { _phase = phase; _meter = new SyncRateMeter(clock); now = true; }
                var time = clock.GetUtcNow();
                if (!now && time - _last < TimeSpan.FromSeconds(1)) return;
                _last = time;
                _meter.Add(done);
                var p = new DedupProgress(phase, done, total, messages, done < total ? _meter.SecondsRemaining(total) : null);
                progress?.Report(p);
                alsoTo?.Invoke(p);
            }
        }
    }

    // ------------------------------------------------------------------ find

    private async Task ReadJournalAsync(DedupPlan plan, Reporter reporter, CancellationToken ct)
    {
        long events = 0;
        plan.Begin();
        await foreach (var ev in store.ReadJournalAsync(ct).WithCancellation(ct))
        {
            plan.Add(ev);
            reporter.Tell("read", ++events, 0, events);
        }
        plan.Commit();
        reporter.Tell("read", events, 0, events, now: true);
    }

    private async Task<DedupResult> FindAndHideAsync(DedupPlan plan, DedupRequest request, Reporter reporter, CancellationToken ct)
    {
        if (parser is not IMessageComparer comparer) throw new NotSupportedException("The parser cannot compare messages.");
        // What is still waiting in the staging goes into the journal first: a place that came later would show a hidden message again.
        if (request.Apply) await store.FlushAsync(ct);
        await ReadJournalAsync(plan, reporter, ct);
        if (plan.UnknownSources(request.Sources) is { Count: > 0 } unknown)
            return new DedupResult(DedupOutcome.Refused, null, Loc.Format("Dedup.UnknownSource", string.Join(", ", unknown)));

        DedupReport report;
        using (var prints = new PrintCache(_local))
        {
            _damaged.Add(() => prints.DamagedCopy);
            await CompareAsync(plan, prints, comparer, request, reporter, ct);
            report = Decide(plan, prints, request.ReportPath, ct);
        }
        reporter.Report = report;
        if (LockedText(plan) is { } locked) return new DedupResult(DedupOutcome.Refused, report, locked);
        if (!request.Apply) return new DedupResult(DedupOutcome.Completed, report);

        var runId = _clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        if (report.Duplicates > 0 && !AuditStart("dedup", runId, report.Duplicates)) return new DedupResult(DedupOutcome.Refused, report, Loc.Get("Dedup.NoAudit"));
        reporter.Report = report = report with { RunId = runId };
        return await HideAsync(plan, runId, request, report, reporter, ct);
    }

    private async Task CompareAsync(DedupPlan plan, PrintCache prints, IMessageComparer comparer, DedupRequest request, Reporter reporter, CancellationToken ct)
    {
        var candidates = plan.Candidates(request.Sources);
        var unread = new List<(long Id, string Sha256, MessageFormat Format, long Size)>();
        plan.Begin();
        foreach (var c in candidates)
            if (prints.TryGet(c.Sha256, out var known)) plan.SetPrint(c.Id, known);
            else unread.Add(c);

        long done = 0, messages = 0, total = unread.Sum(u => u.Size);
        reporter.Tell("compare", 0, total, candidates.Count - unread.Count, now: true);
        var planGate = new object();
        // Read in the order of the packs; a few at a time, because decoding takes longer than reading from a fast disk.
        await Parallel.ForEachAsync(unread, new ParallelOptions { MaxDegreeOfParallelism = CompareThreads, CancellationToken = ct }, async (c, token) =>
        {
            ContentPrint print;
            try { print = await prints.GetOrReadAsync(store, comparer, c.Sha256, c.Format, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _log.Warn($"Not compared, not readable: {c.Sha256} ({ex.GetType().Name}: {ex.Message})");
                print = ContentPrint.Unreadable("damaged");
            }
            lock (planGate)
            {
                plan.SetPrint(c.Id, print);
                done += c.Size;
                reporter.Tell("compare", done, total, ++messages);
            }
        });
        plan.Commit();
        reporter.Tell("compare", total, total, candidates.Count, now: true);
    }

    /// <summary>One content of a group: the copy that stays, and the copies that are taken together with it.</summary>
    private sealed record Kept(PlanMail Mail, ContentPrint Print, List<PlanMail> Copies);

    /// <summary>
    /// Which copies are the same. The oldest one stays. Without a Message-ID, two messages with the same content in one folder of one source stay two: that
    /// can be a notice that was sent twice in one second, and the search could not show that there were two. The second one of one PST file then finds
    /// the second one of the other, so that each file still shows as many as it had.
    /// </summary>
    private DedupReport Decide(DedupPlan plan, PrintCache prints, string? reportPath, CancellationToken ct)
    {
        long different = 0, unclear = 0;
        var kinds = new Dictionary<(string, string), long>();
        var pairs = new List<(long, long)>();
        using var file = reportPath is null ? null : new ReportFile(reportPath, plan);
        void Count(bool isUnclear, IReadOnlyList<string> reasons, PlanMail mail, PlanMail? other)
        {
            if (isUnclear) unclear++; else different++;
            var result = isUnclear ? "unclear" : "different";
            foreach (var r in reasons) kinds[(result, r)] = kinds.GetValueOrDefault((result, r)) + 1;
            file?.Add(result, string.Join(" + ", reasons), mail, other);
        }

        foreach (var group in plan.Groups())
        {
            // A group can be large (a program that gives every email the same Message-ID), so nothing here looks at every pair.
            var kept = new List<Kept>();
            var byContent = new Dictionary<(MessageFormat, string), SameContent>();
            foreach (var (mail, print) in group)
            {
                ct.ThrowIfCancellationRequested();
                if (!print.IsValid) { Count(true, [print.Problem!], mail, null); continue; }
                if (!byContent.TryGetValue((mail.Format, print.Hash), out var content)) byContent[(mail.Format, print.Hash)] = content = new SameContent();
                if (content.Take(mail, mail.HasMessageId ? [] : OwnPlaces(plan, mail).Distinct().ToList()) is not { } same)
                {
                    var next = new Kept(mail, print, [mail]);
                    content.Kept.Add(next);
                    kept.Add(next);
                    continue;
                }
                same.Copies.Add(mail);
                pairs.Add((mail.Id, same.Mail.Id));
                file?.Add("duplicate", "", mail, same.Mail);
            }

            // What found no partner, next to the message it resembles most: that says what keeps them apart.
            var sources = new Dictionary<long, HashSet<string>>();
            HashSet<string> SourcesOf(PlanMail m) => sources.TryGetValue(m.Id, out var known) ? known : sources[m.Id] = Sources(plan, m);
            for (var at = 1; at < kept.Count; at++)
            {
                ct.ThrowIfCancellationRequested();
                var k = kept[at];
                if (k.Copies.Count != 1) continue;
                var here = SourcesOf(k.Mail);
                var others = kept.Count <= MaxCompared ? kept
                    : byContent[(k.Mail.Format, k.Print.Hash)].Kept.Take(3).Concat(kept.Take(3)).Concat(kept.Skip(Math.Max(0, at - MaxCompared / 2)).Take(MaxCompared)).Distinct();
                var other = others.Where(o => o != k).Select(o => (Kept: o, Same: o.Print.IsSameAs(k.Print), Elsewhere: !SourcesOf(o.Mail).Overlaps(here), Differences: Differences(prints, k, o)))
                    .OrderByDescending(o => o.Same).ThenByDescending(o => o.Elsewhere).ThenBy(o => o.Kept.Mail.Format != k.Mail.Format).ThenBy(o => o.Differences.Count).ThenBy(o => Math.Abs(o.Kept.Mail.Size - k.Mail.Size)).First();
                if (other.Same) Count(true, ["sameFolder"], k.Mail, other.Kept.Mail);
                else if (!k.Mail.HasMessageId && !other.Elsewhere) continue;     // two messages of one source that only look alike from outside
                else if (other.Kept.Mail.Format != k.Mail.Format) Count(true, ["format"], k.Mail, other.Kept.Mail);
                else Count(!k.Mail.HasMessageId || other.Differences.All(d => d.StartsWith("propert", StringComparison.Ordinal)), other.Differences, k.Mail, other.Kept.Mail);
            }
        }
        plan.Begin();
        plan.AddPairs(pairs);
        plan.Commit();
        var (count, bytes) = plan.PairTotals();
        return new DedupReport(null, plan.VisibleCount, count, bytes, different, unclear, plan.PairsPerSource().Select(s => new DedupSourceCount(s.Source, s.Count, s.Bytes)).ToList(), ReportPath: reportPath)
        {
            Kinds = kinds.OrderByDescending(k => k.Value).ThenBy(k => k.Key).Select(k => new DedupKind(k.Key.Item1, k.Key.Item2, k.Value)).ToList(),
        };
    }

    /// <summary>
    /// The copies that stay for one content. With a Message-ID that is one. Without one, a message only joins a copy that has none of its places yet: the first such copy, found without
    /// going through all of them again for every message.
    /// </summary>
    private sealed class SameContent
    {
        public List<Kept> Kept { get; } = [];
        private readonly HashSet<(int Copy, string Place)> _taken = [];
        private readonly Dictionary<string, int> _firstFree = new(StringComparer.Ordinal);

        /// <summary>The copy this message joins. Null: it needs one of its own, which the caller adds at the end of <see cref="Kept"/>.</summary>
        public Kept? Take(PlanMail mail, IReadOnlyList<string> places)
        {
            if (mail.HasMessageId) return Kept.FirstOrDefault();
            var at = places.Select(p => _firstFree.GetValueOrDefault(p)).DefaultIfEmpty(0).Max();
            while (at < Kept.Count && places.Any(p => _taken.Contains((at, p)))) at++;
            foreach (var p in places)
            {
                _taken.Add((at, p));
                var free = _firstFree.GetValueOrDefault(p);
                while (_taken.Contains((free, p))) free++;
                _firstFree[p] = free;
            }
            return at < Kept.Count ? Kept[at] : null;
        }
    }

    private static HashSet<string> Sources(DedupPlan plan, PlanMail mail) => plan.Places(mail.Id).Select(p => p.Envelope.AccountId).ToHashSet(StringComparer.Ordinal);

    /// <summary>The parts that differ; the names of single properties only when nothing else does.</summary>
    private IReadOnlyList<string> Differences(PrintCache prints, Kept a, Kept b)
    {
        Compared++;
        var parts = a.Print.DifferencesTo(b.Print);
        return parts is [ContentPrint.OtherProperties] && prints.TryGet(a.Mail.Sha256, out var x) && prints.TryGet(b.Mail.Sha256, out var y) ? x.DifferencesTo(y) : parts;
    }

    /// <summary>Without the places that a stopped run moved here from a copy that is still shown itself.</summary>
    private static IEnumerable<string> OwnPlaces(DedupPlan plan, PlanMail mail) =>
        plan.Places(mail.Id).Where(p => p.Mark is null || !plan.IsVisible(p.Mark.Sha256)).Select(p => p.Key);

    /// <summary>GoBD mode keeps every archived message visible until its retention period ends. One locked duplicate stops the whole run.</summary>
    private string? LockedText(DedupPlan plan)
    {
        var years = GobdService.Locations(settings).Select(p => GobdService.EffectiveYears(p, settings.GobdMode)).DefaultIfEmpty(settings.GobdMode.LockActive ? settings.GobdMode.RetentionYears : 0).Max();
        if (years == 0) return null;
        long locked = 0;
        DateTimeOffset? last = null;
        foreach (var mail in plan.Duplicates())
        {
            var until = GobdRetention.LockedUntil(GobdRetention.Basis(mail.Date, mail.ArchivedAt), years);
            if (AuditLog.Now() >= until) continue;
            locked++;
            if (last is null || until > last) last = until;
        }
        return last is null ? null : Loc.Plural("Dedup.Locked", locked, years, last.Value.ToString("d", Loc.Culture));
    }

    // ------------------------------------------------------------------ hide

    private async Task<DedupResult> HideAsync(DedupPlan plan, string runId, DedupRequest request, DedupReport report, Reporter reporter, CancellationToken ct)
    {
        var archiveId = await store.GetArchiveIdAsync(ct);
        using var db = new SecondaryDedup(_local) { ArchiveId = archiveId };
        _damaged.Add(() => db.DamagedCopy);
        await SettleAsync(db, archiveId, ct, plan);

        var pairs = plan.Pairs();
        if (pairs.Count == 0) { db.PointKeysToSurvivors(); return new DedupResult(DedupOutcome.Completed, report); }
        DedupResult? result = null;
        try { return result = await HideAsync(plan, pairs, db, archiveId, runId, request, report, reporter, ct); }
        finally
        {
            // Also after a cancel or an error: what was hidden so far must be shown somewhere. When that is not possible now, the mark stays for the next archive run.
            if (File.Exists(UnsettledMark(_local)) && (result is not null || !IsCrash()))
                try { await SettleAsync(db, archiveId, CancellationToken.None, hiddenHere: runId); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                {
                    _log.Warn($"What was hidden could not be checked now ({ex.GetType().Name}): {ex.Message}. The next archive run does it.");
                }
        }
    }

    /// <summary>For tests: an exception of <see cref="Step"/> stands for the end of the process, after which nothing runs any more.</summary>
    private bool IsCrash() => _crashed;
    private bool _crashed;

    private void At(string step)
    {
        try { Step?.Invoke(step); }
        catch { _crashed = true; throw; }
    }

    private async Task<DedupResult> HideAsync(DedupPlan plan, IReadOnlyList<(long Duplicate, long Keep)> pairs, SecondaryDedup db, string? archiveId, string runId, DedupRequest request, DedupReport report,
        Reporter reporter, CancellationToken ct)
    {
        var writer = (IJournalWriter)store;
        long hidden = 0, notConfirmed = 0, done = 0;
        using var prints = new PrintCache(_local);
        reporter.Tell("apply", 0, report.DuplicateBytes, 0, now: true);
        foreach (var chunk in pairs.Chunk(Math.Max(1, request.BatchSize)))
        {
            ct.ThrowIfCancellationRequested();
            var batch = chunk.Select(p => (Duplicate: plan.Mail(p.Duplicate), Keep: plan.Mail(p.Keep))).ToList();

            // 1. The copy that stays: really there, on every required location, with the right bytes.
            var confirmed = await store.VerifyDurableOnShareAsync(batch.Select(p => p.Keep.Sha256).Distinct().ToList(), ct);
            var open = batch.RemoveAll(p => !confirmed.Contains(p.Keep.Sha256));
            notConfirmed += open;
            reporter.Report = report = report with { NotConfirmed = notConfirmed };
            if (batch.Count == 0) return new DedupResult(DedupOutcome.Failed, report, Loc.Get("Dedup.NothingConfirmed"));
            At("verified");

            // 2. Its new places, and what the hidden copy was marked with. The file of the hidden copy can hold marks as well; for the other one they must be a note.
            var now = _clock.GetUtcNow();
            var located = new List<JournalEvent>();
            plan.Begin();
            foreach (var (duplicate, keep) in batch)
            {
                var mark = new DuplicateMark(runId, duplicate.Sha256);
                var (duplicateFile, keepFile) = (await MarksInFileAsync(prints, duplicate, ct), await MarksInFileAsync(prints, keep, ct));
                var (duplicateTo, keepTo) = (await DeliveredToInFileAsync(prints, duplicate.Sha256, duplicate.Format, ct), await DeliveredToInFileAsync(prints, keep.Sha256, keep.Format, ct));
                // Account by account, because an account has one state for an email (MailMarks.OfAccount). Both copies had their own: afterwards the one that stays says what both have said together.
                foreach (var account in plan.Places(duplicate.Id).GroupBy(p => p.Envelope.AccountId, StringComparer.Ordinal))
                {
                    var before = plan.Places(keep.Id).Where(p => p.Envelope.AccountId == account.Key).ToList();
                    var said = MailMarks.OfAccount(duplicateFile, account.Key, account.Select(Placed));
                    var stays = before.Count == 0 ? null : MailMarks.OfAccount(keepFile, account.Key, before.Select(Placed));
                    var together = said is null ? null : stays is null ? said : MailMarks.Merge(stays, said);
                    // Moved here by a run that was stopped: this run hides the copy, so its undo must find the note.
                    var again = before.Any(p => p.GotFrom is { } from && from.Sha256 == duplicate.Sha256 && from.RunId != runId);
                    var note = together is null || !again && (before.Count == 0 ? keepFile : stays)?.IsSameAs(together) == true ? null
                        : together.SeenAfter(together.SeenAt ?? duplicate.ArchivedAt, before.Concat(account).Select(Placed));
                    foreach (var place in account)
                    {
                        var here = before.FirstOrDefault(p => p.Key == place.Key);
                        var isNew = here is null;
                        // The addresses this copy was delivered to: what is noted for the place, and what its file says. Without those that the other copy says itself. One that came from a third copy is noted for
                        // this one as well, or an undo of the other would take it away.
                        var addresses = DeliveryAddresses.Without(DeliveryAddresses.Union(place.Envelope.DeliveredTo, duplicateTo), keepTo, here?.Addresses.Where(a => a.From is null).Select(a => a.Address));
                        if (!isNew && note is null && addresses is null) continue;
                        var envelope = place.Envelope with { Size = keep.Size, DeliveredTo = addresses };
                        located.Add(new JournalEvent { Type = JournalEventType.Located, Timestamp = now, Sha256 = keep.Sha256, Envelope = envelope, Reason = mark.ToString(), Marks = note });
                        plan.AddPlace(keep.Id, envelope, mark);
                        if (note is not null) plan.Note(keep.Id, envelope, note, mark);
                        note = null;                                            // once per account
                    }
                }
            }
            plan.Commit();
            await writer.CommitEventsAsync(located, ct);
            At("located");

            // From here on the step is finished also after a cancel: only a few local writes and one small journal file are left.
            // 3. Everything on this PC names the copy that stays, before the duplicate disappears.
            foreach (var keep in batch.Select(p => p.Keep).DistinctBy(k => k.Sha256))
                if (!await index.ContainsAsync(keep.Sha256, CancellationToken.None)) await IndexAsync(plan, keep.Id, CancellationToken.None);
            // All places, not only the ones just written: a run that was stopped here has them in the journal already, but not in the index.
            foreach (var keep in batch.Select(p => p.Keep).DistinctBy(k => k.Sha256))
            {
                var places = plan.Places(keep.Id);
                foreach (var place in places) await index.AddLocationAsync(keep.Sha256, place.Envelope, CancellationToken.None);
                await ShowMarksAsync(keep.Sha256, places, CancellationToken.None);
            }
            At("indexed");
            db.SetHidden(batch.Select(p => (p.Duplicate.Sha256, (string?)p.Keep.Sha256)));
            At("remembered");
            SourceMap.Repoint(_local, batch.Select(p => (p.Duplicate.Sha256, p.Keep.Sha256)).ToList(), archiveId, CancellationToken.None);
            At("repointed");

            // 4. Now the duplicates may go.
            if (hidden == 0) File.WriteAllText(UnsettledMark(_local), runId);
            await writer.CommitEventsAsync(batch.Select(p => new JournalEvent
            {
                Type = JournalEventType.Tombstoned, Timestamp = _clock.GetUtcNow(), Sha256 = p.Duplicate.Sha256, Reason = new DuplicateMark(runId, p.Keep.Sha256).ToString(),
            }).ToList(), CancellationToken.None);
            hidden += batch.Count;
            reporter.Report = report = report with { Hidden = hidden };
            At("hidden");
            foreach (var (duplicate, _) in batch) await index.RemoveAsync(duplicate.Sha256, CancellationToken.None);
            At("removed");
            done += chunk.Sum(p => plan.Mail(p.Duplicate).Size);
            reporter.Tell("apply", done, report.DuplicateBytes, hidden);
        }
        db.PointKeysToSurvivors();
        reporter.Tell("apply", report.DuplicateBytes, report.DuplicateBytes, hidden, now: true);
        return new DedupResult(notConfirmed > 0 ? DedupOutcome.CompletedWithErrors : DedupOutcome.Completed, report,
            notConfirmed > 0 ? Loc.Plural("Dedup.NotConfirmed", notConfirmed) : null);
    }

    private static PlacedMarks Placed(PlanPlace p) => new(p.Envelope.AccountId, p.Envelope.FolderPath, p.Marks);

    /// <summary>The marks that stand in the file of an archived email. Null: it cannot be read now.</summary>
    private Task<MailMarks?> MarksInFileAsync(PrintCache prints, PlanMail mail, CancellationToken ct) => MarksInFileAsync(prints, mail.Sha256, mail.Format, ct);

    private async Task<MailMarks?> MarksInFileAsync(PrintCache prints, string sha256, MessageFormat format, CancellationToken ct)
    {
        if (format != MessageFormat.Msg) return MailMarks.None;
        try { return (await prints.GetOrReadAsync(store, (IMessageComparer)parser, sha256, format, ct)).Marks ?? MailMarks.None; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Marks not known, not readable: {sha256} ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>The addresses that the headers of an archived email name. Null: it cannot be read now.</summary>
    private async Task<IReadOnlyList<string>?> DeliveredToInFileAsync(PrintCache prints, string sha256, MessageFormat format, CancellationToken ct)
    {
        try { return (await prints.GetOrReadAsync(store, (IMessageComparer)parser, sha256, format, ct)).DeliveredTo; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Addresses not known, not readable: {sha256} ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>What is noted for these places goes into the index too.</summary>
    private async Task ShowMarksAsync(string sha256, IEnumerable<PlanPlace> places, CancellationToken ct)
    {
        if (index is not IMarksIndex marked) return;
        foreach (var p in places)
            if (p.Marks is { } marks) await marked.SetMarksAsync(sha256, p.Envelope.AccountId, p.Envelope.FolderPath, marks, ct);
    }

    // ------------------------------------------------------------------ every email is shown

    private static string UnsettledMark(string localDataDir) => Path.Combine(localDataDir, "dedup-unsettled");

    /// <summary>
    /// For the start of an archive run: a deduplication on this PC ended before it could look whether another PC had hidden the other copies. Never throws; what does not work now
    /// is tried again by the next run.
    /// </summary>
    public static async Task FinishStoppedAsync(string localDataDir, IArchiveStore store, ISearchIndex index, IMessageParser parser, ILog log, CancellationToken ct)
    {
        if (!File.Exists(UnsettledMark(localDataDir)) || store is not IJournalWriter) return;
        try
        {
            var archiveId = await store.GetArchiveIdAsync(ct);
            if (archiveId is null) return;
            using var db = new SecondaryDedup(localDataDir) { ArchiveId = archiveId };
            await new ArchiveDeduplicator(new AppSettings { LocalDataDir = localDataDir }, store, index, parser, () => null, log: log).SettleAsync(db, archiveId, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            log.Warn($"The end of the last deduplication could not be checked ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the journal of every location and shows every email again that has no visible copy there, or lacks a place (<see cref="DedupPlan.Unsettled"/>). Only adds located lines, which
    /// GoBD mode never forbids and which do no harm when two PCs write the same ones. Then this PC is brought in line with the journal.
    /// </summary>
    /// <param name="read">The journal as it was just read, when there is only one location.</param>
    /// <param name="hiddenHere">This run has taken its duplicates out of the index already.</param>
    private async Task SettleAsync(SecondaryDedup db, string? archiveId, CancellationToken ct, DedupPlan? read = null, string? hiddenHere = null)
    {
        var writer = (IJournalWriter)store;
        var journals = await writer.ReadJournalsAsync(ct);
        if (journals.Count == 0) journals = [store.ReadJournalAsync(ct)];
        if (journals.Count > 1) read = null;
        DedupPlan? first = null;                                                          // of the location that is read from
        var wrote = false;
        try
        {
            for (var i = journals.Count - 1; i >= 0; i--)
            {
                if (first is not null) { first.Dispose(); first = null; }
                var plan = read;
                if (plan is null)
                {
                    first = plan = new DedupPlan(_local, "dedup-look.db");
                    try { await LoadAsync(plan, journals[i], ct); }
                    catch (Exception ex) when (i > 0 && ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        _log.Warn($"The journal of one location could not be read ({ex.GetType().Name}): {ex.Message}");
                        continue;
                    }
                }
                var (events, shown) = plan.Unsettled(_clock.GetUtcNow());
                if (events.Count == 0) continue;
                _log.Warn($"Another PC has hidden duplicates at the same time: {shown} email(s) are shown again, {events.Count} place(s) added");
                foreach (var chunk in (await WithMarksOfFilesAsync(events, ct)).Chunk(EventsPerStep)) await writer.CommitEventsAsync(chunk, ct);
                wrote = true;
            }
            if (wrote)
            {
                first?.Dispose();
                first = new DedupPlan(_local, "dedup-look.db");
                await LoadAsync(first, store.ReadJournalAsync(ct), ct);
                hiddenHere = null;
            }
            await AlignAsync(first ?? read!, db, archiveId, hiddenHere, ct);
            File.Delete(UnsettledMark(_local));
        }
        finally { first?.Dispose(); }
    }

    /// <summary>A place that moves to another copy without a note has the marks that are in the file of the hidden one. The addresses in that file move with it in any case.</summary>
    private async Task<List<JournalEvent>> WithMarksOfFilesAsync(List<JournalEvent> events, CancellationToken ct)
    {
        if (parser is not IMessageComparer) return events;
        using var prints = new PrintCache(_local);
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i] is not { Envelope: { } place } moved || DuplicateMark.Parse(moved.Reason) is not { } hidden) continue;
            var to = DeliveryAddresses.Union(place.DeliveredTo, await DeliveredToInFileAsync(prints, hidden.Sha256, place.Format, ct));
            events[i] = moved with { Envelope = place with { DeliveredTo = DeliveryAddresses.Without(to, to is null ? null : await DeliveredToInFileAsync(prints, moved.Sha256, place.Format, ct)) } };
            if (events[i] is not { Marks: null, Envelope: { Format: MessageFormat.Msg } } e || DuplicateMark.Parse(e.Reason) is not { } from) continue;
            if (await MarksInFileAsync(prints, from.Sha256, MessageFormat.Msg, ct) is { } was && (await MarksInFileAsync(prints, e.Sha256, MessageFormat.Msg, ct))?.IsSameAs(was) != true)
                events[i] = e with { Marks = was };
        }
        return events;
    }

    private static async Task LoadAsync(DedupPlan plan, IAsyncEnumerable<JournalEvent> journal, CancellationToken ct)
    {
        plan.Begin();
        await foreach (var ev in journal.WithCancellation(ct)) plan.Add(ev);
        plan.Commit();
    }

    /// <summary>
    /// What the journal says is hidden, but this PC does not know completely: a run was stopped after its tombstones, dedup.db was deleted, or another PC did
    /// it. The journal is the truth.
    /// </summary>
    private async Task AlignAsync(DedupPlan plan, SecondaryDedup db, string? archiveId, string? hiddenHere, CancellationToken ct)
    {
        var hidden = plan.Hidden().Select(h => (h.Sha256, Survivor: FinalSurvivor(plan, h.Survivor), h.RunId)).Where(h => h.Survivor is not null).Select(h => (h.Sha256, Survivor: h.Survivor!, h.RunId)).ToList();
        // A copy that this PC took for hidden and that is shown again must be in the index.
        var shown = db.HiddenHere().Where(plan.IsVisible).ToList();
        db.ReplaceHidden(hidden.Select(h => (h.Sha256, (string?)h.Survivor)));
        foreach (var sha in shown)
        {
            var id = plan.Mail(sha)!.Id;
            if (!await index.ContainsAsync(sha, ct)) { if (!await TryIndexAsync(plan, id, ct)) continue; }
            else foreach (var place in plan.Places(id)) await index.AddLocationAsync(sha, place.Envelope, ct);
            await ShowMarksAsync(sha, plan.Places(id), ct);
        }
        if (hidden.Count == 0) return;
        SourceMap.Repoint(_local, hidden.Select(h => (h.Sha256, h.Survivor)).ToList(), archiveId, ct);
        foreach (var (sha, survivor, run) in hidden)
        {
            ct.ThrowIfCancellationRequested();
            if (run is not null && run == hiddenHere || !await index.ContainsAsync(sha, ct)) continue;
            // Only when the other copy is found with all its places. One that cannot be read leaves the hidden one in the index: better twice than not at all.
            var keep = plan.Mail(survivor)!;
            if (!await index.ContainsAsync(survivor, ct) && !await TryIndexAsync(plan, keep.Id, ct)) continue;
            foreach (var place in plan.Places(keep.Id)) await index.AddLocationAsync(survivor, place.Envelope, ct);
            await ShowMarksAsync(survivor, plan.Places(keep.Id), ct);
            await index.RemoveAsync(sha, ct);
        }
    }

    private static string? FinalSurvivor(DedupPlan plan, string sha)
    {
        for (var seen = new HashSet<string>(StringComparer.Ordinal); seen.Add(sha);)
        {
            if (plan.IsVisible(sha)) return sha;
            if (plan.Mail(sha)?.Survivor is not { } next) return null;
            sha = next;
        }
        return null;
    }

    /// <summary>False: the content cannot be read from the archive.</summary>
    private async Task<bool> TryIndexAsync(DedupPlan plan, long mail, CancellationToken ct)
    {
        try { await IndexAsync(plan, mail, ct); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Not readable, so not in the index: {plan.Mail(mail).Sha256} ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    /// <summary>Puts a message into the index as the journal knows it: the oldest place first, like a rebuild.</summary>
    private async Task IndexAsync(DedupPlan plan, long mail, CancellationToken ct)
    {
        var m = plan.Mail(mail);
        var places = plan.Places(mail);
        if (places.Count == 0) return;
        var doc = await IndexDocuments.BuildAsync(store, parser, m.Sha256, places[0].Envelope, m.PackId, _log, null, ct);
        await index.AddAsync([doc], ct);
        foreach (var p in places.Skip(1)) await index.AddLocationAsync(m.Sha256, p.Envelope, ct);
        await ShowMarksAsync(m.Sha256, places, ct);
    }

    // ------------------------------------------------------------------ undo

    private async Task<DedupResult> ShowAgainAsync(DedupPlan plan, string runId, Reporter reporter, CancellationToken ct)
    {
        var writer = (IJournalWriter)store;
        await store.FlushAsync(ct);
        await ReadJournalAsync(plan, reporter, ct);
        var hidden = plan.HiddenBy(runId);
        var marked = plan.MarkedBy(runId);
        if (hidden.Count == 0 && marked.Count == 0) return new DedupResult(DedupOutcome.Refused, null, Loc.Format("Dedup.UnknownRun", runId));
        if (!AuditStart("undo", runId, hidden.Count)) return new DedupResult(DedupOutcome.Refused, null, Loc.Get("Dedup.NoAudit"));

        var archiveId = await store.GetArchiveIdAsync(ct);
        using var db = new SecondaryDedup(_local) { ArchiveId = archiveId };
        _damaged.Add(() => db.DamagedCopy);
        long shown = 0, notConfirmed = 0, done = 0, damaged = 0;
        var report = new DedupReport(runId, plan.VisibleCount, 0, 0, 0, 0, []);
        reporter.Report = report;
        reporter.Tell("undo", 0, hidden.Count, 0, now: true);

        // First every hidden message is shown again where it was. The other copy keeps the places meanwhile: seen twice, never not at all.
        foreach (var chunk in hidden.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var mails = chunk.Select(plan.Mail).ToList();
            var intact = await store.VerifyDurableOnShareAsync(mails.Select(m => m.Sha256).ToList(), ct);
            notConfirmed += mails.RemoveAll(m => !intact.Contains(m.Sha256));
            var now = _clock.GetUtcNow();
            // What was read in one of these places since then was noted for the other copy: it belongs to this one again.
            var places = mails.ToDictionary(m => m.Id, m =>
            {
                var since = m.Survivor is { } s && FinalSurvivor(plan, s) is { } shown ? plan.Places(plan.Mail(shown)!.Id).Where(p => p.Mark is not null && p.Noted is not null).ToDictionary(p => p.Key, p => p.Noted) : [];
                var to = m.Survivor is { } k && FinalSurvivor(plan, k) is { } other ? plan.Places(plan.Mail(other)!.Id).Where(p => p.Mark is not null).ToDictionary(p => p.Key, p => p.Addresses.Where(a => a.From is null).ToList()) : [];
                return plan.Places(m.Id, beforeHidden: true).Select(p => since.TryGetValue(p.Key, out var later) ? p with { Noted = later, Got = null, GotFrom = null } : p)
                    .Select(p => to.TryGetValue(p.Key, out var further) && further.Count > 0 ? p.With(p.Addresses.Concat(further)) : p).ToList();
            });
            await writer.CommitEventsAsync(mails.SelectMany(m => places[m.Id].SelectMany(p => p.ToEvents(m.Sha256, now, new DuplicateMark(runId, m.Sha256).ToUndoString()))).ToList(), ct);
            At("shown");
            plan.Begin();
            foreach (var m in mails) { plan.Reveal(m.Id); plan.KeepOnly(m.Id, places[m.Id]); }
            plan.Commit();
            foreach (var m in mails) await IndexAsync(plan, m.Id, CancellationToken.None);
            At("indexedAgain");
            shown += mails.Count;
            done += chunk.Length;
            reporter.Report = report = report with { Hidden = shown, NotConfirmed = notConfirmed };
            reporter.Tell("undo", done, hidden.Count, shown);
        }

        // Then the copies that stayed give back the places they got. Also for a run whose undoing was stopped before.
        var kept = 0;
        foreach (var chunk in marked.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var events = new List<JournalEvent>();
            var items = new List<(string, string, string, string)>();
            var back = new List<string>();
            var changed = new List<(long Id, IReadOnlyList<PlanPlace> All, IReadOnlyList<PlanPlace> Stay)>();
            foreach (var id in chunk)
            {
                var mail = plan.Mail(id);
                var all = plan.Places(id);
                var returned = all.Where(p => p.Mark?.RunId == runId && plan.IsVisible(p.Mark.Sha256)).ToList();
                bool IsTakenBack(PlanPlace p) => p.GotFrom is { } from && from.RunId == runId && plan.IsVisible(from.Sha256);
                bool IsMovedBack(PlanAddress a) => a.From is { } from && from.RunId == runId && plan.IsVisible(from.Sha256);
                foreach (var sha in returned.Select(p => p.Mark!.Sha256).Concat(all.Where(IsTakenBack).Select(p => p.GotFrom!.Sha256)).Concat(all.SelectMany(p => p.Addresses).Where(IsMovedBack).Select(a => a.From!.Sha256)).Distinct())
                {
                    back.Add(sha);
                    items.AddRange(plan.Places(plan.Mail(sha)!.Id).Select(p => (p.Envelope.FolderPath, p.Envelope.SourceItemId, mail.Sha256, sha)));
                }
                // A place that another duplicate of this message needs, which is still hidden, stays.
                var needed = plan.HiddenUnder(mail.Sha256).SelectMany(h => plan.Places(h, beforeHidden: true)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
                var stay = all.Except(returned.Where(p => !needed.Contains(p.Key))).ToList();
                var before = stay.Count;
                // Marks that came from a copy that is shown again itself.
                stay = stay.Select(p => IsTakenBack(p) && !needed.Contains(p.Key) ? p with { Got = null, GotFrom = null } : p)
                    .Select(p => p.Addresses.Any(IsMovedBack) ? p.With(p.Addresses.Where(a => !IsMovedBack(a))) : p).ToList();
                if (before == 0 || before == all.Count && stay.SequenceEqual(all)) continue;
                var at = _clock.GetUtcNow();
                events.Add(new JournalEvent { Type = JournalEventType.Tombstoned, Timestamp = at, Sha256 = mail.Sha256, Reason = new DuplicateMark(runId, mail.Sha256).ToUndoString() });
                events.AddRange(stay.SelectMany(p => p.ToEvents(mail.Sha256, at.AddTicks(1), p.Mark?.ToString())));
                changed.Add((id, all, stay));
                plan.Begin();
                plan.KeepOnly(id, stay);
                plan.Commit();
            }
            db.SetHidden(back.Select(s => (s, (string?)null)));
            SourceMap.RepointItems(_local, items, archiveId, CancellationToken.None);
            At("forgotten");
            // The index first: stopped before the journal, the marks are still there and this part is done again.
            foreach (var sha in back)
                if (!await index.ContainsAsync(sha, CancellationToken.None)) await IndexAsync(plan, plan.Mail(sha)!.Id, CancellationToken.None);
            var taken = new List<(string Sha256, PlanPlace Place)>();
            foreach (var (id, all, stay) in changed)
            {
                var sha = plan.Mail(id).Sha256;
                taken.AddRange(all.Except(stay).Select(p => (sha, p)));                          // also those that only lose their marks
                // A copy that is damaged by now can only be shown with what the journal says about it. The email itself is shown again already.
                IndexDocument document;
                try { document = await IndexDocuments.BuildAsync(store, parser, sha, stay[0].Envelope, plan.Mail(id).PackId, _log, null, CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _log.Warn($"The copy that stayed is not readable: {sha} ({ex.GetType().Name}: {ex.Message})");
                    damaged++;
                    document = IndexDocuments.HeaderOnly(sha, stay[0].Envelope, plan.Mail(id).PackId);
                }
                await index.RemoveAsync(sha, CancellationToken.None);
                await index.AddAsync([document], CancellationToken.None);
                foreach (var p in stay.Skip(1)) await index.AddLocationAsync(sha, p.Envelope, CancellationToken.None);
                await ShowMarksAsync(sha, stay, CancellationToken.None);
            }
            At("trimmed");
            try { await writer.CommitEventsAsync(events, CancellationToken.None); }
            catch (ArchiveLockedException)
            {
                // GoBD mode was turned on since: no tombstone, so these messages stay in both places.
                foreach (var (sha, place) in taken)
                {
                    await index.AddLocationAsync(sha, place.Envelope, CancellationToken.None);
                    await ShowMarksAsync(sha, [place], CancellationToken.None);
                }
                kept += changed.Count;
                continue;
            }
            At("returned");
        }
        reporter.Tell("undo", hidden.Count, hidden.Count, shown, now: true);
        var message = string.Join(" ", new[]
        {
            notConfirmed > 0 ? Loc.Plural("Dedup.UndoNotConfirmed", notConfirmed) : null, damaged > 0 ? Loc.Plural("Dedup.UndoDamaged", damaged) : null, kept > 0 ? Loc.Plural("Dedup.UndoKept", kept) : null,
        }.OfType<string>()) is { Length: > 0 } said ? said : null;
        return new DedupResult(notConfirmed + damaged > 0 ? DedupOutcome.CompletedWithErrors : DedupOutcome.Completed, report, message);
    }

    // ------------------------------------------------------------------ report file

    /// <summary>One line per duplicate, difference and unclear case. It holds subjects and senders, so it is only written when asked for.</summary>
    private sealed class ReportFile : IDisposable
    {
        private readonly StreamWriter _out;
        private readonly DedupPlan _plan;

        public ReportFile(string path, DedupPlan plan)
        {
            _plan = plan;
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            _out = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _out.WriteLine("result;reason;date;from;subject;size;places;sha256;otherPlaces;otherSha256");
        }

        public void Add(string result, string reason, PlanMail mail, PlanMail? other) =>
            _out.WriteLine(string.Join(';', new[]
            {
                result, reason, mail.Date?.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? "", mail.From, mail.Subject,
                mail.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), Places(mail), mail.Sha256, other is null ? "" : Places(other), other?.Sha256 ?? "",
            }.Select(Cell)));

        private string Places(PlanMail mail) => string.Join(" | ", _plan.Places(mail.Id).Select(p => p.Envelope.AccountId + "/" + p.Envelope.FolderPath));

        /// <summary>Quoted; a text that a spreadsheet would run as a formula gets an apostrophe in front.</summary>
        private static string Cell(string text)
        {
            if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') text = "'" + text;
            return "\"" + text.Replace("\"", "\"\"").ReplaceLineEndings(" ") + "\"";
        }

        public void Dispose() => _out.Dispose();
    }
}
