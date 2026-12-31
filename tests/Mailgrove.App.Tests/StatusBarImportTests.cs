using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

/// <summary>The status bar when the scheduled task is missing while an import from the queue runs: both have to be readable.</summary>
public class StatusBarImportTests
{
    private const string Warning = "Scheduled runs are off: the Windows task is missing.";

    private static ImportQueueSnapshot Queue(ImportQueueState state) => new()
    {
        Entries = [new ImportQueueEntry { ImportId = "one", PstFilePath = "one.pst", DisplayName = "one.pst", State = state, Processed = 42, TotalMails = 100 }],
    };

    private static (MainViewModel Vm, ScheduleProblemSettings Settings, U1ImportViewModelTests.ScriptedImport Import) Create(AppSettings? current = null, SettingsService? file = null)
    {
        var settings = new ScheduleProblemSettings(current ?? new AppSettings());
        var import = new U1ImportViewModelTests.ScriptedImport();
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var vm = new MainViewModel(new RecordingRun(), new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService(),
            importQueue: new ImportQueueViewModel(import), banners: new RecoveryBannersViewModel(settings, file: file ?? new SettingsService(Path.Combine(Path.GetTempPath(), "mg-none", "settings.json"), backupToStorages: false)));
        Settle(vm);
        return (vm, settings, import);
    }

    /// <summary>
    /// The first tick of the two background timers comes at once, and without a dispatcher it runs on its own thread: it could put an old state over
    /// the one a test has just set. The tests refresh by hand, so the timers stop here and a tick under way gets the time to finish.
    /// </summary>
    private static void Settle(MainViewModel vm)
    {
        vm.StopStorageChecks();
        Thread.Sleep(200);
    }

    /// <summary>The text is cut off at its end when there is little room, so the warning has to come first.</summary>
    [Fact]
    public void The_schedule_warning_is_the_first_part_of_the_status_text()
    {
        var (vm, settings, _) = Create();
        try
        {
            settings.ScheduleProblem = Warning;
            settings.RaiseChanged();
            Assert.StartsWith(Warning, vm.StatusText);
        }
        finally { vm.StopStorageChecks(); }
    }

    /// <summary>The status bar shows the green tick only when its text holds no warning; the storage locations alone do not decide it.</summary>
    [Fact]
    public void A_schedule_warning_replaces_the_tick_of_the_status_bar()
    {
        var (vm, settings, _) = Create();
        try
        {
            Assert.False(vm.HasStatusWarning);

            settings.ScheduleProblem = Warning;
            settings.RaiseChanged();
            Assert.True(vm.HasStatusWarning);

            settings.ScheduleProblem = null;
            settings.RaiseChanged();
            Assert.False(vm.HasStatusWarning);
        }
        finally { vm.StopStorageChecks(); }
    }

    /// <summary>The two notices of 1.3.0 are warnings too: no green tick next to "Archive replaced" or a damaged import queue.</summary>
    [Fact]
    public void A_replaced_archive_and_a_damaged_queue_replace_the_tick_as_well()
    {
        var dir = Directory.CreateTempSubdirectory("mg-notice-").FullName;
        var (vm, settings, import) = Create(new AppSettings { LocalDataDir = dir });
        try
        {
            Assert.False(vm.HasStatusWarning);

            File.WriteAllText(Path.Combine(dir, "archive-changed.json"), "{}");
            settings.RaiseChanged();
            Assert.True(vm.HasStatusWarning);
            Assert.StartsWith("Archive replaced: rebuild the search index if the old archive does not come back", vm.StatusText);   // the status bar cuts the end off

            File.Delete(Path.Combine(dir, "archive-changed.json"));
            settings.RaiseChanged();
            Assert.False(vm.HasStatusWarning);

            import.Queue = new ImportQueueSnapshot { DamagedCopy = "import-queue.damaged-1.json" };
            vm.ImportQueue!.Refresh();
            Assert.True(vm.HasStatusWarning);
        }
        finally { vm.StopStorageChecks(); Directory.Delete(dir, true); }
    }

    /// <summary>The two recovery banners are warnings as well: no green tick below "Deleting is paused" or "The settings are damaged".</summary>
    [Fact]
    public void Paused_deleting_and_damaged_settings_replace_the_tick_as_well()
    {
        var dir = Directory.CreateTempSubdirectory("mg-banner-").FullName;
        var file = Path.Combine(dir, "settings.json");
        var (vm, settings, _) = Create(new AppSettings { LocalDataDir = dir }, new SettingsService(file, backupToStorages: false));
        try
        {
            Assert.False(vm.HasStatusWarning);

            DeletePause.Set(dir, DateTimeOffset.UtcNow, null);
            settings.RaiseChanged();
            Assert.True(vm.HasStatusWarning);
            Assert.StartsWith("Deleting paused", vm.StatusText);   // the sign says what it means, also in the tray where no banner is seen

            DeletePause.Clear(dir);
            settings.RaiseChanged();
            Assert.False(vm.HasStatusWarning);

            File.WriteAllText(file, "{ damaged");
            settings.RaiseChanged();
            Assert.True(vm.HasStatusWarning);
            Assert.StartsWith("Settings damaged", vm.StatusText);

            File.Delete(file);
            settings.RaiseChanged();
            Assert.False(vm.HasStatusWarning);
        }
        finally { vm.StopStorageChecks(); Directory.Delete(dir, true); }
    }

    /// <summary>"Turn it back on" in the banner changes no settings: the sign goes away without a settings event.</summary>
    [Fact]
    public void Turning_deleting_back_on_brings_the_tick_back()
    {
        var dir = Directory.CreateTempSubdirectory("mg-banner-").FullName;
        DeletePause.Set(dir, DateTimeOffset.UtcNow.AddHours(-1), null);
        var settings = new ScheduleProblemSettings(new AppSettings { LocalDataDir = dir });
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var banners = new RecoveryBannersViewModel(settings, new RestoreAppTests.RunAfter(DateTimeOffset.UtcNow), new SettingsService(Path.Combine(dir, "settings.json"), backupToStorages: false));
        var vm = new MainViewModel(new RecordingRun(), new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService(), banners: banners);
        Settle(vm);
        try
        {
            Assert.True(vm.HasStatusWarning);
            banners.LiftDeletePause();
            Assert.False(vm.HasStatusWarning);
        }
        finally { vm.StopStorageChecks(); Directory.Delete(dir, true); }
    }

    /// <summary>The encryption choice names the port of SSL/TLS and STARTTLS itself; only without encryption there is a hint next to it.</summary>
    [Theory]
    [InlineData(ImapSecurity.SslTls, "")]
    [InlineData(ImapSecurity.StartTls, "")]
    [InlineData(ImapSecurity.None, "Unencrypted: usually port 143")]
    public void The_port_hint_does_not_repeat_the_choice(ImapSecurity security, string expected) =>
        Assert.Equal(expected, new ImapAccountForm { Security = security }.PortAdvice);

    /// <summary>The queue line already says how far the import is. Bar and counter give their room to the warning, and only then.</summary>
    [Fact]
    public void The_progress_details_make_room_only_while_there_is_a_warning_and_an_import_runs()
    {
        var (vm, settings, import) = Create();
        try
        {
            import.Queue = Queue(ImportQueueState.Running);
            vm.ImportQueue!.Refresh();
            Assert.True(vm.ShowProgressDetails);

            settings.ScheduleProblem = Warning;
            settings.RaiseChanged();
            Assert.False(vm.ShowProgressDetails);
            Assert.NotEmpty(vm.ImportQueue.StatusLine);

            import.Queue = Queue(ImportQueueState.Waiting);                    // an archive run is first: its progress is shown again
            vm.ImportQueue.Refresh();
            Assert.True(vm.ShowProgressDetails);

            import.Queue = Queue(ImportQueueState.Running);
            vm.ImportQueue.Refresh();
            Assert.False(vm.ShowProgressDetails);

            settings.ScheduleProblem = null;
            settings.RaiseChanged();
            Assert.True(vm.ShowProgressDetails);
        }
        finally { vm.StopStorageChecks(); }
    }
}
