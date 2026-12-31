using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Real;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;

namespace Mailgrove.App.Tests;

/// <summary>The window and a deduplication: a check waits for it, and what a run says about older entries is a notice, not an error.</summary>
[Collection("run-lock")]
public sealed class DedupInterplayTests : IDisposable
{
    private readonly TempFolder _dir = new();
    private readonly StubSettings _settings;

    public DedupInterplayTests()
    {
        var archive = _dir.File("archive");
        Directory.CreateDirectory(archive);
        _settings = new StubSettings(new AppSettings
        {
            LocalDataDir = _dir.Path,
            Storages = [new StorageTarget { Id = "a", DisplayName = "Example", Kind = StorageKind.LocalFolder, Path = archive }],
        });
    }

    public void Dispose() => _dir.Dispose();

    private RealMaintenanceService Maintenance() => new(_settings, new Mailgrove.Engine.InMemory.InMemorySearchIndex());

    // ---- check of the archive

    /// <summary>The locks are machine-wide: an archive run or another test run on this PC may hold one for a while.</summary>
    private static async Task<IDisposable?> DedupLockAsync()
    {
        for (var until = DateTime.UtcNow.AddSeconds(60); ; await Task.Delay(200))
            if (ArchiveLocks.TryForDedup() is { } held) return held;
            else if (DateTime.UtcNow > until) return null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_does_not_start_while_duplicates_are_processed(bool perTarget)
    {
        var service = Maintenance();
        Task Check() => perTarget ? service.VerifyPerTargetAsync(false, default) : service.VerifyArchiveAsync(false, default);
        using (var dedup = await DedupLockAsync())
        {
            Assert.NotNull(dedup);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(Check);
            Assert.Equal(Loc.Get("Verify.DedupRunning"), ex.Message);
        }
        await Check();                                                               // afterwards it works again
        using var free = await DedupLockAsync();                                      // and the check has given its lock back
        Assert.NotNull(free);
    }

    [Fact]
    public async Task Two_checks_do_not_disturb_each_other()
    {
        using var other = ArchiveLocks.TryForVerify();
        Assert.NotNull(other);
        Assert.NotNull(await Maintenance().VerifyPerTargetAsync(false, default));
    }

    [Theory]
    [InlineData("en", "Duplicates are being processed right now.")]
    [InlineData("de", "Gerade werden Duplikate verarbeitet.")]
    public async Task The_settings_page_says_why_there_was_no_check(string language, string reason)
    {
        using var _ = Loc.Scope(language);
        var vm = new SettingsViewModel(_settings, new StubStorageService(), Maintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences());
        using var dedup = await DedupLockAsync();
        Assert.NotNull(dedup);
        await vm.VerifyArchiveCommand.ExecuteAsync(null);
        Assert.Contains(reason, vm.MaintenanceText);
        Assert.True(vm.MaintenanceIsError);
        Assert.False(vm.IsBusy);
        Assert.False(File.Exists(_dir.File("verify-state.json")));                   // nothing was checked, so no result is recorded
    }

    // ---- notices of a run

    private static string[] Notices() =>
    [
        "mail: " + RunNotice.Make(Loc.Plural("Run.RecheckRead", 3)),
        "mail: " + RunNotice.Make(Loc.Plural("Run.RecheckAdded", 1)),
        "mail: " + RunNotice.Make(Loc.Plural("Run.RecheckOpen", 1200)),
        "mail: " + RunNotice.Make(Loc.Plural("Run.RecheckGone", 2)),
        "mail: " + RunNotice.Make(Loc.Plural("Run.RecheckUnreadable", 1)),
        RunNotice.Make(Loc.Plural("Run.ImportRecheck", 2, "archive-2019")),
        "mail: " + RunNotice.Make(Loc.Format("Run.CacheDamaged", "source-map.damaged-20261220-100000000.db")),
        "mail: " + RunNotice.Make(Loc.Get("Run.JournalUnclear")),
    ];

    private static RunSummary Summary(params string[] errors) => new(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow, 4, 0, 0, errors);

    private sealed class LastRun(RunSummary run) : IRunService
    {
        public Mailgrove.App.Services.RunStatus Status => new(false, null, run, true, null);
        public event EventHandler<Mailgrove.App.Services.RunStatus>? StatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public void Cancel() { }
        public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>([run]);
    }

    [Theory]
    [InlineData("en", "Notice: ")]
    [InlineData("de", "Hinweis: ")]   // L10N-DATA
    public async Task The_details_show_every_notice_in_full_and_in_the_language_of_the_window(string language, string lead)
    {
        using var _ = Loc.Scope(language);
        var notices = Notices();
        var vm = new RunsViewModel(new LastRun(Summary(notices)));
        await vm.RefreshAsync();
        Assert.Equal(notices.Select(n => n.Replace(RunNotice.Prefix, lead)), vm.Details.Skip(2));
    }

    [Theory]
    [InlineData("Notice: ")]
    [InlineData("Hinweis: ")]   // L10N-DATA
    public void The_marker_inside_a_notice_is_text(string marker)
    {
        using var _ = Loc.Scope("de");
        Assert.Equal("mail: Hinweis: Ordner \"Notice: x\"", AccountTexts.RunDetailLine($"mail: {marker}Ordner \"Notice: x\""));   // L10N-DATA
    }

    [Fact]
    public void Only_a_real_error_gets_the_warning_sign()
    {
        Assert.Equal("\uE73E", new RunItem(Summary()).ResultGlyph);
        Assert.Equal("\uE946", new RunItem(Summary(Notices())).ResultGlyph);
        Assert.Equal("\uE7BA", new RunItem(Summary([.. Notices(), "mail: Inbox [7]: broken"])).ResultGlyph);
    }

    /// <summary>The notice about an open import comes with every run until the file is imported again: it must not keep deleting switched off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_restore_a_run_with_notices_counts_as_finished_but_one_with_an_error_does_not(bool error)
    {
        DeletePause.Set(_dir.Path, DateTimeOffset.UtcNow.AddHours(-1), null);
        var run = new LastRun(Summary(error ? [.. Notices(), "mail: Inbox [7]: broken"] : Notices()));
        var banners = new RecoveryBannersViewModel(_settings, run, new SettingsService(_dir.File("settings.json"), backupToStorages: false));
        Assert.Equal(!error, banners.CanLiftDeletePause);
    }

    // ---- GoBD log

    [Theory]
    [InlineData("en", "dedup", "Started hiding duplicates")]
    [InlineData("en", "undo", "Started showing duplicates again")]
    [InlineData("de", "dedup", "Ausblenden von Duplikaten begonnen")]
    [InlineData("de", "undo", "Wiedereinblenden von Duplikaten begonnen")]
    public void The_log_says_what_was_started(string language, string action, string text)
    {
        using var _ = Loc.Scope(language);
        File.WriteAllText(Path.Combine(_settings.Current.Storages[0].Path, "format.json"), "{\"format\":\"mailtresor\",\"version\":1,\"archiveId\":\"a\"}");   // only a folder with an archive has a log
        AuditLog.Append(_settings.Current.Storages[0].Path, AuditEvents.DedupStart, new { run = "20261220T100000Z-abcdef", action, messages = 2 });
        var vm = new RunsViewModel(new LastRun(Summary()), _settings) { ShowAudit = true };
        Assert.Contains(text, Assert.Single(vm.AuditLines).Text);
    }
}
