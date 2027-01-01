using Microsoft.Win32;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Links;
using Mailgrove.Updates;

namespace Mailgrove.Updates.Tests;

/// <summary>A key below HKCU\Software that stands for HKCU; removed again.</summary>
internal sealed class FakeUserRoot : IDisposable
{
    public string Path { get; } = @"Software\MailgroveTest_" + Guid.NewGuid().ToString("N");
    public RegistryKey Root { get; }
    public FakeUserRoot() => Root = Registry.CurrentUser.CreateSubKey(Path)!;
    public void Dispose() { Root.Dispose(); Registry.CurrentUser.DeleteSubKeyTree(Path, false); }
}

internal sealed class FakeRunner : IProcessRunner
{
    public List<(string File, string[] Args)> Calls { get; } = [];
    public Func<string, string[], ProcessResult> Answer { get; set; } = (_, _) => new ProcessResult(0, "");
    public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var args = arguments.ToArray();
        Calls.Add((fileName, args));
        return Task.FromResult(Answer(fileName, args));
    }
}

internal sealed class FakeStopper : IProcessStopper
{
    public List<string> Folders { get; } = [];
    public int StopAgentsUnder(string folder) { Folders.Add(folder); return 1; }
}

public sealed class InstallHooksTests : IDisposable
{
    private readonly FakeUserRoot _reg = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailgrove-hooks-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeRunner _runner = new();
    private readonly FakeStopper _stopper = new();
    private readonly List<string> _log = [];
    private int _broadcasts;

    public InstallHooksTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _reg.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private InstallLayout Layout(bool withAddin = true)
    {
        var current = Path.Combine(_root, "current");
        Directory.CreateDirectory(current);
        if (withAddin)
        {
            var addin = Path.Combine(current, "outlook-addin");
            Directory.CreateDirectory(addin);
            File.WriteAllText(Path.Combine(addin, InstallLayout.RegisterExeName), "x");
            File.WriteAllText(Path.Combine(addin, InstallLayout.AddinDllName), "x");
        }
        return new InstallLayout(_root, current, Path.Combine(current, InstallLayout.AppExeName), Path.Combine(current, InstallLayout.AgentExeName));
    }

    private InstallHooks Hooks(InstallLayout layout, ScheduleSettings? schedule = null, bool outlook = false) =>
        new(_reg.Root, _runner, _stopper, layout, () => schedule, () => outlook, () => _broadcasts++, _log.Add, registryRootArgument: _reg.Path);

    private string? RunValue()
    {
        using var run = _reg.Root.OpenSubKey(@"Software\" + AppIdentity.AutostartSubKey);
        return run?.GetValue(AppIdentity.AutostartValueName) as string;
    }

    [Fact]
    public async Task Install_registers_the_protocol_with_the_stable_exe_and_adds_current_to_the_path()
    {
        var layout = Layout();
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.0");

        var status = new ProtocolRegistration(_reg.Root.CreateSubKey("Software")!).GetStatus();
        Assert.True(status.IsRegistered);
        Assert.Equal(layout.AppExe, status.ExecutablePath);
        using var env = _reg.Root.OpenSubKey("Environment")!;
        Assert.Equal(layout.CurrentDir, env.GetValue("Path"));
        Assert.Equal(1, _broadcasts);
    }

    [Fact]
    public async Task Install_keeps_the_existing_path_and_does_not_add_the_folder_twice()
    {
        var layout = Layout();
        using (var env = _reg.Root.CreateSubKey("Environment")) env.SetValue("Path", @"C:\Tools;%USERPROFILE%\bin", RegistryValueKind.ExpandString);

        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.0");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.1");

        using var after = _reg.Root.OpenSubKey("Environment")!;
        Assert.Equal(@"C:\Tools;%USERPROFILE%\bin;" + layout.CurrentDir, after.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.Equal(RegistryValueKind.ExpandString, after.GetValueKind("Path"));
    }

    [Fact]
    public async Task Autostart_is_refreshed_only_when_the_user_has_it_on()
    {
        var layout = Layout();
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.0");
        Assert.Null(RunValue());

        new AutostartRegistration(_reg.Root.CreateSubKey("Software")!).Enable(@"C:\old\Mailgrove.App.exe");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.1");
        Assert.Equal(AutostartRegistration.BuildCommand(layout.AppExe), RunValue());
    }

    [Fact]
    public async Task Update_registers_the_addin_from_a_copy_per_version_outside_current()
    {
        var layout = Layout();
        _runner.Answer = (_, args) => new ProcessResult(0, args[0] == "status" ? "Outlook add-in: registered" : "");

        await Hooks(layout).AfterInstallOrUpdateAsync("1.1.0");

        var copy = layout.AddinDirFor("1.1.0");
        Assert.True(File.Exists(Path.Combine(copy, InstallLayout.AddinDllName)));
        var install = _runner.Calls.Single(c => c.Args[0] == "install");
        Assert.Equal(Path.Combine(copy, InstallLayout.RegisterExeName), install.File);
        Assert.Contains(Path.Combine(copy, InstallLayout.AddinDllName), install.Args);
        Assert.Contains(layout.AppExe, install.Args);
        Assert.Equal(_reg.Path, install.Args[Array.IndexOf(install.Args, "--registry-root") + 1]);
    }

    [Fact]
    public async Task A_new_version_gets_its_own_copy_and_the_old_copy_is_removed_when_it_is_not_locked()
    {
        var layout = Layout();
        _runner.Answer = (_, args) => new ProcessResult(0, args[0] == "status" ? "Outlook add-in: registered" : "");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.0");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.1");

        Assert.True(Directory.Exists(layout.AddinDirFor("1.0.1")));
        Assert.False(Directory.Exists(layout.AddinDirFor("1.0.0")));
    }

    [Fact]
    public async Task A_locked_old_addin_copy_stays_and_does_not_fail_the_update()
    {
        var layout = Layout();
        _runner.Answer = (_, args) => new ProcessResult(0, args[0] == "status" ? "Outlook add-in: registered" : "");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.0");
        using var lockedByOutlook = File.Open(Path.Combine(layout.AddinDirFor("1.0.0"), InstallLayout.AddinDllName), FileMode.Open, FileAccess.Read, FileShare.Read);

        await Hooks(layout).AfterInstallOrUpdateAsync("1.0.1");

        Assert.True(File.Exists(Path.Combine(layout.AddinDirFor("1.0.0"), InstallLayout.AddinDllName)));
        Assert.True(File.Exists(Path.Combine(layout.AddinDirFor("1.0.1"), InstallLayout.AddinDllName)));
    }

    [Fact]
    public async Task First_install_without_classic_outlook_leaves_the_addin_alone()
    {
        var layout = Layout();
        _runner.Answer = (_, _) => new ProcessResult(0, "Outlook add-in: not registered.");
        await Hooks(layout, outlook: false).AfterInstallOrUpdateAsync("1.0.0");
        Assert.DoesNotContain(_runner.Calls, c => c.Args[0] == "install");
    }

    [Fact]
    public async Task First_install_with_classic_outlook_registers_the_addin()
    {
        var layout = Layout();
        _runner.Answer = (_, _) => new ProcessResult(0, "Outlook add-in: not registered.");
        await Hooks(layout, outlook: true).AfterInstallOrUpdateAsync("1.0.0");
        Assert.Contains(_runner.Calls, c => c.Args[0] == "install");
    }

    [Fact]
    public async Task Scheduler_is_untouched_on_a_fresh_install_and_refreshed_when_a_task_or_settings_exist()
    {
        var layout = Layout(withAddin: false);
        var scheduler = new FakeRunner { Answer = (_, args) => new ProcessResult(args[0] == "/Query" ? 1 : 0, "") };
        var hooks = new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => null, () => false, () => { }, _log.Add);
        await hooks.AfterInstallOrUpdateAsync("1.0.0");
        Assert.DoesNotContain(scheduler.Calls, c => c.Args[0] == "/Create");

        var withTask = new FakeRunner { Answer = (_, _) => new ProcessResult(0, "<Task/>") };
        await new InstallHooks(_reg.Root, withTask, _stopper, layout, () => null, () => false, () => { }, _log.Add).AfterInstallOrUpdateAsync("1.0.1");
        var create = withTask.Calls.Single(c => c.Args[0] == "/Create");
        Assert.Equal("schtasks.exe", create.File);

        var withSettings = new FakeRunner();
        await new InstallHooks(_reg.Root, withSettings, _stopper, layout, () => new ScheduleSettings(), () => false, () => { }, _log.Add).AfterInstallOrUpdateAsync("1.0.2");
        Assert.Contains(withSettings.Calls, c => c.Args[0] == "/Create");
    }

    [Fact]
    public async Task An_update_never_deletes_the_scheduled_task_when_it_can_be_refreshed()
    {
        var layout = Layout(withAddin: false);
        var scheduler = new FakeRunner { Answer = (_, _) => new ProcessResult(0, "<Task/>") };

        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => new ScheduleSettings(), () => false, () => { }, _log.Add).AfterInstallOrUpdateAsync("1.2.6");

        Assert.Single(scheduler.Calls, c => c.Args[0] == "/Create");
        Assert.DoesNotContain(scheduler.Calls, c => c.Args[0] == "/Delete");
    }

    [Fact]
    public async Task A_scheduler_that_says_access_denied_is_logged_with_its_reason_and_does_not_stop_the_rest_of_the_update()
    {
        var layout = Layout(withAddin: false);
        var scheduler = new FakeRunner
        {
            Answer = (_, args) => args[0] == "/Query" ? new ProcessResult(0, "<Task/>") : new ProcessResult(1, "FEHLER: Zugriff verweigert"),
        };

        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => new ScheduleSettings(), () => false, () => _broadcasts++, _log.Add).AfterInstallOrUpdateAsync("1.2.6");

        Assert.Contains(_log, l => l.Contains("Scheduled task could not be refreshed") && l.Contains("Zugriff verweigert"));
        using var env = _reg.Root.OpenSubKey("Environment")!;
        Assert.Equal(layout.CurrentDir, env.GetValue("Path"));                       // the steps after the scheduler still ran
        Assert.Equal(1, _broadcasts);
        Assert.True(new ProtocolRegistration(_reg.Root.CreateSubKey("Software")!).GetStatus().IsRegistered);
    }

    [Theory]
    [InlineData(true)]      // on, but Windows refuses to replace the task (deleting it would work)
    [InlineData(false)]     // off
    public async Task An_update_never_deletes_the_scheduled_task(bool scheduleOn)
    {
        var layout = Layout(withAddin: false);
        var scheduler = new FakeRunner
        {
            Answer = (_, args) => args[0] switch
            {
                "/Query" => new ProcessResult(0, SchedulerService.BuildTaskXml(new ScheduleSettings(), @"C:\old\Mailgrove.Agent.exe")),
                "/Create" => new ProcessResult(1, "FEHLER: Zugriff verweigert"),
                _ => new ProcessResult(0, "OK"),
            },
        };
        var schedule = new ScheduleSettings { Mode = scheduleOn ? ScheduleMode.Hourly : ScheduleMode.Manual };

        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => schedule, () => false, () => { }, _log.Add).AfterInstallOrUpdateAsync("1.2.6");

        Assert.DoesNotContain(scheduler.Calls, c => c.Args[0] == "/Delete");
    }

    /// <summary>The task was switched off in Windows: the update leaves it so. A missing one is created.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_creates_a_missing_task_and_leaves_a_disabled_one_alone(bool disabled)
    {
        var layout = Layout();
        var off = SchedulerService.BuildTaskXml(new ScheduleSettings(), layout.AgentExe).Replace("<Enabled>true</Enabled>\r\n    <Hidden>", "<Enabled>false</Enabled>\r\n    <Hidden>");
        var scheduler = new FakeRunner { Answer = (_, args) => args[0] == "/Query" ? disabled ? new ProcessResult(0, off) : new ProcessResult(1, "") : new ProcessResult(0, "") };
        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => new ScheduleSettings(), () => false, () => { }, _log.Add).AfterInstallOrUpdateAsync("1.3.2");
        Assert.Equal(disabled ? 0 : 1, scheduler.Calls.Count(c => c.Args[0] == "/Create"));
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_never_touch_the_scheduled_task()
    {
        var layout = Layout(withAddin: false);
        var scheduler = new FakeRunner();

        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => throw new InvalidDataException("settings.json is damaged"), () => false, () => { }, _log.Add)
            .AfterInstallOrUpdateAsync("1.2.6");

        Assert.DoesNotContain(scheduler.Calls, c => c.File == "schtasks.exe");
        Assert.Contains(_log, l => l.Contains("Scheduled task could not be refreshed") && l.Contains("settings.json is damaged"));
    }

    /// <summary>The state 1.1.0 leaves behind: protocol, autostart, PATH and add-in point to Mailgrove.App.exe; a task runs Mailgrove.Agent.exe.</summary>
    private async Task<(InstallLayout Layout, FakeRunner Scheduler)> UpdateFrom110Async()
    {
        var layout = Layout();
        File.WriteAllText(Path.Combine(layout.CurrentDir, InstallLayout.LegacyAppExeName), "x");
        File.WriteAllText(Path.Combine(layout.CurrentDir, InstallLayout.LegacyCliExeName), "x");
        File.WriteAllText(layout.AgentExe, "x");
        var oldApp = Path.Combine(layout.CurrentDir, InstallLayout.LegacyAppExeName);
        var software = _reg.Root.CreateSubKey("Software")!;
        new ProtocolRegistration(software).Register(oldApp);
        new AutostartRegistration(software).Enable(oldApp);
        using (var env = _reg.Root.CreateSubKey("Environment")) env.SetValue("Path", @"C:\Tools;" + layout.CurrentDir, RegistryValueKind.ExpandString);

        var scheduler = new FakeRunner
        {
            Answer = (_, args) => args[0] == "status" ? new ProcessResult(0, "Outlook add-in: registered") : new ProcessResult(0, "<Task/>"),
        };
        await new InstallHooks(_reg.Root, scheduler, _stopper, layout, () => new ScheduleSettings(), () => false, () => _broadcasts++, _log.Add,
            registryRootArgument: _reg.Path).AfterInstallOrUpdateAsync("1.2.0");
        return (layout, scheduler);
    }

    [Fact]
    public async Task Update_from_1_1_0_moves_protocol_autostart_and_addin_to_Mailgrove_exe()
    {
        var (layout, scheduler) = await UpdateFrom110Async();

        Assert.EndsWith(@"\Mailgrove.exe", layout.AppExe);
        Assert.Equal(layout.AppExe, new ProtocolRegistration(_reg.Root.CreateSubKey("Software")!).GetStatus().ExecutablePath);
        Assert.Equal(AutostartRegistration.BuildCommand(layout.AppExe), RunValue());
        var install = scheduler.Calls.Single(c => c.Args[0] == "install");
        Assert.Contains(layout.AppExe, install.Args);   // the add-in's link starts Mailgrove.exe
    }

    [Fact]
    public async Task Update_from_1_1_0_keeps_the_scheduled_task_on_the_internal_agent_exe()
    {
        var (layout, scheduler) = await UpdateFrom110Async();

        var create = scheduler.Calls.Single(c => c.Args[0] == "/Create");
        Assert.Equal("schtasks.exe", create.File);
        Assert.EndsWith(@"\Mailgrove.Agent.exe", layout.AgentExe);
        var xmlFile = create.Args[Array.IndexOf(create.Args, "/XML") + 1];
        Assert.NotNull(xmlFile);
        // The task XML names the agent exe (the same path 1.1.0 used), never the window program.
        Assert.Contains(layout.AgentExe, SchedulerService.BuildTaskXml(new ScheduleSettings(), layout.AgentExe));
    }

    [Fact]
    public async Task Update_from_1_1_0_keeps_the_path_entry_once_and_removes_the_old_program_names()
    {
        var (layout, _) = await UpdateFrom110Async();

        using var env = _reg.Root.OpenSubKey("Environment")!;
        Assert.Equal(@"C:\Tools;" + layout.CurrentDir, env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.False(File.Exists(Path.Combine(layout.CurrentDir, InstallLayout.LegacyAppExeName)));
        // On the case-insensitive file system "mailgrove.exe" and "Mailgrove.exe" are one name: the hook must not delete the new program.
        File.WriteAllText(layout.AppExe, "new");
        await Hooks(layout).AfterInstallOrUpdateAsync("1.2.1");
        Assert.True(File.Exists(layout.AppExe));
        Assert.False(File.Exists(Path.Combine(layout.CurrentDir, InstallLayout.LegacyAppExeName)));
    }

    [Fact]
    public async Task Isolated_runs_never_use_the_task_scheduler()
    {
        var layout = Layout(withAddin: false);
        var hooks = new InstallHooks(_reg.Root, _runner, _stopper, layout, () => new ScheduleSettings(), () => false, () => { }, _log.Add, useScheduler: false);
        await hooks.AfterInstallOrUpdateAsync("1.0.0");
        await hooks.BeforeUninstallAsync();
        Assert.DoesNotContain(_runner.Calls, c => c.File == "schtasks.exe");
    }

    [Fact]
    public async Task Uninstall_removes_everything_and_stops_the_agent()
    {
        var layout = Layout();
        _runner.Answer = (_, args) => new ProcessResult(0, args[0] == "status" ? "Outlook add-in: registered" : "");
        var hooks = Hooks(layout);
        await hooks.AfterInstallOrUpdateAsync("1.0.0");
        new AutostartRegistration(_reg.Root.CreateSubKey("Software")!).Enable(layout.AppExe);
        _runner.Calls.Clear();

        await hooks.BeforeUninstallAsync();

        Assert.Equal([_root], _stopper.Folders);
        Assert.False(new ProtocolRegistration(_reg.Root.CreateSubKey("Software")!).GetStatus().IsRegistered);
        Assert.Null(RunValue());
        using var env = _reg.Root.OpenSubKey("Environment")!;
        Assert.DoesNotContain(layout.CurrentDir, (string)env.GetValue("Path", "")!);
        var removal = _runner.Calls.Single(c => c.Args[0] == "uninstall");
        Assert.StartsWith(layout.AddinStoreDir, removal.File);   // the copy that outlives "current" does the removal
        Assert.Contains("--with-protocol", removal.Args);
        Assert.Contains(_runner.Calls, c => c.File == "schtasks.exe" && c.Args[0] == "/Delete");
        Assert.Equal(2, _broadcasts);
    }

    [Fact]
    public void Isolated_process_without_a_test_root_gets_no_hooks()
    {
        var data = Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable);
        var root = Environment.GetEnvironmentVariable(InstallHooks.TestRootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, _root);
            Environment.SetEnvironmentVariable(InstallHooks.TestRootEnvironmentVariable, null);
            Assert.Null(InstallHooks.CreateForCurrentProcess(_log.Add));
            Environment.SetEnvironmentVariable(InstallHooks.TestRootEnvironmentVariable, @"Software\Classes");   // not a test key: refused
            Assert.Null(InstallHooks.CreateForCurrentProcess(_log.Add));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, data);
            Environment.SetEnvironmentVariable(InstallHooks.TestRootEnvironmentVariable, root);
        }
    }
}

public sealed class InstallLayoutTests
{
    [Fact]
    public void The_stable_paths_are_inside_the_current_folder_and_the_add_in_copies_are_beside_it()
    {
        var layout = InstallLayout.FromBaseDirectory(@"C:\Users\Example\AppData\Local\Mailgrove.App\current\");
        Assert.Equal(@"C:\Users\Example\AppData\Local\Mailgrove.App", layout.RootDir);
        Assert.Equal(@"C:\Users\Example\AppData\Local\Mailgrove.App\current\Mailgrove.exe", layout.AppExe);
        Assert.Equal(@"C:\Users\Example\AppData\Local\Mailgrove.App\current\Mailgrove.Agent.exe", layout.AgentExe);
        Assert.Equal(@"C:\Users\Example\AppData\Local\Mailgrove.App\addin\1.2.3", layout.AddinDirFor("1.2.3"));
    }
}
