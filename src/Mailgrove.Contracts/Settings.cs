using Mailgrove.Localization;
namespace Mailgrove.Contracts;

/// <summary>Persisted as %LOCALAPPDATA%\Mailgrove\settings.json (System.Text.Json, camelCase).</summary>
public sealed record AppSettings
{
    /// <summary>
    /// Storage targets (archive copies). Each enabled target holds a complete, independently readable copy of the archive.
    /// A fresh installation gets one local target (<see cref="StorageTarget.CreateDefaultLocal"/>), see SettingsService.Load.
    /// </summary>
    public IReadOnlyList<StorageTarget> Storages { get; init; } = [];

    /// <summary>
    /// Legacy (before storage targets existed): one UNC path. Only read when an old settings.json is loaded, where
    /// <c>SettingsService.Load</c> turns it into a <see cref="StorageTarget"/> and clears it; an empty value is not written.
    /// </summary>
    public string SharePath { get; init; } = "";
    /// <summary>Index, staging, cursors, logs. Default %LOCALAPPDATA%\Mailgrove.</summary>
    public string LocalDataDir { get; init; } = DefaultLocalDataDir;
    public long PackTargetBytes { get; init; } = 512L * 1024 * 1024;
    public ScheduleSettings Schedule { get; init; } = new();
    public IReadOnlyList<AccountSettings> Accounts { get; init; } = [];

    /// <summary>One-time PST imports (U1). Not accounts: they never run by themselves. See <see cref="ImportEntry"/>.</summary>
    public IReadOnlyList<ImportEntry> Imports { get; init; } = [];

    /// <summary>Names of the account groups (see <see cref="AccountSettings.AccountGroupId"/>). Maintained with <see cref="AccountGroups"/>.</summary>
    public IReadOnlyList<AccountGroupSettings> AccountGroups { get; init; } = [];

    /// <summary>Environment variable that moves all local data (settings, index, staging, status) elsewhere: tests, screenshots, E2E runs.</summary>
    public const string DataDirEnvironmentVariable = "MAILGROVE_DATA_DIR";

    public static string DefaultLocalDataDir
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
            return !string.IsNullOrWhiteSpace(overridden)
                ? overridden
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mailgrove");
        }
    }

    /// <summary>How "PST importieren" reads a PST file (see <see cref="PstImportMode"/>).</summary>
    public PstImportMode PstImport { get; init; } = PstImportMode.Auto;

    /// <summary>Link protocol, quick search hotkey, autostart. Only the app reads this; the agent ignores it.</summary>
    public IntegrationSettings Integration { get; init; } = new();

    /// <summary>
    /// Version of the settings layout. A file without this key is version 1 (before B1) and is migrated on load,
    /// see <c>SettingsService.MigrateToV2</c>; the next save writes the current version.
    /// </summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public const int CurrentSchemaVersion = 2;

    /// <summary>The user closed the onboarding assistant with "Skip"; it does not come up again by itself. Only the app reads this.</summary>
    public bool OnboardingSkipped { get; init; }

    /// <summary>User interface language (settings.json, key "ui"). The app, the agent and the Outlook add-in all read it.</summary>
    public UiSettings Ui { get; init; } = new();

    /// <summary>
    /// GoBD mode (W4/P4, settings.json key "gobd"). Null = never used (the key is then not written, old files stay byte-identical).
    /// Read it through <see cref="GobdMode"/>.
    /// </summary>
    public GobdSettings? Gobd { get; init; }

    /// <summary>The GoBD settings, never null (off if the key is missing).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public GobdSettings GobdMode => Gobd ?? new GobdSettings();
}

/// <summary>
/// GoBD mode, opt-in. Turning it on protects what is archived from then on (hash chain, audit log, deletion lock in the archive);
/// turning it off only stops new protection, existing locks stay (docs/gobd.md). Mailgrove is not certified.
/// </summary>
public sealed record GobdSettings
{
    public bool Enabled { get; init; }
    /// <summary>Retention period in years: 6, 8 or 10. Default 10.</summary>
    public int RetentionYears { get; init; } = DefaultRetentionYears;
    /// <summary>When GoBD mode was turned on the first time (UTC).</summary>
    public DateTimeOffset? EnabledAt { get; init; }
    /// <summary>When it was last turned off (UTC); null while on or never used.</summary>
    public DateTimeOffset? DisabledAt { get; init; }

    public const int DefaultRetentionYears = 10;
    public static readonly IReadOnlyList<int> AllowedRetentionYears = [6, 8, 10];

    /// <summary>The deletion lock is active: while on, and after turning it off (existing locks stay once GoBD mode was used).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LockActive => Enabled || EnabledAt is not null;
}

/// <summary>Language of the user interface: "system" (follow Windows), "en" or "de". See <see cref="Mailgrove.Localization.UiLanguage"/>.</summary>
public sealed record UiSettings
{
    public string Language { get; init; } = Mailgrove.Localization.UiLanguage.System;
    /// <summary>Folder tree of the archive page: "sources" (one node per account) or "addresses" (one node per e-mail address).</summary>
    public string ArchiveView { get; init; } = "sources";
}

/// <summary>Settings of the Windows integration of the app (settings.json, key "integration").</summary>
public sealed record IntegrationSettings
{
    /// <summary>Register/update the link protocol (mailgrove://) for the current user at every app start.</summary>
    public bool RegisterProtocolOnStart { get; init; } = true;
    /// <summary>Global hotkey for the quick search window (works while the app runs, also in the notification area).</summary>
    public bool QuickSearchEnabled { get; init; } = true;
    /// <summary>Hotkey as text, e.g. "Win+Shift+F" (modifiers Win, Ctrl, Alt, Shift + one key).</summary>
    public string QuickSearchHotkey { get; init; } = DefaultQuickSearchHotkey;
    /// <summary>Start with Windows, hidden in the notification area (HKCU Run). On by default (PLAN-v2); an existing settings.json keeps its value.</summary>
    public bool AutostartInTray { get; init; } = true;

    public const string DefaultQuickSearchHotkey = "Win+Shift+F";
}

/// <summary>
/// LocalFolder and SmbShare are "pack targets": a complete archive copy in the Mailgrove format (packs + journal), readable by itself.
/// Imap (additive, package A3) is a "mirror target": the mails are appended unchanged to an IMAP server in the folder scheme
/// <c>&lt;ImapBaseFolder&gt;/&lt;account name&gt;/&lt;original folder&gt;</c>. Nothing is ever read back from it for opening or indexing,
/// and an archive with only IMAP targets does not exist (at least one required pack target is mandatory, see <see cref="StorageValidation"/>).
/// </summary>
public enum StorageKind { LocalFolder, SmbShare, Imap }

/// <summary>One place the archive is stored. Passwords never live here, only the Credential Manager target name.</summary>
public sealed record StorageTarget
{
    public required string Id { get; init; }                // stable slug, e.g. "lokal"
    public required string DisplayName { get; init; }
    public required StorageKind Kind { get; init; }
    /// <summary>
    /// Folder path (local) or UNC path (SMB), e.g. \\nas\archiv\mailgrove. For <see cref="StorageKind.Imap"/> only a display text
    /// (<c>imap://user@host:993/Mailgrove</c>, see <see cref="ImapAddress"/>); build such targets with <see cref="CreateImap"/>.
    /// </summary>
    public required string Path { get; init; }
    /// <summary>
    /// Windows Credential Manager target. SMB: optional (null = Windows logon of the current user). IMAP: mandatory, holds user and
    /// password (the password never lives in settings.json).
    /// </summary>
    public string? CredentialTarget { get; init; }

    // ---- IMAP only (ignored for the other kinds)

    /// <summary>IMAP server name, e.g. the Synology "nas.example.org". No scheme, no port.</summary>
    public string? ImapHost { get; init; }
    /// <summary>Default 993. With <see cref="ImapSsl"/> 993 means TLS from the first byte, any other port means STARTTLS.</summary>
    public int ImapPort { get; init; } = DefaultImapPort;
    /// <summary>Default true. false = unencrypted (only for a trusted test server).</summary>
    public bool ImapSsl { get; init; } = true;
    /// <summary>Login name on the server. Empty = the user stored with <see cref="CredentialTarget"/>.</summary>
    public string? ImapUser { get; init; }
    /// <summary>Top-level folder of the archive on the server, default "Mailgrove"; '/' makes it nested ("Archiv/Mailgrove").</summary>
    public string ImapBaseFolder { get; init; } = DefaultImapBaseFolder;

    public const int DefaultImapPort = 993;
    public const string DefaultImapBaseFolder = "Mailgrove";

    /// <summary>true for <see cref="StorageKind.Imap"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsImap => Kind == StorageKind.Imap;

    /// <summary>true for local folders and SMB shares: they hold the archive format and are the only ones that are read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPackTarget => Kind != StorageKind.Imap;

    /// <summary>Something to connect to: a path (pack targets) or a host (IMAP).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLocation => IsImap ? !string.IsNullOrWhiteSpace(ImapHost) : !string.IsNullOrWhiteSpace(Path);

    /// <summary>"imap://user@host:993/Mailgrove": display text, also stored in <see cref="Path"/> of IMAP targets.</summary>
    public static string ImapAddress(string? host, int port, string? user, string? baseFolder) =>
        "imap://" + (string.IsNullOrWhiteSpace(user) ? "" : user.Trim() + "@") + (host ?? "").Trim() + ":" + port +
        "/" + (string.IsNullOrWhiteSpace(baseFolder) ? DefaultImapBaseFolder : baseFolder.Trim().Trim('/'));

    public static StorageTarget CreateImap(string id, string displayName, string host, string credentialTarget, string? user = null,
        int port = DefaultImapPort, bool ssl = true, string baseFolder = DefaultImapBaseFolder, bool required = false) => new()
    {
        Id = id,
        DisplayName = displayName,
        Kind = StorageKind.Imap,
        Path = ImapAddress(host, port, user, baseFolder),
        CredentialTarget = credentialTarget,
        ImapHost = host.Trim(),
        ImapPort = port,
        ImapSsl = ssl,
        ImapUser = string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
        ImapBaseFolder = string.IsNullOrWhiteSpace(baseFolder) ? DefaultImapBaseFolder : baseFolder.Trim().Trim('/'),
        Required = required,
    };

    /// <summary>
    /// Required targets must hold a message before it counts as durable (deleting from the source needs all of them).
    /// Optional targets are filled when reachable but never decide about deleting.
    /// </summary>
    public bool Required { get; init; } = true;
    public bool Enabled { get; init; } = true;

    public const string DefaultLocalId = "lokal";

    /// <summary>Default location of a new installation (PLAN-v2): Documents\Mailgrove (follows a redirected Documents folder).</summary>
    public static string DefaultLocalPath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Mailgrove");

    /// <summary>Default before B1 (Documents\Mailgrove-Archiv): still used for settings files that never had storage targets.</summary>
    public static string LegacyDefaultLocalPath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Mailgrove-Archiv");

    public static StorageTarget CreateDefaultLocal(string? path = null) => new()
    {
        Id = DefaultLocalId,
        DisplayName = "Lokal",
        Kind = StorageKind.LocalFolder,
        Path = string.IsNullOrWhiteSpace(path) ? DefaultLocalPath : path,
    };

    /// <summary>A target for a legacy single path: UNC paths are SMB shares, everything else a local folder.</summary>
    public static StorageTarget FromLegacyPath(string path) => path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal)
        ? new StorageTarget { Id = "share", DisplayName = "Netzwerkfreigabe", Kind = StorageKind.SmbShare, Path = path.Trim() }
        : new StorageTarget { Id = DefaultLocalId, DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = path.Trim() };
}

public static class StorageSettingsExtensions
{
    /// <summary>
    /// Targets in effect: <see cref="AppSettings.Storages"/>, or the legacy <see cref="AppSettings.SharePath"/> as one target
    /// for settings objects that never went through <c>SettingsService.Load</c>. Only enabled targets with a path.
    /// </summary>
    public static IReadOnlyList<StorageTarget> ActiveStorages(this AppSettings s)
    {
        var all = s.Storages.Count > 0 ? s.Storages
            : !string.IsNullOrWhiteSpace(s.SharePath) ? [StorageTarget.FromLegacyPath(s.SharePath)]
            : [];
        return all.Where(t => t.Enabled && t.HasLocation).ToList();
    }

    public static IReadOnlyList<StorageTarget> RequiredStorages(this AppSettings s) =>
        s.ActiveStorages().Where(t => t.Required).ToList();

    /// <summary>
    /// Deleting from the source needs at least one enabled required <b>pack</b> target (local folder or SMB share). A required IMAP
    /// target must confirm too, but it can never be the only one (A3).
    /// </summary>
    public static bool CanDeleteFromSources(this AppSettings s) => s.RequiredStorages().Any(t => t.IsPackTarget);
}

/// <summary>
/// Checks storage targets before they are saved or used (A3). Returns plain-language problems (German, for the UI), empty = valid.
/// The app shows <see cref="Validate(StorageTarget)"/> per target in the dialog and <see cref="ValidateSet"/> before it saves the list.
/// </summary>
public static class StorageValidation
{
    /// <summary>Why a target cannot be used as it is, or an empty list. Pack targets: a path is needed; IMAP: see the rules below.</summary>
    public static IReadOnlyList<string> Validate(StorageTarget t)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(t.Id)) problems.Add(Loc.Get("Storage.Invalid.NoId"));
        if (string.IsNullOrWhiteSpace(t.DisplayName)) problems.Add(Loc.Get("Storage.Invalid.NoName"));
        if (!t.IsImap)
        {
            if (string.IsNullOrWhiteSpace(t.Path)) problems.Add(Loc.Get("Storage.Invalid.NoPath"));
            return problems;
        }

        var host = t.ImapHost?.Trim() ?? "";
        if (host.Length == 0) problems.Add(Loc.Get("Storage.Invalid.NoHost"));
        else if (host.Contains("://", StringComparison.Ordinal) || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
            problems.Add(Loc.Get("Storage.Invalid.HostFormat"));
        else if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
            problems.Add(Loc.Get("Storage.Invalid.PortInHost"));
        if (t.ImapPort is < 1 or > 65535) problems.Add(Loc.Get("Storage.Invalid.PortRange"));
        if (string.IsNullOrWhiteSpace(t.CredentialTarget))
            problems.Add(Loc.Get("Storage.Invalid.NoCredentials"));
        if (t.ImapUser is { } u && u.Length > 0 && string.IsNullOrWhiteSpace(u)) problems.Add(Loc.Get("Storage.Invalid.EmptyUser"));
        if (BaseFolderProblem(t.ImapBaseFolder) is { } folder) problems.Add(folder);
        return problems;
    }

    /// <summary>The first problem of <see cref="Validate(StorageTarget)"/>, or null.</summary>
    public static string? FirstProblem(StorageTarget t) => Validate(t).FirstOrDefault();

    /// <summary>
    /// Rules for the whole list (enabled targets only): unique ids, every enabled target valid, at least one enabled
    /// <b>required pack target</b> (an archive with IMAP targets only does not exist: format, index rebuild and restore without the tool need packs).
    /// </summary>
    public static IReadOnlyList<string> ValidateSet(IEnumerable<StorageTarget> targets)
    {
        var all = targets.ToList();
        var problems = new List<string>();
        foreach (var dup in all.GroupBy(t => t.Id, StringComparer.Ordinal).Where(g => g.Key.Length > 0 && g.Count() > 1))
            problems.Add(Loc.Format("Storage.Invalid.DuplicateId", dup.Key));
        var active = all.Where(t => t.Enabled).ToList();
        foreach (var t in active)
            foreach (var p in Validate(t)) problems.Add($"{(string.IsNullOrWhiteSpace(t.DisplayName) ? t.Id : t.DisplayName)}: {p}");
        if (active.Count > 0 && !active.Any(t => t.IsPackTarget && t.Required))
            problems.Add(Loc.Get("Storage.Invalid.NeedRequiredFolder"));
        return problems;
    }

    /// <summary>Folder names on the server: non-empty segments separated by '/', no control characters, no '.' or '..', no IMAP wildcards.</summary>
    public static string? BaseFolderProblem(string? baseFolder)
    {
        if (string.IsNullOrWhiteSpace(baseFolder)) return Loc.Get("Storage.Base.Missing");
        var trimmed = baseFolder.Trim();
        if (trimmed.StartsWith('/') || trimmed.EndsWith('/')) return Loc.Get("Storage.Base.Slash");
        foreach (var segment in trimmed.Split('/'))
        {
            if (segment.Trim().Length == 0) return Loc.Get("Storage.Base.EmptyPart");
            if (segment.Trim() is "." or "..") return Loc.Get("Storage.Base.Dots");
            if (segment.Any(c => char.IsControl(c) || c is '*' or '%' or '\\'))
                return Loc.Get("Storage.Base.BadChar");
        }
        return null;
    }
}

/// <summary>
/// Auto: with classic Outlook installed, import through Outlook (COM, lossless .msg), otherwise rebuild .eml from the PST
/// without Outlook. OutlookCom / Reconstruct force one way.
/// </summary>
public enum PstImportMode { Auto, OutlookCom, Reconstruct }

/// <summary>Hourly: every hour while the PC is on (default). Daily: once a day at <see cref="ScheduleSettings.DailyAt"/>. Manual: no task.</summary>
public enum ScheduleMode { Hourly, Daily, Manual }

public sealed record ScheduleSettings
{
    /// <summary>Kept for older files and the agent; false means <see cref="ScheduleMode.Manual"/>. Use <see cref="IsActive"/>.</summary>
    public bool Enabled { get; init; } = true;
    public ScheduleMode Mode { get; init; } = ScheduleMode.Hourly;
    public TimeOnly DailyAt { get; init; } = new(1, 0);      // daily mode only
    public bool RunAtLogon { get; init; } = true;           // catch up when PC was off
    public bool RunOnIdle { get; init; } = true;            // daily mode only (an hourly task needs no idle trigger)
    public bool CatchUpMissedRuns { get; init; } = true;    // Task Scheduler StartWhenAvailable
    public int MinHoursBetweenRuns { get; init; } = 20;     // daily mode only, see EffectiveMinGap

    /// <summary>Verification of the archive copies (hash check), run by the agent.</summary>
    public VerificationSettings Verification { get; init; } = new();

    /// <summary>Deleting from the sources after the retention period runs at most once a day, even if runs are hourly.</summary>
    public bool DeleteAtMostOncePerDay { get; init; } = true;

    /// <summary>The schedule creates a task: not manual and not switched off.</summary>
    public bool IsActive => Enabled && Mode != ScheduleMode.Manual;

    public static readonly TimeSpan HourlyMinGap = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Scheduled runs closer together than this are skipped (the logon trigger and the hourly trigger must not run twice).
    /// Hourly: 30 minutes. Daily: <see cref="MinHoursBetweenRuns"/>.
    /// </summary>
    public TimeSpan EffectiveMinGap => Mode == ScheduleMode.Hourly ? HourlyMinGap : TimeSpan.FromHours(Math.Max(0, MinHoursBetweenRuns));
}

/// <summary>
/// Weekly sample (all packs of the last <see cref="SampleRecentDays"/> days plus <see cref="SamplePercent"/> % random packs) and a
/// monthly full check, each per storage target. PLAN-v2: detect bit rot on a NAS or SMB share without reading all of it every night.
/// </summary>
public sealed record VerificationSettings
{
    public bool Enabled { get; init; } = true;
    public int SampleEveryDays { get; init; } = 7;
    public int SampleRecentDays { get; init; } = 7;
    public int SamplePercent { get; init; } = 2;
    public int FullEveryDays { get; init; } = 30;
    /// <summary>Read speed limit of the background check in MB/s (0 = unlimited). Keeps the PC and the network usable.</summary>
    public int MaxMegabytesPerSecond { get; init; } = 40;
    /// <summary>One run checks for at most this long; a full check that is not finished goes on in the next run (cursor).</summary>
    public int MaxMinutesPerRun { get; init; } = 20;
}

public sealed record AccountSettings
{
    public required string Id { get; init; }                // stable slug, e.g. "lima-info"
    public required string DisplayName { get; init; }
    public required SourceKind Kind { get; init; }
    public bool Enabled { get; init; } = true;

    // IMAP
    public string? ImapHost { get; init; }
    public int ImapPort { get; init; } = 993;
    public bool ImapSsl { get; init; } = true;
    public string? CredentialTarget { get; init; }          // Windows Credential Manager target name

    // Outlook (classic, via COM) - a store = an opened PST/OST in the Outlook profile
    public string? OutlookStoreFilePath { get; init; }
    public string? OutlookStoreDisplayName { get; init; }
    /// <summary>
    /// <c>Store.StoreID</c> of the Outlook store. Preferred way to identify the store; without it the file path is used
    /// (then the display name, only when unambiguous). The store is never matched by name when a path or id is given.
    /// </summary>
    public string? OutlookStoreId { get; init; }

    /// <summary>E-mail address of the account (informational; used to propose merging accounts of the same address).</summary>
    public string? EmailAddress { get; init; }

    /// <summary>
    /// Id of the account group (see <see cref="AppSettings.AccountGroups"/>). Null = the account stands alone.
    /// Accounts of one group appear as one account in the tree and are searched together.
    /// </summary>
    public string? AccountGroupId { get; init; }

    /// <summary>
    /// "Alte PST einmalig importieren": the account is taken by manual runs (the first run after the assistant, "Archive now"),
    /// left out of scheduled runs and never deleted from. A PST that is archived continuously is a normal account without this flag.
    /// </summary>
    public bool OneTimeImport { get; init; }

    /// <summary>
    /// True for a one-off import of a PST through Outlook: the file is attached to the Outlook profile for the duration
    /// of the run and detached again afterwards (only if this run attached it).
    /// </summary>
    public bool OutlookMountTemporarily { get; init; }

    // PST one-off import
    public string? PstFilePath { get; init; }

    public RetentionSettings Retention { get; init; } = new();
    public IReadOnlyList<string> ExcludedFolders { get; init; } = [];

    /// <summary>
    /// "Include trash" (IMAP \Trash, Outlook "Deleted Items", the folder and everything below it): mail the user deleted before the next run
    /// is archived too. On by default, also for settings files from 1.2.0 that do not have the field. Spam / Junk is not affected (it is
    /// archived like any other folder unless it is in <see cref="ExcludedFolders"/>). Deleting from the source never touches the trash.
    /// A PST file has no live trash: its "Deleted Items" folder stays skipped.
    /// </summary>
    public bool IncludeTrash { get; init; } = true;
}

public sealed record RetentionSettings
{
    /// <summary>Archive only messages older than this many days. 0 = archive everything.</summary>
    public int ArchiveOlderThanDays { get; init; } = 0;
    /// <summary>Delete from source after the archive copy is verified durable. Off by default.</summary>
    public bool DeleteFromSourceAfterArchive { get; init; } = false;
    /// <summary>Only delete if older than this (can differ from ArchiveOlderThanDays, e.g. archive all, delete &gt; 365).</summary>
    public int DeleteOlderThanDays
    {
        get => _deleteOlderThanDays;
        // Clamped when settings are loaded or built: 0 or less would delete everything archived, also yesterday's mail.
        init => _deleteOlderThanDays = Math.Max(1, value);
    }
    private readonly int _deleteOlderThanDays = 365;
    /// <summary>false = move to "Deleted Items"; true = hard delete.</summary>
    public bool PermanentDelete { get; init; } = false;
}
