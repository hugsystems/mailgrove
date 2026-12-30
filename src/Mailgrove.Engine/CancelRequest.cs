namespace Mailgrove.Engine;

/// <summary>
/// Cooperative cancel across processes: the app creates &lt;localData&gt;/cancel.request, the running agent notices it
/// within a second, cancels its run (cursor stays at the last successful flush) and removes the file.
/// </summary>
public static class CancelRequest
{
    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "cancel.request");

    public static void Request(string localDataDir)
    {
        Directory.CreateDirectory(localDataDir);
        // Written completely under a temp name, then moved into place: the watcher never sees a half-written file
        // that is still open for writing (on Windows such a file cannot be deleted, which used to leave the request behind).
        var path = PathFor(localDataDir);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, DateTimeOffset.UtcNow.ToString("O"));
        try { File.Move(tmp, path, overwrite: true); }
        catch { AtomicFile.TryDelete(tmp); throw; }
    }

    /// <summary>Removes a stale request (call at start of a run, before watching).</summary>
    public static void Clear(string localDataDir) => AtomicFile.TryDelete(PathFor(localDataDir));

    /// <summary>
    /// For the import worker, which runs on for hours: takes a request that was made after <paramref name="sinceUtc"/>. An older one was meant for
    /// something else and is left alone. True once the request file is really gone.
    /// </summary>
    public static bool TryTake(string localDataDir, DateTime sinceUtc)
    {
        var path = PathFor(localDataDir);
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < sinceUtc) return false;
        AtomicFile.TryDelete(path);
        return !File.Exists(path);
    }

    /// <summary>Polls for the request file until <paramref name="stop"/> is cancelled; on request cancels <paramref name="target"/>.</summary>
    public static Task WatchAsync(string localDataDir, CancellationTokenSource target, TimeSpan interval, CancellationToken stop) =>
        Task.Run(async () =>
        {
            var path = PathFor(localDataDir);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (File.Exists(path))
                    {
                        // Cancel only once the request file is really gone; a failed delete (sharing violation) is
                        // retried on the next poll, otherwise the stale request would cancel the next run as well.
                        AtomicFile.TryDelete(path);
                        if (!File.Exists(path))
                        {
                            target.Cancel();
                            return;
                        }
                    }
                    await Task.Delay(interval, stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
}
