using Mailgrove.Localization;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>What is known about one storage target: reachable right now and when it last confirmed an archive run.</summary>
public sealed record StorageStatus(StorageTarget Target, bool Reachable, DateTimeOffset? LastConfirmedAt, string? Message);

/// <summary>Persisted per target in &lt;localData&gt;\storage-status.json (written by the run, read by the app).</summary>
public sealed record StorageStatusEntry(DateTimeOffset? LastConfirmedAt, DateTimeOffset? LastCheckedAt, string? LastError);

public static class StorageStatusFile
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "storage-status.json");

    public static IReadOnlyDictionary<string, StorageStatusEntry> Read(string localDataDir)
    {
        try
        {
            var path = PathFor(localDataDir);
            if (!File.Exists(path)) return new Dictionary<string, StorageStatusEntry>();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, StorageStatusEntry>>(fs, Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, StorageStatusEntry>();
        }
    }

    /// <summary>Records the outcome of a flush: a target that took part successfully is "confirmed now".</summary>
    public static void Update(string localDataDir, IEnumerable<TargetFlushInfo> flush, TimeProvider? clock = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var all = Read(localDataDir).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var f in flush)
        {
            all.TryGetValue(f.Target.Id, out var old);
            all[f.Target.Id] = new StorageStatusEntry(f.Ok ? now : old?.LastConfirmedAt, now, f.Ok ? null : f.Error);
        }
        try
        {
            Directory.CreateDirectory(localDataDir);
            var path = PathFor(localDataDir);
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, Options));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Status display only: never fails a run.
        }
    }
}

/// <summary>
/// Reachability of the configured targets (status bar, settings list, "nothing reachable" check of a run).
/// The <c>...Async</c> methods never block their caller; the synchronous forms exist for the agent and CLI only and must not run on the UI thread.
/// </summary>
public static class StorageProbe
{
    public static async Task<IReadOnlyList<StorageStatus>> CheckAsync(AppSettings settings, StorageConnections connections, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var targets = settings.Storages.Count > 0 ? settings.Storages : settings.ActiveStorages();
        var confirmed = await Task.Run(() => StorageStatusFile.Read(settings.LocalDataDir), ct).ConfigureAwait(false);
        var tasks = targets.Select(async t =>
        {
            var prep = t.Enabled ? await connections.CheckReachableAsync(t, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false) : new StoragePreparation(t, false, "Deaktiviert.");
            confirmed.TryGetValue(t.Id, out var entry);
            return new StorageStatus(t, prep.Ready, entry?.LastConfirmedAt, prep.Message);
        }).ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(timeout ?? TimeSpan.FromSeconds(45), ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* the targets that did not answer in time are reported below */ }
        catch (Exception) when (!ct.IsCancellationRequested) { /* a failed probe is reported per target below */ }
        return tasks.Select((task, i) => task.IsCompletedSuccessfully
            ? task.Result
            : new StorageStatus(targets[i], false, null, Loc.Get("Status.NoAnswer"))).ToList();
    }

    public static IReadOnlyList<StorageStatus> Check(AppSettings settings, StorageConnections connections, TimeSpan? timeout = null) =>
        Task.Run(() => CheckAsync(settings, connections, timeout)).GetAwaiter().GetResult();

    /// <summary>
    /// True if at least one enabled <b>pack</b> target (local folder, share) can be reached (a run with nothing reachable is not started).
    /// An IMAP target alone does not make a run possible: it is only a mirror (A3).
    /// </summary>
    public static async Task<bool> AnyReachableAsync(AppSettings settings, StorageConnections connections, TimeSpan? timeout = null, CancellationToken ct = default) =>
        (await CheckAsync(new AppSettings { Storages = settings.ActiveStorages().Where(t => t.IsPackTarget).ToList(), LocalDataDir = settings.LocalDataDir }, connections, timeout, ct).ConfigureAwait(false))
            .Any(s => s.Reachable);

    public static bool AnyReachable(AppSettings settings, StorageConnections connections, TimeSpan? timeout = null) =>
        Task.Run(() => AnyReachableAsync(settings, connections, timeout)).GetAwaiter().GetResult();

    /// <summary>Plain existence check of the enabled pack targets (connections are already established by the store); true as soon as one answers.</summary>
    public static async Task<bool> AnyPathReachableAsync(AppSettings settings, TimeSpan timeout, CancellationToken ct = default)
    {
        var pending = settings.ActiveStorages().Where(t => t.IsPackTarget).Select(t => Task.Run(() => Directory.Exists(t.Path.Trim()), ct)).ToList();
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = Task.Delay(timeout, deadlineCts.Token);
        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending.Cast<Task>().Append(deadline)).ConfigureAwait(false);
                if (finished == deadline) return false;
                var done = (Task<bool>)finished;
                if (done.IsCompletedSuccessfully && done.Result) return true;
                pending.Remove(done);
            }
            return false;
        }
        finally { deadlineCts.Cancel(); }
    }

    public static bool AnyPathReachable(AppSettings settings, TimeSpan timeout) =>
        Task.Run(() => AnyPathReachableAsync(settings, timeout)).GetAwaiter().GetResult();

    public static string Describe(AppSettings settings) =>
        string.Join(", ", settings.ActiveStorages().Select(t => $"{t.DisplayName} ({t.Path})"));
}
