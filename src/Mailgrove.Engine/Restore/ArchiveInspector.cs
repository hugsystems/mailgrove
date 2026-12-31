using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

public enum ArchiveInspectionState
{
    /// <summary>A Mailgrove archive that can be restored.</summary>
    Ok,
    /// <summary>The folder does not exist or cannot be reached.</summary>
    Unreachable,
    /// <summary>The folder holds no Mailgrove archive (no format.json, or a format.json of something else).</summary>
    NotAnArchive,
    /// <summary>format.json or the journal is damaged, or the archive is of a newer format.</summary>
    Broken,
    /// <summary>An archive without any email and without a configuration backup: there is nothing to restore.</summary>
    Empty,
}

/// <summary>An account as the archive knows it: from the configuration backup, or from the journal (account id, folders, kind).</summary>
public sealed record ArchiveAccountInfo(string Id, string DisplayName, SourceKind Kind, IReadOnlyList<string> Folders, long Messages, bool FromBackup);

public sealed record ArchiveFormatInfo(string Format, int Version, string? ArchiveId, string? ArchiveSetId, DateTimeOffset? Created);

/// <summary>What the restore summary shows ("Restore an existing archive" before the user presses Restore).</summary>
public sealed record ArchiveInspection
{
    public required ArchiveInspectionState State { get; init; }
    public required string Path { get; init; }
    public string? Message { get; init; }
    public string? ArchiveId { get; init; }
    public string? ArchiveSetId { get; init; }
    public DateTimeOffset? Created { get; init; }
    public long MessageCount { get; init; }
    /// <summary>Number of journal events (the size of the index rebuild, for its progress).</summary>
    public long JournalEvents { get; init; }
    public DateTimeOffset? OldestMessage { get; init; }
    public DateTimeOffset? NewestMessage { get; init; }
    public IReadOnlyList<ArchiveAccountInfo> Accounts { get; init; } = [];
    public bool HasConfigBackup { get; init; }
    public DateTimeOffset? LastBackupAt { get; init; }
    public AppSettings? BackupSettings { get; init; }
    public string? BackupProblem { get; init; }
    public IReadOnlyList<SourceStateHint> StateHints { get; init; } = [];
    /// <summary>Journal lines that could not be read (the restore still works with the others).</summary>
    public int UnreadableJournalLines { get; init; }
    public bool CanRestore => State == ArchiveInspectionState.Ok;
}

/// <summary>
/// Looks at a folder or share that is to be restored, and writes nothing there. Reads format.json, the journal (the same events the
/// index rebuild replays: they carry account, folder and source kind of every message, exactly like the manifests in the packs) and
/// the configuration backup. Foreign or broken folders are recognised here, before anything is written anywhere.
/// </summary>
public static class ArchiveInspector
{
    public const string FormatName = "mailtresor";
    public const string FormatNameAlternative = "mailgrove";
    public const int MaxFormatVersion = 1;

    private static readonly JsonSerializerOptions JournalOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>format.json of a folder, or null if there is none. Throws <see cref="InvalidDataException"/> if it is not ours or damaged.</summary>
    public static ArchiveFormatInfo? ReadFormat(string root)
    {
        var path = System.IO.Path.Combine(root, "format.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var el = doc.RootElement;
            if (el.ValueKind != JsonValueKind.Object) throw new InvalidDataException(Loc.Get("Store.FormatUnknown"));
            string? Str(string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var format = Str("format");
            if (format is not (FormatName or FormatNameAlternative)) throw new InvalidDataException(Loc.Get("Store.FormatUnknown"));
            var version = el.TryGetProperty("version", out var ver) && ver.TryGetInt32(out var n) ? n : 1;
            DateTimeOffset? created = DateTimeOffset.TryParse(Str("created"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var c) ? c : null;
            return new ArchiveFormatInfo(format, version, Str("archiveId"), Str("archiveSetId"), created);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Loc.Format("Store.FormatUnreadable", ex.Message), ex);
        }
    }

    public static async Task<ArchiveInspection> InspectAsync(string path, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var root = path.Trim();
        if (root.Length == 0 || !SafeDirectoryExists(root))
            return Refused(root, ArchiveInspectionState.Unreachable, Loc.Format("Restore.Inspect.Unreachable", root));

        ArchiveFormatInfo? format;
        try
        {
            format = ReadFormat(root);
        }
        catch (InvalidDataException ex)
        {
            return Refused(root, ArchiveInspectionState.NotAnArchive, Loc.Format("Restore.Inspect.NotOurs", root) + " " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refused(root, ArchiveInspectionState.Unreachable, Loc.Format("Restore.Inspect.Unreachable", root) + " " + ex.Message);
        }
        if (format is null)
            return Refused(root, ArchiveInspectionState.NotAnArchive, Loc.Format("Restore.Inspect.NoFormat", root));
        if (format.Version < 1 || format.Version > MaxFormatVersion)
            return Refused(root, ArchiveInspectionState.Broken, Loc.Format("Store.FormatVersion", format.Version), format);

        var journal = await ScanJournalAsync(root, progress, ct);
        if (journal.Error is not null)
            return Refused(root, ArchiveInspectionState.Broken, Loc.Format("Restore.Inspect.JournalBroken", journal.Error), format);
        // A journal that is mostly unreadable is a broken archive, not one with a few torn lines.
        if (journal.Lines > 0 && journal.Unreadable * 2 > journal.Lines)
            return Refused(root, ArchiveInspectionState.Broken, Loc.Format("Restore.Inspect.JournalBroken", journal.Unreadable + " / " + journal.Lines), format);

        var backup = ConfigBackup.ReadLatest(root, out var backupProblem);
        var accounts = MergeAccounts(journal, backup?.Settings);
        var count = Math.Max(0, journal.Added - journal.Hidden.Count);
        var inspection = new ArchiveInspection
        {
            State = ArchiveInspectionState.Ok,
            Path = root,
            ArchiveId = format.ArchiveId,
            ArchiveSetId = string.IsNullOrEmpty(format.ArchiveSetId) ? format.ArchiveId : format.ArchiveSetId,
            Created = format.Created,
            MessageCount = count,
            JournalEvents = journal.Lines - journal.Unreadable,
            OldestMessage = journal.Oldest,
            NewestMessage = journal.Newest,
            Accounts = accounts,
            HasConfigBackup = backup is not null,
            LastBackupAt = backup?.WrittenAt,
            BackupSettings = backup?.Settings,
            BackupProblem = backup is null ? backupProblem : null,
            StateHints = ConfigBackup.ReadStates(root),
            UnreadableJournalLines = (int)Math.Min(int.MaxValue, journal.Unreadable),
        };
        return count == 0 && backup is null
            ? inspection with { State = ArchiveInspectionState.Empty, Message = Loc.Get("Restore.Inspect.Empty") }
            : inspection;
    }

    private static bool SafeDirectoryExists(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static ArchiveInspection Refused(string root, ArchiveInspectionState state, string message, ArchiveFormatInfo? format = null) => new()
    {
        State = state, Path = root, Message = message, ArchiveId = format?.ArchiveId, ArchiveSetId = format?.ArchiveSetId,
    };

    private sealed class JournalScan
    {
        public long Lines, Unreadable, Added;
        public readonly HashSet<string> Hidden = new(StringComparer.Ordinal);   // tombstoned and not seen again
        public DateTimeOffset? Oldest, Newest;
        public string? Error;
        public readonly Dictionary<string, AccountScan> Accounts = new(StringComparer.Ordinal);
    }

    private sealed class AccountScan
    {
        public long Messages;
        public readonly HashSet<string> Folders = new(StringComparer.Ordinal);
        public readonly Dictionary<SourceKind, long> Kinds = [];
    }

    private static async Task<JournalScan> ScanJournalAsync(string root, IProgress<long>? progress, CancellationToken ct)
    {
        var scan = new JournalScan();
        var dir = System.IO.Path.Combine(root, "journal");
        if (!Directory.Exists(dir)) return scan;   // an archive that never flushed: no messages yet
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                {
                    if (line.Length == 0) continue;
                    scan.Lines++;
                    JournalEvent? ev;
                    try { ev = JsonSerializer.Deserialize<JournalEvent>(line, JournalOptions); }
                    catch (JsonException) { ev = null; }
                    if (ev is null) { scan.Unreadable++; continue; }
                    Count(scan, ev);
                    if (scan.Lines % 5000 == 0) progress?.Report(scan.Lines);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            scan.Error = ex.Message;
        }
        progress?.Report(scan.Lines);
        return scan;
    }

    private static void Count(JournalScan scan, JournalEvent ev)
    {
        if (ev.Type == JournalEventType.Tombstoned) { scan.Hidden.Add(ev.Sha256); return; }
        if (ev.Envelope is not { } e) return;
        scan.Hidden.Remove(ev.Sha256);
        if (ev.Type == JournalEventType.Added)
        {
            scan.Added++;
            if (e.Date is { } d)
            {
                if (scan.Oldest is null || d < scan.Oldest) scan.Oldest = d;
                if (scan.Newest is null || d > scan.Newest) scan.Newest = d;
            }
        }
        if (!scan.Accounts.TryGetValue(e.AccountId, out var account)) scan.Accounts[e.AccountId] = account = new AccountScan();
        if (ev.Type == JournalEventType.Added) account.Messages++;
        account.Folders.Add(e.FolderPath);
        account.Kinds[e.Source] = account.Kinds.GetValueOrDefault(e.Source) + 1;
    }

    private static IReadOnlyList<ArchiveAccountInfo> MergeAccounts(JournalScan scan, AppSettings? backup)
    {
        var result = new List<ArchiveAccountInfo>();
        foreach (var a in backup?.Accounts ?? [])
        {
            scan.Accounts.TryGetValue(a.Id, out var seen);
            result.Add(new ArchiveAccountInfo(a.Id, a.DisplayName, a.Kind,
                seen?.Folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList() ?? [], seen?.Messages ?? 0, FromBackup: true));
        }
        foreach (var (id, seen) in scan.Accounts.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (result.Any(r => r.Id == id)) continue;
            var kind = seen.Kinds.Count == 0 ? SourceKind.Imap : seen.Kinds.OrderByDescending(k => k.Value).First().Key;
            result.Add(new ArchiveAccountInfo(id, id, kind, seen.Folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(), seen.Messages, FromBackup: false));
        }
        return result;
    }
}
