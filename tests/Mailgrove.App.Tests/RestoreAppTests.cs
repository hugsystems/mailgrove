using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

/// <summary>The restore wizard (RC1) and the recovery banners (D-03) on the view model level, with a real archive on disk.</summary>
public sealed class RestoreAppTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mgrove-restore-app-" + Guid.NewGuid().ToString("N"));
    private string Share => Path.Combine(_root, "nas", "archive");
    private string NewPc => Path.Combine(_root, "new-pc");

    public RestoreAppTests() => Directory.CreateDirectory(Path.Combine(_root, "nas"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static MessageEnvelope Envelope(string account, string folder, string id, string subject) => new()
    {
        AccountId = account, FolderPath = folder, Source = SourceKind.Imap, SourceItemId = id, Format = MessageFormat.Eml,
        Date = new DateTimeOffset(2025, 3, 1, 8, 0, 0, TimeSpan.Zero), Subject = subject, From = "a@example.test",
    };

    /// <summary>An archive of the "old PC": three emails of one account, no configuration backup.</summary>
    private async Task WriteArchiveAsync()
    {
        var settings = new AppSettings
        {
            LocalDataDir = Path.Combine(_root, "old-pc"),
            Storages = [new StorageTarget { Id = "share", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = Share }],
        };
        await using var store = RealBackend.CreateStore(settings, new MemoryCreds());
        for (var i = 1; i <= 3; i++)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"Subject: Mail {i}\r\nFrom: a@example.test\r\n\r\nBody {i}\r\n");
            await store.PutAsync(Envelope("mail-konto", i == 3 ? "Projekte" : "Inbox", i.ToString(), $"Mail {i}"), new MemoryStream(bytes), default);
        }
        await store.FlushAsync(default);
    }

    private RestoreViewModel Vm(StubSettings settings) => new(settings, new MemoryCreds(), new MappedDrives(("Z:", @"\\nas\archive")));

    [Fact]
    public async Task Inspect_ShowsWhatWasFound_AndRestoreBringsBackTheSetupWithDeletingPaused()
    {
        await WriteArchiveAsync();
        var settings = new StubSettings(new AppSettings { LocalDataDir = NewPc });
        var vm = Vm(settings);
        RestoreResult? finished = null;
        vm.Finished += (_, r) => finished = r;

        await vm.SetPathAsync(Share);

        Assert.True(vm.HasInspection);
        Assert.False(vm.HasProblem);
        Assert.Contains(vm.SummaryLines, l => l.Label == "Emails" && l.Value == "3 emails");
        Assert.Contains(vm.SummaryLines, l => l.Label == "Accounts" && l.Value.StartsWith("mail-konto"));
        Assert.Contains(vm.SummaryLines, l => l.Label == "Last settings backup" && l.Value.StartsWith("none found"));
        Assert.Equal(["mail-konto"], vm.Passwords.Select(p => p.Name));
        Assert.True(vm.Passwords[0].NeedsServerData);
        Assert.Contains(vm.Storages, s => s.Path == Share);
        Assert.True(vm.CanRestore);
        Assert.False(Directory.Exists(NewPc));                              // looking writes nothing

        vm.Passwords[0].User = "anna@example.test";
        vm.Passwords[0].Password = "geheim";
        await vm.RestoreAsync();

        Assert.True(vm.Done);
        Assert.NotNull(finished);
        Assert.Equal(RestoreOutcome.Restored, finished!.Outcome);
        Assert.Equal("mail-konto", Assert.Single(settings.Current.Accounts).Id);
        Assert.True(DeletePause.IsActive(NewPc));
        Assert.Contains("3 emails are searchable", vm.ProgressText);
        Assert.False(vm.CanRestore);                                        // once is enough
    }

    [Fact]
    public async Task ADriveLetterBecomesItsNetworkName_BeforeTheFolderIsLookedAt()
    {
        await WriteArchiveAsync();
        var vm = Vm(new StubSettings(new AppSettings { LocalDataDir = NewPc }));
        // Z: is "\\nas\archive" for the stub: the same folder, reached through its UNC name.
        await vm.SetPathAsync(@"Z:\");
        Assert.Equal(@"\\nas\archive", vm.Path);
        Assert.NotNull(vm.PathNote);
        Assert.Contains(@"\\nas\archive", vm.PathNote);
    }

    [Fact]
    public async Task AForeignFolder_IsRefusedWithAClearMessage_AndNothingIsWritten()
    {
        var holiday = Path.Combine(_root, "holiday");
        Directory.CreateDirectory(holiday);
        File.WriteAllText(Path.Combine(holiday, "photo.jpg"), "x");
        var settings = new StubSettings(new AppSettings { LocalDataDir = NewPc });
        var vm = Vm(settings);

        await vm.SetPathAsync(holiday);

        Assert.False(vm.HasInspection);
        Assert.True(vm.HasProblem);
        Assert.Contains("does not hold a Mailgrove archive", vm.Message);
        Assert.False(vm.CanRestore);
        await vm.RestoreAsync();
        Assert.False(vm.Done);
        Assert.Empty(settings.Current.Accounts);
        Assert.False(Directory.Exists(NewPc));
        Assert.Equal(["photo.jpg"], Directory.GetFileSystemEntries(holiday).Select(Path.GetFileName));
    }

    [Fact]
    public async Task OnAPcWithAccounts_RestoreWaitsForTheConfirmationToReplaceTheSetup()
    {
        await WriteArchiveAsync();
        var existing = new AccountSettings { Id = "old", DisplayName = "old", Kind = SourceKind.Imap };
        var vm = Vm(new StubSettings(new AppSettings { LocalDataDir = NewPc, Accounts = [existing] }));
        await vm.SetPathAsync(Share);

        Assert.True(vm.HasInspection);
        Assert.True(vm.NeedsReplaceConfirmation);
        Assert.False(vm.CanRestore);
        vm.ReplaceConfirmed = true;
        Assert.True(vm.CanRestore);
    }

    [Fact]
    public async Task TheAssistant_OffersRestoreNextToANewArchive_AndClosesAfterTheRestore()
    {
        await WriteArchiveAsync();
        var settings = new StubSettings(new AppSettings { LocalDataDir = NewPc, Storages = [StorageTarget.CreateDefaultLocal()] });
        var onboarding = new OnboardingViewModel(settings, new ScriptedStorage(), new MemoryCreds(), new FakeOutlookAccountDiscovery(),
            new RecordingRun(), new ScriptedImapTester(), new MappedDrives());
        var closed = new List<OnboardingResult>();
        onboarding.Closed += (_, r) => closed.Add(r);

        Assert.Equal(0, onboarding.StartChoiceIndex);
        Assert.True(onboarding.ShowStorageCards);
        Assert.False(onboarding.ShowRestorePanel);
        Assert.True(onboarding.ShowStepProgress);

        onboarding.StartChoiceIndex = 1;                                    // the second radio button
        Assert.True(onboarding.IsRestoreMode);
        Assert.True(onboarding.ShowRestorePanel);
        Assert.False(onboarding.ShowStorageCards);
        Assert.False(onboarding.ShowStepProgress);
        Assert.False(onboarding.CanGoNext);
        Assert.Equal("Restore an existing archive", onboarding.Title);

        onboarding.StartChoiceIndex = 0;
        Assert.Equal(onboarding.Title, new OnboardingViewModel(settings, new ScriptedStorage(), new MemoryCreds(), new FakeOutlookAccountDiscovery(),
            new RecordingRun(), new ScriptedImapTester(), new MappedDrives()).Title);

        onboarding.StartRestore();
        await onboarding.Restore.SetPathAsync(Share);
        await onboarding.Restore.RestoreAsync();

        Assert.Equal(new OnboardingResult(false, false), Assert.Single(closed));
        Assert.Equal("mail-konto", Assert.Single(settings.Current.Accounts).Id);
        onboarding.Reset();                                                  // started again: back to "new archive"
        Assert.False(onboarding.IsRestoreMode);
        Assert.Equal("", onboarding.Restore.Path);
    }

    // ------------------------------------------------------------------ banners

    [Fact]
    public void DeletePausedBanner_ShowsUntilTheUserTurnsDeletingBackOn_AndOnlyAfterOneRun()
    {
        Directory.CreateDirectory(NewPc);
        var settings = new StubSettings(new AppSettings { LocalDataDir = NewPc });
        var banners = new RecoveryBannersViewModel(settings, new RecordingRun(), new SettingsService(Path.Combine(NewPc, "settings.json"), backupToStorages: false));
        Assert.False(banners.ShowDeletePaused);

        DeletePause.Set(NewPc, DateTimeOffset.UtcNow.AddMinutes(1), "id");
        banners.Refresh();
        Assert.True(banners.ShowDeletePaused);
        Assert.False(banners.CanLiftDeletePause);                           // no run since the restore yet
        Assert.Contains("Run an archive first", banners.DeletePausedHint);
        banners.LiftDeletePause();
        Assert.True(DeletePause.IsActive(NewPc));                           // refused: nothing changed

        var after = new RecoveryBannersViewModel(settings, new RunAfter(DateTimeOffset.UtcNow.AddMinutes(5)),
            new SettingsService(Path.Combine(NewPc, "settings.json"), backupToStorages: false));
        Assert.True(after.CanLiftDeletePause);
        Assert.Contains("turn it back on", after.DeletePausedHint);
        after.LiftDeletePause();
        Assert.False(DeletePause.IsActive(NewPc));
        Assert.False(after.ShowDeletePaused);
    }

    private sealed class RunAfter(DateTimeOffset finished) : IRunService
    {
        public Mailgrove.App.Services.RunStatus Status => new(false, null, new RunSummary(finished.AddMinutes(-1), finished, 5, 0, 0, []), true, null);
        public event EventHandler<Mailgrove.App.Services.RunStatus>? StatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public void Cancel() { }
        public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>([]);
    }

    [Fact]
    public async Task DamagedSettingsBanner_OffersTheLastWorkingSettings()
    {
        Directory.CreateDirectory(NewPc);
        var path = Path.Combine(NewPc, "settings.json");
        var file = new SettingsService(path, backupToStorages: false);
        file.Save(new AppSettings { PackTargetBytes = 111 });
        file.Save(new AppSettings { PackTargetBytes = 222 });
        var settings = new StubSettings(new AppSettings { LocalDataDir = NewPc });
        var banners = new RecoveryBannersViewModel(settings, new RecordingRun(), file);
        Assert.False(banners.ShowSettingsDamaged);

        File.WriteAllText(path, "{ not json");
        banners.Refresh();
        Assert.True(banners.ShowSettingsDamaged);
        Assert.True(banners.CanRestoreSettings);
        Assert.Equal("settings.json is damaged. Open Mailgrove to fix it, or restore settings.json.bak.", banners.SettingsMessage);

        await banners.RestoreSettingsAsync();

        Assert.False(banners.ShowSettingsDamaged);
        Assert.Null(banners.Error);
        Assert.Equal(111, file.Load().PackTargetBytes);
    }

    [Fact]
    public void DamagedSettingsBanner_WithoutACopy_SaysSoAndOffersNoButton()
    {
        Directory.CreateDirectory(NewPc);
        var path = Path.Combine(NewPc, "settings.json");
        File.WriteAllText(path, "");
        var banners = new RecoveryBannersViewModel(new StubSettings(new AppSettings { LocalDataDir = NewPc }), new RecordingRun(),
            new SettingsService(path, backupToStorages: false));
        Assert.True(banners.ShowSettingsDamaged);
        Assert.False(banners.CanRestoreSettings);
        Assert.Contains("no earlier working copy", banners.SettingsMessage);
    }
}
