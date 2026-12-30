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
/// verify-state.json in the local data directory: when each target was last checked (written by the agent). Writers (agent, app, CLI) take a lock
/// file around read-modify-write, so two of them cannot overwrite each other's target. A file that somebody else holds is not damaged: it is tried
/// again, and when it stays locked nothing is written and the caller gets the error.
/// </summary>
public sealed class VerificationStateStore(string localDataDir, TimeSpan? writeWait = null)
{
    /// <summary>
    /// The entry that a damaged file leaves behind: what it said about the targets is unknown, so each one counts as failed (deleting is paused, a
    /// full check is due) until its next check is recorded. No target can have this id.
    /// </summary>
    private const string UnknownTargets = "*";
    private static readonly VerificationState Unknown = new(null, null, LastOk: false);
    private static readonly TimeSpan ReadWait = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan _writeWait = writeWait ?? TimeSpan.FromSeconds(30);
    private readonly string _path = Path.Combine(localDataDir, "verify-state.json");

    public string FilePath => _path;

    /// <summary>Test hook: runs between putting a damaged file aside and writing the new one (a crash at this point).</summary>
    internal Action? BeforeSwap { get; init; }

    /// <summary>The state of one target. Throws when the file stays locked: "never checked" would be a wrong answer that forgets a failed check.</summary>
    public VerificationState Read(string targetId)
    {
        try { return Of(Load(DateTime.UtcNow + _writeWait), targetId) ?? new VerificationState(null, null); }
        catch (JsonException) { return Unknown; }
    }

    /// <summary>The state of a target in what <see cref="TryReadAll"/> returned, or null if it was never checked.</summary>
    internal static VerificationState? Of(IReadOnlyDictionary<string, VerificationState> all, string targetId) =>
        all.GetValueOrDefault(targetId) ?? all.GetValueOrDefault(UnknownTargets);

    /// <summary>Records the state of one target and keeps all others. Throws an <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the file stays locked; nothing was changed then.</summary>
    public void Write(string targetId, VerificationState state)
    {
        var deadline = DateTime.UtcNow + _writeWait;
        using var gate = Lock(deadline);
        Dictionary<string, VerificationState> all;
        try { all = Load(deadline); }
        catch (JsonException)
        {
            // Readable, but not what this program writes: a copy is kept for the user (never silently thrown away). The file itself stays until it is
            // replaced in one step: without it, nothing would have failed and deleting would go on.
            KeepCopy(_path + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff"), deadline);
            all = new Dictionary<string, VerificationState> { [UnknownTargets] = Unknown };
        }
        BeforeSwap?.Invoke();
        all[targetId] = state;
        Contracts.AtomicFile.Swap(_path, JsonSerializer.Serialize(all, SettingsService.JsonOptions), deadline);
    }

    /// <summary>The recorded states by target id; empty when the file cannot be read (see <see cref="TryReadAll"/>).</summary>
    public IReadOnlyDictionary<string, VerificationState> ReadEvery() =>
        TryReadAll(out _).Where(kv => kv.Key != UnknownTargets).ToDictionary(kv => kv.Key, kv => kv.Value);

    /// <summary>
    /// A missing file is "nothing checked yet" (<paramref name="unreadable"/> false). A file that cannot be read (after a short wait) or parsed is
    /// <paramref name="unreadable"/> = true: the delete gate treats that as a failed check (fail closed).
    /// </summary>
    public IReadOnlyDictionary<string, VerificationState> TryReadAll(out bool unreadable)
    {
        unreadable = false;
        try { return Load(DateTime.UtcNow + ReadWait); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return new Dictionary<string, VerificationState>();
        }
    }

    /// <summary>Reads the file, waiting for whoever holds it. <see cref="JsonException"/>: it was read and is damaged. Other errors: it could not be read in time.</summary>
    private Dictionary<string, VerificationState> Load(DateTime deadline)
    {
        while (true)
        {
            try
            {
                string text;
                using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs)) text = reader.ReadToEnd();
                var all = JsonSerializer.Deserialize<Dictionary<string, VerificationState>>(text, SettingsService.JsonOptions);
                return all is null || all.Values.Any(v => v is null) ? throw new JsonException("empty") : all;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new Dictionary<string, VerificationState>(); }
            catch (NotSupportedException ex) { throw new JsonException(ex.Message, ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline) { Thread.Sleep(20); }
        }
    }

    private void KeepCopy(string to, DateTime deadline)
    {
        while (true)
        {
            try { File.Copy(_path, to, overwrite: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline) { Thread.Sleep(20); }
        }
    }

    private FileStream Lock(DateTime deadline)
    {
        Directory.CreateDirectory(localDataDir);
        while (true)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline) { Thread.Sleep(20); }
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
        Failed(settings, new VerificationStateStore(settings.LocalDataDir).TryReadAll(out _));

    private static List<string> Failed(AppSettings settings, IReadOnlyDictionary<string, VerificationState> states) =>
        settings.ActiveStorages().Where(t => t.IsPackTarget && VerificationStateStore.Of(states, t.Id) is { LastOk: false }).Select(t => t.DisplayName).ToList();
}
