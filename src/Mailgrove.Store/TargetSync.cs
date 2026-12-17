using Mailgrove.Localization;
namespace Mailgrove.Store;

// Types of the "Refill" (sync) of storage targets and of the per-target copy status (package S2).
// ReplicatedArchiveStore implements them; the Engine and the app only see these records.

/// <summary>
/// What one target holds and what it still lacks compared with the other targets of the same archive. Taken from the journal
/// and the pack list only (no deep verify), so it is cheap enough to show in the settings page.
/// </summary>
public sealed record TargetCopyState(
    StoreTarget Target, bool Reachable, string? Error, bool ForeignArchive, bool HasArchive,
    int Messages, int Packs, long Bytes,
    int TotalMessages, int TotalPacks, long TotalBytes,
    int MissingMessages, int MissingPacks, long MissingBytes)
{
    /// <summary>Reachable, no foreign archive, nothing missing.</summary>
    public bool Complete => Reachable && !ForeignArchive && Error is null && MissingPacks == 0;
}

public sealed record SyncOptions
{
    /// <summary>Only fill this target (null = every reachable target that lacks something).</summary>
    public string? TargetId { get; init; }
    /// <summary>Only copy from this target (null = the first target that has the pack, local ones first).</summary>
    public string? SourceId { get; init; }
    /// <summary>Only report what would be copied; nothing is written to any target.</summary>
    public bool DryRun { get; init; }
    /// <summary>Waits between the attempts to copy one pack after a network error. After the last one the pack stays "missing".</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    /// <summary>Pause after every copied pack (test aid: makes a cancel in the middle of a sync reproducible).</summary>
    public TimeSpan PackDelay { get; init; }
}

/// <summary>Progress of the copy to one target: counts are per target; bytes are the bytes of the pack files.</summary>
public sealed record SyncProgress(string TargetId, string TargetName, int PacksDone, int PacksTotal, long BytesDone, long BytesTotal,
    int MessagesDone, string? CurrentPack);

public sealed record TargetSyncResult(
    StoreTarget Target, int PacksMissing, int MessagesMissing, long BytesMissing,
    int PacksCopied, int MessagesCopied, long BytesCopied,
    IReadOnlyList<string> Failed, string? Error, bool Cancelled, IReadOnlyList<string> Planned, bool Unreachable = false)
{
    /// <summary>Nothing went wrong and the copy was not stopped.</summary>
    public bool Ok => Error is null && Failed.Count == 0 && !Cancelled;
    /// <summary>Packs that are still missing after this sync (a dry run copies nothing).</summary>
    public int PacksStillMissing => PacksMissing - PacksCopied;
}

public sealed record SyncReport(IReadOnlyList<TargetSyncResult> Targets, bool Cancelled, bool DryRun)
{
    public bool Ok => !Cancelled && Targets.All(t => t.Ok);
    public int PacksCopied => Targets.Sum(t => t.PacksCopied);
    public int MessagesCopied => Targets.Sum(t => t.MessagesCopied);
    public long BytesCopied => Targets.Sum(t => t.BytesCopied);
    public int PacksMissing => Targets.Sum(t => t.PacksMissing);
}

/// <summary>Check result of one copy of the archive. <see cref="UniqueMessages"/> counts the messages this copy holds (each hash once).</summary>
/// <param name="ChainProblemCount">How many of the last <paramref name="Problems"/> come from the GoBD chain check (added by the engine). They are reported
/// and make <c>verify</c> exit with 1, but they do not pause deleting from the source: a chain can break without tampering. Pack problems do.</param>
public sealed record TargetVerifyResult(StoreTarget Target, bool Reachable, int Packs, int Messages, int UniqueMessages, IReadOnlyList<string> Problems, int ChainProblemCount = 0)
{
    public bool Ok => Reachable && Problems.Count == 0;

    /// <summary>The problems of the archive files themselves (hash mismatch, missing or unreadable file): these keep deleting paused.</summary>
    public IReadOnlyList<string> PackProblems => ChainProblemCount <= 0 ? Problems : Problems.Take(Math.Max(0, Problems.Count - ChainProblemCount)).ToList();
}

/// <summary>Per-target check plus the number of different messages over all copies (the sum over the copies looks like duplicates).</summary>
public sealed record ReplicaVerifyReport(IReadOnlyList<TargetVerifyResult> Targets, int UniqueMessages)
{
    public bool Ok => Targets.All(t => t.Ok);
}

/// <summary>Several storage targets as seen by sync, copy status and per-target verify (implemented by <see cref="ReplicatedArchiveStore"/>).</summary>
public interface IReplicaStore : IAsyncDisposable
{
    Task<IReadOnlyList<TargetCopyState>> GetCopyStatesAsync(CancellationToken ct);
    Task<SyncReport> SyncAsync(SyncOptions options, IProgress<SyncProgress>? progress, CancellationToken ct);
    Task<ReplicaVerifyReport> VerifyPerTargetAsync(bool deep, CancellationToken ct);

    // ---- W4 P3: check of single packs (sample, slice with cursor, throttled), one pack target at a time

    /// <summary>The active pack targets (local folders and shares; IMAP targets have no packs).</summary>
    IReadOnlyList<StoreTarget> PackTargets => [];

    /// <summary>The packs of one target (cheap, opens no pack); null when the target is not reachable.</summary>
    Task<IReadOnlyList<PackFileInfo>?> ListPacksAsync(string targetId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Checks the packs selected by <paramref name="options"/> of one pack target.</summary>
    Task<TargetPackVerify> VerifyTargetPacksAsync(string targetId, PackVerifyOptions options, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Check of some packs of one target: the per-target result for reports plus the pack details (bytes, cursor, speed).</summary>
public sealed record TargetPackVerify(TargetVerifyResult Result, PackVerifyResult? Packs);

/// <summary>What a folder looks like before it becomes a storage target.</summary>
public enum TargetFolderKind
{
    /// <summary>The folder does not exist yet (it is created with the first copy).</summary>
    Missing,
    /// <summary>Exists and is empty.</summary>
    Empty,
    /// <summary>Holds a Mailgrove archive.</summary>
    Archive,
    /// <summary>Holds other files and no archive.</summary>
    ForeignFiles,
    /// <summary>Not reachable or not readable.</summary>
    Unreadable,
}

public sealed record TargetFolderInfo(TargetFolderKind Kind, string? ArchiveId, string? SetId, string? Message);

/// <summary>Reads the state of a folder without writing anything.</summary>
public static class TargetFolderProbe
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = StoreJson.Options;

    public static TargetFolderInfo Inspect(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return new(TargetFolderKind.Missing, null, null, null);
            var format = Path.Combine(path, "format.json");
            if (File.Exists(format))
            {
                var info = System.Text.Json.JsonSerializer.Deserialize<FormatInfo>(File.ReadAllText(format), Options);
                if (info is null || info.Format is not ("mailtresor" or "mailgrove"))
                    return new(TargetFolderKind.ForeignFiles, null, null, Loc.Get("Replica.FormatNotOurs"));
                return new(TargetFolderKind.Archive, info.ArchiveId, info.EffectiveSetId, null);
            }
            // Own test folders of "Test storage location" do not count as content.
            var any = Directory.EnumerateFileSystemEntries(path)
                .Any(e => !Path.GetFileName(e).StartsWith(".mailgrove-storagetest-", StringComparison.Ordinal));
            return any
                ? new(TargetFolderKind.ForeignFiles, null, null, Loc.Get("Replica.FolderHasFiles"))
                : new(TargetFolderKind.Empty, null, null, null);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return new(TargetFolderKind.ForeignFiles, null, null, Loc.Format("Store.FormatUnreadable", ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(TargetFolderKind.Unreadable, null, null, ex.Message);
        }
    }
}
