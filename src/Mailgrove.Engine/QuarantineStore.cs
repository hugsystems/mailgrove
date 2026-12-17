using System.Text.Json;

namespace Mailgrove.Engine;

/// <summary>A source item that stayed unreadable for <see cref="QuarantineStore.MaxFailedRuns"/> runs and is skipped from now on.</summary>
public sealed record QuarantineEntry(string Scope, string Folder, string SourceItemId, DateTimeOffset Since, int FailedRuns, string? LastError);

/// <summary>
/// Keeps permanently unreadable items from blocking the cursor forever. Failed runs are counted per item in
/// &lt;localData&gt;/failures/&lt;scope&gt;.json; after <see cref="MaxFailedRuns"/> failed runs the item is appended to
/// &lt;localData&gt;/quarantine.jsonl and skipped (also by the delete pass). Remove the line to retry an item.
/// </summary>
public sealed class QuarantineStore
{
    public const int MaxFailedRuns = 3;

    private readonly string _root;

    public QuarantineStore(string localDataDir) => _root = localDataDir;

    public string QuarantinePath => Path.Combine(_root, "quarantine.jsonl");

    private string FailuresPath(string scope)
    {
        var safe = string.Concat(scope.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(_root, "failures", safe + ".json");
    }

    internal static string Key(string folder, string itemId) => folder + "\n" + itemId;

    public async Task<QuarantineTracker> OpenAsync(string scope, CancellationToken ct)
    {
        var quarantined = new HashSet<string>();
        if (File.Exists(QuarantinePath))
        {
            using var fs = new FileStream(QuarantinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var e = JsonSerializer.Deserialize<QuarantineEntry>(line, SettingsService.JsonOptions);
                    if (e is not null && e.Scope == scope) quarantined.Add(Key(e.Folder, e.SourceItemId));
                }
                catch (JsonException) { /* torn line */ }
            }
        }

        var failures = new Dictionary<string, int>();
        var path = FailuresPath(scope);
        if (File.Exists(path))
        {
            try
            {
                failures = JsonSerializer.Deserialize<Dictionary<string, int>>(await File.ReadAllTextAsync(path, ct),
                    SettingsService.JsonOptions) ?? [];
            }
            catch (JsonException) { /* counters are best effort */ }
        }
        return new QuarantineTracker(this, scope, quarantined, failures);
    }

    internal Task AppendAsync(IEnumerable<QuarantineEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(_root);
        return File.AppendAllLinesAsync(QuarantinePath,
            entries.Select(e => JsonSerializer.Serialize(e, SettingsService.CompactJsonOptions)), ct);
    }

    internal Task SaveFailuresAsync(string scope, Dictionary<string, int> failures, CancellationToken ct) =>
        AtomicFile.WriteAllTextAsync(FailuresPath(scope),
            JsonSerializer.Serialize(failures, SettingsService.CompactJsonOptions), ct);
}

/// <summary>Per-run view of the quarantine state of one scope (account or import key).</summary>
public sealed class QuarantineTracker
{
    private readonly QuarantineStore _store;
    private readonly string _scope;
    private readonly HashSet<string> _quarantined;
    private readonly Dictionary<string, int> _failures;
    private readonly List<(string Folder, string Id, string Error)> _failedThisRun = [];
    private readonly HashSet<string> _failedKeys = [];
    private bool _failuresDirty;

    internal QuarantineTracker(QuarantineStore store, string scope, HashSet<string> quarantined, Dictionary<string, int> failures)
    {
        _store = store;
        _scope = scope;
        _quarantined = quarantined;
        _failures = failures;
    }

    public bool IsQuarantined(string folder, string itemId) => _quarantined.Contains(QuarantineStore.Key(folder, itemId));

    /// <summary>True if this failure is the one that will quarantine the item at the end of the run.</summary>
    public bool RecordFailure(string folder, string itemId, string error)
    {
        var key = QuarantineStore.Key(folder, itemId);
        if (!_failedKeys.Add(key)) return _failures.GetValueOrDefault(key) + 1 >= QuarantineStore.MaxFailedRuns;
        _failedThisRun.Add((folder, itemId, error));
        return _failures.GetValueOrDefault(key) + 1 >= QuarantineStore.MaxFailedRuns;
    }

    /// <summary>A successful read clears the counter.</summary>
    public void RecordSuccess(string folder, string itemId)
    {
        if (_failures.Count > 0 && _failures.Remove(QuarantineStore.Key(folder, itemId))) _failuresDirty = true;
    }

    /// <summary>Failures recorded so far in this run (used to drop a streak that looks like a lost connection).</summary>
    public int PendingFailureCount => _failedThisRun.Count;

    public void DiscardFailuresFrom(int index)
    {
        for (var i = _failedThisRun.Count - 1; i >= index; i--)
        {
            _failedKeys.Remove(QuarantineStore.Key(_failedThisRun[i].Folder, _failedThisRun[i].Id));
            _failedThisRun.RemoveAt(i);
        }
    }

    /// <summary>Counts this run's failures, quarantines items that reached the limit and returns them.</summary>
    public async Task<IReadOnlyList<QuarantineEntry>> CommitAsync(DateTimeOffset now, CancellationToken ct)
    {
        var added = new List<QuarantineEntry>();
        foreach (var (folder, id, error) in _failedThisRun)
        {
            var key = QuarantineStore.Key(folder, id);
            var count = _failures.GetValueOrDefault(key) + 1;
            _failuresDirty = true;
            if (count >= QuarantineStore.MaxFailedRuns)
            {
                _failures.Remove(key);
                _quarantined.Add(key);
                added.Add(new QuarantineEntry(_scope, folder, id, now, count, error));
            }
            else
            {
                _failures[key] = count;
            }
        }
        _failedThisRun.Clear();
        _failedKeys.Clear();

        if (added.Count > 0) await _store.AppendAsync(added, ct);
        if (_failuresDirty) await _store.SaveFailuresAsync(_scope, _failures, ct);
        _failuresDirty = false;
        return added;
    }
}
