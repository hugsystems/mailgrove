using Microsoft.Win32;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Links;

namespace Mailgrove.Updates;

/// <summary>
/// Where Velopack put the app. Velopack keeps one stable folder per install (<c>&lt;root&gt;\current</c>) and replaces it on every update,
/// so everything that must survive an update (protocol, autostart, scheduled task, PATH) points to paths that are the same for
/// every version. The Outlook add-in is the exception: Outlook locks its DLL, so it is copied to <c>&lt;root&gt;\addin\&lt;version&gt;</c>.
/// </summary>
public sealed record InstallLayout(string RootDir, string CurrentDir, string AppExe, string AgentExe)
{
    /// <summary>The program for the window and the command line (since 1.2; the pack id and the install folder stay "Mailgrove.App").</summary>
    public const string AppExeName = "Mailgrove.exe";
    /// <summary>The console program next to it: what a terminal starts for "mailgrove" (see docs/cli.md).</summary>
    public const string CliExeName = "Mailgrove.com";
    /// <summary>Internal: the scheduled task, the app's own runs and the Outlook add-in start it, so it stays (also in 1.1.0 installs).</summary>
    public const string AgentExeName = "Mailgrove.Agent.exe";
    /// <summary>Names of 1.1.0: the app, and the command-line copy of the agent.</summary>
    public const string LegacyAppExeName = "Mailgrove.App.exe";
    public const string LegacyCliExeName = "mailgrove.exe";
    public const string RegisterExeName = "Mailgrove.OutlookAddin.Register.exe";
    public const string AddinDllName = "Mailgrove.OutlookAddin.dll";

    public string AddinStoreDir => Path.Combine(RootDir, "addin");
    public string AddinSourceDir => Path.Combine(CurrentDir, "outlook-addin");
    public string AddinDirFor(string version) => Path.Combine(AddinStoreDir, version);

    /// <summary>
    /// Layout for the running app: <paramref name="baseDirectory"/> is the <c>current</c> folder. Its path is the same for every version
    /// (Velopack replaces the folder in place), so the exe in it is the stable path for the protocol, autostart and the scheduled task.
    /// </summary>
    public static InstallLayout FromBaseDirectory(string baseDirectory)
    {
        var current = Path.GetFullPath(baseDirectory).TrimEnd('\\', '/');
        var root = Path.GetDirectoryName(current) ?? current;
        return new InstallLayout(root, current, Path.Combine(current, AppExeName), Path.Combine(current, AgentExeName));
    }
}

/// <summary>Stops processes that run from a folder (the agent, before uninstall). A seam for tests.</summary>
public interface IProcessStopper
{
    /// <summary>Stops every Mailgrove.Agent/mailgrove process whose exe is below <paramref name="folder"/>; returns how many.</summary>
    int StopAgentsUnder(string folder);
}

public sealed class SystemProcessStopper : IProcessStopper
{
    public int StopAgentsUnder(string folder)
    {
        var stopped = 0;
        var prefix = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        // Process names: "Mailgrove.Agent" (Mailgrove.Agent.exe), "Mailgrove" (Mailgrove.exe, the window program: only the process that runs
        // this hook is spared, a window that is open during an update must be closed) and "Mailgrove.com" (.NET strips only ".exe", so the console program keeps its extension).
        foreach (var name in new[] { "Mailgrove.Agent", "Mailgrove", "Mailgrove.com" })
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                using (p)
                {
                    try
                    {
                        if (p.Id == Environment.ProcessId) continue;
                        var path = p.MainModule?.FileName;
                        if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        p.Kill(true);
                        p.WaitForExit(5000);
                        stopped++;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { /* gone or not ours to stop */ }
                }
        return stopped;
    }
}

/// <summary>
/// The Velopack install, update and uninstall hooks. All side effects go through injected parts: a registry root (the key that stands
/// for HKCU, so tests use their own sub key), a process runner (schtasks.exe, the Register tool) and a process stopper.
/// </summary>
public sealed class InstallHooks
{
    private readonly RegistryKey _userRoot;
    private readonly IProcessRunner _runner;
    private readonly IProcessStopper _stopper;
    private readonly InstallLayout _layout;
    private readonly Func<ScheduleSettings?> _loadSchedule;
    private readonly Func<bool> _outlookClassicInstalled;
    private readonly Action _environmentChanged;
    private readonly Action<string> _log;
    private readonly string? _registryRootArgument;
    private readonly bool _useScheduler;

    /// <param name="userRoot">HKCU, or a test key that stands for it (it gets the sub keys Software and Environment).</param>
    /// <param name="loadSchedule">The schedule from settings.json, or null if there is no settings.json yet (fresh install).</param>
    /// <param name="registryRootArgument">Passed to the Register tool as <c>--registry-root</c> (tests only).</param>
    /// <param name="useScheduler">False in isolated runs: the Task Scheduler is the user's real one.</param>
    public InstallHooks(RegistryKey userRoot, IProcessRunner runner, IProcessStopper stopper, InstallLayout layout,
        Func<ScheduleSettings?> loadSchedule, Func<bool> outlookClassicInstalled, Action environmentChanged, Action<string> log,
        string? registryRootArgument = null, bool useScheduler = true)
    {
        _userRoot = userRoot; _runner = runner; _stopper = stopper; _layout = layout; _loadSchedule = loadSchedule;
        _outlookClassicInstalled = outlookClassicInstalled; _environmentChanged = environmentChanged; _log = log;
        _registryRootArgument = registryRootArgument; _useScheduler = useScheduler;
    }

    public const string TestRootEnvironmentVariable = "MAILGROVE_TEST_REGISTRY_ROOT";
    public const string TestRootPrefix = @"Software\MailgroveTest_";

    /// <summary>
    /// Builds the hooks for this process. A run with its own data folder (<c>MAILGROVE_DATA_DIR</c>) never touches the user's real registry
    /// or Task Scheduler: it writes to the test key named in <c>MAILGROVE_TEST_REGISTRY_ROOT</c>, or does nothing (returns null).
    /// </summary>
    public static InstallHooks? CreateForCurrentProcess(Action<string> log)
    {
        var isolated = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable));
        var layout = InstallLayout.FromBaseDirectory(AppContext.BaseDirectory);
        Func<ScheduleSettings?> schedule = () =>
        {
            var file = Path.Combine(AppSettings.DefaultLocalDataDir, "settings.json");
            return File.Exists(file) ? new SettingsService().Load().Schedule : null;
        };
        Func<bool> outlook = () => Registry.ClassesRoot.OpenSubKey("Outlook.Application") is not null;
        if (!isolated)
            return new InstallHooks(Registry.CurrentUser, new SystemProcessRunner(), new SystemProcessStopper(), layout, schedule, outlook,
                UserEnvironment.Broadcast, log);

        var test = Environment.GetEnvironmentVariable(TestRootEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(test) || !test.StartsWith(TestRootPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        return new InstallHooks(Registry.CurrentUser.CreateSubKey(test)!, new SystemProcessRunner(), new SystemProcessStopper(), layout, schedule,
            () => false, () => { }, log, registryRootArgument: test, useScheduler: false);
    }

    /// <summary>After install and after every update (runs in the new version).</summary>
    public async Task AfterInstallOrUpdateAsync(string version, CancellationToken ct = default)
    {
        using var software = _userRoot.CreateSubKey("Software")!;
        new ProtocolRegistration(software).Register(_layout.AppExe);
        _log("Protocol registered: " + _layout.AppExe);

        // Start with Windows: only refresh a value that exists (the user's setting decides whether there is one).
        var autostart = new AutostartRegistration(software);
        if (autostart.IsEnabled) { autostart.Enable(_layout.AppExe); _log("Autostart value refreshed."); }

        await RegisterAddinAsync(version, ct);
        await RefreshScheduleAsync(ct);

        UserEnvironment.AddToPath(_userRoot, _layout.CurrentDir);
        _environmentChanged();
        _log("PATH contains " + _layout.CurrentDir);
        RemoveLegacyExecutables();
    }

    /// <summary>
    /// Update from 1.1.0: Velopack puts the new version into a fresh "current" folder, so the old names are normally gone. Where they are not
    /// (a copy over the old folder), the command-line copy "mailgrove.exe" would hide behind Mailgrove.exe in a terminal; it and the old app exe are removed.
    /// </summary>
    private void RemoveLegacyExecutables()
    {
        foreach (var name in new[] { InstallLayout.LegacyCliExeName, InstallLayout.LegacyAppExeName })
        {
            var file = Path.Combine(_layout.CurrentDir, name);
            // A case-insensitive file system: "mailgrove.exe" and "Mailgrove.exe" can be the same file. Never delete the new app.
            if (string.Equals(file, _layout.AppExe, StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) continue;
            try { File.Delete(file); _log("Old program removed: " + name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log("Old program kept (in use): " + name); }
        }
    }

    /// <summary>Before the uninstall: remove everything the install registered and stop the agent.</summary>
    public async Task BeforeUninstallAsync(CancellationToken ct = default)
    {
        var stopped = _stopper.StopAgentsUnder(_layout.RootDir);
        _log($"Agent processes stopped: {stopped}");

        // The add-in is registered from a copy that outlives "current"; ask that copy's Register tool, else the one in "current".
        var register = Directory.Exists(_layout.AddinStoreDir)
            ? Directory.EnumerateFiles(_layout.AddinStoreDir, InstallLayout.RegisterExeName, SearchOption.AllDirectories).FirstOrDefault()
            : null;
        register ??= Path.Combine(_layout.AddinSourceDir, InstallLayout.RegisterExeName);
        if (File.Exists(register))
        {
            var result = await _runner.RunAsync(register, WithRoot(["uninstall", "--with-protocol"]), ct);
            _log($"Add-in removed (exit {result.ExitCode}).");
        }

        using var software = _userRoot.CreateSubKey("Software")!;
        new ProtocolRegistration(software).Unregister();
        var autostart = new AutostartRegistration(software);
        if (autostart.IsEnabled) autostart.Disable();

        if (_useScheduler) await new SchedulerService(_runner).UninstallAsync(ct);

        UserEnvironment.RemoveFromPath(_userRoot, _layout.CurrentDir);
        _environmentChanged();
        _log("Registrations removed.");
    }

    private async Task RegisterAddinAsync(string version, CancellationToken ct)
    {
        var source = _layout.AddinSourceDir;
        if (!Directory.Exists(source)) { _log("No outlook-addin folder next to the app; add-in skipped."); return; }

        // Register only where it belongs: an add-in that is already registered (update) or a PC with classic Outlook (first install).
        var status = await _runner.RunAsync(Path.Combine(source, InstallLayout.RegisterExeName), WithRoot(["status"]), ct);
        var wasRegistered = status.ExitCode == 0
            && (status.Output.Contains("Outlook add-in: registered", StringComparison.OrdinalIgnoreCase)
                || status.Output.Contains("incompletely registered", StringComparison.OrdinalIgnoreCase));
        if (!wasRegistered && !_outlookClassicInstalled()) { _log("Classic Outlook not found; add-in not registered."); return; }

        // Outlook holds the DLL of the running version. A copy per version means the registration never points into "current".
        var target = _layout.AddinDirFor(version);
        try { CopyDirectory(source, target); }
        catch (IOException ex) { _log("Add-in copy incomplete (files in use?), using what is there: " + ex.Message); }
        var register = Path.Combine(target, InstallLayout.RegisterExeName);
        var run = await _runner.RunAsync(register,
            WithRoot(["install", "--dll", Path.Combine(target, InstallLayout.AddinDllName), "--app", _layout.AppExe]), ct);
        _log($"Add-in registered from {target} (exit {run.ExitCode}). Outlook picks it up at its next start.");
        if (run.ExitCode != 0) return;
        RemoveOldAddinCopies(version);
    }

    private async Task RefreshScheduleAsync(CancellationToken ct)
    {
        if (!_useScheduler) return;
        try
        {
            var scheduler = new SchedulerService(_runner);
            var schedule = _loadSchedule();
            // Fresh install: the setup assistant creates the schedule. Update or reinstall: bring the existing one to this install.
            var task = await scheduler.QueryAsync(ct);
            if (schedule is null && !task.Exists) { _log("No schedule yet; left to the setup assistant."); return; }
            schedule ??= new ScheduleSettings();
            // The hook never deletes a task: it has little time and may be stopped in between. The app repairs the task at its start.
            if (!schedule.IsActive) { _log("The schedule is off; the scheduled task is left as it is."); return; }
            if (task.Xml is { } xml && ScheduleGuard.IsDisabled(xml)) { _log("The scheduled task is disabled in Windows; it is left as it is."); return; }
            await scheduler.InstallAsync(schedule, _layout.AgentExe, ct, mayDelete: false);
            _log("Scheduled task refreshed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The task is not touched when the settings cannot be read or Windows refuses it.
            // This must not stop the rest of the hook (PATH, old programs). The app checks the task when it starts and creates it again if it is missing.
            _log($"Scheduled task could not be refreshed ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private IReadOnlyList<string> WithRoot(IReadOnlyList<string> args) =>
        _registryRootArgument is null ? args : [.. args, "--registry-root", _registryRootArgument];

    private void RemoveOldAddinCopies(string keepVersion)
    {
        if (!Directory.Exists(_layout.AddinStoreDir)) return;
        foreach (var dir in Directory.EnumerateDirectories(_layout.AddinStoreDir))
        {
            if (string.Equals(Path.GetFileName(dir), keepVersion, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(dir, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log("Old add-in copy kept (in use): " + dir); }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }
}
