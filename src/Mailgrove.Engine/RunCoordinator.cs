using Mailgrove.Localization;
using Mailgrove.Contracts;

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

    public RunCoordinator(AppSettings settings, ArchiveRunner runner, RunStatusStore status, RunHistory history,
        Func<bool> shareReachable, Func<IDisposable?> acquireLock, TimeProvider? clock = null, ILog? log = null)
    {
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

        using var gate = _acquireLock();
        if (gate is null)
            return new CoordinatorResult(CoordinatorOutcome.AlreadyRunning, null, Loc.Get("Run.AlreadyRunning"));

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
            report = await _runner.RunAsync(accounts, request.DryRunDelete, progress, ct, allowDelete: !deleteHeldBack,
                requiredLocations: _settings.RequiredStorages().Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Run failed", ex);
            return await FinishAsync(baseStatus, request, started, RunState.Failed, CoordinatorOutcome.Failed, null,
                [ex.Message], shareReachable: true);
        }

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
            result = await _runner.RunAccountAsync(account, options, new StatusProgress(this, running, extraProgress), ct);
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
