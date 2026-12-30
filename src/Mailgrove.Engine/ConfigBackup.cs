using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>What <see cref="ConfigBackup.ReadLatest"/> found on a storage location.</summary>
public sealed record ConfigBackupInfo(AppSettings Settings, DateTimeOffset WrittenAt, string File);

/// <summary>Content of config/state/&lt;sourceId&gt;.json: a hint for faster continuation after a restore, never required.</summary>
public sealed record SourceStateHint(string SourceId, DateTimeOffset SavedAt, string? ArchiveId, SourceCursor? Cursor);

/// <summary>
/// Configuration backup on every pack target (RC1, docs/FORMAT.md "Configuration backup"): <c>config/settings.json</c> (the current
/// settings, without secrets), <c>config/settings-&lt;ts&gt;.json</c> (the last <see cref="KeepVersions"/> versions) and
/// <c>config/state/&lt;sourceId&gt;.json</c> (cursor hints). Everything is best effort: a missing or slow share never stops a save or a run.
/// Only locations that already hold an archive (format.json) are written to, so an empty folder is never turned into "foreign files".
/// </summary>
public static class ConfigBackup
{
    public const string Folder = "config";
    public const string StateFolder = "state";
    public const string CurrentFile = "settings.json";
    public const int KeepVersions = 10;

    public static string FolderOf(string root) => Path.Combine(root, Folder);

    private static bool HoldsArchive(string root)
    {
        try { return File.Exists(Path.Combine(root, "format.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Pack targets that can take a backup: enabled, local folder or share, with an archive in it.</summary>
    public static IReadOnlyList<string> Roots(AppSettings settings) =>
        settings.ActiveStorages().Where(t => t.IsPackTarget).Select(t => t.Path.Trim()).Where(HoldsArchive).ToList();

    /// <summary>Settings as written to the backup. The settings hold credential target names only; nothing secret is added here.</summary>
    public static string Serialize(AppSettings settings) =>
        JsonSerializer.Serialize(settings.Storages.Count == 0 && !string.IsNullOrWhiteSpace(settings.SharePath)
            ? settings with { Storages = [StorageTarget.FromLegacyPath(settings.SharePath)], SharePath = "" }
            : settings, SettingsService.JsonOptions);

    /// <summary>Writes the settings backup to every pack target that holds an archive. Returns the number of targets written (never throws).</summary>
    public static int TryWriteSettings(AppSettings settings, TimeProvider? clock = null, ILog? log = null)
    {
        var written = 0;
        var json = Serialize(settings);
        foreach (var root in Roots(settings))
        {
            try
            {
                if (WriteSettings(root, json, clock ?? TimeProvider.System)) written++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (log ?? NullLog.Instance).Warn($"Configuration backup to '{root}' failed ({ex.GetType().Name}): {ex.Message}");
            }
        }
        return written;
    }

    /// <summary>Atomic write of config/settings.json plus a new version file; unchanged content writes nothing. Returns true if written.</summary>
    public static bool WriteSettings(string root, string json, TimeProvider clock)
    {
        var dir = FolderOf(root);
        var current = Path.Combine(dir, CurrentFile);
        if (File.Exists(current) && string.Equals(File.ReadAllText(current), json, StringComparison.Ordinal)) return false;
        StorageFolder.CreateBelow(root, Folder);   // never the location itself: it may have gone away since it was looked at
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'");
        Contracts.AtomicFile.WriteAllTextInExistingFolder(Path.Combine(dir, $"settings-{stamp}.json"), json);
        Contracts.AtomicFile.WriteAllTextInExistingFolder(current, json);
        Prune(dir);
        return true;
    }

    private static void Prune(string dir)
    {
        var versions = Directory.EnumerateFiles(dir, "settings-*.json").Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        foreach (var old in versions.Skip(KeepVersions)) AtomicFile.TryDelete(old);
    }

    /// <summary>The newest backup that can be read: config/settings.json, then the version files from new to old. Null if none.</summary>
    public static ConfigBackupInfo? ReadLatest(string root, out string? problem)
    {
        problem = null;
        var dir = FolderOf(root);
        if (!Directory.Exists(dir)) return null;
        var candidates = new List<string> { Path.Combine(dir, CurrentFile) };
        candidates.AddRange(Directory.EnumerateFiles(dir, "settings-*.json").Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal));
        foreach (var file in candidates)
        {
            try
            {
                if (!File.Exists(file)) continue;
                var settings = SettingsService.Parse(File.ReadAllText(file), file);
                return new ConfigBackupInfo(settings, File.GetLastWriteTimeUtc(file), file);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problem ??= ex.Message;   // try the next older version
            }
        }
        return null;
    }

    // ---- source state hints

    public static string StateFileFor(string root, string sourceId)
    {
        var safe = string.Concat(sourceId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(FolderOf(root), StateFolder, safe + ".json");
    }

    public static void WriteState(string root, SourceStateHint hint)
    {
        StorageFolder.CreateBelow(root, Folder, StateFolder);
        Contracts.AtomicFile.WriteAllTextInExistingFolder(StateFileFor(root, hint.SourceId), JsonSerializer.Serialize(hint, SettingsService.JsonOptions));
    }

    public static IReadOnlyList<SourceStateHint> ReadStates(string root)
    {
        var dir = Path.Combine(FolderOf(root), StateFolder);
        var list = new List<SourceStateHint>();
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<SourceStateHint>(File.ReadAllText(file), SettingsService.JsonOptions) is { } hint) list.Add(hint);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* a hint is optional */ }
        }
        return list;
    }

    /// <summary>
    /// After a run: refreshes the settings backup (the first run creates the archive, so the first backup can only happen now) and
    /// writes the cursor hint of every account. Reads settings.json of <paramref name="localDataDir"/> (the agent's own settings).
    /// Best effort, never throws.
    /// </summary>
    public static async Task AfterRunAsync(string localDataDir, IEnumerable<AccountSettings> accounts, ILog log, TimeProvider clock, CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(localDataDir, "settings.json");
            if (!File.Exists(path)) return;
            var settings = new SettingsService(path, backupToStorages: false).Load();
            TryWriteSettings(settings, clock, log);

            var cursors = new CursorStore(localDataDir, log);
            foreach (var root in Roots(settings))
            {
                string? archiveId = null;
                try { archiveId = ArchiveInspector.ReadFormat(root)?.ArchiveId; } catch (Exception ex) when (ex is IOException or InvalidDataException) { }
                foreach (var account in accounts)
                {
                    var cursor = await cursors.LoadAsync(account.Id, ct);
                    try { WriteState(root, new SourceStateHint(account.Id, clock.GetUtcNow(), archiveId, cursor)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log.Warn($"Cursor hint of '{account.Id}' not written to '{root}' ({ex.GetType().Name})");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn($"Configuration backup after the run failed ({ex.GetType().Name}): {ex.Message}");
        }
    }
}
