using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine;

public sealed record RunRequest
{
    public string? AccountId { get; init; }
    public bool Scheduled { get; init; }
    public bool DryRunDelete { get; init; }
}

public enum CoordinatorOutcome { Completed, CompletedWithErrors, Skipped, AlreadyRunning, ShareUnreachable, Cancelled, Failed }

public sealed record CoordinatorResult(CoordinatorOutcome Outcome, RunReport? Report, string? Message = null);

/// <summary>
/// One full agent run: skip rule for scheduled runs, single-instance lock, share check, archive run,
/// status.json updates and run history.
/// </summary>
public sealed class RunCoordinator
{
    private const int MaxStatusErrors = 50;
    private readonly AppSettings _settings;
    private readonly ArchiveRunner _runner;
    private readonly RunStatusStore _status;
    private readonly RunHistory _history;
    private readonly Func<bool> _shareReachable;
    private readonly Func<IDisposable?> _acquireLock;
    private readonly TimeProvider _clock;
    private readonly ILog _log;
    private readonly IReplicaStore? _verifyView;
    private readonly IImportYield? _importYield;
    private readonly TimeSpan _yieldWait, _yieldLimit, _yieldRefresh;

    /// <summary>
    /// How long an archive run waits for a running import to step aside before it gives up with "already running". While the import reports that it
    /// is still saving (<see cref="IImportYield.ImportSaving"/>), the time starts again, up to <see cref="DefaultYieldLimit"/>.
    /// </summary>
    public static readonly TimeSpan DefaultYieldWait = TimeSpan.FromMinutes(2);
    /// <summary>The end of all waiting: an upload that takes longer hangs (512 MB written and read back at 0.5 MB/s take about 35 minutes).</summary>
    public static readonly TimeSpan DefaultYieldLimit = TimeSpan.FromMinutes(60);
    /// <summary>A request is void after 10 minutes, so it is renewed while waiting.</summary>
    private static readonly TimeSpan DefaultYieldRefresh = TimeSpan.FromMinutes(1);

    /// <param name="verifyView">Storage locations for the archive check that follows a scheduled run (W4 P3); null = no check.</param>
    /// <param name="importYield">U6: the import queue. An archive run that finds the lock held by an import asks it to step aside (see <see cref="IImportYield"/>).</param>
    public RunCoordinator(AppSettings settings, ArchiveRunner runner, RunStatusStore status, RunHistory history,
        Func<bool> shareReachable, Func<IDisposable?> acquireLock, TimeProvider? clock = null, ILog? log = null, IReplicaStore? verifyView = null,
        IImportYield? importYield = null, TimeSpan? yieldWait = null, TimeSpan? yieldLimit = null, TimeSpan? yieldRefresh = null)
    {
        _yieldLimit = yieldLimit ?? DefaultYieldLimit;
        _yieldRefresh = yieldRefresh ?? DefaultYieldRefresh;
        _importYield = importYield;
        _yieldWait = yieldWait ?? DefaultYieldWait;
        _verifyView = verifyView;
        _settings = settings;
        _runner = runner;
        _status = status;
        _history = history;
        _shareReachable = shareReachable;
        _acquireLock = acquireLock;
        _clock = clock ?? TimeProvider.System;
        _log = log ?? NullLog.Instance;
    }

    public async Task<CoordinatorResult> RunAsync(RunRequest request, CancellationToken ct, IProgress<RunProgress>? extraProgress = null)
    {
        var previous = _status.Read();
        var minGap = _settings.Schedule.EffectiveMinGap;
        if (request.Scheduled && previous?.LastSuccessAt is { } last && _clock.GetUtcNow() - last < minGap)
        {
            var msg = Loc.Format("Run.SkippedTooSoon", last.ToLocalTime(), Formatting.Gap(minGap));
            _log.Info("Scheduled run skipped: " + msg);
            return new CoordinatorResult(CoordinatorOutcome.Skipped, null, msg);
        }

        var asked = _clock.GetUtcNow();
        var (gate, importInTheWay) = await AcquireAsync(ct);
        using var releaseGate = gate;
        if (gate is null)
        {
            if (request.Scheduled) await RecordNotStartedAsync(asked, importInTheWay, ct.IsCancellationRequested);
            return new CoordinatorResult(CoordinatorOutcome.AlreadyRunning, null, Loc.Get("Run.AlreadyRunning"));
        }

        using var audit = new AuditWatch(this);
        var started = _clock.GetUtcNow();
        var baseStatus = new RunStatus
        {
            StartedAt = started,
            LastSuccessAt = previous?.LastSuccessAt,
            LastDeletePassAt = previous?.LastDeletePassAt,
            NextRunAt = SchedulerService.ComputeNextRun(_clock, _settings.Schedule),
        };

        // One-time PST imports are taken by manual runs only; scheduled runs leave them out.
        var accounts = _settings.Accounts
            .Where(a => a.Enabled && (request.AccountId is null || a.Id == request.AccountId) && !(request.Scheduled && a.OneTimeImport)).ToList();

        // Hourly runs archive every time, but deleting from the sources after the retention happens at most once a day.
        // Manual runs and dry runs are not held back.
        var deleteHeldBack = request.Scheduled && _settings.Schedule.DeleteAtMostOncePerDay
                             && previous?.LastDeletePassAt is { } lastDelete && started - lastDelete < TimeSpan.FromHours(24);
        var deletesPossible = !deleteHeldBack && !request.DryRunDelete
                              && accounts.Any(a => a.Retention.DeleteFromSourceAfterArchive && !a.OneTimeImport);
        if (deleteHeldBack) _log.Info("Deleting from the source skipped: at most once a day.");
        // W4 P3: after a failed archive check nothing is deleted from the sources until a check passes (same way as for missing copies).
        var verifyBlock = request.DryRunDelete ? null : VerificationGate.DeleteBlockedReason(_settings);
        var deleteBlockedByCheck = verifyBlock is not null && accounts.Any(a => a.Retention.DeleteFromSourceAfterArchive && !a.OneTimeImport);
        if (verifyBlock is not null) _log.Warn(verifyBlock);
        if (verifyBlock is not null) deletesPossible = false;
        if (request.AccountId is not null && accounts.Count == 0)
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.Failed, null,
                [Loc.Format("Run.AccountNotFound", request.AccountId)], shareReachable: null);

        var reachable = _shareReachable();
        if (!reachable)
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.ShareUnreachable, null,
                [NoStorageReachableText(_settings)], shareReachable: false);

        var running = baseStatus with { State = RunState.Running, ShareReachable = true };
        _status.Write(running);
        var progress = new StatusProgress(this, running, extraProgress);

        RunReport report;
        try
        {
            report = await _runner.RunAsync(accounts, request.DryRunDelete, progress, ct, allowDelete: !deleteHeldBack && verifyBlock is null,
                requiredLocations: _settings.RequiredStorages().Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Run failed", ex);
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.Failed, null,
                [ex.Message], shareReachable: true);
        }

        // W4 P3: the archive check that follows a scheduled run (sample or full as the planner says). Same lock, so never together with an archive run.
        var extra = new List<string>();
        // A completed import does not run again by itself, so the user is told which file to import once more.
        foreach (var import in report.OpenImports)
            extra.Add(RunNotice.Make(Loc.Plural("Run.ImportRecheck", import.Emails, _settings.Imports.FirstOrDefault(i => SourceMap.FileNameOf(i.Id) == import.Account)?.DisplayName
                                                                                   ?? _settings.Accounts.FirstOrDefault(a => SourceMap.FileNameOf(a.Id) == import.Account)?.DisplayName ?? import.Account)));
        if (deleteBlockedByCheck) extra.Add(RunNotice.Make(verifyBlock!));
        if (!report.Cancelled && !ct.IsCancellationRequested && request.Scheduled && !request.DryRunDelete && request.AccountId is null && _verifyView is not null)
            extra.AddRange(await RunVerificationAsync(running, ct));
        if (extra.Count > 0)
            report = report with { Summary = report.Summary with { Errors = [.. report.Summary.Errors, .. extra] } };

        var (state, outcome) =
            report.Cancelled ? (RunState.Cancelled, CoordinatorOutcome.Cancelled)
            : RunNotice.HasFailures(report.Summary.Errors) ? (RunState.Failed, CoordinatorOutcome.CompletedWithErrors)
            : (RunState.Succeeded, CoordinatorOutcome.Completed);
        // The "once a day" clock only starts when the delete pass ran and completed without delete errors: after a failed pass
        // the next run tries again instead of waiting 24 hours.
        return await FinishAsync(
            deletesPossible && !report.Cancelled && report.DeletePassCompleted ? baseStatus with { LastDeletePassAt = started } : baseStatus,
            request, started, state, outcome, report, report.Summary.Errors, shareReachable: true);
    }

    /// <summary>
    /// The run lock for an archive run. When an import from the queue holds it, the import is asked to step aside (it stops where it is and
    /// continues after this run), and the lock is taken as soon as it is free. Archive runs therefore never wait for a whole PST file,
    /// and an archive run and an import never run together. Without a running import worker it is a plain try-once.
    /// </summary>
    private async Task<(IDisposable? Gate, bool ImportInTheWay)> AcquireAsync(CancellationToken ct)
    {
        var gate = _acquireLock();
        if (gate is not null || _importYield is not { WorkerActive: true } yield) return (gate, false);
        try
        {
            var started = DateTime.UtcNow;
            var (deadline, renewAt) = (started + _yieldWait, started);
            var warned = false;
            // A request file that is locked right now (virus scanner, backup) is tried again with the next look at the lock.
            void Ask()
            {
                try { yield.RequestYield(); renewAt = DateTime.UtcNow + _yieldRefresh; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!warned) _log.Warn($"The request to the import could not be written yet: {ex.Message}");
                    warned = true;
                }
            }
            Ask();
            while (gate is null && DateTime.UtcNow < deadline && DateTime.UtcNow - started < _yieldLimit && !ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(200), ct); } catch (OperationCanceledException) { break; }
                gate = _acquireLock();
                if (gate is not null) break;
                // Slow storage: the import has stopped and is still writing what it has. That is no reason to skip a scheduled run.
                if (yield.ImportSaving) deadline = DateTime.UtcNow + _yieldWait;
                if (DateTime.UtcNow >= renewAt) Ask();
            }
            return (gate, true);
        }
        finally { yield.ClearYield(); }   // the lock is ours (or we gave up): the import may go on, it waits for the lock
    }

    /// <summary>
    /// A scheduled run that never got the lock must not vanish without a trace: it goes into the run history. status.json belongs to the run
    /// that holds the lock and is not touched.
    /// </summary>
    private async Task RecordNotStartedAsync(DateTimeOffset asked, bool importInTheWay, bool cancelled)
    {
        var text = Loc.Get(importInTheWay ? "Run.NotStartedImport" : "Run.NotStartedOther");
        _log.Warn(text);
        try
        {
            await _history.AppendAsync(new RunHistoryEntry(asked, _clock.GetUtcNow(), cancelled ? RunState.Cancelled : RunState.Failed, 0, 0, 0, 0, [text], Scheduled: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warn($"Run history not written: {ex.Message}"); }
    }

    /// <summary>Runs the due archive check. Returns error lines (failed check) or notices (could not run); never throws.</summary>
    private async Task<IReadOnlyList<string>> RunVerificationAsync(RunStatus running, CancellationToken ct)
    {
        try
        {
            var result = await new ScheduledVerification(_settings, _verifyView!, _clock, _log)
                .RunAsync(new InlineProgress<string>(name => _status.Write(running with { Phase = "Verify", CurrentAccountId = name })), ct);
            var lines = new List<string>(result.NotSaved);
            foreach (var t in result.Targets)
            {
                if (!t.Reachable) continue;
                if (t.Problems.Count > 0)
                    lines.Add(Loc.Plural("Verify.Failed", t.Problems.Count, t.TargetName, t.Problems[0]));
                else if (!t.Completed)
                    lines.Add(RunNotice.Make(Loc.Format("Verify.Partial", t.TargetName, t.PacksChecked, t.PacksPlanned)));
                _log.Info($"Archive check '{t.TargetName}': {t.Kind}, {t.PacksChecked}/{t.PacksPlanned} packs, {t.BytesRead / 1048576.0:0.0} MB at {t.MegabytesPerSecond:0.0} MB/s, {(t.Problems.Count == 0 ? "ok" : t.Problems.Count + " problems")}");
            }
            return lines;
        }
        catch (OperationCanceledException)
        {
            return [RunNotice.Make(Loc.Get("Verify.Interrupted"))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever went wrong inside the check (a damaged state file, a bad pack, a parser error) must not turn an archive run that worked into a crash.
            _log.Error("Archive check failed to run", ex);
            return [RunNotice.Make(Loc.Format("Verify.CouldNotRun", ex.Message))];
        }
    }

    private static class Formatting
    {
        public static string Gap(TimeSpan gap) => gap.TotalHours >= 1 && gap.TotalMinutes % 60 == 0 ? $"{gap.TotalHours:0} h" : $"{gap.TotalMinutes:0} min";
    }

    /// <summary>
    /// One-off account run (PST import): same lock, share check, status.json and history as <see cref="RunAsync"/>, but
    /// with the given runner options (own cursor key, no retention) and without moving LastSuccessAt, so an import
    /// never suppresses the next scheduled run.
    /// </summary>
    public async Task<CoordinatorResult> RunImportAsync(AccountSettings account, AccountRunOptions options,
        CancellationToken ct, IProgress<RunProgress>? extraProgress = null)
    {
        using var gate = _acquireLock();
        if (gate is null)
            return new CoordinatorResult(CoordinatorOutcome.AlreadyRunning, null, Loc.Get("Run.AlreadyRunning"));

        using var audit = new AuditWatch(this);
        var previous = _status.Read();
        var started = _clock.GetUtcNow();
        var request = new RunRequest();
        var baseStatus = new RunStatus
        {
            StartedAt = started,
            LastSuccessAt = previous?.LastSuccessAt,
            NextRunAt = previous?.NextRunAt ?? SchedulerService.ComputeNextRun(_clock, _settings.Schedule),
        };

        if (!_shareReachable())
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.ShareUnreachable, null,
                [NoStorageReachableText(_settings)], shareReachable: false, kind: ImportKind, updateLastSuccess: false);

        var running = baseStatus with { State = RunState.Running, ShareReachable = true };
        _status.Write(running);

        AccountRunResult result;
        try
        {
            result = await _runner.RunAccountAsync(account, options with { ContinuesAfterCancel = true }, new StatusProgress(this, running, extraProgress), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Import failed", ex);
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.Failed, null,
                [ex.Message], shareReachable: true, kind: ImportKind, updateLastSuccess: false);
        }

        var errors = result.Errors.Select(e => $"{result.AccountId}: {e}").ToList();
        var summary = new RunSummary(started, _clock.GetUtcNow(), result.Added, result.Duplicates, result.Deleted, errors, result.WouldDelete);
        var report = new RunReport(summary, result.WouldDelete, result.Cancelled, [result]);
        var (state, outcome) =
            result.Cancelled ? (RunState.Cancelled, CoordinatorOutcome.Cancelled)
            : RunNotice.HasFailures(errors) ? (RunState.Failed, CoordinatorOutcome.CompletedWithErrors)
            : (RunState.Succeeded, CoordinatorOutcome.Completed);
        return await FinishAsync(baseStatus, request, started, state, outcome, report, errors, shareReachable: true,
            kind: ImportKind, updateLastSuccess: false);
    }

    private const string ImportKind = "import-pst";

    /// <summary>A run needs at least one reachable storage target; a missing optional or required one only delays its copy.</summary>
    public static string NoStorageReachableText(AppSettings settings)
    {
        var paths = settings.ActiveStorages().Where(t => t.IsPackTarget).Select(t => t.Path).ToList();   // IMAP targets only mirror (A3)
        return paths.Count == 0
            ? Loc.Get("Run.NoStorageActive")
            : Loc.Format("Run.NoStorageReachable", string.Join(", ", paths));
    }

    private async Task<CoordinatorResult> FinishAsync(RunStatus baseStatus, RunRequest request, DateTimeOffset started,
        RunState state, CoordinatorOutcome outcome, RunReport? report, IReadOnlyList<string> errors, bool? shareReachable,
        string kind = "run", bool updateLastSuccess = true)
    {
        var finished = _clock.GetUtcNow();
        // First, so that an entry that could not be written is part of what the run reports.
        RecordAudit(request, kind, state, started, finished, report, errors.Count);
        if (TakeAuditFailures().Select(f => RunNotice.Make(f.Text)).ToList() is { Count: > 0 } gaps)
        {
            errors = [.. errors, .. gaps];
            if (report is not null) report = report with { Summary = report.Summary with { Errors = [.. report.Summary.Errors, .. gaps] } };
        }
        _status.Write(baseStatus with
        {
            State = state,
            FinishedAt = finished,
            LastSuccessAt = updateLastSuccess && state == RunState.Succeeded ? finished : baseStatus.LastSuccessAt,
            ShareReachable = shareReachable,
            Added = report?.Summary.Added ?? 0,
            Duplicates = report?.Summary.Duplicates ?? 0,
            Deleted = report?.Summary.Deleted ?? 0,
            Errors = errors.Take(MaxStatusErrors).ToList(),
        });
        await _history.AppendAsync(new RunHistoryEntry(started, finished, state,
            report?.Summary.Added ?? 0, report?.Summary.Duplicates ?? 0, report?.Summary.Deleted ?? 0,
            report?.WouldDelete ?? 0, errors.Take(MaxStatusErrors).ToList(), request.Scheduled, kind));
        _log.Info($"Run finished: {state}, new {report?.Summary.Added ?? 0}, duplicates {report?.Summary.Duplicates ?? 0}, " +
                  $"deleted {report?.Summary.Deleted ?? 0}, errors {errors.Count}");
        foreach (var e in errors.Take(MaxStatusErrors)) _log.Warn("Error: " + e);
        return new CoordinatorResult(outcome, report, errors.FirstOrDefault());
    }

    private readonly List<Gobd.AuditFailure> _auditFailures = [];

    private IReadOnlyList<Gobd.AuditFailure> TakeAuditFailures()
    {
        lock (_auditFailures)
        {
            var taken = _auditFailures.ToList();
            _auditFailures.Clear();
            return taken;
        }
    }

    /// <summary>Collects the audit entries of this run that could not be written, wherever they come from (the run itself, the chain anchor, the check).</summary>
    private sealed class AuditWatch : IDisposable
    {
        private readonly RunCoordinator _owner;
        private readonly HashSet<string> _locations;

        public AuditWatch(RunCoordinator owner)
        {
            _owner = owner;
            _locations = owner._settings.ActiveStorages().Where(t => t.IsPackTarget).Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Gobd.AuditLog.Failed += OnFailed;
        }

        private void OnFailed(Gobd.AuditFailure f)
        {
            if (!_locations.Contains(f.LocationPath)) return;
            lock (_owner._auditFailures) _owner._auditFailures.Add(f);
        }

        public void Dispose() => Gobd.AuditLog.Failed -= OnFailed;
    }

    /// <summary>GoBD mode: the run and the deletion from the source go into the audit log of every location (no-op while GoBD mode is off; never fails the run).</summary>
    private void RecordAudit(RunRequest request, string kind, RunState state, DateTimeOffset started, DateTimeOffset finished, RunReport? report, int errors)
    {
        if (!_settings.GobdMode.Enabled) return;
        try
        {
            Gobd.GobdService.RecordRun(_settings, new
            {
                kind, state = state.ToString(), started, finished, scheduled = request.Scheduled,
                added = report?.Summary.Added ?? 0, duplicates = report?.Summary.Duplicates ?? 0, deleted = report?.Summary.Deleted ?? 0, errors,
            });
            if ((report?.Summary.Deleted ?? 0) > 0)
                Gobd.GobdService.Record(_settings, Gobd.AuditEvents.DeleteFromSource, new { deleted = report!.Summary.Deleted, started });
        }
        catch (Exception ex) { _log.Warn("Audit log entry failed: " + ex.Message); }
    }

    /// <summary>Updates status.json at most once per second while running.</summary>
    private sealed class StatusProgress(RunCoordinator owner, RunStatus initial, IProgress<RunProgress>? extra) : IProgress<RunProgress>
    {
        private RunStatus _current = initial;
        private DateTimeOffset _lastWrite = owner._clock.GetUtcNow();

        public void Report(RunProgress value)
        {
            extra?.Report(value);
            _current = _current with
            {
                CurrentAccountId = value.AccountId,
                Phase = value.Phase,
                Processed = value.Processed,
                Total = value.Total,
                CurrentItem = value.CurrentItem,
            };
            var now = owner._clock.GetUtcNow();
            if (now - _lastWrite < TimeSpan.FromSeconds(1)) return;
            _lastWrite = now;
            owner._status.Write(_current);
        }
    }
}
