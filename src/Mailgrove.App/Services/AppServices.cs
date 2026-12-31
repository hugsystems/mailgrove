using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Services;

// App-level service interfaces. They cover what the UI needs beyond Mailgrove.Contracts.
// Real implementations: Services/Real. The fakes (Services/Fakes) are used with the start parameter --demo.

/// <summary>Loads and saves settings.json (AppSettings).</summary>
public interface ISettingsService
{
    AppSettings Current { get; }
    Task<AppSettings> LoadAsync(CancellationToken ct);
    Task SaveAsync(AppSettings settings, CancellationToken ct);
    event EventHandler? Changed;
    /// <summary>Hint from the last save that did not stop it (e.g. the Task Scheduler entry could not be updated); null if none.</summary>
    string? LastWarning { get; }

    /// <summary>
    /// Set while the schedule is on but the Windows task is missing or starts another program, and was not created again: the text for the
    /// status bar (it names the two cases differently), with the reason and the hint after a failed fix. Null when all is well.
    /// </summary>
    string? ScheduleProblem => null;

    /// <summary>Looks at the Windows task (when the app starts) and creates it again, silently, if it is missing or starts another program.</summary>
    Task CheckScheduleAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>The [Fix] button of the status bar: creates the task again from the saved schedule. Null if it worked, otherwise the reason with the hint.</summary>
    Task<string?> RepairScheduleAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>The kinds of a run in runs.jsonl and as the phase in status.json that the window tells apart from an archive run.</summary>
public static class RunKinds
{
    public const string Sync = "sync";
    /// <summary>"mailgrove dedup --apply": hides duplicates that are already in the archive.</summary>
    public const string Dedup = "dedup";
    /// <summary>"mailgrove dedup undo": shows them again.</summary>
    public const string DedupUndo = "dedup-undo";

    public static bool IsDedup(string? kind) => kind is Dedup or DedupUndo;

    /// <summary>An archive run or an import. A refill and a deduplication archive nothing, so they are never "the last run" of the status bar.</summary>
    public static bool Archives(string? kind) => kind != Sync && !IsDedup(kind);
}

/// <summary>Snapshot of the archive run state, shown in the status bar and tray.</summary>
public sealed record RunStatus(bool IsRunning, RunProgress? Progress, RunSummary? LastRun, bool ShareReachable, DateTimeOffset? NextRun);

/// <summary>Starts runs (in-process or via the Agent) and reports state (status.json).</summary>
public interface IRunService
{
    RunStatus Status { get; }
    /// <summary>May be raised on any thread.</summary>
    event EventHandler<RunStatus>? StatusChanged;
    Task StartAsync(CancellationToken ct);
    void Cancel();
    /// <summary>Past runs, newest first.</summary>
    Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct);
}

/// <summary>Storage targets: reachability for the status bar and list, and the "Test storage location" measurement.</summary>
public interface IStorageService
{
    /// <summary>One entry per configured target (also disabled ones). Connects SMB targets with stored credentials; creates nothing.</summary>
    Task<IReadOnlyList<Mailgrove.Composition.StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct);

    /// <summary>Reachability, permissions, free space, latency and throughput of one target (see Composition.StorageTester).</summary>
    Task<Mailgrove.Composition.StorageTestReport> TestAsync(StorageTarget target, int megabytes,
        IProgress<Mailgrove.Composition.StorageTestProgress>? progress, CancellationToken ct);

    /// <summary>
    /// What a target that is about to be added would mean: archive size, free space, time, existing archive (see Composition.StorageAnalyzer).
    /// <paramref name="test"/> is the test that was just run (its rates give the time). Null if the service cannot analyse.
    /// </summary>
    Task<Mailgrove.Composition.StorageAnalysis?> AnalyzeAsync(StorageTarget candidate, AppSettings settings,
        Mailgrove.Composition.StorageTestReport? test, CancellationToken ct) =>
        Task.FromResult<Mailgrove.Composition.StorageAnalysis?>(null);

    /// <summary>Copy state per enabled target (journal and pack list, no deep check) and the space at its location.</summary>
    Task<IReadOnlyList<Mailgrove.Composition.StorageCopyInfo>> GetCopyInfoAsync(AppSettings settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Mailgrove.Composition.StorageCopyInfo>>([]);
}

/// <summary>Outcome of a sync run in the agent: its exit code (0 ok, 1 errors, 3 another run active, 4 unreachable, 130 cancelled) and the last error text.</summary>
public sealed record SyncRunResult(int ExitCode, string? Message);

/// <summary>
/// Fills a storage target with the packs it lacks ("Sync now"): runs <c>Mailgrove.Agent.exe sync --storage &lt;id&gt;</c> and follows it
/// through sync-progress.json (a local file, written at most once a second; nothing polls the share).
/// </summary>
public interface ISyncService
{
    /// <summary>A sync is running (started here or elsewhere).</summary>
    bool IsRunning { get; }
    /// <summary>Latest progress of the running sync, null when none runs.</summary>
    Engine.SyncProgressInfo? Progress { get; }
    /// <summary>May be raised on any thread.</summary>
    event EventHandler? Changed;
    /// <summary>Starts the agent for one target and returns when it ended.</summary>
    Task<SyncRunResult> RunAsync(string targetId, CancellationToken ct);
    /// <summary>Asks the running agent to stop (cancel.request); finished packs stay, the next sync continues.</summary>
    void Cancel();
    /// <summary>Looks at the local state files once (page opened): a sync started earlier is picked up.</summary>
    void Refresh();
}

/// <summary>Maintenance actions from the settings page.</summary>
public interface IMaintenanceService
{
    /// <summary>Replays journal + packs into a fresh index.</summary>
    Task RebuildIndexAsync(IProgress<string>? progress, CancellationToken ct);
    Task<VerifyReport> VerifyArchiveAsync(bool deep, CancellationToken ct);
    /// <summary>Check of every copy by itself plus the number of different mails (the sum over the copies looks like duplicates). Null: not available.</summary>
    Task<Mailgrove.Store.ReplicaVerifyReport?> VerifyPerTargetAsync(bool deep, CancellationToken ct) =>
        Task.FromResult<Mailgrove.Store.ReplicaVerifyReport?>(null);
    /// <summary>Estimated number of messages a retention delete would affect.</summary>
    Task<long> EstimateDeletionAsync(string accountId, int olderThanDays, CancellationToken ct);
}

/// <summary>
/// The one-time PST import behind the import dialog and the queue view (U6). The dialog only analyses the file and puts the import in the
/// queue; the queue worker (the agent, in the background) runs the imports one after the other. The same file again continues where it
/// stopped (own cursor key in the agent).
/// </summary>
public interface IImportService
{
    /// <summary>Mails, size, folders, the addresses found and a sample read for the time estimate. Reads the file only; never changes it.</summary>
    Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct);

    /// <summary>The queue as the worker left it (running import with progress, the waiting ones in order). Throws an IOException or UnauthorizedAccessException while another program holds the file, like the calls that change the queue.</summary>
    ImportQueueSnapshot ReadQueue();

    /// <summary>Puts the import (an entry of the settings) at the end of the queue and starts the worker if none runs. Optional time range, both days inclusive. The result says whether it was refused (it runs right now with another range).</summary>
    Task<ImportEnqueueResult> EnqueueAsync(ImportEntry entry, PstAnalysis? analysis, DateOnly? rangeFrom, DateOnly? rangeTo);

    /// <summary>Pause: a running import stops where it is, a waiting one is skipped. Resume puts it back at its place.</summary>
    void Pause(string importId);
    void Resume(string importId);

    /// <summary>Cancel (running) or remove (waiting). What was archived stays; the PST file is never changed.</summary>
    void Cancel(string importId);

    /// <summary>Starts the worker when something is waiting and none runs (at the start of the app, so a queue goes on after a reboot).</summary>
    void EnsureWorker();
}

/// <summary>State of the Outlook (classic) add-in, and installing/removing it (see Integration\OutlookAddinService).</summary>
public interface IOutlookAddinService
{
    Task<Integration.AddinStatus> GetStatusAsync(CancellationToken ct);
    Task<Integration.AddinOperationResult> InstallAsync(CancellationToken ct);
    Task<Integration.AddinOperationResult> UninstallAsync(CancellationToken ct);
}

/// <summary>What the Windows integration did with the settings (shown in the settings page).</summary>
public sealed record IntegrationStatus(Integration.HotkeyStatus Hotkey, string? AutostartError)
{
    public static IntegrationStatus None { get; } = new(Integration.HotkeyStatus.Off, null);
}

/// <summary>The quick search: global hotkey and window. Settings changes are applied by the implementation.</summary>
public interface IQuickSearchService
{
    IntegrationStatus Status { get; }
    event EventHandler? StatusChanged;
    /// <summary>Opens the quick search window (tray menu, hotkey).</summary>
    void Show();
}

/// <summary>
/// A store of the classic Outlook profile (package A2): every store can be chosen, also OST/IMAP and Exchange without a file (identified by
/// <see cref="StoreId"/>). <see cref="FilePath"/> is empty for such stores.
/// </summary>
public sealed record OutlookStoreInfo(string DisplayName, string FilePath, string? StoreId = null, OutlookStoreType Type = OutlookStoreType.Pst, string? Account = null)
{
    /// <summary>"PST file" / "OST (IMAP)" / "Exchange" plus the account it belongs to.</summary>
    public string Description => (Type switch
    {
        OutlookStoreType.Pst => L10n.Get("Store.Pst"), OutlookStoreType.OstImap => L10n.Get("Store.OstImap"), OutlookStoreType.ExchangePrimary => L10n.Get("Store.Exchange"),
        OutlookStoreType.ExchangeArchive => L10n.Get("Store.ExchangeArchive"), OutlookStoreType.Public => L10n.Get("Store.Public"), _ => L10n.Get("Store.DataFile"),
    }) + (string.IsNullOrEmpty(Account) ? "" : " · " + Account) + (string.IsNullOrEmpty(FilePath) ? "" : " · " + FilePath);
}

/// <summary>Lists PST/OST stores opened in the classic Outlook profile.</summary>
public interface IOutlookStoreCatalog
{
    Task<IReadOnlyList<OutlookStoreInfo>> ListStoresAsync(CancellationToken ct);
}
