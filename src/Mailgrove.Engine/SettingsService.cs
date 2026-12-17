using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

/// <summary>Loads and saves <see cref="AppSettings"/> as camelCase JSON; saves atomically (tmp + replace).</summary>
public sealed class SettingsService
{
    public static readonly JsonSerializerOptions JsonOptions = CreateOptions();
    /// <summary>Single-line variant for JSONL files.</summary>
    public static readonly JsonSerializerOptions CompactJsonOptions = new(JsonOptions) { WriteIndented = false };

    private readonly string _path;
    private readonly bool _backupToStorages;

    /// <param name="backupToStorages">
    /// After a save, also write config/settings.json to every pack target that holds an archive (RC1). Default: on, except when
    /// MAILGROVE_DATA_DIR redirects the data (tests, demo, E2E): those settings often point at the real default folders.
    /// </param>
    public SettingsService(string? path = null, bool? backupToStorages = null)
    {
        _path = path ?? DefaultPath;
        _backupToStorages = backupToStorages ?? string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable));
    }

    public static string DefaultPath => Path.Combine(AppSettings.DefaultLocalDataDir, "settings.json");

    public string FilePath => _path;

    /// <summary>Missing file = defaults. A corrupt file throws <see cref="InvalidDataException"/> (never silently overwritten).</summary>
    public AppSettings Load()
    {
        // First start: one local target, everything runs locally by default.
        if (!File.Exists(_path)) return new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] };
        string json;
        using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
            json = reader.ReadToEnd();
        return Parse(json, _path);
    }

    /// <summary>Settings from JSON text (settings.json, its .bak, or a configuration backup on a storage location), including the migrations.</summary>
    public static AppSettings Parse(string json, string source)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                           ?? throw new InvalidDataException($"The settings file is empty: {source}");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var isObject = root.ValueKind == JsonValueKind.Object;
            var hasStorages = isObject && root.TryGetProperty("storages", out var st) && st.ValueKind == JsonValueKind.Array;
            settings = MigrateStorages(settings, hasStorages);
            settings = isObject && !root.TryGetProperty("schemaVersion", out _) ? MigrateToV2(settings, root) : settings;
            return ImportMigration.Apply(settings);   // U1: "PST imported once" accounts become import entries
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The settings file is invalid: {source} ({ex.Message})", ex);
        }
    }

    public string BackupPath => _path + ".bak";

    /// <summary>
    /// D-03: before each save the file on disk is kept as <c>settings.json.bak</c>, but only when it is valid itself: a damaged file never
    /// replaces the last working copy.
    /// </summary>
    private void BackupLastValid()
    {
        try
        {
            if (!File.Exists(_path)) return;
            string text;
            using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs))
                text = reader.ReadToEnd();
            Parse(text, _path);
            if (File.Exists(BackupPath) && string.Equals(File.ReadAllText(BackupPath), text, StringComparison.Ordinal)) return;
            AtomicFile.WriteAllText(BackupPath, text);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Damaged file or a locked one: the existing .bak stays, and a missing backup must not stop saving.
        }
    }

    /// <summary>State of settings.json for the app banner and the agent: fine, missing (first start) or damaged (with or without a usable .bak).</summary>
    public SettingsHealth Inspect()
    {
        var backup = BackupUsable();
        if (!File.Exists(_path)) return new SettingsHealth(SettingsHealthState.Missing, null, backup);
        try
        {
            Load();
            return new SettingsHealth(SettingsHealthState.Ok, null, backup);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new SettingsHealth(SettingsHealthState.Damaged, ex.Message, backup);
        }
    }

    private bool BackupUsable()
    {
        try { return File.Exists(BackupPath) && Parse(File.ReadAllText(BackupPath), BackupPath) is not null; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// "Restore last working settings": the damaged file is kept as settings.json.defekt-&lt;time&gt;, then the .bak becomes settings.json.
    /// Throws <see cref="InvalidDataException"/> when there is no usable .bak (nothing is changed then).
    /// </summary>
    public AppSettings RestoreLastWorking()
    {
        if (!File.Exists(BackupPath)) throw new InvalidDataException(Loc.Get("Settings.NoBackup"));
        var text = File.ReadAllText(BackupPath);
        var restored = Parse(text, BackupPath);
        if (File.Exists(_path))
            File.Copy(_path, _path + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), overwrite: true);
        AtomicFile.WriteAllText(_path, text);
        return restored;
    }

    /// <summary>
    /// Settings written before storage targets existed (no "storages" key): the old single path becomes one target, without
    /// a path the default local target is used. A file that has "storages" (even an empty list) is taken as it is.
    /// </summary>
    public static AppSettings MigrateStorages(AppSettings settings, bool hasStorages)
    {
        if (hasStorages) return settings with { SharePath = "" };
        // A file without storages predates the storage targets: its archive (if any) is in the old default folder.
        var target = string.IsNullOrWhiteSpace(settings.SharePath)
            ? StorageTarget.CreateDefaultLocal(StorageTarget.LegacyDefaultLocalPath)
            : StorageTarget.FromLegacyPath(settings.SharePath);
        return settings with { Storages = [target], SharePath = "" };
    }

    /// <summary>The old default of the daily time (before B1); a different value was chosen by the user.</summary>
    private static readonly TimeOnly OldDefaultDailyAt = new(2, 0);
    private const int OldDefaultMinHours = 20;

    /// <summary>
    /// Settings written before B1 (no "schemaVersion"): the new standards apply, but no decision of the user is overwritten.
    /// <list type="bullet">
    /// <item>Schedule switched off → manual. A changed daily time or minimum gap → stays daily with the user's values.
    /// Only the untouched old defaults (daily 02:00, 20 h) become the new standard: hourly.</item>
    /// <item>Autostart, hotkey, retention, PST mode, storage paths and accounts keep what the file says.</item>
    /// <item>Fields that did not exist (verification, delete once a day) get the standards.</item>
    /// </list>
    /// The result is only in memory; the next save writes version 2 (after keeping a copy as settings.json.v1.bak).
    /// </summary>
    public static AppSettings MigrateToV2(AppSettings settings, JsonElement root)
    {
        var schedule = settings.Schedule;
        var rawSchedule = root.TryGetProperty("schedule", out var sch) && sch.ValueKind == JsonValueKind.Object ? sch : (JsonElement?)null;

        bool Has(string name) => rawSchedule is { } r && r.TryGetProperty(name, out _);
        var enabled = !Has("enabled") || schedule.Enabled;
        var dailyAt = Has("dailyAt") ? schedule.DailyAt : OldDefaultDailyAt;
        var minHours = Has("minHoursBetweenRuns") ? schedule.MinHoursBetweenRuns : OldDefaultMinHours;
        var mode = !enabled ? ScheduleMode.Manual
            : dailyAt != OldDefaultDailyAt || minHours != OldDefaultMinHours ? ScheduleMode.Daily
            : ScheduleMode.Hourly;
        return settings with
        {
            SchemaVersion = AppSettings.CurrentSchemaVersion,
            Schedule = schedule with { Mode = mode, DailyAt = dailyAt, MinHoursBetweenRuns = minHours },
        };
    }

    /// <summary>The first save of a file from before B1 keeps the original next to it (once).</summary>
    private void BackupOldVersion()
    {
        try
        {
            var backup = _path + ".v1.bak";
            if (!File.Exists(_path) || File.Exists(backup)) return;
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var text = reader.ReadToEnd();
            if (!text.Contains("\"schemaVersion\"", StringComparison.Ordinal)) File.WriteAllText(backup, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a missing backup must not stop saving */ }
    }

    public void Save(AppSettings settings)
    {
        BackupOldVersion();
        BackupLastValid();
        var previous = ReadTextOrNull();
        settings = KeepGobdLock(previous, settings);
        AtomicFile.WriteAllText(_path, Serialize(settings));
        if (_backupToStorages) ConfigBackup.TryWriteSettings(settings);
        AuditChange(previous, settings);
    }

    private string? ReadTextOrNull()
    {
        try { return File.Exists(_path) ? File.ReadAllText(_path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// GoBD lock guard for every save path (settings page, CLI, <c>config import</c>, restore): once GoBD mode was used, a save can never
    /// clear <see cref="GobdSettings.EnabledAt"/> or shorten the period, and it can only switch GoBD off the documented way
    /// (<see cref="Gobd.GobdService.TurnOff"/> sets <see cref="GobdSettings.DisabledAt"/>). A file without a "gobd" block keeps the lock.
    /// </summary>
    internal static AppSettings KeepGobdLock(string? previousJson, AppSettings next)
    {
        if (previousJson is null) return next;
        AppSettings before;
        try { before = Parse(previousJson, "previous settings"); }
        catch (InvalidDataException) { return next; }
        return KeepGobdLock(before.GobdMode, next);
    }

    internal static AppSettings KeepGobdLock(GobdSettings before, AppSettings next)
    {
        if (!before.LockActive) return next;
        var g = next.GobdMode;
        var silentOff = before.Enabled && !g.Enabled && g.DisabledAt is null;
        var kept = g with
        {
            Enabled = silentOff || g.Enabled,
            EnabledAt = before.EnabledAt ?? g.EnabledAt,
            RetentionYears = Math.Max(before.RetentionYears, g.RetentionYears),
            DisabledAt = silentOff ? null : g.DisabledAt,
        };
        return kept == g && next.Gobd is not null ? next : next with { Gobd = kept };
    }

    /// <summary>GoBD lock active (before or after): a changed settings file goes into the audit log with old and new value of every setting that changed (no secrets). Never fails the save.</summary>
    private static void AuditChange(string? previousJson, AppSettings now)
    {
        if (previousJson is null) return;
        try
        {
            var before = Parse(previousJson, "previous settings");
            Gobd.GobdService.RecordSettingsChange(before, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* the audit entry is best effort here; the settings are saved */ }
    }

    public Task<AppSettings> LoadAsync(CancellationToken ct = default) => Task.Run(Load, ct);

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        BackupOldVersion();
        BackupLastValid();
        var previous = ReadTextOrNull();
        settings = KeepGobdLock(previous, settings);
        await AtomicFile.WriteAllTextAsync(_path, Serialize(settings), ct);
        // A share can be slow: the copy to the storage locations must not hold up the caller.
        if (_backupToStorages) await Task.Run(() => ConfigBackup.TryWriteSettings(settings), CancellationToken.None);
        await Task.Run(() => AuditChange(previous, settings), CancellationToken.None);
    }

    /// <summary>A legacy SharePath on an object that was never loaded is written as a storage target, never as SharePath.</summary>
    private static string Serialize(AppSettings settings)
    {
        if (settings.Storages.Count == 0 && !string.IsNullOrWhiteSpace(settings.SharePath))
            settings = settings with { Storages = [StorageTarget.FromLegacyPath(settings.SharePath)], SharePath = "" };
        return JsonSerializer.Serialize(settings, JsonOptions);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            // The legacy SharePath is read (migration) but an empty one is not written.
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    typeInfo =>
                    {
                        if (typeInfo.Type != typeof(AppSettings)) return;
                        foreach (var p in typeInfo.Properties)
                        {
                            if (p.Name == "sharePath") p.ShouldSerialize = (_, value) => value is string { Length: > 0 };
                            if (p.Name == "gobd") p.ShouldSerialize = (_, value) => value is not null;   // never used: the key stays out of the file
                        }
                    },
                },
            },
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}
