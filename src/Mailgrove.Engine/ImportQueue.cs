using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>U6: where an entry of the import queue stands. Finished imports leave the queue (they are in the run history).</summary>
public enum ImportQueueState { Waiting, Running, Paused }

/// <summary>One PST import in the queue. <see cref="ImportId"/> is the id of the import entry in the settings; a file is queued at most once.</summary>
public sealed record ImportQueueEntry
{
    public required string ImportId { get; init; }
    public required string PstFilePath { get; init; }
    public required string DisplayName { get; init; }
    public string? Address { get; init; }
    public ImportQueueState State { get; init; } = ImportQueueState.Waiting;
    public DateTimeOffset AddedAt { get; init; }
    /// <summary>Known from the analysis in the dialog (0 when the import was queued from the command line without one).</summary>
    public long TotalMails { get; init; }
    public long TotalBytes { get; init; }
    /// <summary>Only a time range (both inclusive, local days); null = the whole file.</summary>
    public DateOnly? RangeFrom { get; init; }
    public DateOnly? RangeTo { get; init; }
    public long Processed { get; init; }
    /// <summary>Start of the current run segment and the mails done by then: the base of the remaining-time estimate.</summary>
    public DateTimeOffset? SegmentStartedAt { get; init; }
    public long SegmentStartProcessed { get; init; }
    /// <summary>Why an entry was paused by the worker (failed, storage not reachable). Null otherwise.</summary>
    public string? Message { get; init; }
}

/// <summary>The persisted queue (<c>import-queue.json</c>). <see cref="CompletedInBatch"/> counts the imports finished since the queue was last empty ("2 of 3").</summary>
public sealed record ImportQueueSnapshot
{
    public int Version { get; init; } = 1;
    public int CompletedInBatch { get; init; }
    public IReadOnlyList<ImportQueueEntry> Entries { get; init; } = [];
    /// <summary>
    /// The queue file was damaged: the name under which it was put aside, so that app and command line can say so. Goes away when the queue was
    /// filled again and has run empty.
    /// </summary>
    public string? DamagedCopy { get; init; }

    public ImportQueueEntry? Running => Entries.FirstOrDefault(e => e.State == ImportQueueState.Running);
    public ImportQueueEntry? Find(string id) => Entries.FirstOrDefault(e => e.ImportId.Equals(id, StringComparison.OrdinalIgnoreCase));
    /// <summary>Entries that still count in "x of y": running, waiting and paused ones plus the finished ones of this batch.</summary>
    public int BatchTotal => CompletedInBatch + Entries.Count;
    /// <summary>Number of the import that runs now (or runs next): finished ones + 1.</summary>
    public int BatchPosition => Math.Min(CompletedInBatch + 1, Math.Max(1, BatchTotal));
}

/// <param name="Added">False: the import was in the queue already.</param>
/// <param name="RangeChanged">It was in the queue with another time range and has the new one now.</param>
/// <param name="RefusedRunning">It runs right now with another time range: nothing was changed.</param>
public sealed record ImportEnqueueResult(ImportQueueEntry Entry, bool Added, bool RangeChanged = false, bool RefusedRunning = false);

/// <summary>
/// The queue file in the local data folder. App, agent and the command line all change it, so every change is one read-modify-write under a
/// lock file; the file itself is swapped in one step, so a reader never sees half of it or none. FIFO = the order of the entries.
/// Another program (virus scanner, backup) may hold the file for a moment: that is an <see cref="IOException"/> or
/// <see cref="UnauthorizedAccessException"/> after a short wait, never an empty queue.
/// </summary>
public sealed class ImportQueueStore
{
    public const string FileName = "import-queue.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _path;
    private readonly string _lockPath;
    private readonly TimeProvider _clock;

    /// <param name="readWait">With <paramref name="editWait"/>: how long this caller waits for a file that somebody else holds (default: 0.5 s to read, 15 s to change something). The window waits less.</param>
    public ImportQueueStore(string localDataDir, TimeProvider? clock = null, TimeSpan? readWait = null, TimeSpan? editWait = null)
    {
        _readWait = readWait ?? TimeSpan.FromMilliseconds(500);
        _editWait = editWait ?? TimeSpan.FromSeconds(15);
        Directory.CreateDirectory(localDataDir);
        _path = Path.Combine(localDataDir, FileName);
        _lockPath = _path + ".lock";
        _clock = clock ?? TimeProvider.System;
        Dir = localDataDir;
    }

    public string Dir { get; }

    private readonly TimeSpan _readWait, _editWait;

    /// <summary>The file is held by somebody else right now: not damaged, not gone. Look again later.</summary>
    internal static bool IsBusy(Exception ex) => ex is IOException or UnauthorizedAccessException;

    /// <summary>The queue as it is now. Throws when the file stays locked (see <see cref="TryRead"/>).</summary>
    public ImportQueueSnapshot Read()
    {
        var deadline = DateTime.UtcNow + _readWait;
        try { return Load(deadline, editing: false); }
        catch (JsonException)
        {
            using var gate = Lock(DateTime.UtcNow + _readWait);
            return LoadOrPutAside(deadline);
        }
    }

    /// <summary>False when the file is locked right now; then nothing is known about the queue.</summary>
    public bool TryRead(out ImportQueueSnapshot snapshot)
    {
        try { snapshot = Read(); return true; }
        catch (Exception ex) when (IsBusy(ex)) { snapshot = new ImportQueueSnapshot(); return false; }
    }

    private ImportQueueSnapshot Load(DateTime deadline, bool editing)
    {
        while (true)
        {
            try
            {
                string text;
                using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs)) text = reader.ReadToEnd();
                var s = JsonSerializer.Deserialize<ImportQueueSnapshot>(text, Json);
                return s?.Entries is null || s.Entries.Any(e => e is null) ? throw new JsonException("no entries") : s;
            }
            catch (FileNotFoundException)
            {
                // Nobody changes the queue: there is none. While somebody does, the file may be about to appear.
                if (editing || !File.Exists(_lockPath) && !File.Exists(_path) || DateTime.UtcNow >= deadline) return new ImportQueueSnapshot();
            }
            catch (Exception ex) when (IsBusy(ex) && DateTime.UtcNow < deadline) { }
            Thread.Sleep(20);
        }
    }

    /// <summary>Under the lock: a file that can be read but holds no queue is kept under another name, and the new, empty queue remembers it.</summary>
    private ImportQueueSnapshot LoadOrPutAside(DateTime deadline)
    {
        try { return Load(deadline, editing: true); }
        catch (JsonException)
        {
            var name = $"import-queue.damaged-{_clock.GetUtcNow().UtcDateTime:yyyyMMdd-HHmmssfff}.json";
            File.Move(_path, Path.Combine(Dir, name));   // fails: the damaged file stays and nothing is written over it
            var empty = new ImportQueueSnapshot { DamagedCopy = name };
            Save(empty, deadline);
            return empty;
        }
    }

    private void Save(ImportQueueSnapshot s, DateTime deadline) => Contracts.AtomicFile.Swap(_path, JsonSerializer.Serialize(s, Json), deadline);

    /// <summary>Applies <paramref name="change"/> to the current queue under the lock and saves the result. Throws when the file stays locked: nothing was changed then.</summary>
    private T Edit<T>(Func<ImportQueueSnapshot, (ImportQueueSnapshot Next, T Result)> change, TimeSpan? wait = null)
    {
        var deadline = DateTime.UtcNow + (wait ?? _editWait);
        using var gate = Lock(deadline);
        var current = LoadOrPutAside(deadline);
        var (next, result) = change(current);
        if (ReferenceEquals(next, current)) return result;
        if (next.Entries.Count == 0) next = next with { CompletedInBatch = 0, DamagedCopy = null };
        Save(next, deadline);
        return result;
    }

    private FileStream Lock(DateTime deadline)
    {
        while (true)
        {
            try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception ex) when (IsBusy(ex) && DateTime.UtcNow < deadline) { Thread.Sleep(20); }
        }
    }

    /// <summary>
    /// Adds the import at the end. The same import again keeps its place (a paused one is not resumed here); another time range replaces the old
    /// one and the import begins again with it (what is archived is recognised). Only an import that runs right now keeps its range: refused.
    /// </summary>
    public ImportEnqueueResult Enqueue(string importId, string pstFilePath, string displayName, string? address, long totalMails = 0, long totalBytes = 0,
        DateOnly? rangeFrom = null, DateOnly? rangeTo = null) =>
        Edit(s =>
        {
            if (s.Find(importId) is { } existing)
            {
                var otherRange = existing.RangeFrom != rangeFrom || existing.RangeTo != rangeTo;
                // "Running" without a living worker is what a crash left behind.
                if (otherRange && existing.State == ImportQueueState.Running && ImportWorkerLock.IsHeld(Dir))
                    return (s, new ImportEnqueueResult(existing, false, RefusedRunning: true));
                var updated = existing with
                {
                    Address = address ?? existing.Address, PstFilePath = pstFilePath, DisplayName = displayName,
                    TotalMails = totalMails > 0 ? totalMails : existing.TotalMails, TotalBytes = totalBytes > 0 ? totalBytes : existing.TotalBytes,
                };
                if (otherRange)
                    updated = updated with
                    {
                        RangeFrom = rangeFrom, RangeTo = rangeTo, Processed = 0, SegmentStartedAt = null, SegmentStartProcessed = 0,
                        State = existing.State == ImportQueueState.Running ? ImportQueueState.Waiting : existing.State,
                    };
                return (s with { Entries = s.Entries.Select(e => ReferenceEquals(e, existing) ? updated : e).ToList() }, new ImportEnqueueResult(updated, false, otherRange));
            }
            var entry = new ImportQueueEntry
            {
                ImportId = importId, PstFilePath = pstFilePath, DisplayName = displayName, Address = address,
                AddedAt = _clock.GetUtcNow(), TotalMails = totalMails, TotalBytes = totalBytes, RangeFrom = rangeFrom, RangeTo = rangeTo,
            };
            return (s with { Entries = [.. s.Entries, entry] }, new ImportEnqueueResult(entry, true));
        });

    /// <summary>Takes an entry out of the queue: cancel (it runs now: the worker stops it) or remove (it waits). Null when it is not queued.</summary>
    public ImportQueueEntry? Remove(string importId) =>
        Edit(s => s.Find(importId) is { } e ? (s with { Entries = s.Entries.Where(x => !ReferenceEquals(x, e)).ToList() }, e) : (s, null));

    public bool Pause(string importId) => SetState(importId, ImportQueueState.Paused, null, from: s => s != ImportQueueState.Paused);

    /// <summary>A paused entry waits again at its old place.</summary>
    public bool Resume(string importId) => SetState(importId, ImportQueueState.Waiting, null, from: s => s == ImportQueueState.Paused);

    /// <summary>For the worker: running → waiting again (an archive run was first, or the worker was stopped).</summary>
    public bool Requeue(string importId) => SetState(importId, ImportQueueState.Waiting, null, from: s => s == ImportQueueState.Running);

    /// <summary>For the worker: a failed entry stops here and shows why; the user resumes it or removes it.</summary>
    public bool Park(string importId, string message) => SetState(importId, ImportQueueState.Paused, message, from: s => s != ImportQueueState.Paused);

    private bool SetState(string id, ImportQueueState state, string? message, Func<ImportQueueState, bool> from) =>
        Edit(s =>
        {
            if (s.Find(id) is not { } e || !from(e.State)) return (s, false);
            var changed = e with { State = state, Message = message, SegmentStartedAt = null, SegmentStartProcessed = 0 };
            return (s with { Entries = s.Entries.Select(x => ReferenceEquals(x, e) ? changed : x).ToList() }, true);
        });

    /// <summary>For the worker at its start: nothing can be running when no worker is (a crash or a reboot left the state behind).</summary>
    public void RecoverAfterRestart() =>
        Edit(s => (s with
        {
            Entries = s.Entries.Select(e => e.State == ImportQueueState.Running ? e with { State = ImportQueueState.Waiting, SegmentStartedAt = null, SegmentStartProcessed = 0 } : e).ToList(),
        }, 0));

    /// <summary>The first waiting entry (paused ones are skipped), or null.</summary>
    public ImportQueueEntry? NextRunnable() => Read().Entries.FirstOrDefault(e => e.State == ImportQueueState.Waiting);

    /// <summary>
    /// There is something for a worker that is about to start: an entry waits, or one is marked as running. Ask only when no worker is alive: then
    /// "running" is what a crash or a reboot left behind, and the new worker takes it up again (<see cref="RecoverAfterRestart"/>).
    /// </summary>
    public bool HasWorkForNewWorker => Read().Entries.Any(e => e.State is ImportQueueState.Waiting or ImportQueueState.Running);

    public bool MarkRunning(string importId) => Start(importId) is not null;

    /// <summary>For the worker: waiting → running. Returns the entry as it is now (its time range may have changed since it was looked up), or null.</summary>
    public ImportQueueEntry? Start(string importId) =>
        Edit(s =>
        {
            if (s.Find(importId) is not { State: ImportQueueState.Waiting } e) return (s, (ImportQueueEntry?)null);
            var changed = e with { State = ImportQueueState.Running, Message = null, SegmentStartedAt = null, SegmentStartProcessed = 0 };
            return (s with { Entries = s.Entries.Select(x => ReferenceEquals(x, e) ? changed : x).ToList() }, changed);
        });

    /// <summary>
    /// Progress of the running entry. It never goes back: a part that has to read the first mails again shows the old number until it is past them,
    /// and the remaining-time estimate counts from there. Never more than the total (a file can hold more items than the analysis counted).
    /// Waits only briefly for the file: the next report comes soon.
    /// </summary>
    public void ReportProgress(string importId, long processed, long? total) =>
        Edit(s =>
        {
            if (s.Find(importId) is not { State: ImportQueueState.Running } e) return (s, 0);
            var totalMails = total is > 0 ? total.Value : e.TotalMails;
            var done = Math.Max(e.Processed, totalMails > 0 ? Math.Min(processed, totalMails) : processed);
            var nothingNewYet = e.SegmentStartedAt is null || done == e.SegmentStartProcessed;
            var changed = e with
            {
                Processed = done,
                TotalMails = totalMails,
                SegmentStartedAt = nothingNewYet ? _clock.GetUtcNow() : e.SegmentStartedAt,
                SegmentStartProcessed = nothingNewYet ? done : e.SegmentStartProcessed,
            };
            return (s with { Entries = s.Entries.Select(x => ReferenceEquals(x, e) ? changed : x).ToList() }, 0);
        }, _readWait);

    /// <summary>The import is finished: it leaves the queue and counts for "x of y".</summary>
    public bool Complete(string importId) =>
        Edit(s => s.Find(importId) is { } e
            ? (s with { Entries = s.Entries.Where(x => !ReferenceEquals(x, e)).ToList(), CompletedInBatch = s.CompletedInBatch + 1 }, true)
            : (s, false));

    /// <summary>Changes the address of a queued import (the settings entry is changed by the caller).</summary>
    public void SetAddress(string importId, string? address) =>
        Edit(s => s.Find(importId) is { } e
            ? (s with { Entries = s.Entries.Select(x => ReferenceEquals(x, e) ? e with { Address = address } : x).ToList() }, 0)
            : (s, 0));
}

/// <summary>
/// "An import worker is alive" as a file held open: there is at most one worker per data folder, and everybody (app, archive run) can
/// ask whether it runs without a process list.
/// </summary>
public sealed class ImportWorkerLock : IDisposable
{
    private readonly FileStream _stream;
    private ImportWorkerLock(FileStream stream) => _stream = stream;

    private static string PathFor(string dir) => Path.Combine(dir, "import-worker.lock");

    public static ImportWorkerLock? TryAcquire(string localDataDir)
    {
        Directory.CreateDirectory(localDataDir);
        for (var attempt = 0; ; attempt++)
        {
            try { return new ImportWorkerLock(new FileStream(PathFor(localDataDir), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            // Somebody who only asks IsHeld has the file open for a moment: that must not keep a new worker from starting.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(20); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public static bool IsHeld(string localDataDir)
    {
        if (!File.Exists(PathFor(localDataDir))) return false;
        try { using var s = new FileStream(PathFor(localDataDir), FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// How an archive run and the import worker avoid each other. They share the run lock, so they can never run together. When an archive run
/// finds an import holding it, it asks the import to step aside: the import stops at once (like a pause, it continues where it stopped),
/// the archive run takes the lock, and the import starts again when the archive run is over.
/// </summary>
public interface IImportYield
{
    /// <summary>An import worker is running (so waiting for the lock makes sense).</summary>
    bool WorkerActive { get; }
    bool YieldRequested { get; }
    void RequestYield();
    void ClearYield();
    /// <summary>The import was asked to step aside and is saving what it has (reported within the last seconds): waiting on makes sense.</summary>
    bool ImportSaving => false;
    /// <summary>For the worker, again and again while it saves after a request.</summary>
    void ReportSaving() { }
}

/// <summary>The request is the file <c>import-yield.request</c> in the local data folder.</summary>
public sealed class FileImportYield(string localDataDir) : IImportYield
{
    private static readonly TimeSpan SavingFresh = TimeSpan.FromSeconds(15);
    private string Path => System.IO.Path.Combine(localDataDir, "import-yield.request");
    private string SavingPath => System.IO.Path.Combine(localDataDir, "import-yield.saving");
    public bool WorkerActive => ImportWorkerLock.IsHeld(localDataDir);
    /// <summary>A request older than 10 minutes is a leftover of an archive run that died: it is ignored, so imports are never blocked for good.</summary>
    public bool YieldRequested => File.Exists(Path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(Path) < TimeSpan.FromMinutes(10);

    public void RequestYield()
    {
        Directory.CreateDirectory(localDataDir);
        File.WriteAllText(Path, DateTimeOffset.UtcNow.ToString("O"));
    }

    public void ClearYield()
    {
        Contracts.AtomicFile.TryDelete(Path);
        Contracts.AtomicFile.TryDelete(SavingPath);
    }

    public bool ImportSaving => File.Exists(SavingPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(SavingPath) < SavingFresh;

    public void ReportSaving()
    {
        try { File.WriteAllText(SavingPath, DateTimeOffset.UtcNow.ToString("O")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next report comes in a moment */ }
    }
}
