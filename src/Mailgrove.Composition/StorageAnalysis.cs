using Mailgrove.Localization;
using System.Globalization;
using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Free and total space of the volume or share a path is on.</summary>
public sealed record DiskSpaceInfo(long FreeBytes, long TotalBytes);

public static class DiskSpace
{
    /// <summary>
    /// Space of the volume (also for UNC paths). A folder that does not exist yet is answered by its nearest existing parent
    /// (the share root at the latest). Null if Windows cannot tell.
    /// </summary>
    public static DiskSpaceInfo? TryGet(string path)
    {
        try
        {
            var p = path.Trim().TrimEnd('\\', '/');
            while (p.Length > 0 && !Directory.Exists(p))
            {
                var parent = Path.GetDirectoryName(p);
                if (string.IsNullOrEmpty(parent) || parent == p) return null;
                p = parent;
            }
            if (p.Length == 0) return null;
            var probe = p.EndsWith('\\') ? p : p + "\\";
            return GetDiskFreeSpaceEx(probe, out var free, out var total, out _) ? new DiskSpaceInfo(free, total) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long freeBytesAvailable, out long totalBytes, out long totalFreeBytes);
}

public enum NewTargetState
{
    /// <summary>Empty folder: a new copy of the archive.</summary>
    New,
    /// <summary>Holds this archive already (same archive set): it is completed.</summary>
    ExistingArchive,
    /// <summary>Holds another Mailgrove archive: refused, nothing is overwritten or mixed.</summary>
    ForeignArchive,
    /// <summary>Holds files that are not an archive: allowed with a warning and a suggested subfolder.</summary>
    ForeignFiles,
    Unreachable,
}

/// <summary>What the dialog "Add storage location" shows after a successful connection test.</summary>
public sealed record StorageAnalysis
{
    public required StorageTarget Target { get; init; }
    public NewTargetState State { get; init; }
    public string? Message { get; init; }
    public string? SuggestedPath { get; init; }

    // size of the archive (its largest existing copy) and what this target lacks
    public int ArchivePacks { get; init; }
    public int ArchiveMessages { get; init; }
    public long ArchiveBytes { get; init; }
    public int MissingPacks { get; init; }
    public int MissingMessages { get; init; }
    public long MissingBytes { get; init; }

    // space at the target (null = Windows cannot tell)
    public long? FreeBytes { get; init; }
    public long? TotalBytes { get; init; }
    /// <summary>Missing bytes plus a 10 % reserve.</summary>
    public long RequiredFreeBytes { get; init; }
    public bool EnoughSpace { get; init; } = true;
    public string? SpaceWarning { get; init; }

    // measured by the connection test
    public double? WriteMegabytesPerSecond { get; init; }
    public double? ReadMegabytesPerSecond { get; init; }
    /// <summary>Copy plus read back at the measured rates; null without a measurement.</summary>
    public TimeSpan? EstimatedDuration { get; init; }

    /// <summary>The target may be added (not for an unreachable one or one with a foreign archive).</summary>
    public bool CanAdd { get; init; }
    /// <summary>Adding is possible but only after an explicit confirmation (not enough space).</summary>
    public bool RequiresConfirmationToAdd { get; init; }
    /// <summary>"Add and copy now" is offered: something is missing, the target takes it and there is room.</summary>
    public bool CanCopy { get; init; }
}

/// <summary>
/// Looks at a target that is about to be added: how big the archive is, what the target lacks, how much room it has, how long the
/// copy will take, whether it already holds an archive. It writes nothing anywhere (no folder is created, no pack is opened).
/// </summary>
public static class StorageAnalyzer
{
    public const double ReserveFactor = 1.10;

    /// <param name="test">Result of the connection test that was just run; its write and read rate give the time estimate.</param>
    /// <param name="measure">Only used when <paramref name="test"/> has no rate: measures with a small probe file.</param>
    /// <param name="diskSpace">Replaced in tests; default <see cref="DiskSpace.TryGet"/>.</param>
    public static async Task<StorageAnalysis> AnalyzeAsync(StorageTarget candidate, AppSettings settings, ICredentialStore credentials,
        StorageTestReport? test, Func<StorageTarget, CancellationToken, Task<StorageTestReport?>>? measure,
        Func<string, DiskSpaceInfo?>? diskSpace, CancellationToken ct)
    {
        var path = candidate.Path.Trim();
        using var connections = new StorageConnections(credentials);
        // Only pack targets are compared (an IMAP target is filled from them and never read, A3).
        var existing = settings.ActiveStorages()
            .Where(t => t.IsPackTarget && t.Id != candidate.Id && !string.Equals(t.Path.Trim().TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            .Select((t, i) => (t, i)).OrderBy(x => x.t.Kind == StorageKind.LocalFolder ? 0 : 1).ThenBy(x => x.i).Select(x => x.t).ToList();

        if (candidate.IsImap && StorageValidation.FirstProblem(candidate) is { } invalid)
            return new StorageAnalysis { Target = candidate, State = NewTargetState.Unreachable, CanAdd = false, Message = invalid };
        if (candidate.IsImap && existing.Count == 0)
            return new StorageAnalysis
            {
                Target = candidate, State = NewTargetState.Unreachable, CanAdd = false,
                Message = Loc.Get("Analysis.ImapNeedsFolder"),
            };

        var prepared = await Task.Run(() =>
        {
            foreach (var t in existing) connections.PrepareOne(t, createFolder: false);
            return connections.PrepareOne(candidate, createFolder: false);
        }, CancellationToken.None).ConfigureAwait(false);
        if (!prepared.Ready)
            return new StorageAnalysis
            {
                Target = candidate, State = NewTargetState.Unreachable, CanAdd = false,
                Message = prepared.Message ?? Loc.Get("Analysis.Unreachable"),
            };

        var folder = candidate.IsImap ? new TargetFolderInfo(TargetFolderKind.Empty, null, null, null) : TargetFolderProbe.Inspect(path);
        if (folder.Kind == TargetFolderKind.Unreadable)
            return new StorageAnalysis { Target = candidate, State = NewTargetState.Unreachable, CanAdd = false, Message = Loc.Format("Analysis.FolderUnreadable", folder.Message) };

        // The candidate comes last: the archive of the existing targets decides which archive "ours" is.
        var all = existing.Select(t => StoreTargets.ToStoreTarget(t, credentials))
            .Append(StoreTargets.ToStoreTarget(candidate with { Path = candidate.IsImap ? candidate.Path : path }, credentials)).ToList();
        await using var view = ReplicatedArchiveStore.CreateView(all, settings.LocalDataDir, StoreTargets.AccountNames(settings));
        var states = await view.GetCopyStatesAsync(ct).ConfigureAwait(false);
        var self = states.First(s => s.Target.Id == candidate.Id);
        var others = states.Where(s => s.Target.Id != candidate.Id && !s.Target.IsImap && s.Reachable && !s.ForeignArchive && s.HasArchive).ToList();

        if (candidate.IsImap)
        {
            // "Packs" of an IMAP target count mail copies (one mail in two folders is two); there is no folder whose free space could be read.
            var copies = self.MissingPacks;
            var message = !self.Reachable
                ? self.Error ?? Loc.Get("Analysis.ImapUnreachable")
                : copies == 0
                    ? Loc.Format("Analysis.ImapNothing", candidate.ImapBaseFolder)
                    : Loc.Format("Analysis.ImapCopies", candidate.ImapBaseFolder, copies, Size(self.MissingBytes));
            return new StorageAnalysis
            {
                Target = candidate,
                State = self.Reachable ? NewTargetState.New : NewTargetState.Unreachable,
                Message = message,
                ArchivePacks = self.TotalPacks,
                ArchiveMessages = self.TotalMessages,
                ArchiveBytes = self.TotalBytes,
                MissingPacks = copies,
                MissingMessages = self.MissingMessages,
                MissingBytes = self.MissingBytes,
                EnoughSpace = true,
                CanAdd = self.Reachable,
                CanCopy = self.Reachable && copies > 0,
            };
        }
        var largest = others.OrderByDescending(s => s.Bytes).FirstOrDefault();

        // Rates from the test that was just run; a probe only if there is none.
        var write = test?.WriteMegabytesPerSecond;
        var read = test?.ReadMegabytesPerSecond;
        if (write is null && measure is not null)
        {
            var probe = await measure(candidate, ct).ConfigureAwait(false);
            write = probe?.WriteMegabytesPerSecond;
            read = probe?.ReadMegabytesPerSecond;
        }

        var state = self.ForeignArchive ? NewTargetState.ForeignArchive
            : folder.Kind == TargetFolderKind.Archive ? NewTargetState.ExistingArchive
            : folder.Kind == TargetFolderKind.ForeignFiles ? NewTargetState.ForeignFiles
            : NewTargetState.New;

        var missingPacks = state == NewTargetState.ForeignArchive ? 0 : self.MissingPacks;
        var missingBytes = state == NewTargetState.ForeignArchive ? 0 : self.MissingBytes;
        var missingMessages = state == NewTargetState.ForeignArchive ? 0 : self.MissingMessages;

        var space = (diskSpace ?? DiskSpace.TryGet)(path);
        var required = (long)Math.Ceiling(missingBytes * ReserveFactor);
        var enough = space is null || space.FreeBytes >= required;
        string? spaceWarning = null;
        if (space is null) spaceWarning = Loc.Get("Analysis.SpaceUnknown");
        else if (!enough)
            spaceWarning = Loc.Format("Analysis.NoSpace", Size(space.FreeBytes), Size(missingBytes), Size(required));

        TimeSpan? duration = null;
        if (write is > 0 && missingBytes > 0)
        {
            var mb = missingBytes / (1024.0 * 1024.0);
            duration = TimeSpan.FromSeconds(mb / write.Value + mb / (read is > 0 ? read.Value : write.Value));
        }

        var canAdd = state != NewTargetState.ForeignArchive;
        var suggested = state == NewTargetState.ForeignFiles ? Path.Combine(path, "Mailgrove") : null;
        return new StorageAnalysis
        {
            Target = candidate,
            State = state,
            Message = MessageFor(state, self, others.Count > 0, missingPacks, suggested),
            SuggestedPath = suggested,
            ArchivePacks = largest?.Packs ?? self.Packs,
            ArchiveMessages = state == NewTargetState.ForeignArchive ? 0 : Math.Max(self.TotalMessages, 0),
            ArchiveBytes = largest?.Bytes ?? self.Bytes,
            MissingPacks = missingPacks,
            MissingMessages = missingMessages,
            MissingBytes = missingBytes,
            FreeBytes = space?.FreeBytes,
            TotalBytes = space?.TotalBytes,
            RequiredFreeBytes = required,
            EnoughSpace = enough,
            SpaceWarning = spaceWarning,
            WriteMegabytesPerSecond = write,
            ReadMegabytesPerSecond = read,
            EstimatedDuration = duration,
            CanAdd = canAdd,
            RequiresConfirmationToAdd = canAdd && !enough,
            CanCopy = canAdd && enough && missingPacks > 0,
        };
    }

    private static string MessageFor(NewTargetState state, TargetCopyState self, bool existingArchive, int missingPacks, string? suggested)
    {
        var packs = Loc.Plural("Analysis.FilesMissing", missingPacks);
        return state switch
        {
            NewTargetState.ForeignArchive =>
                Loc.Get("Analysis.Foreign"),
            NewTargetState.ExistingArchive when !existingArchive =>
                Loc.Format("Analysis.ExistingOnly", self.Messages),
            NewTargetState.ExistingArchive when missingPacks == 0 =>
                Loc.Get("Analysis.Complete"),
            NewTargetState.ExistingArchive =>
                Loc.Format("Analysis.Completes", packs),
            NewTargetState.ForeignFiles =>
                Loc.Format("Analysis.ForeignFiles", suggested),
            _ when missingPacks == 0 => Loc.Get("Analysis.EmptyNothing"),
            _ => Loc.Get("Analysis.EmptyNew"),
        };
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024L * 1024 => $"{(bytes / 1024.0).ToString("0", Loc.Culture)} KB",
        < 1024L * 1024 * 1024 => $"{(bytes / (1024.0 * 1024)).ToString("0.#", Loc.Culture)} MB",
        _ => $"{(bytes / (1024.0 * 1024 * 1024)).ToString("0.#", Loc.Culture)} GB",
    };

}
