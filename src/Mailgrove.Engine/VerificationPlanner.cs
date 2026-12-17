using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public enum VerificationKind { None, Sample, Full }

/// <summary>
/// When a storage target was last checked (a full check also counts as a sample) and how the last check ended.
/// The first two fields are the original state; the rest was added for the scheduled check (W4 P3).
/// </summary>
/// <param name="LastCheckAt">End of the last check of any kind.</param>
/// <param name="LastKind">"sample", "full" or "manual".</param>
/// <param name="LastOk">null = never checked; false = the last check found problems (deleting from the source is paused).</param>
/// <param name="LastProblems">Number of problems of the last check.</param>
/// <param name="LastProblemText">First problem, for status and Settings.</param>
/// <param name="Cursor">Resumable full check: id of the last pack that was checked. null = no full check is half done.</param>
/// <param name="CycleProblems">Problems found by the slices of the full check that is in progress.</param>
public sealed record VerificationState(DateTimeOffset? LastSampleAt, DateTimeOffset? LastFullAt,
    DateTimeOffset? LastCheckAt = null, string? LastKind = null, bool? LastOk = null, int LastProblems = 0, string? LastProblemText = null,
    string? Cursor = null, int CycleProblems = 0, long LastBytes = 0, double LastMegabytesPerSecond = 0);

/// <summary>
/// Decides what the agent has to verify on a storage target (PLAN-v2): weekly a sample (all archive files of the last
/// 7 days plus 2 % random ones), monthly everything. Pure logic; reading the packs is done by the store.
/// </summary>
public static class VerificationPlanner
{
    public static VerificationKind Due(VerificationSettings settings, VerificationState state, DateTimeOffset now)
    {
        if (!settings.Enabled) return VerificationKind.None;
        // A full check that is half done is finished first, and after a failed check everything is read again: only a full pass lifts the pause.
        if (state.Cursor is not null || state.LastOk == false) return VerificationKind.Full;
        // Never checked completely: a full check first (the archive of a new target is checked once while it is copied anyway).
        if (state.LastFullAt is not { } full || now - full >= TimeSpan.FromDays(Math.Max(1, settings.FullEveryDays)))
            return VerificationKind.Full;
        var lastCheck = state.LastSampleAt is { } s && s > full ? s : full;
        return now - lastCheck >= TimeSpan.FromDays(Math.Max(1, settings.SampleEveryDays)) ? VerificationKind.Sample : VerificationKind.None;
    }

    /// <summary>The next check that falls due and when (now if it is due already). null = checks are off.</summary>
    public static (VerificationKind Kind, DateTimeOffset At)? NextDue(VerificationSettings settings, VerificationState state, DateTimeOffset now)
    {
        if (!settings.Enabled) return null;
        var due = Due(settings, state, now);
        if (due != VerificationKind.None) return (due, now);
        var full = state.LastFullAt!.Value;
        var lastCheck = state.LastSampleAt is { } s && s > full ? s : full;
        var sampleAt = lastCheck.AddDays(Math.Max(1, settings.SampleEveryDays));
        var fullAt = full.AddDays(Math.Max(1, settings.FullEveryDays));
        return fullAt <= sampleAt ? (VerificationKind.Full, fullAt) : (VerificationKind.Sample, sampleAt);
    }

    /// <summary>Ids of the packs of the sample: every pack of the last <see cref="VerificationSettings.SampleRecentDays"/> days, plus the given percentage (rounded up) of the older ones.</summary>
    public static IReadOnlyList<string> PickSample(VerificationSettings settings, IReadOnlyList<(string Id, DateTimeOffset Created)> packs,
        DateTimeOffset now, Random random)
    {
        var limit = now.AddDays(-Math.Max(0, settings.SampleRecentDays));
        var recent = packs.Where(p => p.Created >= limit).Select(p => p.Id).ToList();
        var older = packs.Where(p => p.Created < limit).Select(p => p.Id).ToList();
        var count = Math.Min(older.Count, (int)Math.Ceiling(older.Count * Math.Clamp(settings.SamplePercent, 0, 100) / 100.0));
        var randomPart = older.OrderBy(_ => random.Next()).Take(count);
        return [.. recent, .. randomPart];
    }
}

/// <summary>
/// verify-state.json in the local data directory: when each target was last checked (written by the agent). Writers (agent, app, CLI) take a
/// named mutex around read-modify-write, so two of them cannot overwrite each other's target.
/// </summary>
public sealed class VerificationStateStore(string localDataDir)
{
    private readonly string _path = Path.Combine(localDataDir, "verify-state.json");

    public string FilePath => _path;

    public VerificationState Read(string targetId) => TryReadAll(out _).GetValueOrDefault(targetId) ?? new VerificationState(null, null);

    public void Write(string targetId, VerificationState state)
    {
        using var gate = NamedLock.Acquire("verify-state", _path, TimeSpan.FromSeconds(20));
        var all = new Dictionary<string, VerificationState>(TryReadAll(out var unreadable));
        if (unreadable)
        {
            // A damaged file is kept for the user (never silently thrown away) and replaced; the targets that are not in the new file count as
            // "never checked" and get a full check at the next run.
            try { File.Move(_path, _path + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        all[targetId] = state;
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(all, SettingsService.JsonOptions));
    }

    public IReadOnlyDictionary<string, VerificationState> ReadEvery() => TryReadAll(out _);

    /// <summary>
    /// A missing file is "nothing checked yet" (<paramref name="unreadable"/> false). A file that cannot be read or parsed is
    /// <paramref name="unreadable"/> = true: the delete gate treats that as a failed check (fail closed). A read that fails on a lock is retried first.
    /// </summary>
    public IReadOnlyDictionary<string, VerificationState> TryReadAll(out bool unreadable)
    {
        unreadable = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(_path)) return new Dictionary<string, VerificationState>();
                string text;
                using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs)) text = reader.ReadToEnd();
                return JsonSerializer.Deserialize<Dictionary<string, VerificationState>>(text, SettingsService.JsonOptions) ?? throw new JsonException("empty");
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(50 * (attempt + 1)); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                unreadable = true;
                return new Dictionary<string, VerificationState>();
            }
        }
    }
}

/// <summary>
/// The rule "no deleting from the source while the last check failed" (W4 P3). It reuses the way "missing copies" block deleting:
/// <c>allowDelete = false</c> for the run. A target that is no longer configured does not count. Fails closed: a damaged or unreadable
/// verify-state.json blocks deleting too (a missing one does not: nothing has been checked yet, nothing failed).
/// </summary>
public static class VerificationGate
{
    /// <summary>A reason text while deleting is blocked by a failed check or an unreadable check state, otherwise null. The caller logs it.</summary>
    public static string? DeleteBlockedReason(AppSettings settings)
    {
        var states = new VerificationStateStore(settings.LocalDataDir).TryReadAll(out var unreadable);
        if (unreadable) return Mailgrove.Localization.Loc.Format("Verify.StateUnreadable", Path.Combine(settings.LocalDataDir, "verify-state.json"));
        var failed = Failed(settings, states);
        return failed.Count == 0 ? null : Mailgrove.Localization.Loc.Format("Verify.DeleteBlocked", string.Join(", ", failed));
    }

    public static IReadOnlyList<string> FailedTargets(AppSettings settings) =>
        Failed(settings, new VerificationStateStore(settings.LocalDataDir).ReadEvery());

    private static List<string> Failed(AppSettings settings, IReadOnlyDictionary<string, VerificationState> states) =>
        settings.ActiveStorages().Where(t => t.IsPackTarget && states.TryGetValue(t.Id, out var s) && s.LastOk == false).Select(t => t.DisplayName).ToList();
}
