using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.App.Tests;

internal sealed class StubSyncService : ISyncService
{
    public bool IsRunning { get; private set; }
    public SyncProgressInfo? Progress { get; private set; }
    public event EventHandler? Changed;
    public List<string> Started { get; } = [];
    public bool Cancelled { get; private set; }
    public SyncRunResult Result { get; set; } = new(0, null);
    public TaskCompletionSource? Gate { get; set; }
    public void Refresh() { }
    public void Cancel() => Cancelled = true;

    public void Publish(SyncProgressInfo? p)
    {
        Progress = p;
        IsRunning = p?.IsRunning == true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<SyncRunResult> RunAsync(string targetId, CancellationToken ct)
    {
        Started.Add(targetId);
        IsRunning = true;
        Changed?.Invoke(this, EventArgs.Empty);
        if (Gate is not null) await Gate.Task;
        IsRunning = false;
        Progress = null;
        Changed?.Invoke(this, EventArgs.Empty);
        return Result;
    }
}

internal sealed class CopyInfoStorageService : IStorageService
{
    public List<StorageCopyInfo> Infos { get; set; } = [];
    public StorageAnalysis? Analysis { get; set; }
    public StorageTestReport? Report { get; set; }
    public int CopyInfoCalls { get; private set; }
    public int AnalyzeCalls { get; private set; }
    public StorageTestReport? AnalyzedWith { get; private set; }

    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StorageStatus>>(settings.Storages.Select(t => new StorageStatus(t, true, null, null)).ToList());

    public Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct) =>
        Task.FromResult(Report ?? new StorageTestReport(target, [new("Erreichbar", StorageTestLevel.Ok, target.Path)], 100, 120, "ok", null, false));

    public Task<IReadOnlyList<StorageCopyInfo>> GetCopyInfoAsync(AppSettings settings, CancellationToken ct)
    {
        CopyInfoCalls++;
        return Task.FromResult<IReadOnlyList<StorageCopyInfo>>(Infos);
    }

    public Task<StorageAnalysis?> AnalyzeAsync(StorageTarget candidate, AppSettings settings, StorageTestReport? test, CancellationToken ct)
    {
        AnalyzeCalls++;
        AnalyzedWith = test;
        return Task.FromResult(Analysis);
    }
}

public class StorageTextsTests
{
    private static StorageTarget T(string id = "nas") => new() { Id = id, DisplayName = id, Kind = StorageKind.SmbShare, Path = @"\\nas\a" };

    private static TargetCopyState State(int messages = 124, int total = 124, int packs = 2, int totalPacks = 2, long bytes = 476 * 1024, bool reachable = true,
        bool foreign = false) =>
        new(new StoreTarget("nas", "nas", @"\\nas\a", true), reachable, null, foreign, true, messages, packs, bytes, total, totalPacks, bytes * totalPacks / Math.Max(packs, 1),
            total - messages, totalPacks - packs, bytes * (totalPacks - packs) / Math.Max(packs, 1));

    [Fact]
    public void CopyLine_ShowsMailsPacksAndSize()
    {
        Assert.Equal("124 of 124 emails · 2 of 2 archive files · 476 KB", StorageTexts.CopyLine(State()));
        Assert.Equal("62 of 124 emails · 1 of 2 archive files · 238 KB", StorageTexts.CopyLine(State(messages: 62, packs: 1, bytes: 238 * 1024)));
        Assert.Equal("4,812 of 4,812 emails · 12 of 12 archive files · 3.2 GB",
            StorageTexts.CopyLine(State(4812, 4812, 12, 12, (long)(3.2 * 1024 * 1024 * 1024))));
    }

    [Fact]
    public void CopyStatus_SaysCompleteOrHowManyPacksAreMissing()
    {
        Assert.Equal("complete", StorageTexts.CopyStatus(State()));
        Assert.Equal("1 archive file missing", StorageTexts.CopyStatus(State(messages: 62, packs: 1, totalPacks: 2)));
        Assert.Equal("5 archive files missing", StorageTexts.CopyStatus(State(messages: 0, packs: 0, totalPacks: 5, bytes: 0)));
    }

    [Fact]
    public void UnreachableOrForeign_AreNotShownAsNumbers()
    {
        Assert.Contains("not reachable", StorageTexts.CopyLine(State(reachable: false)));
        Assert.Contains("different archive", StorageTexts.CopyLine(State(foreign: true)));
        Assert.Contains("different archive", StorageTexts.CopyStatus(State(foreign: true)));
    }

    [Fact]
    public void SpaceLine_UsedAndFree()
    {
        var info = new StorageCopyInfo(State(), new DiskSpaceInfo((long)(970.2 * 1024 * 1024 * 1024), (long)(3566.4 * 1024 * 1024 * 1024)));
        Assert.Equal("used 476 KB · free 970.2 GB of 3,566.4 GB", StorageTexts.SpaceLine(info));
        Assert.Equal("used 476 KB · free space unknown", StorageTexts.SpaceLine(info with { Space = null }));
    }

    [Fact]
    public void ProgressLine_BytesPercentRateAndRemainingTime()
    {
        var p = new SyncProgressInfo
        {
            BytesDone = (long)(12.4 * 1024 * 1024 * 1024), BytesTotal = (long)(61.0 * 1024 * 1024 * 1024),
            BytesPerSecond = 38 * 1024 * 1024, SecondsRemaining = 21 * 60,
        };
        Assert.Equal("12.4 of 61.0 GB · 20 % · 38 MB/s · 21 min left", StorageTexts.ProgressLine(p));
        Assert.Equal("12.4 of 61.0 GB · 20 % · measuring speed …", StorageTexts.ProgressLine(p with { BytesPerSecond = 0, SecondsRemaining = null }));
    }

    [Theory]
    [InlineData(20, "20 s left")]
    [InlineData(95, "2 min left")]
    [InlineData(21 * 60, "21 min left")]
    [InlineData(2 * 3600 + 10 * 60, "2 h 10 min left")]
    [InlineData(30 * 3600, "more than 24 h left")]
    public void Eta_IsShortAndHuman(double seconds, string expected) => Assert.Equal(expected, StorageTexts.Eta(seconds));

    [Fact]
    public void LastSync_ReadsLikeTheOtherStatusTexts()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("never refilled", StorageTexts.LastSync(null, now));
        Assert.StartsWith("last refill today", StorageTexts.LastSync(now.AddHours(-1), now));
        Assert.StartsWith("last refill yesterday", StorageTexts.LastSync(now.AddDays(-1), now));
    }

    [Fact]
    public void RemoveDialog_SaysTheFilesStay()
    {
        var text = StorageTexts.RemoveTitle;
        Assert.Equal("Remove from Mailgrove (the files stay in the location)", text);
        Assert.Contains("Nothing is deleted", StorageTexts.RemoveText("NAS", hasCredentials: false));
        Assert.Contains("sign-in details", StorageTexts.RemoveText("NAS", hasCredentials: true));
    }
}

public class StorageAnalysisViewModelTests
{
    private static StorageTarget Target => new() { Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = @"\\nas\a" };

    private static StorageAnalysis Analysis(Func<StorageAnalysis, StorageAnalysis>? change = null)
    {
        var a = new StorageAnalysis
        {
            Target = Target, State = NewTargetState.New, CanAdd = true, CanCopy = true, EnoughSpace = true,
            ArchivePacks = 12, ArchiveMessages = 4812, ArchiveBytes = (long)(3.2 * 1024 * 1024 * 1024),
            MissingPacks = 12, MissingMessages = 4812, MissingBytes = (long)(3.2 * 1024 * 1024 * 1024),
            FreeBytes = (long)(970.2 * 1024 * 1024 * 1024), TotalBytes = (long)(3566.4 * 1024 * 1024 * 1024),
            WriteMegabytesPerSecond = 99.1, ReadMegabytesPerSecond = 98.1, EstimatedDuration = TimeSpan.FromMinutes(11),
            Message = "The location is empty and will get a new copy of the archive.",
        };
        return change?.Invoke(a) ?? a;
    }

    [Fact]
    public void Shows_ArchiveSize_FreeSpace_Duration_AndTheTargetsState()
    {
        var vm = new StorageAnalysisViewModel(Analysis());

        Assert.Equal("12 archive files · 4,812 emails · 3.2 GB", vm.ArchiveText);
        Assert.Equal("free 970.2 GB of 3,566.4 GB", vm.FreeSpaceText);
        Assert.Equal("about 11 min (write 99 MB/s, read 98 MB/s)", vm.DurationText);
        Assert.Equal("The location is empty and will get a new copy of the archive.", vm.StateText);
        Assert.False(vm.HasSpaceWarning);
    }

    [Fact]
    public void Normal_PrimaryIsCopyNow_SecondaryIsAddOnly()
    {
        var vm = new StorageAnalysisViewModel(Analysis());

        Assert.Equal("Add and copy now", vm.PrimaryText);
        Assert.Equal("Add only (copy at the next run)", vm.SecondaryText);
        Assert.True(vm.PrimaryEnabled);
        Assert.True(vm.SecondaryEnabled);
        Assert.False(vm.NeedsConfirmation);
    }

    [Fact]
    public void NotEnoughSpace_CopyIsBlocked_AddOnlyNeedsAnExplicitConfirmation()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with
        {
            EnoughSpace = false, CanCopy = false, RequiresConfirmationToAdd = true,
            SpaceWarning = "Der freie Platz (2 GB) reicht nicht für die 3,2 GB des Archivs plus 10 % Reserve (3,5 GB).",
        }));

        Assert.True(vm.HasSpaceWarning);
        Assert.False(vm.PrimaryEnabled);
        Assert.True(vm.NeedsConfirmation);
        Assert.False(vm.SecondaryEnabled);                 // not before the confirmation
        vm.ConfirmedAddWithoutSpace = true;
        Assert.True(vm.SecondaryEnabled);
        Assert.False(vm.PrimaryEnabled);                    // copying stays blocked
        vm.ConfirmedAddWithoutSpace = false;
        Assert.False(vm.SecondaryEnabled);
    }

    [Fact]
    public void ForeignArchive_NothingCanBeDone()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with
        {
            State = NewTargetState.ForeignArchive, CanAdd = false, CanCopy = false, Message = "Das Ziel enthält ein anderes Mailgrove-Archiv.",
        }));

        Assert.False(vm.PrimaryEnabled);
        Assert.False(vm.SecondaryEnabled);
        Assert.True(vm.IsRefused);
    }

    [Fact]
    public void ExistingArchive_SaysWhatIsMissing_AndPrimaryStaysCopy()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with
        {
            State = NewTargetState.ExistingArchive, MissingPacks = 3, MissingMessages = 120, MissingBytes = 90L * 1024 * 1024,
            Message = "Das Ziel enthält schon dieses Archiv (gleiche archiveId): wird ergänzt, 3 Packs fehlen. Vorhandenes bleibt unverändert.",
        }));

        Assert.Contains("wird ergänzt", vm.StateText);
        Assert.Equal("3 archive files · 120 emails · 90.0 MB still missing", vm.MissingText);
        Assert.True(vm.PrimaryEnabled);
    }

    [Fact]
    public void NothingToCopy_OnlyAddingIsOffered()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with { CanCopy = false, MissingPacks = 0, MissingMessages = 0, MissingBytes = 0, ArchivePacks = 0, ArchiveMessages = 0, ArchiveBytes = 0 }));

        Assert.Equal("Add", vm.PrimaryText);
        Assert.True(vm.PrimaryEnabled);
        Assert.False(vm.ShowSecondary);
    }

    [Fact]
    public void WithoutAMeasurement_NoDurationIsInvented()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with { EstimatedDuration = null, WriteMegabytesPerSecond = null, ReadMegabytesPerSecond = null }));
        Assert.Equal("unknown (no measurement)", vm.DurationText);
    }

    [Fact]
    public void ForeignFiles_ShowTheSuggestion()
    {
        var vm = new StorageAnalysisViewModel(Analysis(a => a with { State = NewTargetState.ForeignFiles, SuggestedPath = @"\\nas\a\Mailgrove", Message = "Der Ordner enthält fremde Dateien." }));
        Assert.Equal(@"\\nas\a\Mailgrove", vm.SuggestedPath);
        Assert.True(vm.PrimaryEnabled);
    }
}

public class SettingsCopyStateTests
{
    private static StorageTarget Local(string id) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = @"C:\Archiv\" + id };

    private static TargetCopyState State(string id, int have, int total, int packs, int totalPacks, long bytes = 476 * 1024) =>
        new(new StoreTarget(id, id, @"C:\Archiv\" + id, true), true, null, false, true, have, packs, bytes, total, totalPacks, bytes * totalPacks / Math.Max(packs, 1),
            total - have, totalPacks - packs, bytes);

    private static (SettingsViewModel Vm, CopyInfoStorageService Storage, StubSyncService Sync, StubSettings Settings) Create(params StorageTarget[] targets)
    {
        var storage = new CopyInfoStorageService();
        var sync = new StubSyncService();
        var settings = new StubSettings(new AppSettings { Storages = targets });
        var vm = new SettingsViewModel(settings, storage, new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences(), null, null, sync);
        return (vm, storage, sync, settings);
    }

    [Fact]
    public async Task RefreshShowsTheCopyStatePerTarget_AndAnActiveButtonOnlyWhenSomethingIsMissing()
    {
        var (vm, storage, _, _) = Create(Local("a"), Local("b"));
        storage.Infos =
        [
            new(State("a", 124, 124, 2, 2), new DiskSpaceInfo(900L << 30, 1000L << 30)),
            new(State("b", 62, 124, 1, 2), new DiskSpaceInfo(500L << 30, 1000L << 30)),
        ];

        await vm.RefreshCopyInfoAsync();

        var a = vm.Storages[0];
        Assert.Equal("124 of 124 emails · 2 of 2 archive files · 476 KB", a.CopyLine);
        Assert.Equal("complete", a.CopyStatus);
        Assert.False(a.CanSync);
        Assert.Equal("used 476 KB · free 900.0 GB of 1,000.0 GB", a.SpaceLine);
        var b = vm.Storages[1];
        Assert.Equal("62 of 124 emails · 1 of 2 archive files · 476 KB", b.CopyLine);
        Assert.Equal("1 archive file missing", b.CopyStatus);
        Assert.True(b.CanSync);
    }

    [Fact]
    public async Task ADisabledOrUnreachableTarget_CannotBeSynced()
    {
        var (vm, storage, _, _) = Create(Local("a"), Local("b"));
        var down = State("b", 0, 124, 0, 2) with { Reachable = false };
        storage.Infos = [new(State("a", 124, 124, 2, 2), null), new(down, null)];

        await vm.RefreshCopyInfoAsync();

        Assert.False(vm.Storages[1].CanSync);
        Assert.Contains("not reachable", vm.Storages[1].CopyLine);
    }

    [Fact]
    public async Task Sync_StartsTheAgentForThatTarget_ShowsProgress_AndRefreshesAfterwards()
    {
        var (vm, storage, sync, _) = Create(Local("a"), Local("b"));
        storage.Infos = [new(State("a", 124, 124, 2, 2), null), new(State("b", 62, 124, 1, 2), null)];
        await vm.RefreshCopyInfoAsync();
        sync.Gate = new TaskCompletionSource();
        var callsBefore = storage.CopyInfoCalls;

        var run = vm.SyncStorageAsync(vm.Storages[1]);
        sync.Publish(new SyncProgressInfo
        {
            State = SyncProgressFile.StateRunning, TargetId = "b", BytesDone = 50L << 20, BytesTotal = 200L << 20, BytesPerSecond = 10L << 20,
            SecondsRemaining = 15, PacksDone = 1, PacksTotal = 4,
        });

        Assert.Equal(["b"], sync.Started);
        Assert.True(vm.Storages[1].IsSyncing);
        Assert.False(vm.Storages[0].IsSyncing);
        Assert.Equal(25, vm.Storages[1].SyncPercent, 1);
        Assert.Equal("50.0 of 200.0 MB · 25 % · 10 MB/s · 15 s left", vm.Storages[1].SyncLine);
        Assert.False(vm.Storages[1].CanSync);                          // running: no second start
        Assert.True(vm.IsSyncRunning);

        sync.Gate.SetResult();
        await run;

        Assert.False(vm.Storages[1].IsSyncing);
        Assert.False(vm.IsSyncRunning);
        Assert.True(storage.CopyInfoCalls > callsBefore);              // state is read again once at the end
    }

    [Fact]
    public async Task Sync_FailureOrCancel_IsReported()
    {
        var (vm, storage, sync, _) = Create(Local("a"), Local("b"));
        storage.Infos = [new(State("a", 124, 124, 2, 2), null), new(State("b", 62, 124, 1, 2), null)];
        await vm.RefreshCopyInfoAsync();

        sync.Result = new SyncRunResult(130, null);
        await vm.SyncStorageAsync(vm.Storages[1]);
        Assert.Contains("cancelled", vm.SyncMessage);
        Assert.Contains("still missing", vm.SyncMessage);
        Assert.False(vm.SyncMessageIsError);

        sync.Result = new SyncRunResult(1, "Fehler: b: Pack fehlt weiterhin: pack-1");
        await vm.SyncStorageAsync(vm.Storages[1]);
        Assert.True(vm.SyncMessageIsError);
        Assert.Contains("Pack fehlt weiterhin", vm.SyncMessage);

        sync.Result = new SyncRunResult(3, "An archive run, a refill or an index rebuild is already in progress.");
        await vm.SyncStorageAsync(vm.Storages[1]);
        Assert.True(vm.SyncMessageIsError);
        Assert.Contains("already in progress", vm.SyncMessage);

        sync.Result = new SyncRunResult(0, null);
        await vm.SyncStorageAsync(vm.Storages[1]);
        Assert.False(vm.SyncMessageIsError);
        Assert.Contains("complete", vm.SyncMessage);
    }

    [Fact]
    public async Task CancelSync_UsesTheExistingCancelMechanism()
    {
        var (vm, _, sync, _) = Create(Local("a"));
        vm.CancelSyncCommand.Execute(null);
        Assert.True(sync.Cancelled);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ASyncStartedElsewhere_IsShown_AlsoWhenThePageWasOpenedLater()
    {
        var (vm, _, sync, _) = Create(Local("a"), Local("b"));
        sync.Publish(new SyncProgressInfo { State = SyncProgressFile.StateRunning, TargetId = "b", BytesDone = 10, BytesTotal = 100, PacksTotal = 2 });

        Assert.True(vm.Storages[1].IsSyncing);
        Assert.Equal(10, vm.Storages[1].SyncPercent, 1);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AddAndCopy_SavesTheSettingsFirst_ThenStartsTheSyncForTheNewTarget()
    {
        var (vm, _, sync, settings) = Create(Local("a"));

        var item = await vm.AddStorageAndSyncAsync("NAS", StorageKind.LocalFolder, @"C:\Archiv\nas", required: true);

        Assert.Equal(["nas"], sync.Started);
        Assert.Contains(settings.Current.Storages, t => t.Id == "nas" && t.Required);      // the agent reads settings.json
        Assert.Equal("nas", item.Id);
    }

    [Fact]
    public async Task AddOnly_DoesNotStartAnything()
    {
        var (vm, _, sync, _) = Create(Local("a"));

        vm.AddStorage("NAS", StorageKind.LocalFolder, @"C:\Archiv\nas", required: false);

        Assert.Empty(sync.Started);
        Assert.False(vm.Storages.Last().Required);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Analysis_RunsTheTestFirst_AndAnalysesOnlyAfterASuccessfulTest()
    {
        var (vm, storage, _, _) = Create(Local("a"));
        var candidate = new StorageTarget { Id = "neu", DisplayName = "neu", Kind = StorageKind.LocalFolder, Path = @"C:\Archiv\neu" };
        storage.Analysis = new StorageAnalysis { Target = candidate, CanAdd = true, CanCopy = true };

        storage.Report = new StorageTestReport(candidate, [new("Erreichbar", StorageTestLevel.Failed, "nein")], null, null, null, null, false);
        var failed = await vm.AnalyzeCandidateAsync(candidate, null, default);
        Assert.False(failed.TestOk);
        Assert.Null(failed.Analysis);
        Assert.Equal(0, storage.AnalyzeCalls);

        storage.Report = new StorageTestReport(candidate, [new("Erreichbar", StorageTestLevel.Ok, "ok")], 80, 90, null, null, false);
        var ok = await vm.AnalyzeCandidateAsync(candidate, null, default);
        Assert.True(ok.TestOk);
        Assert.NotNull(ok.Analysis);
        Assert.Same(storage.Report, storage.AnalyzedWith);                  // the rates of this test are used
    }
}
