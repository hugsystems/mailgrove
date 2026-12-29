using System.Runtime.InteropServices;
using Mailgrove.App.Services.Integration;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Mailgrove.App.Views;
using Mailgrove.Updates;
using Velopack;

namespace Mailgrove.App;

/// <summary>
/// Own entry point (DISABLE_XAML_GENERATED_MAIN): one instance per key. A second start (link click in Outlook, jump list,
/// "--search") hands its arguments to the running instance and ends at once; the running instance shows the search.
/// </summary>
public static class Program
{
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack first: when the installer calls the app with a hook argument (after install, after update, before uninstall), this runs
        // the hook and ends the process here. A normal start continues. Updates are applied by our own code (UpdateController), not at once.
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(v => RunHook(h => h.AfterInstallOrUpdateAsync(v.ToString())))
            .OnAfterUpdateFastCallback(v => RunHook(h => h.AfterInstallOrUpdateAsync(v.ToString())))
            .OnBeforeUninstallFastCallback(_ => RunHook(h => h.BeforeUninstallAsync()))
            .Run();

        // One Mailgrove.exe for the window and the command line: a known command word ("status", "search", "run", "help", ...) runs the command
        // line here, before anything of WinUI starts, so no window is ever created. No arguments, a mailgrove:// link or --search: the window.
        if (Mailgrove.Agent.Cli.CliEntry.IsCliInvocation(args))
            return Mailgrove.Agent.Cli.CliEntry.Run(args);

        WinRT.ComWrappersSupport.InitializeComWrappers();
        // Fixed AppUserModelID: taskbar grouping and the jump list of the unpackaged app belong to it (before the first window).
        try { JumpListBuilder.SetProcessAppId(); } catch { /* cosmetic */ }

        var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var key = InstanceKey.For(
            demo: argv.Contains("--demo", StringComparer.OrdinalIgnoreCase),
            dataDir: Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable),
            capture: argv.Contains("--capture", StringComparer.OrdinalIgnoreCase),
            processId: Environment.ProcessId);

        // "--wait-for-pid <id>": a restart from the settings. The old process still holds the instance key, so wait until it is gone.
        var waitIndex = Array.IndexOf(argv, "--wait-for-pid");
        if (waitIndex >= 0 && waitIndex + 1 < argv.Length && int.TryParse(argv[waitIndex + 1], out var oldPid))
        {
            try { System.Diagnostics.Process.GetProcessById(oldPid).WaitForExit(15000); } catch (Exception) { /* already gone */ }
        }

        var instance = AppInstance.FindOrRegisterForKey(key);
        if (!instance.IsCurrent)
        {
            RedirectToRunningInstance(instance);
            return 0;
        }

        // An update that was downloaded silently (Settings › About) installs now, unless an archive run is active. Not in demo and test runs.
        if (!App.IsIsolatedRunFor(argv) && UpdateController.TryInstallPendingAtStart(new VelopackUpdateClient(), new UpdatePreferencesStore()))
            return 0;

        // First start after the rename Mailtresor to Mailgrove: take over the old data folder before the settings are read.
        // Only the one running instance does this; demo and test runs (own data folder) never touch the real folders.
        if (!argv.Contains("--demo", StringComparer.OrdinalIgnoreCase))
            App.LegacyData = LegacyDataMigration.RunForCurrentUser();

        instance.Activated += (_, e) => App.OnRedirectedActivation(e);
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }

    /// <summary>Runs one install hook. The hooks have 30 seconds on install and only 15 seconds on update (Velopack then stops the hook); a failure is logged and never fails the install or the update.</summary>
    private static void RunHook(Func<InstallHooks, Task> hook)
    {
        // Every line goes to app-crash.log and to the normal log (agent-yyyyMMdd.log in the same folder, what "mailgrove log tail" shows):
        // an update hook that fails must not leave its reason in one hidden file only.
        ILog? normal = null;
        try { normal = new FileLog(Mailgrove.App.Helpers.CrashLog.Directory); }
        catch (Exception) { /* the log folder is not writable: app-crash.log is all there is */ }
        void Log(string line)
        {
            Mailgrove.App.Helpers.CrashLog.Write(line);
            normal?.Info("[install hook] " + line);
        }

        try
        {
            var hooks = InstallHooks.CreateForCurrentProcess(Log);
            if (hooks is not null) Task.Run(() => hook(hooks)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Mailgrove.App.Helpers.CrashLog.Write($"Install hook failed: {ex}");
            normal?.Error("Install hook failed", ex);
        }
    }

    private static void RedirectToRunningInstance(AppInstance running)
    {
        try
        {
            // The user just started this process (click on a link), so it may pass the right to come to the front on.
            AllowSetForegroundWindow((int)running.ProcessId);
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // RedirectActivationToAsync must not run on this STA thread (it waits for a message loop that does not exist here).
            Task.Run(async () => await running.RedirectActivationToAsync(activation)).Wait(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            Mailgrove.App.Helpers.CrashLog.Write($"Redirect failed: {ex}");
        }
    }
}
