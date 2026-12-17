using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public enum VerificationKind { None, Sample, Full }

/// <summary>When a storage target was last checked: by a sample, by a full check (a full check also counts as a sample).</summary>
public sealed record VerificationState(DateTimeOffset? LastSampleAt, DateTimeOffset? LastFullAt);

/// <summary>
/// Decides what the agent has to verify on a storage target (PLAN-v2): weekly a sample (all archive files of the last
/// 7 days plus 2 % random ones), monthly everything. Pure logic; reading the packs is done by the store.
/// </summary>
public static class VerificationPlanner
{
    public static VerificationKind Due(VerificationSettings settings, VerificationState state, DateTimeOffset now)
    {
        if (!settings.Enabled) return VerificationKind.None;
        // Never checked completely: a full check first (the archive of a new target is checked once while it is copied anyway).
        if (state.LastFullAt is not { } full || now - full >= TimeSpan.FromDays(Math.Max(1, settings.FullEveryDays)))
            return VerificationKind.Full;
        var lastCheck = state.LastSampleAt is { } s && s > full ? s : full;
        return now - lastCheck >= TimeSpan.FromDays(Math.Max(1, settings.SampleEveryDays)) ? VerificationKind.Sample : VerificationKind.None;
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

/// <summary>verify-state.json in the local data directory: when each target was last checked (written by the agent).</summary>
public sealed class VerificationStateStore(string localDataDir)
{
    private readonly string _path = Path.Combine(localDataDir, "verify-state.json");

    public VerificationState Read(string targetId) => ReadAll().GetValueOrDefault(targetId) ?? new VerificationState(null, null);

    public void Write(string targetId, VerificationState state)
    {
        var all = ReadAll();
        all[targetId] = state;
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(all, SettingsService.JsonOptions));
    }

    private Dictionary<string, VerificationState> ReadAll()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, VerificationState>>(File.ReadAllText(_path), SettingsService.JsonOptions) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return []; }
    }
}
