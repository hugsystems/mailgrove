using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine;

/// <summary>Result of "verify --full --dry-run --estimate" for one pack target.</summary>
public sealed record VerifyEstimate(string TargetId, string TargetName, bool Reachable, int Packs, long TotalBytes, int SampledPacks, long SampledBytes,
    double MegabytesPerSecond, TimeSpan Estimated, IReadOnlyList<string> Problems)
{
    /// <summary>Full check duration at the measured speed; zero if nothing could be measured.</summary>
    public static TimeSpan Extrapolate(long totalBytes, long sampledBytes, TimeSpan sampledTime) =>
        sampledBytes <= 0 || sampledTime <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromSeconds(sampledTime.TotalSeconds * totalBytes / sampledBytes);
}

public static class VerificationTools
{
    /// <summary>
    /// Reads about <paramref name="fraction"/> (1 %) of the bytes of every pack target (at least one pack), hashes it like a full check and
    /// extrapolates the duration of the full check. Nothing is written, no state changes.
    /// </summary>
    public static async Task<IReadOnlyList<VerifyEstimate>> EstimateFullAsync(IReplicaStore view, double fraction, Random random, CancellationToken ct)
    {
        var list = new List<VerifyEstimate>();
        foreach (var target in view.PackTargets)
        {
            ct.ThrowIfCancellationRequested();
            var packs = await view.ListPacksAsync(target.Id, ct).ConfigureAwait(false);
            if (packs is null)
            {
                list.Add(new VerifyEstimate(target.Id, target.DisplayName, false, 0, 0, 0, 0, 0, TimeSpan.Zero, []));
                continue;
            }
            var total = packs.Sum(p => p.Size);
            var wanted = (long)Math.Ceiling(total * Math.Clamp(fraction, 0.0001, 1));
            // Random packs until the wanted share of the bytes is reached: one pack of a small archive is already more than 1 %.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            long picked = 0;
            foreach (var p in packs.OrderBy(_ => random.Next()))
            {
                if (picked >= wanted && ids.Count > 0) break;
                ids.Add(p.Id);
                picked += p.Size;
            }
            if (ids.Count == 0)
            {
                list.Add(new VerifyEstimate(target.Id, target.DisplayName, true, 0, 0, 0, 0, 0, TimeSpan.Zero, []));
                continue;
            }
            var r = await view.VerifyTargetPacksAsync(target.Id, new PackVerifyOptions { Deep = true, OnlyPackIds = ids, WriteStatusFile = false }, ct).ConfigureAwait(false);
            var pv = r.Packs;
            list.Add(new VerifyEstimate(target.Id, target.DisplayName, r.Result.Reachable, packs.Count, total, pv?.Report.PacksChecked ?? 0, pv?.BytesRead ?? 0,
                pv?.MegabytesPerSecond ?? 0, pv is null ? TimeSpan.Zero : VerifyEstimate.Extrapolate(total, pv.BytesRead, pv.Elapsed), r.Result.Problems));
        }
        return list;
    }

    /// <summary>
    /// Records a check the user started by hand (CLI, Settings). A complete deep check of a target counts as a full check; a flat check
    /// only records a failure (it proves nothing about the content). Without this a failed check could never be cleared by checking again.
    /// </summary>
    public static void RecordManual(AppSettings settings, ReplicaVerifyReport report, bool deep, DateTimeOffset now)
    {
        var states = new VerificationStateStore(settings.LocalDataDir);
        var done = new List<string>();
        var problems = 0;
        foreach (var t in report.Targets.Where(t => t.Reachable && !t.Target.IsImap))
        {
            var old = states.Read(t.Target.Id);
            VerificationState next;
            // Only problems of the archive files pause deleting; chain and audit findings are reported by verify but do not (docs/gobd.md).
            var packProblems = t.PackProblems;
            if (packProblems.Count > 0)
                next = old with { LastCheckAt = now, LastKind = "manual", LastOk = false, LastProblems = packProblems.Count, LastProblemText = packProblems[0], Cursor = null, CycleProblems = 0 };
            else if (deep)
                next = old with { LastFullAt = now, LastSampleAt = now, LastCheckAt = now, LastKind = "manual", LastOk = true, LastProblems = 0, LastProblemText = null, Cursor = null, CycleProblems = 0 };
            else continue;
            states.Write(t.Target.Id, next);
            done.Add(t.Target.DisplayName);
            problems += t.Problems.Count;
        }
        if (done.Count > 0) ExtraTargetChecks.Audit(settings, deep, problems == 0, problems);
    }

    /// <summary>Adds the extra checks (GoBD chain) to the per-target report: their problems are reported (and make verify exit with 1) but, unlike a hash mismatch, do not pause deleting.</summary>
    public static async Task<ReplicaVerifyReport> WithExtraChecksAsync(AppSettings settings, ReplicaVerifyReport report, CancellationToken ct)
    {
        var targets = new List<TargetVerifyResult>();
        foreach (var t in report.Targets)
        {
            if (!t.Reachable || t.Target.IsImap) { targets.Add(t); continue; }
            var extra = await ExtraTargetChecks.RunAsync(settings, t.Target.Path, ct).ConfigureAwait(false);
            targets.Add(extra.Count == 0 ? t : t with { Problems = [.. t.Problems, .. extra], ChainProblemCount = t.ChainProblemCount + extra.Count });
        }
        return report with { Targets = targets };
    }
}
