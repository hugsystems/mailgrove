using System.Text.Json;

namespace Mailgrove.Engine;

/// <summary>
/// Progress of a running sync as seen by the app: &lt;localData&gt;\sync-progress.json, written by the agent at most once a second
/// (never more often, so the app does not need to poll the share and the disk stays quiet). The last write carries the final state.
/// </summary>
public sealed record SyncProgressInfo
{
    public string State { get; init; } = SyncProgressFile.StateRunning;
    public string TargetId { get; init; } = "";
    public string TargetName { get; init; } = "";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public int PacksDone { get; init; }
    public int PacksTotal { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public int MessagesDone { get; init; }
    public double BytesPerSecond { get; init; }
    public double? SecondsRemaining { get; init; }
    public string? CurrentPack { get; init; }
    public int ProcessId { get; init; }

    public bool IsRunning => State == SyncProgressFile.StateRunning;
    public double Fraction => BytesTotal > 0 ? Math.Clamp((double)BytesDone / BytesTotal, 0, 1) : PacksTotal > 0 ? (double)PacksDone / PacksTotal : 0;
}

public static class SyncProgressFile
{
    public const string StateRunning = "running";
    public const string StateDone = "done";
    public const string StateFailed = "failed";
    public const string StateCancelled = "cancelled";

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "sync-progress.json");

    public static void Write(string localDataDir, SyncProgressInfo info)
    {
        try { AtomicFile.WriteAllText(PathFor(localDataDir), JsonSerializer.Serialize(info, SettingsService.JsonOptions)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked progress file must never abort a sync.
        }
    }

    /// <summary>Null if there is none or it cannot be read.</summary>
    public static SyncProgressInfo? Read(string localDataDir)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var path = PathFor(localDataDir);
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<SyncProgressInfo>(fs, SettingsService.JsonOptions);
            }
            catch (JsonException) { return null; }
            catch (IOException) { Thread.Sleep(30); }
        }
        return null;
    }
}

/// <summary>Transfer rate over the last seconds (a long-term average hides a slowdown) and the remaining time derived from it.</summary>
public sealed class SyncRateMeter(TimeProvider clock, TimeSpan window)
{
    private readonly List<(DateTimeOffset At, long Bytes)> _samples = [];

    public SyncRateMeter(TimeProvider clock) : this(clock, TimeSpan.FromSeconds(15)) { }

    public void Add(long bytesDone)
    {
        var now = clock.GetUtcNow();
        _samples.Add((now, bytesDone));
        while (_samples.Count > 2 && _samples[1].At <= now - window) _samples.RemoveAt(0);
    }

    public double BytesPerSecond
    {
        get
        {
            if (_samples.Count < 2) return 0;
            var (t0, b0) = _samples[0];
            var (t1, b1) = _samples[^1];
            var seconds = (t1 - t0).TotalSeconds;
            return seconds <= 0 || b1 <= b0 ? 0 : (b1 - b0) / seconds;
        }
    }

    /// <summary>Null as long as no rate is known.</summary>
    public double? SecondsRemaining(long bytesTotal)
    {
        var rate = BytesPerSecond;
        if (rate <= 0 || _samples.Count == 0) return null;
        return Math.Max(0, (bytesTotal - _samples[^1].Bytes) / rate);
    }
}
