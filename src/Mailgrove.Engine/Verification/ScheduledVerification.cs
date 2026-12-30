using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Engine;

/// <summary>
/// Extra read-only check per storage location that runs as part of every verify: the GoBD hash chain of the journal and of audit.jsonl
/// (P4, see docs/briefs/W4-interfaces.md). Nothing to do for a location that never used GoBD mode. Problems are reported like a hash mismatch but do not pause deleting.
/// </summary>
internal static class ExtraTargetChecks
{
    internal static async Task<IReadOnlyList<string>> RunAsync(AppSettings settings, string locationPath, CancellationToken ct)
    {
        try
        {
            var r = await Gobd.GobdChainCheck.Instance.CheckAsync(locationPath, new Gobd.IntegrityCheckOptions(settings.GobdMode.Enabled), ct).ConfigureAwait(false);
            return r.Applicable ? r.Problems.Select(p => p.ToString()).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [Loc.Format("Verify.ChainUnreadable", ex.Message)];
        }
    }

    /// <summary>Audit entry "verification" on every location (only while GoBD mode is on; never throws).</summary>
    internal static void Audit(AppSettings settings, bool deep, bool ok, int problems)
    {
        try { Gobd.GobdService.Record(settings, Gobd.AuditEvents.Verification, new { deep, ok, problems }); }
        catch (Exception) { /* an audit entry must never break a check */ }
    }
}

public sealed record TargetVerification(string TargetId, string TargetName, VerificationKind Kind, bool Reachable, bool Ok, int PacksChecked,
    int PacksPlanned, long BytesRead, double MegabytesPerSecond, bool Completed, IReadOnlyList<string> Problems);

public sealed record VerificationRunResult(IReadOnlyList<TargetVerification> Targets)
{
    /// <summary>Results that could not be written to verify-state.json (one text per target): a failed check does not pause deleting then, so the run must say it.</summary>
    public IReadOnlyList<string> NotSaved { get; init; } = [];
    public bool Ok => Targets.All(t => t.Ok);
    public IReadOnlyList<string> Problems => Targets.SelectMany(t => t.Problems.Select(p => $"[{t.TargetName}] {p}")).ToList();
}

/// <summary>
/// The check that follows the scheduled archive run (W4 P3): asks <see cref="VerificationPlanner"/> per pack target, checks a sample or
/// (resumable, with a cursor) everything, throttled and at low priority, and records the result in verify-state.json.
/// The caller holds the run lock, so this never runs together with an archive run.
/// </summary>
public sealed class ScheduledVerification(AppSettings settings, IReplicaStore view, TimeProvider? clock = null, ILog? log = null, Random? random = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILog _log = log ?? NullLog.Instance;
    private readonly Random _random = random ?? Random.Shared;

    public async Task<VerificationRunResult> RunAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var states = new VerificationStateStore(settings.LocalDataDir);
        var v = settings.Schedule.Verification;
        var results = new List<TargetVerification>();
        var notSaved = new List<string>();
        using var low = LowPriority.Enter();
        foreach (var target in view.PackTargets)
        {
            ct.ThrowIfCancellationRequested();
            var state = states.Read(target.Id);
            var now = _clock.GetUtcNow();
            var kind = VerificationPlanner.Due(v, state, now);
            if (kind == VerificationKind.None) continue;

            var packs = await view.ListPacksAsync(target.Id, ct).ConfigureAwait(false);
            if (packs is null)
            {
                // Not reachable now: the check waits for the next run, and the state stays as it was (an outage is no failed check).
                _log.Warn($"Archive check: '{target.DisplayName}' is not reachable, check postponed.");
                results.Add(new TargetVerification(target.Id, target.DisplayName, kind, false, true, 0, 0, 0, 0, false, []));
                continue;
            }

            progress?.Report(target.DisplayName);
            var options = new PackVerifyOptions
            {
                Deep = true,
                BytesPerSecond = v.MaxMegabytesPerSecond > 0 ? v.MaxMegabytesPerSecond * 1_048_576L : null,
                Budget = kind == VerificationKind.Full && v.MaxMinutesPerRun > 0 ? TimeSpan.FromMinutes(v.MaxMinutesPerRun) : null,
                AfterPackId = kind == VerificationKind.Full ? state.Cursor : null,
                OnlyPackIds = kind == VerificationKind.Sample
                    ? VerificationPlanner.PickSample(v, packs.Select(p => (p.Id, p.Created)).ToList(), now, _random).ToHashSet(StringComparer.Ordinal)
                    : null,
                // A slice of a full check and a sample must not overwrite the "last complete check" file on the share.
                WriteStatusFile = false,
            };
            var r = await view.VerifyTargetPacksAsync(target.Id, options, ct).ConfigureAwait(false);
            if (r.Packs is null)
            {
                results.Add(new TargetVerification(target.Id, target.DisplayName, kind, false, true, 0, 0, 0, 0, false, []));
                continue;
            }

            // Pack problems (hash mismatch, missing archive file) pause deleting. Chain and audit findings are reported in the result but do not: a chain
            // can break without tampering (clock, crash), and one broken line must not lock deleting from the source for good.
            var packProblems = r.Result.Problems.ToList();
            var chainProblems = await ExtraTargetChecks.RunAsync(settings, target.Path, ct).ConfigureAwait(false);
            var problems = packProblems.Concat(chainProblems).ToList();
            try { Record(states, target.Id, state, kind, r.Packs, packProblems, _clock.GetUtcNow()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error($"Archive check: the result for '{target.DisplayName}' could not be saved", ex);
                notSaved.Add(Loc.Format("Verify.StateNotSaved", target.DisplayName, states.FilePath, ex.Message));
            }
            results.Add(new TargetVerification(target.Id, target.DisplayName, kind, true, problems.Count == 0,
                r.Packs.Report.PacksChecked, r.Packs.PacksPlanned, r.Packs.BytesRead, r.Packs.MegabytesPerSecond, r.Packs.Completed, problems));
        }

        var checkedTargets = results.Where(t => t.Reachable).ToList();
        if (checkedTargets.Count > 0)
            ExtraTargetChecks.Audit(settings, deep: true, checkedTargets.All(t => t.Problems.Count == 0), checkedTargets.Sum(t => t.Problems.Count));
        return new VerificationRunResult(results) { NotSaved = notSaved };
    }

    /// <summary>Writes the new state of a target after a (partial) check and returns it.</summary>
    internal static VerificationState Record(VerificationStateStore states, string targetId, VerificationState old, VerificationKind kind,
        PackVerifyResult r, IReadOnlyList<string> problems, DateTimeOffset now)
    {
        var first = problems.FirstOrDefault();
        VerificationState next;
        if (kind == VerificationKind.Full && !r.Completed)
        {
            // Slice of a full check: remember the cursor, keep problems found so far. The result stays "unknown" until the cycle ends,
            // except that a problem already blocks deleting.
            var cycle = old.CycleProblems + problems.Count;
            next = old with
            {
                Cursor = r.LastPackId, CycleProblems = cycle, LastCheckAt = now, LastKind = "full",
                LastOk = cycle > 0 ? false : old.LastOk, LastProblems = cycle > 0 ? cycle : old.LastProblems,
                LastProblemText = cycle > 0 ? first ?? old.LastProblemText : old.LastProblemText,
                LastBytes = r.BytesRead, LastMegabytesPerSecond = r.MegabytesPerSecond,
            };
        }
        else if (kind == VerificationKind.Full)
        {
            var total = old.CycleProblems + problems.Count;
            next = total == 0
                ? old with
                {
                    LastFullAt = now, LastSampleAt = now, LastCheckAt = now, LastKind = "full", LastOk = true, LastProblems = 0, LastProblemText = null,
                    Cursor = null, CycleProblems = 0, LastBytes = r.BytesRead, LastMegabytesPerSecond = r.MegabytesPerSecond,
                }
                : old with
                {
                    LastCheckAt = now, LastKind = "full", LastOk = false, LastProblems = total, LastProblemText = first ?? old.LastProblemText,
                    Cursor = null, CycleProblems = 0, LastBytes = r.BytesRead, LastMegabytesPerSecond = r.MegabytesPerSecond,
                };
        }
        else
        {
            // A sample: a pass does not lift an earlier failure (Due() sends a failed target to a full check first, so this is not reached then).
            next = old with
            {
                LastSampleAt = problems.Count == 0 ? now : old.LastSampleAt, LastCheckAt = now, LastKind = "sample",
                LastOk = problems.Count == 0 ? old.LastOk ?? true : false,
                LastProblems = problems.Count, LastProblemText = first, LastBytes = r.BytesRead, LastMegabytesPerSecond = r.MegabytesPerSecond,
            };
        }
        states.Write(targetId, next);
        return next;
    }
}

/// <summary>Background priority (CPU and disk) for the check, so mail and the PC stay responsive. Undone on dispose; a no-op off Windows.</summary>
internal sealed class LowPriority : IDisposable
{
    private const uint BeginBackground = 0x00100000, EndBackground = 0x00200000;
    private readonly bool _on;

    private LowPriority(bool on) => _on = on;

    public static LowPriority Enter()
    {
        try
        {
            return new LowPriority(OperatingSystem.IsWindows() && SetPriorityClass(GetCurrentProcess(), BeginBackground));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return new LowPriority(false); }
    }

    public void Dispose()
    {
        if (!_on) return;
        try { SetPriorityClass(GetCurrentProcess(), EndBackground); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);
}
