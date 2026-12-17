using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Links;
using Microsoft.Win32;

namespace Mailgrove.App.Tests;

public class ShellIntegrationTests
{
    private const string Exe = @"C:\Apps\Mailgrove\Mailgrove.App.exe";

    [Fact]
    public void Protocol_is_registered_at_start_and_left_alone_when_current()
    {
        using var t = new TestRegistryRoot();
        var shell = new ShellIntegration(new ProtocolRegistration(t.Root), null, Exe);
        Assert.Equal(ProtocolSyncResult.Registered, shell.ApplyProtocol(new IntegrationSettings()));
        Assert.Equal(ProtocolSyncResult.AlreadyCurrent, shell.ApplyProtocol(new IntegrationSettings()));
    }

    [Fact]
    public void Protocol_pointing_to_another_exe_is_updated()
    {
        using var t = new TestRegistryRoot();
        new ProtocolRegistration(t.Root).Register(@"D:\alt\Mailgrove.App.exe");
        var shell = new ShellIntegration(new ProtocolRegistration(t.Root), null, Exe);
        Assert.Equal(ProtocolSyncResult.Updated, shell.ApplyProtocol(new IntegrationSettings()));
        Assert.Equal(Exe, new ProtocolRegistration(t.Root).GetStatus().ExecutablePath);
    }

    [Fact]
    public void Protocol_switched_off_in_the_settings_is_not_touched()
    {
        using var t = new TestRegistryRoot();
        var shell = new ShellIntegration(new ProtocolRegistration(t.Root), null, Exe);
        Assert.Null(shell.ApplyProtocol(new IntegrationSettings { RegisterProtocolOnStart = false }));
        Assert.False(new ProtocolRegistration(t.Root).GetStatus().IsRegistered);
    }

    [Fact]
    public void Without_registrations_nothing_happens()
    {
        var shell = new ShellIntegration(null, null, Exe);
        Assert.Null(shell.ApplyProtocol(new IntegrationSettings()));
        Assert.Null(shell.ApplyAutostart(new IntegrationSettings { AutostartInTray = true }));
    }

    [Fact]
    public void Autostart_follows_the_setting_both_ways()
    {
        using var t = new TestRegistryRoot();
        var auto = new AutostartRegistration(t.Root);
        var shell = new ShellIntegration(null, auto, Exe);
        Assert.Null(shell.ApplyAutostart(new IntegrationSettings { AutostartInTray = true }));
        Assert.True(auto.IsEnabledFor(Exe));
        Assert.Null(shell.ApplyAutostart(new IntegrationSettings { AutostartInTray = false }));
        Assert.False(auto.IsEnabled);
    }

    [Fact]
    public void Autostart_is_on_by_default()
    {
        Assert.True(new IntegrationSettings().AutostartInTray);   // B1 (PLAN-v2): Standard an, im Infobereich
        using var t = new TestRegistryRoot();
        new ShellIntegration(null, new AutostartRegistration(t.Root), Exe).ApplyAutostart(new IntegrationSettings());
        using var run = t.Root.OpenSubKey(AppIdentity.AutostartSubKey);
        Assert.NotNull(run);
    }

    [Fact]
    public void Autostart_with_a_moved_app_is_rewritten()
    {
        using var t = new TestRegistryRoot();
        var auto = new AutostartRegistration(t.Root);
        auto.Enable(@"D:\alt\Mailgrove.App.exe");
        new ShellIntegration(null, auto, Exe).ApplyAutostart(new IntegrationSettings { AutostartInTray = true });
        Assert.True(auto.IsEnabledFor(Exe));
    }

    [Fact]
    public void Autostart_error_comes_back_as_german_text()
    {
        using var t = new TestRegistryRoot();
        var auto = new AutostartRegistration(t.Root);
        var shell = new ShellIntegration(null, auto, "relative.exe");
        var error = shell.ApplyAutostart(new IntegrationSettings { AutostartInTray = true });
        Assert.StartsWith("The autostart entry could not be changed", error);
    }

    [Fact]
    public void New_settings_have_the_agreed_defaults_and_survive_json()
    {
        var d = new IntegrationSettings();
        Assert.True(d.RegisterProtocolOnStart);
        Assert.True(d.QuickSearchEnabled);
        Assert.Equal("Win+Shift+F", d.QuickSearchHotkey);
        Assert.True(d.AutostartInTray);

        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { Integration = d with { QuickSearchHotkey = "Ctrl+Alt+F", AutostartInTray = true } }, Mailgrove.Engine.SettingsService.JsonOptions);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, Mailgrove.Engine.SettingsService.JsonOptions)!;
        Assert.Equal("Ctrl+Alt+F", back.Integration.QuickSearchHotkey);
        Assert.True(back.Integration.AutostartInTray);
        // An old settings.json without the key keeps the defaults.
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"accounts\":[]}", Mailgrove.Engine.SettingsService.JsonOptions)!;
        Assert.Equal(new IntegrationSettings(), old.Integration);
    }
}

internal sealed class StubQuickSearch : IQuickSearchService
{
    public IntegrationStatus Status { get; private set; } = IntegrationStatus.None;
    public event EventHandler? StatusChanged;
    public int Shown { get; private set; }
    public void Show() => Shown++;
    public void Set(IntegrationStatus s) { Status = s; StatusChanged?.Invoke(this, EventArgs.Empty); }
}

public class SettingsIntegrationTests
{
    private static (SettingsViewModel Vm, StubSettings Settings, FakeAddinRunner Runner, StubQuickSearch Quick) Create(
        IntegrationSettings? integration = null, FakeAddinRunner? runner = null, bool outlook = true)
    {
        runner ??= new FakeAddinRunner();
        var settings = new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal(@"C:\Archiv")], Integration = integration ?? new() });
        var quick = new StubQuickSearch();
        var vm = new SettingsViewModel(settings, new StubStorageService(), new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences(),
            new OutlookAddinService(runner, () => outlook, @"C:\Apps\Mailgrove.App.exe"), quick);
        return (vm, settings, runner, quick);
    }

    [Fact]
    public async Task Hotkey_is_shown_in_german_and_saved_in_canonical_form()
    {
        var (vm, settings, _, _) = Create(new IntegrationSettings { QuickSearchHotkey = "Win+Shift+F" });
        Assert.Equal("Win+Shift+F", vm.QuickSearchHotkey);

        vm.QuickSearchHotkey = "strg+alt+k";
        vm.AutostartInTray = true;
        vm.RegisterProtocolOnStart = false;
        await vm.SaveNowAsync();

        Assert.Equal(new IntegrationSettings { RegisterProtocolOnStart = false, QuickSearchEnabled = true, QuickSearchHotkey = "Ctrl+Alt+K", AutostartInTray = true },
            settings.Current.Integration);
    }

    [Fact]
    public async Task An_unusable_hotkey_blocks_saving_and_says_why()
    {
        var (vm, settings, _, _) = Create();
        var before = settings.Current;
        vm.QuickSearchHotkey = "F";
        Assert.Contains("at least Ctrl, Alt or Win", vm.HotkeyInputError);

        await vm.SaveNowAsync();

        Assert.StartsWith("Not saved:", vm.SaveText);
        Assert.Same(before, settings.Current);
    }

    [Fact]
    public async Task A_bad_hotkey_does_not_matter_while_the_quick_search_is_off()
    {
        var (vm, settings, _, _) = Create();
        vm.QuickSearchEnabled = false;
        vm.QuickSearchHotkey = "F";
        Assert.Null(vm.HotkeyInputError);
        await vm.SaveNowAsync();
        Assert.False(settings.Current.Integration.QuickSearchEnabled);
    }

    [Fact]
    public void Conflict_status_shows_the_message_and_the_suggestion_can_be_taken_over()
    {
        var (vm, _, _, quick) = Create();
        quick.Set(new IntegrationStatus(new HotkeyStatus(HotkeyState.Conflict, "The shortcut Win+Shift+F is already in use. Suggestion: Ctrl+Alt+F is free.", "Ctrl+Alt+F"), null));

        Assert.True(vm.HotkeyStatusIsProblem);
        Assert.Contains("already in use", vm.HotkeyStatusText);
        Assert.Equal("Ctrl+Alt+F", vm.HotkeySuggestion);

        vm.UseSuggestedHotkeyCommand.Execute(null);
        Assert.Equal("Ctrl+Alt+F", vm.QuickSearchHotkey);
    }

    [Fact]
    public void Active_status_is_not_a_problem_and_off_has_no_text()
    {
        var (vm, _, _, quick) = Create();
        quick.Set(new IntegrationStatus(new HotkeyStatus(HotkeyState.Active, "Aktiv: Win+Umschalt+F"), null));
        Assert.False(vm.HotkeyStatusIsProblem);
        Assert.Equal("Aktiv: Win+Umschalt+F", vm.HotkeyStatusText);
        quick.Set(IntegrationStatus.None);
        Assert.Null(vm.HotkeyStatusText);
    }

    [Fact]
    public void Autostart_error_is_passed_on()
    {
        var (vm, _, _, quick) = Create();
        quick.Set(new IntegrationStatus(HotkeyStatus.Off, "The autostart entry could not be changed: x"));
        Assert.Contains("autostart", vm.AutostartError);
    }

    [Fact]
    public void ResetHotkey_restores_the_default()
    {
        var (vm, _, _, _) = Create();
        vm.QuickSearchHotkey = "Ctrl+Alt+Q";
        vm.ResetHotkeyCommand.Execute(null);
        Assert.Equal("Win+Shift+F", vm.QuickSearchHotkey);
    }

    // ---- Outlook add-in switch

    [Fact]
    public async Task Initial_status_is_read_from_the_tool()
    {
        var (vm, _, runner, _) = Create();
        await vm.AddinOperation;
        Assert.Equal(AddinState.NotInstalled, vm.AddinState);
        Assert.Equal("Not installed", vm.AddinStatusText);
        Assert.False(vm.AddinInstalled);
        Assert.True(vm.AddinCanToggle);
        Assert.Equal([["status"]], runner.Calls);
    }

    [Fact]
    public async Task Without_classic_outlook_the_switch_is_disabled_and_the_status_says_so()
    {
        var (vm, _, runner, _) = Create(outlook: false);
        await vm.AddinOperation;
        Assert.Equal(AddinState.OutlookClassicNotFound, vm.AddinState);
        Assert.Equal("Outlook classic not found", vm.AddinStatusText);
        Assert.False(vm.AddinCanToggle);
        Assert.Equal([["status"]], runner.Calls);
    }

    [Fact]
    public async Task Switching_on_installs_through_the_tool_and_shows_the_result()
    {
        var (vm, _, runner, _) = Create();
        await vm.AddinOperation;

        vm.AddinInstalled = true;
        await vm.AddinOperation;

        Assert.Equal(["install", "--app", @"C:\Apps\Mailgrove.App.exe"], runner.Calls[1]);
        Assert.True(runner.Installed);
        Assert.True(vm.AddinInstalled);
        Assert.Equal("Installed", vm.AddinStatusText);
        Assert.False(vm.AddinMessageIsError);
        Assert.Contains("Restart Outlook", vm.AddinMessage);
        Assert.True(vm.AddinCanToggle);
        Assert.False(vm.AddinBusy);
    }

    [Fact]
    public async Task Switching_off_removes_it()
    {
        var (vm, _, runner, _) = Create(runner: new FakeAddinRunner { Installed = true });
        await vm.AddinOperation;
        Assert.True(vm.AddinInstalled);

        vm.AddinInstalled = false;
        await vm.AddinOperation;

        Assert.Equal(["uninstall"], runner.Calls[1]);
        Assert.False(runner.Installed);
        Assert.False(vm.AddinInstalled);
        Assert.Equal("Not installed", vm.AddinStatusText);
    }

    [Fact]
    public async Task A_failed_install_shows_the_error_and_the_switch_jumps_back()
    {
        var runner = new FakeAddinRunner { Override = a => a[0] == "install" ? new AddinRunResult(true, 1, "Error: access denied") : null };
        var (vm, _, _, _) = Create(runner: runner);
        await vm.AddinOperation;

        vm.AddinInstalled = true;
        await vm.AddinOperation;

        Assert.True(vm.AddinMessageIsError);
        Assert.Contains("access denied", vm.AddinMessage);
        Assert.False(vm.AddinInstalled);   // what is really registered
        Assert.Equal(AddinState.NotInstalled, vm.AddinState);
    }

    [Fact]
    public async Task A_refresh_does_not_trigger_an_install()
    {
        var (vm, _, runner, _) = Create(runner: new FakeAddinRunner { Installed = true });
        await vm.AddinOperation;
        await vm.RefreshAddinAsync();
        Assert.All(runner.Calls, c => Assert.Equal("status", c[0]));
    }

    [Fact]
    public void The_outlook_hint_text_is_the_agreed_one()
    {
        Assert.Equal("Only for Outlook (classic). The new Outlook doesn't support add-ins like this. Use quick search (the shortcut) there.",
            SettingsViewModel.OutlookHint);
    }

    [Fact]
    public async Task Without_an_addin_service_the_settings_still_work()
    {
        var vm = new SettingsViewModel(new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")] }),
            new StubStorageService(), new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences());
        Assert.False(vm.AddinAvailable);
        await vm.AddinOperation;
        Assert.Null(vm.HotkeyStatusText);
    }
}
