using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine;

public sealed record SyncRequest
{
    /// <summary>Only fill this target (null = all that lack something).</summary>
    public string? TargetId { get; init; }
    /// <summary>Only copy from this target (null = the first one that has the pack).</summary>
    public string? SourceId { get; init; }
    /// <summary>Only report what is missing; no lock-free side effects: nothing is written to a target, status or history.</summary>
    public bool DryRun { get; init; }
    public IReadOnlyList<TimeSpan>? RetryDelays { get; init; }
    /// <summary>Pause after each pack (test aid).</summary>
    public TimeSpan PackDelay { get; init; }
}

public sealed record SyncCoordinatorResult(CoordinatorOutcome Outcome, SyncReport? Report, string? Message = null);

/// <summary>
/// "Refill" as an own run: the same run lock as an archive run and an index rebuild (they exclude each other), status.json
/// while it runs, <c>sync-progress.json</c> for the progress bar, and an entry of kind "sync" in runs.jsonl at the end. It does not
/// move the "last success" of the archive run. A dry run only reads: no status, no history, no progress file.
/// </summary>
public sealed class SyncCoordinator
{
    private const int MaxStatusErrors = 50;
    private readonly AppSettings _settings;
    private readonly IReplicaStore _store;
    private readonly RunStatusStore _status;
    private readonly RunHistory _history;
    private readonly Func<IDisposable?> _acquireLock;
    private readonly TimeProvider _clock;
    private readonly ILog _log;

    public SyncCoordinator(AppSettings settings, IReplicaStore store, RunStatusStore status, RunHistory history,
        Func<IDisposable?> acquireLock, TimeProvider? clock = null, ILog? log = null)
    {
        _settings = settings;
        _store = store;
        _status = status;
        _history = history;
        _acquireLock = acquireLock;
        _clock = clock ?? TimeProvider.System;
        _log = log ?? NullLog.Instance;
    }

    public async Task<SyncCoordinatorResult> RunAsync(SyncRequest request, CancellationToken ct, IProgress<SyncProgress>? extraProgress = null)
    {
        using var gate = _acquireLock();
        if (gate is null)
            return new SyncCoordinatorResult(CoordinatorOutcome.AlreadyRunning, null,
                Loc.Get("Run.AlreadyRunningAny"));

        var options = new SyncOptions
        {
            TargetId = request.TargetId, SourceId = request.SourceId, DryRun = request.DryRun, PackDelay = request.PackDelay,
        };
        if (request.RetryDelays is { } delays) options = options with { RetryDelays = delays };

        if (request.DryRun)
        {
            var plan = await _store.SyncAsync(options, null, ct).ConfigureAwait(false);
            return Result(plan, errors: ErrorsOf(plan));
        }

        var started = _clock.GetUtcNow();
        var previous = _status.Read();
        var baseStatus = new RunStatus
        {
            StartedAt = started,
            LastSuccessAt = previous?.LastSuccessAt,
            NextRunAt = previous?.NextRunAt,
            ShareReachable = true,
            CurrentAccountId = request.TargetId,
            Phase = "sync",
        };
        _status.Write(baseStatus with { State = RunState.Running });
        var sink = new ProgressSink(this, baseStatus, started, request.TargetId, extraProgress);

        SyncReport report;
        try
        {
            report = await _store.SyncAsync(options, sink, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Sync failed", ex);
            return await FinishAsync(baseStatus, request, started, sink, RunState.Failed, CoordinatorOutcome.Failed, null, [ex.Message]);
        }
        catch (OperationCanceledException)
        {
            return await FinishAsync(baseStatus, request, started, sink, RunState.Cancelled, CoordinatorOutcome.Cancelled, null, []);
        }

        var errors = ErrorsOf(report);
        var (state, outcome) =
            report.Cancelled ? (RunState.Cancelled, CoordinatorOutcome.Cancelled)
            : report.Targets.Count > 0 && report.Targets.All(t => t.Unreachable) ? (RunState.Failed, CoordinatorOutcome.ShareUnreachable)
            : errors.Count > 0 ? (RunState.Failed, CoordinatorOutcome.CompletedWithErrors)
            : (RunState.Succeeded, CoordinatorOutcome.Completed);
        return await FinishAsync(baseStatus, request, started, sink, state, outcome, report, errors);
    }

    private static SyncCoordinatorResult Result(SyncReport report, IReadOnlyList<string> errors)
    {
        var outcome =
            report.Targets.Count > 0 && report.Targets.All(t => t.Unreachable) ? CoordinatorOutcome.ShareUnreachable
            : errors.Count > 0 ? CoordinatorOutcome.CompletedWithErrors
            : CoordinatorOutcome.Completed;
        return new SyncCoordinatorResult(outcome, report, errors.FirstOrDefault());
    }

    private static List<string> ErrorsOf(SyncReport report)
    {
        var errors = new List<string>();
        foreach (var t in report.Targets)
        {
            if (t.Error is not null) errors.Add($"{t.Target.DisplayName}: {t.Error}");
            foreach (var f in t.Failed) errors.Add($"{t.Target.DisplayName}: Pack fehlt weiterhin: {f}");
        }
        return errors;
    }

    private async Task<SyncCoordinatorResult> FinishAsync(RunStatus baseStatus, SyncRequest request, DateTimeOffset started, ProgressSink sink,
        RunState state, CoordinatorOutcome outcome, SyncReport? report, IReadOnlyList<string> errors)
    {
        var finished = _clock.GetUtcNow();
        var copiedMessages = report?.MessagesCopied ?? 0;
        var copiedPacks = report?.PacksCopied ?? 0;
        var copiedBytes = report?.BytesCopied ?? 0;

        _status.Write(baseStatus with
        {
            State = state,
            FinishedAt = finished,
            Added = copiedMessages,
            Errors = errors.Take(MaxStatusErrors).ToList(),
        });
        sink.WriteFinal(state switch
        {
            RunState.Succeeded => SyncProgressFile.StateDone,
            RunState.Cancelled => SyncProgressFile.StateCancelled,
            _ => SyncProgressFile.StateFailed,
        }, report);

        var target = request.TargetId ?? (report?.Targets.Count == 1 ? report.Targets[0].Target.Id : null);
        await _history.AppendAsync(new RunHistoryEntry(started, finished, state, copiedMessages, 0, 0, 0,
            errors.Take(MaxStatusErrors).ToList(), Scheduled: false, Kind: "sync", Packs: copiedPacks, Bytes: copiedBytes, Target: target));
        _log.Info($"Sync finished: {state}, {copiedPacks} archive files, {copiedMessages} messages, {copiedBytes} bytes, errors {errors.Count}");
        foreach (var e in errors.Take(MaxStatusErrors)) _log.Warn("Error: " + e);

        var message = errors.FirstOrDefault();
        return new SyncCoordinatorResult(outcome, report, message);
    }

    /// <summary>Receives the store's progress and writes the progress file and status.json at most once a second.</summary>
    private sealed class ProgressSink(SyncCoordinator owner, RunStatus initial, DateTimeOffset started, string? targetId, IProgress<SyncProgress>? extra)
        : IProgress<SyncProgress>
    {
        private readonly SyncRateMeter _meter = new(owner._clock);
        private DateTimeOffset _lastWrite = DateTimeOffset.MinValue;
        private SyncProgress? _last;

        public void Report(SyncProgress value)
        {
            extra?.Report(value);
            _last = value;
            _meter.Add(value.BytesDone);
            var now = owner._clock.GetUtcNow();
            if (now - _lastWrite < TimeSpan.FromSeconds(1)) return;
            _lastWrite = now;
            SyncProgressFile.Write(owner._settings.LocalDataDir, Info(value, SyncProgressFile.StateRunning, now));
            owner._status.Write(initial with
            {
                State = RunState.Running, CurrentAccountId = value.TargetId, Phase = "sync",
                Processed = value.BytesDone, Total = value.BytesTotal, CurrentItem = value.CurrentPack,
            });
        }

        public void WriteFinal(string state, SyncReport? report)
        {
            var now = owner._clock.GetUtcNow();
            var last = _last;
            if (report is { Targets.Count: > 0 } && (last is null || state == SyncProgressFile.StateDone))
            {
                var t = report.Targets[^1];
                last = new SyncProgress(t.Target.Id, t.Target.DisplayName, t.PacksCopied, t.PacksMissing, t.BytesCopied, t.BytesMissing, t.MessagesCopied, null);
            }
            last ??= new SyncProgress(targetId ?? "", targetId ?? "", 0, 0, 0, 0, 0, null);
            var info = Info(last, state, now);
            // A finished sync has no rate or remaining time any more.
            SyncProgressFile.Write(owner._settings.LocalDataDir,
                state == SyncProgressFile.StateRunning ? info : info with { SecondsRemaining = null });
        }

        private SyncProgressInfo Info(SyncProgress p, string state, DateTimeOffset now) => new()
        {
            State = state,
            TargetId = p.TargetId,
            TargetName = p.TargetName,
            StartedAt = started,
            UpdatedAt = now,
            PacksDone = p.PacksDone,
            PacksTotal = p.PacksTotal,
            BytesDone = p.BytesDone,
            BytesTotal = p.BytesTotal,
            MessagesDone = p.MessagesDone,
            BytesPerSecond = _meter.BytesPerSecond,
            SecondsRemaining = _meter.SecondsRemaining(p.BytesTotal),
            CurrentPack = p.CurrentPack,
            ProcessId = Environment.ProcessId,
        };
    }
}
