using Mailgrove.Localization;
using Mailgrove.App.Helpers;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Services.Fakes;

/// <summary>In-memory settings with the three demo accounts.</summary>
public sealed class FakeSettingsService : ISettingsService
{
    /// <summary>--demo-group: the IMAP account and the old PST of the same address are already one account group (screenshots).</summary>
    private static readonly bool DemoGroup = App.StartArgs.ContainsKey("demo-group");
    private const string DemoGroupId = "group-info-example";

    /// <summary>--demo-fresh: a first start (one default local target, no account), for the screenshots of the assistant.</summary>
    private static readonly bool Fresh = App.StartArgs.ContainsKey("demo-fresh");

    /// <summary>--demo-imports: the old PST of the demo is an import entry (not an account); --demo-view addresses: the tree starts in the address view (screenshots).</summary>
    private static readonly bool DemoImports = App.StartArgs.ContainsKey("demo-imports");

    private AppSettings _current = Fresh ? new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] } : new()
    {
        Ui = new UiSettings { ArchiveView = App.StartArgs.GetValueOrDefault("demo-view", "sources") },
        Imports = DemoImports
            ? [new ImportEntry { Id = FakeData.Pst2019Id, DisplayName = "archive-2019.pst", PstFilePath = @"D:\Old\archive-2019.pst", EmailAddress = FakeData.OwnAddress }]
            : [],
        AccountGroups = DemoGroup ? [new AccountGroupSettings(DemoGroupId, FakeData.OwnAddress)] : [],
        // --hotkey "Ctrl+Alt+Y": demo only, for tests (the default hotkey may be taken on the machine that runs them).
        Integration = App.StartArgs.TryGetValue("hotkey", out var hotkey) && hotkey.Length > 0
            ? new IntegrationSettings { QuickSearchHotkey = hotkey }
            : new IntegrationSettings(),
        Storages =
        [
            new StorageTarget { Id = "lokal", DisplayName = L10n.Get("Demo.StorageLocal"), Kind = StorageKind.LocalFolder, Path = @"C:\Users\Example\Documents\Mailgrove" },
            new StorageTarget
            {
                Id = "nas", DisplayName = L10n.Get("Demo.StorageNas"), Kind = StorageKind.SmbShare, Path = @"\\nas\archive\mailgrove",
                CredentialTarget = "Mailgrove/storage/nas",
            },
            new StorageTarget
            {
                Id = "usb", DisplayName = L10n.Get("Demo.StorageUsb"), Kind = StorageKind.LocalFolder, Path = @"E:\Mailgrove", Required = false, Enabled = false,
            },
        ],
        Accounts =
        [
            new AccountSettings { Id = FakeData.LimaId, DisplayName = "Example Mail", Kind = SourceKind.Imap, ImapHost = "imap.example.example", ImapPort = 993, ImapSsl = true, CredentialTarget = "Mailgrove/lima-info",
                EmailAddress = FakeData.OwnAddress, AccountGroupId = DemoGroup ? DemoGroupId : null },
            new AccountSettings { Id = FakeData.OutlookId, DisplayName = L10n.Get("Demo.OutlookPst"), Kind = SourceKind.OutlookStore, OutlookStoreDisplayName = L10n.Get("Demo.OutlookFile"), OutlookStoreFilePath = @"C:\Users\Example\Documents\Outlook Files\private.pst",
                Retention = new RetentionSettings { ArchiveOlderThanDays = 0, DeleteFromSourceAfterArchive = false, DeleteOlderThanDays = 365 } },
            .. (DemoImports ? Array.Empty<AccountSettings>() : [new AccountSettings { Id = FakeData.Pst2019Id, DisplayName = L10n.Get("Demo.Pst2019"), Kind = SourceKind.PstFile, PstFilePath = @"D:\Old\archive-2019.pst",
                EmailAddress = FakeData.OwnAddress, AccountGroupId = DemoGroup ? DemoGroupId : null }]),
        ],
    };

    public AppSettings Current => _current;
    public string? LastWarning => null;
    public event EventHandler? Changed;
    public Task<AppSettings> LoadAsync(CancellationToken ct) => Task.FromResult(_current);
    public Task SaveAsync(AppSettings settings, CancellationToken ct) { _current = settings; Changed?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
}

/// <summary>Simulates a run with progress. Real implementation: Engine/Agent + status.json.</summary>
public sealed class FakeRunService : IRunService
{
    private RunStatus _status;
    private CancellationTokenSource? _cts;
    private readonly List<RunSummary> _history;

    public FakeRunService()
    {
        var now = DateTimeOffset.Now;
        // The newest run happened right after the newest fake mail; older runs are one day apart at the same time of day.
        var last = FakeData.LastRunStarted;
        RunSummary Run(int daysAgo, int minutes, long added, long skipped, long deleted, params string[] warnings) =>
            new(last.AddDays(-daysAgo), last.AddDays(-daysAgo).AddMinutes(minutes), added, skipped, deleted, warnings);
        _history =
        [
            new(FakeData.LastRunStarted, FakeData.LastRunFinished, 128, 14, 0, []),
            Run(1, 9, 311, 40, 0),
            Run(2, 2, 0, 0, 0, L10n.Format("Demo.RunNoStorage", "C:\\Users\\Example\\Documents\\Mailgrove, \\\\nas\\archive\\mailgrove")),
            Run(3, 21, 2210, 380, 1840, L10n.Format("Demo.RunSkipped", L10n.Get("Demo.OutlookPst"), "Re: Rückfrage zum Angebot")),   // L10N-DATA: German sample subject
            Run(4, 4, 57, 3, 0),
            new(last.AddDays(-1).AddMinutes(12), last.AddDays(-1).AddMinutes(31), 2140, 0, 0, [], 0, "sync", 5, (long)(1.4 * 1024 * 1024 * 1024), L10n.Get("Demo.StorageNas")),
        ];
        _status = new RunStatus(false, null, _history[0], true, new DateTimeOffset(now.Date.AddDays(1).AddHours(2)));
    }

    public RunStatus Status => _status;
    public event EventHandler<RunStatus>? StatusChanged;
    public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>(_history.ToList());
    public void Cancel() => _cts?.Cancel();

    public async Task StartAsync(CancellationToken ct)
    {
        if (_status.IsRunning) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t = _cts.Token;
        var started = DateTimeOffset.Now;
        string[] accounts = ["Example Mail", L10n.Get("Demo.OutlookPst")];
        const long total = 120;
        long done = 0;
        try
        {
            foreach (var a in accounts)
                for (var i = 0; i < total / accounts.Length; i++)
                {
                    t.ThrowIfCancellationRequested();
                    await Task.Delay(40, t);
                    done++;
                    Publish(_status with { IsRunning = true, Progress = new RunProgress(a, "Enumerate", done, total, $"Message {done}") });
                }
            var summary = new RunSummary(started, DateTimeOffset.Now, done, 5, 0, []);
            _history.Insert(0, summary);
            Publish(_status with { IsRunning = false, Progress = null, LastRun = summary });
        }
        catch (OperationCanceledException)
        {
            Publish(_status with { IsRunning = false, Progress = null });
        }
    }

    private void Publish(RunStatus s) { _status = s; StatusChanged?.Invoke(this, s); }
}

/// <summary>Demo storage state: local and NAS are reachable, the optional USB disk is disabled. Tests show typical values.</summary>
public sealed class FakeStorageService : IStorageService
{
    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct)
    {
        var last = FakeData.LastRunFinished;
        IReadOnlyList<StorageStatus> list = settings.Storages.Select(t => t.Enabled
            ? new StorageStatus(t, true, last, null)
            : new StorageStatus(t, false, last.AddDays(-9), L10n.Get("StorageItem.Disabled") + ".")).ToList();
        return Task.FromResult(list);
    }

    public async Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        var smb = target.Kind == StorageKind.SmbShare;
        for (var i = 1; i <= 20; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(60, ct);
            progress?.Report(new(i <= 10 ? L10n.Get("Demo.PhaseWrite") : L10n.Get("Demo.PhaseRead"), i / 20.0));
        }
        var write = smb ? 94.3 : 812.0;
        var read = smb ? 108.7 : 1480.0;
        var seconds = 200 * 1024.0 / write + 200 * 1024.0 / read;
        var steps = new List<StorageTestStep>
        {
            new(smb ? Loc.Get("Test.ReachableLogon") : Loc.Get("Test.Reachable"), StorageTestLevel.Ok, target.Path),
            new(Loc.Get("Test.FolderContent"), StorageTestLevel.Ok, Loc.Get("Test.HasArchive")),
            new(Loc.Get("Test.CreateFolder"), StorageTestLevel.Ok, ".mailgrove-storagetest-3f9a1c2e"),
            new(Loc.Get("Test.Write"), StorageTestLevel.Ok, "64 KB"),
            new(Loc.Get("Test.ReadChecksum"), StorageTestLevel.Ok, Loc.Get("Test.ShaOk")),
            new(Loc.Get("Test.Rename"), StorageTestLevel.Ok, Loc.Get("Test.RenameDetail")),
            new(Loc.Get("Test.Delete"), StorageTestLevel.Ok, Loc.Get("Test.DeleteDetail")),
            new(Loc.Get("Test.FreeSpace"), StorageTestLevel.Ok, smb ? Loc.Format("Test.FreeDetail", (1842.3).ToString("N1", Loc.Culture) + " GB", (3725.0).ToString("N1", Loc.Culture) + " GB") : Loc.Format("Test.FreeDetail", (412.6).ToString("N1", Loc.Culture) + " GB", (931.5).ToString("N1", Loc.Culture) + " GB")),
            new(Loc.Format("Test.Latency", 20, 4), StorageTestLevel.Ok, smb ? Loc.Format("Test.LatencyDetail", (6.4).ToString("0.#", Loc.Culture), (2.1).ToString("0.#", Loc.Culture), (4.8).ToString("0.#", Loc.Culture))
                : Loc.Format("Test.LatencyDetail", (0.3).ToString("0.#", Loc.Culture), (0.1).ToString("0.#", Loc.Culture), (0.2).ToString("0.#", Loc.Culture))),
            new(Loc.Format("Test.Throughput", megabytes), StorageTestLevel.Ok, Loc.Format("Test.ThroughputDetail", write.ToString("0.#", Loc.Culture), read.ToString("0.#", Loc.Culture))),
        };
        var assessment = Loc.Format("Test.Assess", 200, Loc.Format("Test.Hours", (seconds / 3600).ToString("0.#", Loc.Culture))) + " " + Loc.Get("Test.AssessFast");
        return new StorageTestReport(target, steps, write, read, assessment, null, false);
    }

    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>Demo copy state: local is complete, the NAS holds 5 of 12 packs until a (fake) sync filled it.</summary>
    public Task<IReadOnlyList<StorageCopyInfo>> GetCopyInfoAsync(AppSettings settings, CancellationToken ct)
    {
        var list = new List<StorageCopyInfo>();
        foreach (var t in settings.Storages.Where(t => t.Enabled))
        {
            var filled = t.Id == "lokal" || FakeSyncService.Filled.Contains(t.Id);
            var space = t.Id == "lokal" ? new DiskSpaceInfo((long)(412.6 * Gb), (long)(931.5 * Gb)) : new DiskSpaceInfo((long)(1842.3 * Gb), (long)(3725.0 * Gb));
            var state = filled
                ? new Mailgrove.Store.TargetCopyState(new Mailgrove.Store.StoreTarget(t.Id, t.DisplayName, t.Path, t.Required), true, null, false, true,
                    4812, 12, (long)(3.2 * Gb), 4812, 12, (long)(3.2 * Gb), 0, 0, 0)
                : new Mailgrove.Store.TargetCopyState(new Mailgrove.Store.StoreTarget(t.Id, t.DisplayName, t.Path, t.Required), true, null, false, true,
                    2140, 5, (long)(1.4 * Gb), 4812, 12, (long)(3.2 * Gb), 2672, 7, (long)(1.8 * Gb));
            list.Add(new StorageCopyInfo(state, space));
        }
        return Task.FromResult<IReadOnlyList<StorageCopyInfo>>(list);
    }

    /// <summary>Demo analysis. --analysis new|space|existing|foreign picks the variant shown in the add dialog (screenshots).</summary>
    public Task<StorageAnalysis?> AnalyzeAsync(StorageTarget candidate, AppSettings settings, StorageTestReport? test, CancellationToken ct)
    {
        App.StartArgs.TryGetValue("analysis", out var variant);
        var a = new StorageAnalysis
        {
            Target = candidate, State = NewTargetState.New, CanAdd = true, CanCopy = true,
            ArchivePacks = 12, ArchiveMessages = 4812, ArchiveBytes = (long)(3.2 * Gb),
            MissingPacks = 12, MissingMessages = 4812, MissingBytes = (long)(3.2 * Gb),
            FreeBytes = (long)(1842.3 * Gb), TotalBytes = (long)(3725.0 * Gb),
            WriteMegabytesPerSecond = test?.WriteMegabytesPerSecond ?? 94.3, ReadMegabytesPerSecond = test?.ReadMegabytesPerSecond ?? 108.7,
            Message = Loc.Get("Analysis.EmptyNew"),
        };
        a = a with
        {
            RequiredFreeBytes = (long)Math.Ceiling(a.MissingBytes * StorageAnalyzer.ReserveFactor),
            EstimatedDuration = TimeSpan.FromSeconds(a.MissingBytes / (1024.0 * 1024) / a.WriteMegabytesPerSecond!.Value + a.MissingBytes / (1024.0 * 1024) / a.ReadMegabytesPerSecond!.Value),
        };
        a = variant switch
        {
            "space" => a with
            {
                FreeBytes = (long)(3.3 * Gb), TotalBytes = (long)(465.8 * Gb), EnoughSpace = false, CanCopy = false, RequiresConfirmationToAdd = true,
                SpaceWarning = Loc.Format("Analysis.NoSpace", (3.3).ToString("0.#", Loc.Culture) + " GB", (3.2).ToString("0.#", Loc.Culture) + " GB", (3.5).ToString("0.#", Loc.Culture) + " GB"),
            },
            "existing" => a with
            {
                State = NewTargetState.ExistingArchive, MissingPacks = 7, MissingMessages = 2672, MissingBytes = (long)(1.8 * Gb),
                Message = Loc.Format("Analysis.Completes", Loc.Plural("Analysis.FilesMissing", 7)),
            },
            "foreign" => a with
            {
                State = NewTargetState.ForeignArchive, CanAdd = false, CanCopy = false, MissingPacks = 0, MissingMessages = 0, MissingBytes = 0,
                Message = Loc.Get("Analysis.Foreign"),
            },
            _ => a,
        };
        return Task.FromResult<StorageAnalysis?>(a);
    }
}

/// <summary>Demo of "Sync now": a sync with progress for screenshots. --sync-hold keeps it at 38 %.</summary>
public sealed class FakeSyncService : ISyncService
{
    /// <summary>Targets the demo sync has filled (the demo copy state shows them complete afterwards).</summary>
    public static readonly HashSet<string> Filled = [];

    private const long Total = (long)(1.8 * 1024 * 1024 * 1024);
    private CancellationTokenSource? _cts;
    private SyncProgressInfo? _progress;

    public bool IsRunning { get; private set; }
    public SyncProgressInfo? Progress => _progress;
    public event EventHandler? Changed;
    public void Refresh() { }
    public void Cancel() => _cts?.Cancel();

    public async Task<SyncRunResult> RunAsync(string targetId, CancellationToken ct)
    {
        if (IsRunning) return new SyncRunResult(3, Loc.Get("Run.AlreadyRunningAny"));
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IsRunning = true;
        var started = DateTimeOffset.Now;
        var hold = App.StartArgs.ContainsKey("sync-hold");
        try
        {
            for (var i = 0; i <= 100; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var fraction = hold ? 0.38 : i / 100.0;
                var done = (long)(Total * fraction);
                _progress = new SyncProgressInfo
                {
                    State = SyncProgressFile.StateRunning, TargetId = targetId, TargetName = targetId, StartedAt = started, UpdatedAt = DateTimeOffset.Now,
                    PacksDone = (int)(7 * fraction), PacksTotal = 7, BytesDone = done, BytesTotal = Total, MessagesDone = (int)(2672 * fraction),
                    BytesPerSecond = 38.2 * 1024 * 1024, SecondsRemaining = Math.Max(1, (Total - done) / (38.2 * 1024 * 1024)),
                    CurrentPack = $"pack-20261216-HOSTA-{(int)(7 * fraction) + 1:D4}",
                };
                Changed?.Invoke(this, EventArgs.Empty);
                if (hold) { await Task.Delay(Timeout.Infinite, _cts.Token); }
                await Task.Delay(120, _cts.Token);
            }
            Filled.Add(targetId);
            return new SyncRunResult(0, null);
        }
        catch (OperationCanceledException)
        {
            return new SyncRunResult(130, null);
        }
        finally
        {
            IsRunning = false;
            _progress = null;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

public sealed class FakeMaintenanceService : IMaintenanceService
{
    public async Task RebuildIndexAsync(IProgress<string>? progress, CancellationToken ct)
    {
        for (var i = 1; i <= 5; i++) { await Task.Delay(300, ct); progress?.Report(L10n.Format("Demo.Reindexed", (i * 1000).ToString("N0", Loc.Culture), (5000).ToString("N0", Loc.Culture))); }
    }

    public async Task<VerifyReport> VerifyArchiveAsync(bool deep, CancellationToken ct)
    {
        await Task.Delay(900, ct);
        return new VerifyReport(12, 5000, []);
    }

    public Task<long> EstimateDeletionAsync(string accountId, int olderThanDays, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.Now.AddDays(-olderThanDays);
        var n = FakeData.All.LongCount(m => m.Message.Envelope.AccountId == accountId && m.Message.Envelope.Date < cutoff);
        return Task.FromResult(n);
    }
}

public sealed class FakeOutlookStoreCatalog : IOutlookStoreCatalog
{
    public Task<IReadOnlyList<OutlookStoreInfo>> ListStoresAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OutlookStoreInfo>>(
        [
            new(L10n.Get("Demo.OutlookFilePrivate"), @"C:\Users\Example\Documents\Outlook Files\private.pst", "0000fake-pst", OutlookStoreType.Pst, "mail@example.example"),
            new("old-mailbox@example.example", @"C:\Users\Example\AppData\Local\Microsoft\Outlook\old-mailbox@example.example.ost", "0000fake-ost", OutlookStoreType.OstImap, "old-mailbox@example.example"),
            new(L10n.Get("Store.Exchange"), "", "0000fake-ex", OutlookStoreType.ExchangePrimary, "info@company.example"),
        ]);
}

/// <summary>
/// Demo of the import dialog: a fixed analysis and a run with progress for screenshots. --import-hold keeps the run at 38 %;
/// --import-skips ends with a few skipped items.
/// </summary>
public sealed class FakeImportService : IImportService
{
    private CancellationTokenSource? _cts;

    public Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct) =>
        Task.FromResult(new PstAnalysis(12480, (long)(2.4 * 1024 * 1024 * 1024), 23, 30, TimeSpan.FromSeconds(3.1)));

    public async Task<ImportRunOutcome> RunAsync(string pstPath, string? address, IProgress<RunProgress> progress, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hold = App.StartArgs.ContainsKey("import-hold");
        const long total = 12480;
        try
        {
            for (var i = 0; i <= 100; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var done = hold ? (long)(total * 0.38) : total * i / 100;
                progress.Report(new RunProgress("import", "import", done, total, null));
                if (hold) await Task.Delay(Timeout.Infinite, _cts.Token);
                await Task.Delay(100, _cts.Token);
            }
            var skipped = App.StartArgs.ContainsKey("import-skips")
                ? [new ImportSkipped("Kalender/Termin 2016", L10n.Get("Demo.ImportSkipNoMail")), new ImportSkipped("Posteingang/Re: Rückfrage", L10n.Get("Demo.ImportSkipDamaged"))]   // L10N-DATA: German sample subject
                : new List<ImportSkipped>();
            return new ImportRunOutcome(false, false, new ImportResult(11930, 548, skipped), null);
        }
        catch (OperationCanceledException)
        {
            return new ImportRunOutcome(true, false, new ImportResult(4700, 40, []), null);
        }
    }

    public void Cancel() => _cts?.Cancel();
}
