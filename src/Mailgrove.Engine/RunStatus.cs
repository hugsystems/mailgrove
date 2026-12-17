using System.Text.Json;

namespace Mailgrove.Engine;

public enum RunState { Idle, Running, Succeeded, Failed, Cancelled }

/// <summary>Content of &lt;localData&gt;/status.json. Written by the agent, read by the app.</summary>
public sealed record RunStatus
{
    public RunState State { get; init; } = RunState.Idle;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? NextRunAt { get; init; }
    /// <summary>Last run that was allowed to delete from the sources; scheduled runs delete at most once a day (B1).</summary>
    public DateTimeOffset? LastDeletePassAt { get; init; }
    public bool? ShareReachable { get; init; }
    public string? CurrentAccountId { get; init; }
    public string? Phase { get; init; }
    public long Processed { get; init; }
    public long? Total { get; init; }
    public string? CurrentItem { get; init; }
    public long Added { get; init; }
    public long Duplicates { get; init; }
    public long Deleted { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>Atomic reader/writer for status.json.</summary>
public sealed class RunStatusStore
{
    private readonly string _path;
    private readonly ILog _log;

    public RunStatusStore(string localDataDir, ILog? log = null)
    {
        _path = Path.Combine(localDataDir, "status.json");
        _log = log ?? NullLog.Instance;
    }

    public void Write(RunStatus status)
    {
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(status, SettingsService.JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked status file must never abort an archive run.
            _log.Warn($"status.json is not writable: {ex.Message}");
        }
    }

    /// <summary>Null if missing or unreadable.</summary>
    public RunStatus? Read()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(_path)) return null;
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<RunStatus>(fs, SettingsService.JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
            catch (IOException)
            {
                Thread.Sleep(30);
            }
        }
        return null;
    }
}

public sealed record RunHistoryEntry(DateTimeOffset Started, DateTimeOffset Finished, RunState State, long Added,
    long Duplicates, long Deleted, long WouldDelete, IReadOnlyList<string> Errors, bool Scheduled, string Kind = "run",
    long Packs = 0, long Bytes = 0, string? Target = null);

/// <summary>Run history as append-only JSONL (&lt;localData&gt;/runs.jsonl).</summary>
public sealed class RunHistory
{
    private readonly string _path;

    public RunHistory(string localDataDir) => _path = Path.Combine(localDataDir, "runs.jsonl");

    public async Task AppendAsync(RunHistoryEntry entry, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var line = JsonSerializer.Serialize(entry, SettingsService.CompactJsonOptions);
        await File.AppendAllTextAsync(_path, line + Environment.NewLine, ct).ConfigureAwait(false);
    }

    /// <summary>Bytes read from the file by the last <see cref="ReadLast"/> (test hook: it must stay far below the file size).</summary>
    internal long LastReadBytes { get; private set; }

    public Task<IReadOnlyList<RunHistoryEntry>> ReadLastAsync(int count, CancellationToken ct = default) =>
        Task.Run(() => ReadLast(count), ct);

    /// <summary>
    /// The last <paramref name="count"/> readable entries, oldest first. Reads from the end of the file in growing windows, so a
    /// history of many years costs the same as a short one (the app polls this every second during a run).
    /// </summary>
    public IReadOnlyList<RunHistoryEntry> ReadLast(int count)
    {
        LastReadBytes = 0;
        if (count <= 0 || !File.Exists(_path)) return [];
        try
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            var window = 64L * 1024;
            while (true)
            {
                var start = Math.Max(0, length - window);
                var buffer = new byte[length - start];
                fs.Position = start;
                fs.ReadExactly(buffer);
                LastReadBytes += buffer.Length;

                var lines = System.Text.Encoding.UTF8.GetString(buffer).Split('\n');
                var entries = new List<RunHistoryEntry>();
                // When the window starts inside the file, its first line is cut off: skip it.
                foreach (var line in lines.Skip(start > 0 ? 1 : 0))
                {
                    var text = line.Trim();
                    if (text.Length == 0) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<RunHistoryEntry>(text, SettingsService.JsonOptions);
                        if (entry is not null) entries.Add(entry);
                    }
                    catch (JsonException)
                    {
                        // Skip a torn line.
                    }
                }
                if (entries.Count >= count || start == 0) return entries.TakeLast(count).ToList();
                window *= 4;
            }
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
