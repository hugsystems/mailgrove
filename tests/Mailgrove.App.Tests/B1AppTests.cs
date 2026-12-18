using System.Net.Sockets;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Real;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.App.Tests;

internal sealed class RecordingRun : IRunService
{
    public int Started { get; private set; }
    public Mailgrove.App.Services.RunStatus Status => new(false, null, null, true, null);
    public event EventHandler<Mailgrove.App.Services.RunStatus>? StatusChanged { add { } remove { } }
    public Task StartAsync(CancellationToken ct) { Started++; return Task.CompletedTask; }
    public void Cancel() { }
    public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>([]);
}

internal sealed class ScriptedDiscovery(params DiscoveredAccount[] accounts) : IOutlookAccountDiscovery
{
    public Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DiscoveredAccount>>(accounts);
}

internal sealed class ScriptedImapTester(Func<ImapEndpoint, ImapCheckResult>? answer = null) : IImapConnectionTester
{
    public List<ImapEndpoint> Calls { get; } = [];
    public Task<ImapCheckResult> CheckAsync(ImapEndpoint e, CancellationToken ct)
    {
        Calls.Add(e);
        return Task.FromResult(answer?.Invoke(e) ?? new ImapCheckResult(true, "OK"));
    }
}

/// <summary>Storage service that reports success or the first failing step of the connection test.</summary>
internal sealed class ScriptedStorage(bool ok = true, string failure = "Anmeldung") : IStorageService
{
    public List<(StorageTarget Target, int Mb)> Tests { get; } = [];
    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StorageStatus>>(settings.Storages.Select(t => new StorageStatus(t, true, null, null)).ToList());

    public Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        Tests.Add((target, megabytes));
        var steps = ok ? new List<StorageTestStep> { new("Erreichbar", StorageTestLevel.Ok, target.Path) }
                       : [new("Reachable and sign-in", StorageTestLevel.Failed, failure)];
        return Task.FromResult(new StorageTestReport(target, steps, 100, 100, "", null, false));
    }
}

internal sealed class MappedDrives(params (string Drive, string Unc)[] map) : IUniversalNames
{
    public string? TryResolve(string path) =>
        map.Where(m => path.StartsWith(m.Drive, StringComparison.OrdinalIgnoreCase)).Select(m => m.Unc + path[m.Drive.Length..]).FirstOrDefault();
}

public class UncPathTests
{
    private static readonly MappedDrives Z = new(("Z:", @"\\nas\archiv"));

    [Fact]
    public void A_connected_drive_becomes_the_unc_path_because_the_agent_runs_without_the_mapping()
    {
        var r = UncPath.Resolve(@"Z:\mailgrove\2026", Z);
        Assert.Equal(@"\\nas\archiv\mailgrove\2026", r.Path);
        Assert.Equal("Z:", r.FromDrive);
        Assert.True(r.WasMappedDrive);
    }

    [Fact]
    public void The_root_of_a_drive_has_no_trailing_backslash()
    {
        Assert.Equal(@"\\nas\archiv", UncPath.Resolve(@"Z:\", Z).Path);
    }

    /// <summary>
    /// The real Windows call against every network drive mapped on this PC (none on a build agent: nothing to check). Regression:
    /// the size query with a null buffer answers 87 on current Windows, and every mapped drive was taken for a local path.
    /// </summary>
    [Fact]
    public void A_drive_mapped_in_windows_resolves_to_its_unc_name()
    {
        var mapped = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network && d.IsReady).ToList();
        foreach (var drive in mapped)
        {
            var r = UncPath.Resolve(drive.Name + "Mailgrove-probe", new Win32UniversalNames());
            Assert.True(r.WasMappedDrive, drive.Name + " was not recognised as a network drive");
            Assert.StartsWith(@"\\", r.Path);
            Assert.EndsWith(@"\Mailgrove-probe", r.Path);
        }
        Assert.Null(new Win32UniversalNames().TryResolve(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
    }

    [Theory]
    [InlineData(@"C:\Users\x\Documents\Mailgrove")]    // local drive: not a network drive
    [InlineData(@"\\nas\archiv\mailgrove")]              // already UNC
    [InlineData(@"relativ\pfad")]
    [InlineData("")]
    public void Local_unc_and_odd_paths_stay_as_they_are(string path)
    {
        var r = UncPath.Resolve(path, Z);
        Assert.Equal(path, r.Path);
        Assert.Null(r.FromDrive);
    }

    [Fact]
    public void The_windows_call_for_a_local_drive_gives_no_unc_name()
    {
        // WNetGetUniversalName on the system drive: not a network drive, so the path is unchanged.
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)!;
        var r = UncPath.Resolve(systemDrive + "Windows");
        Assert.Equal(systemDrive + "Windows", r.Path);
        Assert.False(r.WasMappedDrive);
    }
}

public class AutoSaverTests
{
    [Fact]
    public async Task Many_changes_in_a_short_time_are_one_save()
    {
        var saves = 0;
        var clock = new ManualTimeProvider();
        using var saver = new AutoSaver(() => { Interlocked.Increment(ref saves); return Task.CompletedTask; }, TimeSpan.FromMilliseconds(80), time: clock);
        for (var i = 0; i < 10; i++) { saver.Touch(); clock.Advance(TimeSpan.FromMilliseconds(10)); }   // every touch restarts the delay
        Assert.Equal(0, saves);
        Assert.True(saver.IsDirty);

        clock.Advance(TimeSpan.FromMilliseconds(80));
        await WaitFor.UntilAsync(() => Volatile.Read(ref saves) == 1 && !saver.IsDirty, "the single debounced save");
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, saves);
    }

    [Fact]
    public async Task Flush_saves_at_once_and_a_change_during_a_save_is_saved_right_after()
    {
        var saves = 0;
        AutoSaver? saver = null;
        saver = new AutoSaver(async () =>
        {
            if (Interlocked.Increment(ref saves) == 1) { saver!.Touch(); await Task.Yield(); }
        }, TimeSpan.FromHours(1), time: new ManualTimeProvider());
        saver.Touch();

        await saver.FlushAsync();

        Assert.Equal(2, saves);
        saver.Dispose();
    }

    [Fact]
    public async Task Flush_without_a_change_saves_nothing()
    {
        var saves = 0;
        using var saver = new AutoSaver(() => { saves++; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(10));
        await saver.FlushAsync();
        Assert.Equal(0, saves);
    }
}

public class AutoSaveSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-b1-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingScheduler _scheduler = new();
    private readonly MemoryCreds _creds = new();

    public AutoSaveSettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string File_ => Path.Combine(_dir, "settings.json");

    private RealSettingsService NewService() => new(_scheduler, new SettingsService(File_));

    private SettingsViewModel NewVm(RealSettingsService? service = null, IImapConnectionTester? tester = null)
    {
        var vm = new SettingsViewModel(service ?? NewService(), new StubStorageService(), new StubMaintenance(), _creds, new StubCatalog(), new UiPreferences(),
            imapTester: tester);
        vm.AutoSaveDelay = TimeSpan.FromMilliseconds(30);
        return vm;
    }

    [Fact]
    public async Task An_imap_account_that_was_added_is_still_there_after_the_app_is_loaded_again()
    {
        var vm = NewVm();
        vm.AddImapAccount("alex.meyer@example.com", "imap.example.com", 993, true, "alex.meyer@example.com", "geheim");
        await vm.FlushSaveAsync();

        // "App neu laden": new service reads settings.json, new view model
        var reloaded = NewVm();
        var account = Assert.Single(reloaded.Accounts);
        Assert.Equal("imap.example.com", account.ToSettings().ImapHost);
        Assert.True(account.IsComplete);
        Assert.NotNull(_creds.Read(account.ToSettings().CredentialTarget!));
        var json = await File.ReadAllTextAsync(File_);
        Assert.DoesNotContain("geheim", json);
        Assert.Equal(AppSettings.CurrentSchemaVersion, new SettingsService(File_).Load().SchemaVersion);
    }

    [Fact]
    public async Task Without_a_password_the_account_stays_in_the_list_marked_but_is_not_saved_yet()
    {
        var vm = NewVm();
        var item = vm.AddImapAccount("Test", "imap.example.org", 993, true, "user", "");
        await vm.FlushSaveAsync();

        Assert.False(item.IsComplete);
        Assert.Equal("incomplete: password missing", item.StatusText);
        Assert.Single(vm.Accounts);                                           // not lost
        Assert.Empty(new SettingsService(File_).Load().Accounts);              // but not written
    }

    [Fact]
    public async Task Every_change_on_every_page_is_saved_without_a_save_button()
    {
        var vm = NewVm();
        vm.AutostartInTray = false;
        vm.ScheduleModeIndex = 1;
        vm.DailyAt = new TimeSpan(3, 30, 0);
        vm.VerifySamplePercent = 5;
        vm.PstImportIndex = 2;
        await vm.FlushSaveAsync();

        var s = new SettingsService(File_).Load();
        Assert.False(s.Integration.AutostartInTray);
        Assert.Equal(ScheduleMode.Daily, s.Schedule.Mode);
        Assert.Equal(new TimeOnly(3, 30), s.Schedule.DailyAt);
        Assert.Equal(5, s.Schedule.Verification.SamplePercent);
        Assert.Equal(PstImportMode.Reconstruct, s.PstImport);
        Assert.Equal("Saved", vm.SaveText);
        Assert.True(vm.ShowSaved);
    }

    [Fact]
    public async Task The_timer_saves_by_itself_after_the_delay()
    {
        var vm = NewVm();
        vm.AutostartInTray = false;
        Assert.True(vm.IsSaving);

        await WaitFor.UntilAsync(() => File.Exists(File_), "the auto-save to write settings.json");

        Assert.True(File.Exists(File_));
        Assert.False(new SettingsService(File_).Load().Integration.AutostartInTray);
    }

    [Fact]
    public async Task Invalid_input_is_not_written_and_the_problem_is_shown_inline_until_it_is_fixed()
    {
        var vm = NewVm();
        vm.AutostartInTray = false;
        await vm.FlushSaveAsync();
        var before = await File.ReadAllTextAsync(File_);

        vm.QuickSearchHotkey = "F";
        await vm.FlushSaveAsync();
        Assert.True(vm.SaveFailed);
        Assert.StartsWith("Not saved:", vm.SaveText);
        Assert.Equal(before, await File.ReadAllTextAsync(File_));

        vm.QuickSearchHotkey = "Strg+Alt+K";
        await vm.FlushSaveAsync();
        Assert.False(vm.SaveFailed);
        Assert.Equal("Saved", vm.SaveText);
        Assert.Equal("Ctrl+Alt+K", new SettingsService(File_).Load().Integration.QuickSearchHotkey);
    }

    [Fact]
    public async Task A_storage_without_a_path_is_not_saved()
    {
        var vm = NewVm();
        vm.Storages[0].Path = "";
        await vm.FlushSaveAsync();
        Assert.True(vm.SaveFailed);
        Assert.Contains("path", vm.SaveText);
    }

    [Fact]
    public async Task Saving_is_atomic_no_temp_files_stay_and_the_old_file_is_kept_as_a_backup_once()
    {
        // a file from before B1
        await File.WriteAllTextAsync(File_, """{ "storages": [ { "id": "lokal", "displayName": "Lokal", "kind": "LocalFolder", "path": "D:\\Archiv" } ], "schedule": { "enabled": false } }""");
        var vm = NewVm();
        Assert.Equal(2, vm.ScheduleModeIndex);          // switched off stays "manual only"
        vm.AutostartInTray = true;
        await vm.FlushSaveAsync();
        vm.AutostartInTray = false;
        await vm.FlushSaveAsync();

        var names = Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).OrderBy(n => n).ToArray();
        // settings.json.bak is the "last working settings" copy that every save keeps (D-03); .v1.bak is the one-time copy of the pre-B1 file.
        Assert.Equal(["settings.json", "settings.json.bak", "settings.json.v1.bak"], names);
        Assert.Contains("\"enabled\": false", await File.ReadAllTextAsync(File_ + ".v1.bak"));
    }

    [Fact]
    public async Task The_task_scheduler_is_only_touched_when_the_schedule_changed()
    {
        var service = NewService();
        var vm = NewVm(service);
        vm.AutostartInTray = false;
        await vm.FlushSaveAsync();
        Assert.Single(_scheduler.Applied);                        // first save of the session

        vm.QuickSearchEnabled = false;
        await vm.FlushSaveAsync();
        Assert.Single(_scheduler.Applied);                        // nothing about the schedule changed

        vm.ScheduleModeIndex = 1;
        await vm.FlushSaveAsync();
        Assert.Equal(2, _scheduler.Applied.Count);
        Assert.Equal(ScheduleMode.Daily, _scheduler.Applied[1].Mode);
    }

    [Fact]
    public async Task Defaults_of_a_new_installation_are_hourly_autostart_on_thorough_check()
    {
        var vm = NewVm();
        Assert.Equal(0, vm.ScheduleModeIndex);
        Assert.True(vm.AutostartInTray);
        Assert.True(vm.DeepVerify);
        Assert.True(vm.VerificationEnabled);
        Assert.Equal(PstImportMode.Auto, vm.BuildSettings().PstImport);
        Assert.Equal(ScheduleMode.Hourly, vm.BuildSettings().Schedule.Mode);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Manual_schedule_switches_the_task_off()
    {
        var vm = NewVm();
        vm.ScheduleModeIndex = 2;
        await vm.FlushSaveAsync();
        var s = new SettingsService(File_).Load();
        Assert.Equal(ScheduleMode.Manual, s.Schedule.Mode);
        Assert.False(s.Schedule.IsActive);
    }

    // ---- manual IMAP account: all fields, check with a clear error

    [Fact]
    public async Task A_manual_imap_account_with_starttls_and_all_fields_is_saved_like_that()
    {
        var vm = NewVm();
        var form = new ImapAccountForm { DisplayName = "Büro", Host = "mail.example.org", User = "info", Password = "pw", Security = ImapSecurity.StartTls };
        Assert.Equal(143, form.PortNumber);                    // the port follows the encryption
        vm.AddImapAccount(form);
        await vm.FlushSaveAsync();

        var a = Assert.Single(new SettingsService(File_).Load().Accounts);
        Assert.Equal(("Büro", "mail.example.org", 143, true), (a.DisplayName, a.ImapHost, a.ImapPort, a.ImapSsl));
        Assert.Equal("info", _creds.Read(a.CredentialTarget!)!.Value.User);
    }

    [Fact]
    public async Task Check_connection_reports_the_testers_answer_in_the_form()
    {
        var tester = new ScriptedImapTester(_ => ImapErrorTexts.Describe(new MailKit.Security.AuthenticationException("no"), new ImapEndpoint("h", 993, ImapSecurity.SslTls, "u", "p")));
        var vm = NewVm(tester: tester);
        var form = new ImapAccountForm { Host = "imap.example.org", User = "u", Password = "p" };

        await vm.CheckImapAsync(form);

        Assert.Equal(CheckState.Failed, form.CheckState);
        Assert.Contains("sign-in", form.CheckText);
        Assert.Equal("imap.example.org", Assert.Single(tester.Calls).Host);
    }

    // ---- retention for several accounts at once

    private static AppSettings ThreeAccounts() => new()
    {
        Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")],
        Accounts =
        [
            new AccountSettings { Id = "a", DisplayName = "A", Kind = SourceKind.Imap, ImapHost = "h", CredentialTarget = "t/a" },
            new AccountSettings { Id = "b", DisplayName = "B", Kind = SourceKind.Imap, ImapHost = "h", CredentialTarget = "t/b" },
            new AccountSettings { Id = "p", DisplayName = "P", Kind = SourceKind.PstFile, PstFilePath = @"D:\p.pst" },
        ],
    };

    private SettingsViewModel VmWith(AppSettings s)
    {
        _creds.Write("t/a", "u", "p"); _creds.Write("t/b", "u", "p");
        var vm = new SettingsViewModel(new StubSettings(s), new StubStorageService(), new StubMaintenance(), _creds, new StubCatalog(), new UiPreferences());
        vm.AutoSaveDelay = TimeSpan.FromHours(1);
        return vm;
    }

    [Fact]
    public void One_setting_applies_to_all_selected_accounts_including_a_continuously_archived_pst()
    {
        var vm = VmWith(ThreeAccounts());

        vm.SetRetentionSelection(vm.Accounts);
        vm.Retention.DeleteFromSource = true;
        vm.Retention.DeleteOlderThanDays = 90;

        Assert.All(vm.Accounts, a => { Assert.True(a.DeleteFromSource); Assert.Equal(90, a.DeleteOlderThanDays); });
        var saved = vm.BuildSettings().Accounts;
        Assert.All(saved, a => { Assert.True(a.Retention.DeleteFromSourceAfterArchive); Assert.Equal(90, a.Retention.DeleteOlderThanDays); });
        Assert.Equal("Applies to 3 accounts together.", vm.Retention.ScopeText);
    }

    [Fact]
    public void An_exception_is_made_by_selecting_only_that_account_and_the_difference_is_announced_on_the_next_multi_selection()
    {
        var vm = VmWith(ThreeAccounts());
        vm.SetRetentionSelection(vm.Accounts);
        vm.Retention.DeleteFromSource = true;

        vm.SetRetentionSelection([vm.Accounts[1]]);
        vm.Retention.DeleteFromSource = false;                 // exception for "B"

        Assert.True(vm.Accounts[0].DeleteFromSource);
        Assert.False(vm.Accounts[1].DeleteFromSource);
        vm.SetRetentionSelection(vm.Accounts);
        Assert.True(vm.Retention.HasMixed);
        Assert.Contains("different values", vm.Retention.MixedText);
        Assert.Contains("deletes nothing from the source", vm.Accounts[1].RetentionSummary);
    }

    [Fact]
    public void A_one_time_pst_import_and_an_ost_store_cannot_delete_and_say_why()
    {
        var s = ThreeAccounts() with
        {
            Accounts =
            [
                new AccountSettings { Id = "once", DisplayName = "Alt", Kind = SourceKind.PstFile, PstFilePath = @"D:\alt.pst", OneTimeImport = true,
                                      Retention = new RetentionSettings { DeleteFromSourceAfterArchive = true } },
                new AccountSettings { Id = "ost", DisplayName = "OST", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\x\a.ost" },
                new AccountSettings { Id = "pst", DisplayName = "PST", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\x\a.pst" },
            ],
        };
        var vm = VmWith(s);

        Assert.False(vm.Accounts[0].CanDeleteFromSource);
        Assert.False(vm.Accounts[0].DeleteFromSource);        // switched off although the file said on
        Assert.False(vm.Accounts[1].CanDeleteFromSource);
        Assert.Equal(OutlookDeleteHint.Text, vm.Accounts[1].DeleteBlockedReason);
        Assert.True(vm.Accounts[2].CanDeleteFromSource);

        vm.SetRetentionSelection(vm.Accounts);
        vm.Retention.DeleteFromSource = true;
        Assert.False(vm.Accounts[0].DeleteFromSource);
        Assert.False(vm.Accounts[1].DeleteFromSource);
        Assert.True(vm.Accounts[2].DeleteFromSource);
    }

    [Fact]
    public void A_pst_file_is_added_as_a_running_source_and_a_one_time_import_is_no_account()
    {
        var vm = VmWith(new AppSettings
        {
            Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")],
            Imports = [new ImportEntry { Id = "import-2019", DisplayName = "2019.pst", PstFilePath = @"D:\Alt\2019.pst", EmailAddress = "me@example.test" }],
        });

        var live = vm.AddPstFile(@"D:\Alt\privat.pst");

        Assert.False(live.OneTimeImport);
        Assert.True(live.CanDeleteFromSource);
        Assert.Equal("PST file", live.KindText);                     // U1: "PST file", not "PST file (ongoing)"
        var import = Assert.Single(vm.Imports);                      // listed apart from the accounts, with its address
        Assert.Equal("me@example.test", import.EmailAddress);
        var saved = vm.BuildSettings();
        Assert.Equal([live.Id], saved.Accounts.Select(a => a.Id).ToArray());
        Assert.Equal("import-2019", Assert.Single(saved.Imports).Id);
    }

    // ---- account groups from the archive tree must not be undone by the next auto-save

    [Fact]
    public async Task A_group_made_in_the_tree_survives_the_next_auto_save_of_the_settings_page()
    {
        var service = NewService();
        await service.SaveAsync(ThreeAccounts() with { Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")] }, default);
        _creds.Write("t/a", "u", "p"); _creds.Write("t/b", "u", "p");
        var vm = NewVm(service);

        // the archive tree merges A and B and saves
        await service.SaveAsync(AccountGroups.Merge(service.Current, ["a", "b"]), default);
        vm.AutostartInTray = false;                      // an unrelated change on the settings page
        await vm.FlushSaveAsync();

        var s = new SettingsService(File_).Load();
        Assert.Equal(s.Accounts[0].AccountGroupId, s.Accounts[1].AccountGroupId);
        Assert.NotNull(s.Accounts[0].AccountGroupId);
        Assert.Single(s.AccountGroups);
    }
}

public class ImapFormTests
{
    [Fact]
    public void All_fields_are_checked_with_a_clear_message()
    {
        var f = new ImapAccountForm();
        Assert.Contains("server", f.Validate());
        f.Host = "imap://mail.example.org:993";
        Assert.Contains("without \"imap://\"", f.Validate());
        f.Host = "mail.example.org:993";
        Assert.Contains("Put the port in the", f.Validate());
        f.Host = "mail.example.org";
        Assert.Contains("user name", f.Validate());
        f.User = "info";
        Assert.Contains("password", f.Validate());
        Assert.Null(f.Validate(passwordRequired: false));
        f.Password = "x";
        Assert.Null(f.Validate());
    }

    [Fact]
    public void The_encryption_and_the_port_must_fit_together_the_way_the_source_reads_them()
    {
        var f = new ImapAccountForm { Host = "h", User = "u", Password = "p" };
        Assert.Equal(993, f.PortNumber);
        f.Security = ImapSecurity.StartTls;
        Assert.Equal(143, f.PortNumber);                       // follows
        f.Port = 993;
        Assert.Contains("port 993", f.Validate());              // STARTTLS on 993 would be read as SSL/TLS
        f.Security = ImapSecurity.SslTls;
        f.Port = 994;
        Assert.Contains("only on port 993", f.Validate());
        f.Security = ImapSecurity.None;
        f.Port = 143;
        Assert.Null(f.Validate());
        Assert.NotNull(f.PlainTextWarning);
    }

    [Theory]
    [InlineData(ImapSecurity.SslTls, true, 993)]
    [InlineData(ImapSecurity.StartTls, true, 143)]
    [InlineData(ImapSecurity.None, false, 143)]
    public void The_account_gets_the_ssl_flag_and_port_that_Sources_understands(ImapSecurity sec, bool ssl, int port)
    {
        var f = new ImapAccountForm { DisplayName = "X", Host = " h ", User = "u@h", Password = "p", Security = sec };
        var a = f.ToAccount("x", "Mailgrove/x");
        Assert.Equal((ssl, port, "h", "Mailgrove/x"), (a.ImapSsl, a.ImapPort, a.ImapHost, a.CredentialTarget));
    }

    [Fact]
    public async Task An_account_from_outlook_is_prefilled_but_every_field_stays_editable()
    {
        var d = (await new FakeOutlookAccountDiscovery().DiscoverAsync(default))[0];
        var f = ImapAccountForm.FromDiscovered(d);

        Assert.Equal(("imap.example.com", 993, ImapSecurity.SslTls, FakeOutlookAccountDiscovery.ImapAddress), (f.Host, f.PortNumber, f.Security, f.User));
        Assert.Equal(FakeOutlookAccountDiscovery.ImapAddress, f.DisplayName);
        Assert.Equal("", f.Password);                           // the only thing Outlook does not give
        f.Host = "imap2.example.com"; f.Security = ImapSecurity.StartTls; f.User = "anderer"; f.DisplayName = "Privat";
        Assert.Equal(143, f.PortNumber);
        Assert.Equal(("imap2.example.com", "Privat"), (f.ToAccount("x", "t").ImapHost, f.ToAccount("x", "t").DisplayName));
        Assert.Equal("anderer", f.User);
    }

    private static readonly ImapEndpoint E = new("imap.example.org", 993, ImapSecurity.SslTls, "u", "p");

    public static IEnumerable<object[]> Failures()
    {
        yield return [new MailKit.Security.AuthenticationException("x"), "sign-in was refused"];
        yield return [new MailKit.Security.SslHandshakeException("x", new Exception("y")), "certificate"];
        yield return [new SocketException((int)SocketError.HostNotFound), "was not found"];
        yield return [new SocketException((int)SocketError.ConnectionRefused), "does not accept connections"];
        yield return [new SocketException((int)SocketError.TimedOut), "timeout"];
        yield return [new TimeoutException(), "timeout"];
        yield return [new OperationCanceledException(), "timeout"];
        yield return [new SocketException((int)SocketError.NetworkUnreachable), "not reachable"];
        yield return [new MailKit.Net.Imap.ImapProtocolException("x"), "did not answer like an IMAP server"];
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void Each_typical_failure_gets_its_own_clear_sentence(Exception ex, string expected)
    {
        var r = ImapErrorTexts.Describe(ex, E);
        Assert.False(r.Ok);
        Assert.Contains(expected, r.Text);
    }

    [Fact]
    public async Task Check_without_a_valid_entry_says_what_is_missing_and_does_not_connect()
    {
        var tester = new ScriptedImapTester();
        var f = new ImapAccountForm { Host = "h", User = "u" };
        await f.CheckAsync(tester);
        Assert.Equal(CheckState.Failed, f.CheckState);
        Assert.Contains("password", f.CheckText);
        Assert.Empty(tester.Calls);
    }

    [Fact]
    public async Task The_real_tester_names_a_closed_port_instead_of_a_stack_trace()
    {
        // 127.0.0.1:1 accepts nothing: a refused connection must become one sentence.
        var r = await new MailKitImapConnectionTester().CheckAsync(new ImapEndpoint("127.0.0.1", 1, ImapSecurity.SslTls, "u", "p"), default);
        Assert.False(r.Ok);
        Assert.Contains("127.0.0.1", r.Text);
        Assert.DoesNotContain("   at ", r.Text);
    }
}

public class OnboardingTests
{
    private readonly StubSettings _settings;
    private readonly ScriptedStorage _storage;
    private readonly MemoryCreds _creds = new();
    private readonly RecordingRun _run = new();
    private readonly ScriptedImapTester _imap = new();

    public OnboardingTests() : this(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] }) { }

    private OnboardingTests(AppSettings s)
    {
        _settings = new StubSettings(s);
        _storage = new ScriptedStorage();
    }

    private OnboardingViewModel Create(IOutlookAccountDiscovery? discovery = null, ScriptedStorage? storage = null, IUniversalNames? names = null) =>
        new(_settings, storage ?? _storage, _creds, discovery ?? new FakeOutlookAccountDiscovery(), _run, _imap, names ?? new MappedDrives(("Z:", @"\\nas\archiv")));

    [Fact]
    public void It_comes_up_at_the_first_start_and_without_accounts_but_not_after_skipping()
    {
        Assert.True(OnboardingViewModel.ShouldShow(new AppSettings()));
        Assert.False(OnboardingViewModel.ShouldShow(new AppSettings { Accounts = [new AccountSettings { Id = "a", DisplayName = "a", Kind = SourceKind.Imap }] }));
        Assert.False(OnboardingViewModel.ShouldShow(new AppSettings { OnboardingSkipped = true }));
    }

    [Fact]
    public void The_defaults_are_local_documents_mailgrove_hourly_autostart_on_deleting_off()
    {
        var vm = Create();

        Assert.True(vm.UseLocal);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Mailgrove"), vm.LocalPath);
        Assert.False(vm.UseNetwork);
        Assert.Equal(0, vm.ScheduleModeIndex);
        Assert.Equal("Hourly, while the PC is on", ScheduleTexts.Name(vm.ScheduleModeIndex));
        Assert.Equal(new TimeSpan(1, 0, 0), vm.DailyAt);
        Assert.True(vm.AutostartInTray);
        Assert.False(vm.DeleteFromSource);
        Assert.Equal(365, vm.DeleteOlderThanDays);
        Assert.Equal(OnboardingStep.Storage, vm.Step);
        Assert.Equal(20, vm.Progress);
        Assert.Equal("Next", vm.NextText);
    }

    [Fact]
    public async Task The_steps_go_forward_and_back_with_progress_and_the_last_one_finishes()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();
        vm.Accounts[0].Form!.Password = "geheim";
        vm.NotifyAccountEdited();
        var steps = new List<OnboardingStep> { vm.Step };

        while (vm.Step != OnboardingStep.Done)
        {
            Assert.True(await vm.NextAsync());
            steps.Add(vm.Step);
        }
        Assert.Equal([OnboardingStep.Storage, OnboardingStep.Accounts, OnboardingStep.Schedule, OnboardingStep.Start, OnboardingStep.Done], steps);
        Assert.Equal(100, vm.Progress);
        Assert.Equal("Start the first run", vm.NextText);

        vm.Back();
        Assert.Equal(OnboardingStep.Start, vm.Step);
        Assert.True(vm.CanGoBack);
        vm.GoTo(OnboardingStep.Storage);
        Assert.False(vm.CanGoBack);
    }

    // ---- 1. Speicherorte

    [Fact]
    public async Task A_network_path_from_a_connected_drive_is_stored_as_unc_and_tested_by_itself_with_a_small_probe()
    {
        var vm = Create();

        await vm.SetNetworkPathAsync(@"Z:\mailgrove");

        Assert.True(vm.UseNetwork);
        Assert.Equal(@"\\nas\archiv\mailgrove", vm.NetworkPath);
        Assert.Contains("Drive Z:", vm.NetworkNote);
        Assert.Equal(CheckState.Ok, vm.ConnectionState);
        Assert.Equal("Connection works.", vm.ConnectionText);
        var (target, mb) = Assert.Single(_storage.Tests);
        Assert.Equal(@"\\nas\archiv\mailgrove", target.Path);
        Assert.Equal(StorageKind.SmbShare, target.Kind);
        Assert.Equal(OnboardingViewModel.ConnectionTestMegabytes, mb);
    }

    [Fact]
    public async Task A_typed_unc_path_is_accepted_too_and_a_failure_is_one_clear_error_that_blocks_continuing()
    {
        var storage = new ScriptedStorage(ok: false, failure: "Access denied");
        var vm = Create(storage: storage);

        await vm.SetNetworkPathAsync(@"\\nas\archiv\mailgrove");

        Assert.Equal(CheckState.Failed, vm.ConnectionState);
        Assert.Equal("Connection failed: Reachable and sign-in: Access denied", vm.ConnectionText);
        Assert.False(await vm.NextAsync());
        Assert.Equal(OnboardingStep.Storage, vm.Step);
        vm.UseNetwork = false;                                 // without the share it goes on
        Assert.True(await vm.NextAsync());
    }

    [Fact]
    public async Task Next_runs_the_connection_test_by_itself_when_it_has_not_run_yet()
    {
        var vm = Create();
        vm.UseNetwork = true;
        vm.NetworkPath = @"\\nas\archiv";

        Assert.True(await vm.NextAsync());

        Assert.Single(_storage.Tests);
        Assert.Equal(OnboardingStep.Accounts, vm.Step);
    }

    [Fact]
    public void Without_any_storage_or_with_a_bad_path_the_first_step_says_what_is_wrong()
    {
        var vm = Create();
        vm.UseLocal = false;
        Assert.Contains("at least one storage location", vm.StorageProblem);
        Assert.False(vm.CanGoNext);
        vm.UseNetwork = true;
        Assert.Contains("network share", vm.StorageProblem);
        vm.NetworkPath = @"\\nur-server";
        Assert.Contains("server and share", vm.StorageProblem);
        vm.UseLocal = true;
        vm.UseNetwork = false;
        vm.LocalPath = @"relativ";
        Assert.Contains("full folder path", vm.StorageProblem);
        vm.LocalPath = @"\\nas\x";
        Assert.Contains("Network share", vm.StorageProblem);
    }

    [Fact]
    public void An_imap_server_alone_is_not_enough_a_local_folder_or_share_stays_mandatory()
    {
        var vm = Create();
        vm.UseLocal = false;
        vm.UseImapServer = true;
        vm.ImapStorage.Host = "nas.example.org"; vm.ImapStorage.User = "archiv"; vm.ImapStorage.Password = "pw";
        Assert.Contains("alone is not enough", vm.StorageProblem);
        vm.UseLocal = true;
        Assert.Null(vm.StorageProblem);
        vm.ImapStorage.BaseFolder = "a//b";
        Assert.Contains("IMAP server:", vm.StorageProblem);        // validated with StorageValidation
    }

    // ---- 2. Konten

    [Fact]
    public async Task Outlook_accounts_are_suggested_imap_directly_and_the_pst_through_outlook()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();

        Assert.Equal(2, vm.Accounts.Count);
        var imap = vm.Accounts[0];
        Assert.Equal("alex.meyer@example.com", imap.Title);
        Assert.Equal("IMAP · directly via IMAP (recommended)", imap.Subtitle);
        Assert.True(imap.IsImap);
        Assert.Equal("imap.example.com", imap.Form!.Host);            // from the profile, editable
        Assert.True(imap.HasFallback);                                       // OST only as "Weitere Optionen"
        Assert.False(imap.UseFallback);
        var pst = vm.Accounts[1];
        Assert.Equal("POP3 · Outlook data file (PST) · through Outlook", pst.Subtitle);
        Assert.False(pst.IsImap);
        Assert.All(vm.Accounts, a => Assert.True(a.IsSelected));
    }

    [Fact]
    public async Task A_selected_imap_account_without_a_password_blocks_continuing_until_it_is_entered_or_deselected()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();
        vm.GoTo(OnboardingStep.Accounts);

        Assert.Contains("password", vm.AccountsProblem);
        Assert.False(vm.CanGoNext);
        Assert.False(await vm.NextAsync());

        vm.Accounts[0].Form!.Password = "geheim";
        vm.NotifyAccountEdited();
        Assert.Null(vm.AccountsProblem);
        Assert.True(await vm.NextAsync());

        vm.GoTo(OnboardingStep.Accounts);
        vm.Accounts[0].Form!.Password = "";
        vm.Accounts[0].IsSelected = false;                     // deselected: no longer in the way
        Assert.Null(vm.AccountsProblem);
    }

    [Fact]
    public async Task An_imap_account_can_always_be_added_by_hand_with_all_fields()
    {
        var vm = Create(new ScriptedDiscovery());              // Outlook found nothing
        await vm.LoadSuggestionsAsync();
        Assert.True(vm.NoAccountsFound);

        var card = vm.AddManualImap();
        card.Form!.DisplayName = "Büro"; card.Form.Host = "mail.example.org"; card.Form.User = "info"; card.Form.Password = "pw";
        card.Form.Security = ImapSecurity.StartTls;
        vm.NotifyAccountEdited();

        Assert.True(card.IsExpanded);                          // not hidden: the form is open
        Assert.Null(vm.AccountsProblem);
        await vm.FinishAsync(startFirstRun: false);

        var a = Assert.Single(_settings.Current.Accounts);
        Assert.Equal(("Büro", "mail.example.org", 143, true), (a.DisplayName, a.ImapHost, a.ImapPort, a.ImapSsl));
        Assert.Equal(("info", "pw"), _creds.Read(a.CredentialTarget!));
    }

    [Fact]
    public async Task Pst_files_are_added_as_running_sources_or_as_one_time_imports_with_multiple_selection()
    {
        var vm = Create(new ScriptedDiscovery());
        await vm.LoadSuggestionsAsync();

        var live = vm.AddPstFiles([@"D:\a.pst", @"D:\b.pst", @"D:\A.pst"], once: false);
        var once = vm.AddPstFiles([@"D:\alt-2019.pst"], once: true);

        Assert.Equal(2, live.Count);                           // the same file twice counts once
        Assert.Contains("PST", live[0].Subtitle);
        Assert.Contains("Import PST file once", once[0].Subtitle);
        Assert.False(live[0].Item.OneTimeImport);
        Assert.True(once[0].Item.OneTimeImport);
        Assert.NotEqual(live[0].Item.Id, live[1].Item.Id);
    }

    [Fact]
    public async Task One_retention_for_all_selected_accounts_exceptions_per_account_and_no_deleting_for_one_time_imports_or_ost()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();
        vm.Accounts[0].Form!.Password = "x";
        var live = vm.AddPstFiles([@"D:\a.pst"], once: false)[0];
        var once = vm.AddPstFiles([@"D:\old.pst"], once: true)[0];

        vm.DeleteFromSource = true;
        vm.DeleteOlderThanDays = 180;

        Assert.True(vm.Accounts[0].Item.DeleteFromSource);       // IMAP
        Assert.True(live.Item.DeleteFromSource);                  // PST archived continuously: deleting works there too
        Assert.False(once.Item.DeleteFromSource);                 // one-time import: never
        Assert.All(new[] { vm.Accounts[0], live }, a => Assert.Equal(180, a.Item.DeleteOlderThanDays));

        live.Item.DeleteFromSource = false;                       // "Anpassen": an exception
        Assert.True(live.Customized);
        vm.DeleteOlderThanDays = 30;
        Assert.False(live.Item.DeleteFromSource);                 // the common setting no longer overwrites it
        Assert.Equal(30, vm.Accounts[0].Item.DeleteOlderThanDays);
        Assert.True(vm.DeleteSupportedForSelection);
    }

    [Fact]
    public async Task The_ost_is_only_a_fallback_and_never_deletes()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();
        var imap = vm.Accounts[0];
        vm.DeleteFromSource = true;

        imap.UseFallback = true;                               // "Weitere Optionen": OST in Outlook
        vm.NotifyAccountEdited();
        vm.AddManualImap();                                    // irrelevant card, deselect
        vm.Accounts[^1].IsSelected = false;
        await vm.FinishAsync(false);

        var a = _settings.Current.Accounts.Single(x => x.Id == imap.Item.Id);
        Assert.Equal(SourceKind.OutlookStore, a.Kind);
        Assert.Equal("0000fake-ost", a.OutlookStoreId);
        Assert.False(a.Retention.DeleteFromSourceAfterArchive);
        Assert.Null(a.CredentialTarget);                       // no password needed for the fallback
    }

    // ---- 3.-5. Schedule, start, done

    [Fact]
    public async Task Finishing_writes_storages_accounts_schedule_autostart_and_credentials_and_starts_the_first_run()
    {
        var vm = Create();
        await vm.SetNetworkPathAsync(@"Z:\mailgrove");
        vm.LocalPath = @"D:\Mail\Mailgrove";
        await vm.LoadSuggestionsAsync();
        vm.Accounts[0].Form!.Password = "geheim";
        vm.DeleteFromSource = true;
        vm.ScheduleModeIndex = 1;
        vm.DailyAt = new TimeSpan(2, 15, 0);
        vm.AutostartInTray = false;
        OnboardingResult? result = null;
        vm.Closed += (_, r) => result = r;

        await vm.FinishAsync(startFirstRun: true);

        var s = _settings.Current;
        Assert.Collection(s.Storages,
            t => { Assert.Equal(StorageKind.LocalFolder, t.Kind); Assert.Equal(@"D:\Mail\Mailgrove", t.Path); },
            t => { Assert.Equal(StorageKind.SmbShare, t.Kind); Assert.Equal(@"\\nas\archiv\mailgrove", t.Path); });
        Assert.Equal(2, s.Accounts.Count);
        var imap = s.Accounts[0];
        Assert.Equal(("imap.example.com", 993, true), (imap.ImapHost, imap.ImapPort, imap.ImapSsl));
        Assert.True(imap.Retention.DeleteFromSourceAfterArchive);
        Assert.Equal(365, imap.Retention.DeleteOlderThanDays);
        Assert.False(imap.Retention.PermanentDelete);                     // moved to "Deleted Items"
        Assert.Equal(("alex.meyer@example.com", "geheim"), _creds.Read(imap.CredentialTarget!));
        Assert.Equal((ScheduleMode.Daily, new TimeOnly(2, 15)), (s.Schedule.Mode, s.Schedule.DailyAt));
        Assert.True(s.Schedule.CatchUpMissedRuns);
        Assert.False(s.Integration.AutostartInTray);
        Assert.True(s.OnboardingSkipped);
        Assert.False(OnboardingViewModel.ShouldShow(s));
        Assert.False(result!.Skipped);
        Assert.True(result.FirstRunStarted);
        Assert.Empty(result.ImportPaths ?? []);
        await WaitFor.UntilAsync(() => _run.Started == 1, "the first run to start");
    }

    [Fact]
    public async Task A_one_time_pst_import_in_the_assistant_makes_no_account_and_is_handed_to_the_import_dialog()
    {
        var vm = Create(new ScriptedDiscovery());
        await vm.LoadSuggestionsAsync();
        vm.AddPstFiles([@"D:\alt-2019.pst"], once: true);
        OnboardingResult? result = null;
        vm.Closed += (_, r) => result = r;

        await vm.FinishAsync(startFirstRun: false);

        Assert.DoesNotContain(_settings.Current.Accounts, a => a.OneTimeImport || a.PstFilePath == @"D:\alt-2019.pst");
        Assert.Equal([@"D:\alt-2019.pst"], result!.ImportPaths);
    }

    [Fact]
    public async Task Finishing_without_a_first_run_or_without_accounts_does_not_start_a_run()
    {
        var vm = Create(new ScriptedDiscovery());
        await vm.LoadSuggestionsAsync();
        await vm.FinishAsync(startFirstRun: true);

        Assert.Empty(_settings.Current.Accounts);
        Assert.True(_settings.Current.OnboardingSkipped);       // no nagging again, but "Einrichtungsassistent" in the settings stays
        await WaitFor.StaysFalseAsync(() => _run.Started != 0, TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task Skipping_changes_nothing_but_remembers_it()
    {
        var before = _settings.Current;
        var vm = Create();
        OnboardingResult? result = null;
        vm.Closed += (_, r) => result = r;

        await vm.SkipAsync();

        Assert.Equal(new OnboardingResult(true, false), result);
        Assert.Equal(before.Storages, _settings.Current.Storages);
        Assert.Empty(_settings.Current.Accounts);
        Assert.True(_settings.Current.OnboardingSkipped);
    }

    [Fact]
    public async Task Started_again_from_the_settings_it_keeps_the_existing_targets_and_accounts_and_adds_the_new_ones()
    {
        var existing = new AppSettings
        {
            Storages = [StorageTarget.CreateDefaultLocal(@"D:\Alt"), new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = @"\\nas\a\b" }],
            Accounts = [new AccountSettings { Id = "alex-meyer-example-com", DisplayName = "alt", Kind = SourceKind.Imap, ImapHost = "h", CredentialTarget = "x" }],
            OnboardingSkipped = true,
        };
        var t = new OnboardingTests(existing);
        var vm = t.Create();
        Assert.Equal(@"D:\Alt", vm.LocalPath);                  // shows what is there
        await vm.LoadSuggestionsAsync();
        Assert.StartsWith("alex-meyer-example-com-", vm.Accounts[0].Item.Id);   // no id clash with the account that exists
        vm.Accounts[0].Form!.Password = "pw";

        await vm.FinishAsync(false);

        var s = t._settings.Current;
        Assert.Equal(2, s.Storages.Count);                      // existing targets stay (the chosen local path is one of them)
        Assert.Equal(3, s.Accounts.Count);                      // the old account stays, the two suggestions are added
        Assert.Equal("alt", s.Accounts[0].DisplayName);
        Assert.StartsWith("alex-meyer-example-com-", s.Accounts[1].Id);
    }

    [Fact]
    public async Task The_summary_lists_what_will_be_set_up()
    {
        var vm = Create();
        await vm.LoadSuggestionsAsync();
        vm.Accounts[0].Form!.Password = "x";
        vm.DeleteFromSource = true;

        var lines = vm.SummaryLines.ToDictionary(l => l.Label, l => l.Value);

        Assert.Contains("Local: ", lines["Storage locations"]);
        Assert.Equal("2 accounts: alex.meyer@example.com, mail@example.example", lines["Accounts"]);
        Assert.Equal("Delete from the source after 365 days (moved to \"Deleted Items\")", lines["Retention"]);
        Assert.Equal("Hourly, while the PC is on", lines["Schedule"]);
        Assert.Equal("Start with Windows, in the notification area", lines["Start"]);
    }

    [Fact]
    public async Task The_imap_server_storage_is_written_with_its_credential_in_the_store_and_never_in_settings()
    {
        var vm = Create(new ScriptedDiscovery());
        vm.UseImapServer = true;
        vm.ImapStorage.Host = "nas.example.org"; vm.ImapStorage.User = "archiv"; vm.ImapStorage.Password = "pw";
        await vm.LoadSuggestionsAsync();

        await vm.FinishAsync(false);

        var imap = _settings.Current.Storages.Single(t => t.Kind == StorageKind.Imap);
        Assert.Equal("nas.example.org", imap.ImapHost);
        Assert.Equal("Mailgrove/storage-imap-server", imap.CredentialTarget);
        Assert.Equal(("archiv", "pw"), _creds.Read(imap.CredentialTarget!));
        Assert.False(imap.Required);                                                  // an extra copy, not a mandatory one
        Assert.Empty(StorageValidation.ValidateSet(_settings.Current.Storages));   // local target stays: an IMAP server alone would not do
    }
}

public class AccountGroupTreeTests
{
    private static (ArchiveViewModel Vm, StubSettings Settings) Create()
    {
        var settings = new StubSettings(new AppSettings
        {
            Accounts = FakeData.German.Accounts.Select(a => new AccountSettings { Id = a.Id, DisplayName = a.Name, Kind = a.Kind, EmailAddress = a.Id == FakeData.Pst2019Id || a.Id == FakeData.LimaId ? "info@beispiel.example" : null }).ToList(),
        });
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(FakeData.German), new FakeMessageParser(FakeData.German), new RecordingLauncher());
        return (new ArchiveViewModel(new FakeSearchIndex(FakeData.German), reader, settings), settings);
    }

    [Fact]
    public async Task Merging_two_accounts_shows_one_group_with_united_folders_and_searches_both()
    {
        var (vm, settings) = Create();
        await vm.InitializeAsync();
        Assert.True(vm.GroupingAvailable);
        var lima = vm.FolderRoots.Single(f => f.AccountId == FakeData.LimaId);
        var pst = vm.FolderRoots.Single(f => f.AccountId == FakeData.Pst2019Id);
        Assert.Contains(pst, vm.MergeCandidates(lima));
        Assert.DoesNotContain(lima, vm.MergeCandidates(lima));

        await vm.MergeAsync(lima, pst);

        var group = Assert.Single(vm.FolderRoots, f => f.IsGroup);
        Assert.Equal([FakeData.LimaId, FakeData.Pst2019Id], group.MemberAccountIds);
        Assert.DoesNotContain(vm.FolderRoots, f => f.AccountId == FakeData.LimaId);
        Assert.Equal(1, group.Children.Count(c => c.Name == "Posteingang"));           // same folder name: united
        Assert.NotNull(settings.Current.Accounts[0].AccountGroupId);
        Assert.Single(settings.Current.AccountGroups);

        vm.SelectedFolder = group;
        await vm.SearchNowAsync();
        var q = vm.BuildQuery();
        Assert.Null(q.AccountId);
        Assert.Equal(group.GroupId, q.AccountGroupId);
        Assert.Contains("account group", vm.ResultSummary);
        // every mail of both accounts, none of the third (the first page alone holds only the newest ones)
        Assert.Equal(FakeData.German.All.LongCount(m => m.Message.Envelope.AccountId is FakeData.LimaId or FakeData.Pst2019Id), vm.Results!.TotalCount);
        Assert.DoesNotContain(vm.Results, m => m.Message.Envelope.AccountId == FakeData.OutlookId);

        vm.SelectedFolder = group.Children.First(c => c.Name == "Posteingang");
        Assert.Equal(group.GroupId, vm.BuildQuery().AccountGroupId);
        Assert.Equal("Posteingang", vm.BuildQuery().FolderPath);
    }

    [Fact]
    public async Task Dissolving_the_group_gives_every_account_its_own_node_again()
    {
        var (vm, settings) = Create();
        await vm.InitializeAsync();
        await vm.MergeAsync(vm.FolderRoots.Single(f => f.AccountId == FakeData.LimaId), vm.FolderRoots.Single(f => f.AccountId == FakeData.Pst2019Id));
        var group = vm.FolderRoots.Single(f => f.IsGroup);

        await vm.DissolveAsync(group);

        Assert.DoesNotContain(vm.FolderRoots, f => f.IsGroup);
        Assert.Contains(vm.FolderRoots, f => f.AccountId == FakeData.LimaId);
        Assert.Contains(vm.FolderRoots, f => f.AccountId == FakeData.Pst2019Id);
        Assert.All(settings.Current.Accounts, a => Assert.Null(a.AccountGroupId));
        Assert.Empty(settings.Current.AccountGroups);
    }

    [Fact]
    public async Task A_third_account_joins_an_existing_group_and_a_link_to_a_member_finds_the_group()
    {
        var (vm, settings) = Create();
        await vm.InitializeAsync();
        await vm.MergeAsync(vm.FolderRoots.Single(f => f.AccountId == FakeData.LimaId), vm.FolderRoots.Single(f => f.AccountId == FakeData.Pst2019Id));
        await vm.MergeAsync(vm.FolderRoots.Single(f => f.IsGroup), vm.FolderRoots.Single(f => f.AccountId == FakeData.OutlookId));

        var group = Assert.Single(vm.FolderRoots, f => f.IsGroup);
        Assert.Equal(3, group.MemberAccountIds.Count);
        Assert.Single(settings.Current.AccountGroups);

        await vm.ApplyLinkAsync(new Mailgrove.Links.SearchLink { Account = FakeData.Pst2019Id });
        Assert.Same(group, vm.SelectedFolder);
    }
}

public class FeinschliffTests
{
    [Fact]
    public void The_status_bar_does_not_count_switched_off_targets_and_says_so()
    {
        Assert.Equal("2 storage locations reachable · 1 off", Formatting.StorageText(2, 2, 1));
        Assert.Equal("1 of 2 storage locations reachable", Formatting.StorageText(1, 2));
        Assert.Equal("No storage location active · 2 off", Formatting.StorageText(0, 0, 2));
    }

    [Fact]
    public void The_interface_says_archive_files_not_packs()
    {
        Assert.Equal("2 archive files", StorageTexts.Plural(2, "Unit.File"));
        var texts = new[]
        {
            StorageTexts.CopyStatus(new Mailgrove.Store.TargetCopyState(new Mailgrove.Store.StoreTarget("a", "a", "p", true), true, null, false, true, 1, 1, 1, 2, 3, 2, 1, 2, 1)),
        };
        Assert.All(texts, t => Assert.DoesNotContain("Pack", t));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_hit_highlight_is_a_light_green_with_about_28_percent_and_readable_on_every_page_color(bool dark)
    {
        var (color, alpha, fg) = MarkColors.Tint(MarkColors.Accent, dark);

        Assert.InRange(alpha, 0.25, 0.30);
        // worst case: the lightest and the darkest page color of the theme the text may sit on
        foreach (var page in dark ? MarkColors.DarkPages : MarkColors.LightPages)
        {
            var composite = MarkColors.Composite(color, alpha, page);
            Assert.True(MarkColors.Contrast(fg, composite) >= MarkColors.MinContrast,
                $"{(dark ? "dunkel" : "hell")} auf {page}: {MarkColors.Contrast(fg, composite):0.0}:1");
        }
        Assert.Contains("rgba(", MarkColors.ToCssRgba(color, alpha));
    }

    [Fact]
    public void The_highlight_is_much_less_aggressive_than_before()
    {
        var oldLight = MarkColors.For(MarkColors.Accent, dark: false).Background;
        var (color, alpha, _) = MarkColors.Tint(MarkColors.Accent, dark: false);
        var now = MarkColors.Composite(color, alpha, new MarkColors.Rgb(255, 255, 255));
        // lighter = closer to the page: higher luminance than the old tint
        Assert.True(MarkColors.Luminance(now) >= MarkColors.Luminance(oldLight) - 0.001);
    }
}
