using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

/// <summary>Last and next archive check of one pack target, for "mailgrove status" and Settings › Maintenance.</summary>
public sealed record TargetCheckStatus(string TargetId, string TargetName, DateTimeOffset? LastCheckAt, string? LastKind, bool? LastOk, int LastProblems,
    string? LastProblemText, bool InProgress, string? NextKind, DateTimeOffset? NextAt, double LastMegabytesPerSecond);

public static class VerificationStatus
{
    public static IReadOnlyList<TargetCheckStatus> Read(AppSettings settings, DateTimeOffset now)
    {
        var states = new VerificationStateStore(settings.LocalDataDir).ReadEvery();
        var list = new List<TargetCheckStatus>();
        foreach (var t in settings.ActiveStorages().Where(t => t.IsPackTarget))
        {
            var s = states.GetValueOrDefault(t.Id) ?? new VerificationState(null, null);
            var next = VerificationPlanner.NextDue(settings.Schedule.Verification, s, now);
            list.Add(new TargetCheckStatus(t.Id, t.DisplayName, s.LastCheckAt ?? s.LastFullAt ?? s.LastSampleAt, s.LastKind ?? (s.LastFullAt is not null ? "full" : null),
                s.LastOk ?? (s.LastFullAt is not null ? true : null), s.LastProblems, s.LastProblemText, s.Cursor is not null,
                next is { } n ? n.Kind.ToString().ToLowerInvariant() : null, next?.At, s.LastMegabytesPerSecond));
        }
        return list;
    }

    /// <summary>
    /// One line per storage location: last check and result, then the next due date, joined with " · ". The same text in the CLI and in
    /// Settings. A failed check adds one more line with the first problem.
    /// </summary>
    public static IReadOnlyList<string> Lines(AppSettings settings, DateTimeOffset now)
    {
        var status = Read(settings, now);
        var lines = new List<string>();
        if (!settings.Schedule.Verification.Enabled) lines.Add(Loc.Get("Verify.Status.Off"));
        foreach (var t in status)
        {
            var parts = new List<string>();
            if (t.LastCheckAt is not { } at) parts.Add(Loc.Get("Verify.Status.Never"));
            else
            {
                var kind = Loc.Get($"Verify.Kind.{t.LastKind ?? "full"}");
                var result = t.LastOk == false ? Loc.Plural("Verify.Result.problems", t.LastProblems) : Loc.Get("Verify.Result.ok");
                parts.Add(Loc.Format("Verify.Status.Last", at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), kind, result));
            }
            if (t.InProgress) parts.Add(Loc.Get("Verify.Status.InProgress"));
            if (settings.Schedule.Verification.Enabled && t.NextAt is { } nextAt && t.NextKind is { } nextKind)
            {
                var when = nextAt <= now ? Loc.Get("Verify.Status.Due") : nextAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                parts.Add(Loc.Format("Verify.Status.Next", when, Loc.Get($"Verify.Kind.{nextKind}")));
            }
            lines.Add(Loc.Format("Verify.Status.Target", t.TargetName, string.Join(" · ", parts)));
            if (t.LastCheckAt is not null && t.LastOk == false && t.LastProblemText is { } first) lines.Add("  " + first);
        }
        return lines;
    }

    /// <summary>True while no storage location has a check result yet (the status box is informational, not green).</summary>
    public static bool NoResultYet(AppSettings settings, DateTimeOffset now) => Read(settings, now).All(t => t.LastCheckAt is null);

    public static bool AnyFailed(AppSettings settings, DateTimeOffset now) => Read(settings, now).Any(t => t.LastOk == false);
}
