using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.Services.Real;
using Mailgrove.App.Views;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Links;
using Mailgrove.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;

namespace Mailgrove.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindow { get; private set; }
    /// <summary>Optional start parameters: --demo (fake data instead of the real archive), for screenshots --page archive|runs|settings, --search text, --select N, --scroll 0..1, --theme dark|light.</summary>
    public static IReadOnlyDictionary<string, string> StartArgs { get; private set; } = new Dictionary<string, string>();

    public static T GetService<T>() where T : notnull => Services.GetRequiredService<T>();

    public App()
    {
        StartArgs = ParseArgs();
        // Language first: before any window, XAML text or view model text exists. "--lang system|en|de" is for screenshots and tests.
        ApplyLanguage(StartArgs.TryGetValue("lang", out var lang) && lang.Length > 0 ? lang : StartArgs.ContainsKey("demo") ? UiLanguage.System : ReadLanguageSetting());
        // Normally the app follows the system theme. "--theme dark|light" forces one (screenshots, tests); it must be set before the UI exists.
        if (StartArgs.TryGetValue("theme", out var theme))
            RequestedTheme = theme.Equals("dark", StringComparison.OrdinalIgnoreCase) ? ApplicationTheme.Dark : ApplicationTheme.Light;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            LogCrash(e.Exception.ToString());
        };
        // GoBD mode: an audit entry that could not be written (a settings change, for example) stops nothing, but it is in the log.
        Engine.Gobd.AuditLog.Failed += f => LogCrash(f.Text);
        // WebView2 profile lives in the local data dir (MAILGROVE_DATA_DIR overrides it, used for tests/screenshots).
        var dir = Contracts.AppSettings.DefaultLocalDataDir;   // honours MAILGROVE_DATA_DIR
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(dir, "WebView2"));

        var sc = new ServiceCollection();
        // Real backend by default; --demo keeps the in-memory fakes (screenshots, UI work).
        if (StartArgs.ContainsKey("demo")) sc.AddFakeBackend(); else sc.AddRealBackend();
        sc.AddAppViewModels();
        Services = sc.BuildServiceProvider();
    }

    /// <summary>The language the user chose in the settings ("system", "en" or "de"); "system" if the settings cannot be read.</summary>
    private static string ReadLanguageSetting()
    {
        try { return new SettingsService().Load().Ui.Language; }
        catch (Exception) { return UiLanguage.System; }
    }

    /// <summary>
    /// Sets the language of the process: the texts of the shared libraries and of L10n (through <see cref="Loc"/>) and the MRT Core
    /// language that resolves <c>x:Uid</c> in XAML. The language of XAML is fixed when a view is created, so a change in the settings
    /// needs a restart (the settings page offers it).
    /// </summary>
    public static void ApplyLanguage(string? setting)
    {
        Loc.Apply(setting);
        try { Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = Loc.IsGerman ? "de-DE" : "en-US"; }
        catch (Exception ex) { LogCrash("The UI language override failed: " + ex.Message); }
    }

    private static Dictionary<string, string> ParseArgs()
    {
        var parsed = new Dictionary<string, string>();
        var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var link = AppIdentity.ProtocolScheme + "://";
        for (var i = 0; i < argv.Length; i++)
            if (argv[i].StartsWith("--", StringComparison.Ordinal))
            {
                // A link is not the value of the option before it ("--demo mailgrove://search?q=x").
                var hasValue = i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal)
                               && !argv[i + 1].StartsWith(link, StringComparison.OrdinalIgnoreCase);
                parsed[argv[i][2..]] = hasValue ? argv[++i] : "";
            }
        return parsed;
    }

    /// <summary>What the process was started with: a link and/or --search, --tray.</summary>
    public static ActivationRequest StartRequest { get; private set; } = ActivationRequest.Parse([]);

    /// <summary>True for --demo and for runs with MAILGROVE_DATA_DIR: nothing is written to the user's registry then.</summary>
    public static bool IsIsolatedRun => InstanceKey.IsIsolatedRun(StartArgs.ContainsKey("demo"), Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable));

    /// <summary>The same decision before <see cref="StartArgs"/> exists (<c>Program.Main</c>).</summary>
    public static bool IsIsolatedRunFor(string[] argv) =>
        InstanceKey.IsIsolatedRun(argv.Contains("--demo", StringComparer.OrdinalIgnoreCase), Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable));

    /// <summary>Result of taking over the old Mailtresor data folder at this start (set by Program.Main before the app is created).</summary>
    public static LegacyDataResult LegacyData { get; set; } = new(LegacyDataOutcome.NotNeeded);

    private static ActivationRequest? _pendingActivation;

    /// <summary>
    /// A later start handed its arguments over (see Program.Main). May be called on any thread. The window shows the search,
    /// or the request waits until the window exists.
    /// </summary>
    public static void OnRedirectedActivation(AppActivationArguments e)
    {
        string? text = null;
        if (e.Kind == ExtendedActivationKind.Launch && e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch)
            text = launch.Arguments;
        var request = ActivationRequest.ParseCommandLine(text);
        LogActivation($"redirected: kind={e.Kind}, arguments=[{text}], link={(request.Link is null ? "no" : "yes")}, search=[{request.SearchText}], invalid={request.IgnoredInvalidLink}");
        HandleActivation(request);
    }

    private static void HandleActivation(ActivationRequest request)
    {
        var window = MainWindow;
        if (window is null) { _pendingActivation = request; return; }
        window.DispatcherQueue.TryEnqueue(() => _ = window.ApplyActivationAsync(request));
    }

    private static void LogActivation(string text)
    {
        // Only when asked for (diagnosis of link hand-over); the file holds no mail content.
        if (Environment.GetEnvironmentVariable("MAILGROVE_LOG_ACTIVATION") is not { Length: > 0 } path) return;
        try { File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {text}\n"); } catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            StartRequest = ActivationRequest.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
            LogActivation($"Start: arguments=[{string.Join(" ", Environment.GetCommandLineArgs().Skip(1))}], link={(StartRequest.Link is null ? "no" : "yes")}, tray={StartRequest.Tray}");
            MainWindow = new MainWindow();
            SafeAsync.UserMessage = ShowUnexpectedError;
            MainWindow.Closed += (_, _) => Mailgrove.Sources.Launcher.MailTempFiles.Shared.DeleteTracked();
            StartIntegration();
            // --tray (autostart): only the tray icon and the hotkey, no window. --quicksearch: the quick search window alone (screenshots).
            if (!StartRequest.Tray && !StartArgs.ContainsKey("quicksearch")) MainWindow.Activate();
            if (_pendingActivation is { } pending) { _pendingActivation = null; HandleActivation(pending); }
            // Mail content that a crashed earlier session left in %TEMP% (unencrypted): remove what is older than a day.
            _ = Task.Run(() => Mailgrove.Sources.Launcher.MailTempFiles.DeleteOlderThan(TimeSpan.FromDays(1)));
        }
        catch (Exception ex)
        {
            LogCrash("Start failed: " + ex);
            throw;
        }
    }

    /// <summary>Link protocol, quick search hotkey, jump list. Failures here never stop the app: they only cost a convenience.</summary>
    private void StartIntegration()
    {
        try
        {
            var settings = GetService<ISettingsService>();
            var shell = GetService<ShellIntegration>();
            try { shell.ApplyProtocol(settings.Current.Integration ?? new IntegrationSettings()); }
            catch (Exception ex) { LogCrash("The link protocol could not be registered: " + ex.Message); }
            if (!IsIsolatedRun)
                try { JumpListBuilder.Apply(Environment.ProcessPath!); }
                catch (Exception ex) { LogCrash("The jump list could not be set: " + ex.Message); }
            if (LegacyData.Outcome == LegacyDataOutcome.Failed) LogCrash(LegacyData.Message ?? "Taking over the old data failed.");
            // One after the other (both may change the Windows task): first the clean-up of the old product name, then the check of the task.
            // The task may be gone (an update hook that was refused, an old install folder): it is created again now, or the status bar warns.
            if (!IsIsolatedRun)
                _ = Task.Run(async () =>
                {
                    await RemoveLegacyRegistrationsAsync(settings.Current.Schedule);
                    await settings.CheckScheduleAsync(CancellationToken.None);
                });
            if (!IsIsolatedRun) GetService<UpdateController>().Start();
            var quick = GetService<QuickSearchController>();
            quick.Start();
            if (StartArgs.TryGetValue("quicksearch", out var text))
                _ = quick.ShowForStartArgsAsync(text, StartArgs.TryGetValue("capture", out var file) && file.Length > 0 ? file : null);
        }
        catch (Exception ex) { LogCrash("The Windows integration could not be started: " + ex); }
    }

    /// <summary>
    /// Removes what the previous product name (Mailtresor) registered for this user: protocol, Outlook add-in, Run value (each only if
    /// it points to a Mailtresor program) and the scheduled task. A removed autostart or schedule is set up again for this app, so the
    /// user's settings keep working. Only in a normal run; failures cost nothing but the clean-up.
    /// </summary>
    private static async Task RemoveLegacyRegistrationsAsync(ScheduleSettings schedule)
    {
        try
        {
            using var software = Registry.CurrentUser.CreateSubKey("Software")!;
            var cleanup = new LegacyRegistrationCleanup(software);
            var hadAutostart = cleanup.HasLegacyAutostart();
            cleanup.RemoveAll();
            if (hadAutostart) AutostartRegistration.ForCurrentUser().Enable(Environment.ProcessPath!);
            // Development builds named the task "\\Mailgrove\\Archivlauf" (L10N-DATA: the old German name): remove it and install the schedule under the English name.
            if (!WindowsSchedulerApplier.IsDisabledByEnvironment
                && await new SchedulerService(new SystemProcessRunner()).RemovePreviousTaskAsync(CancellationToken.None)
                && AgentProcess.Locate() is { } agentExe)
                await new SchedulerService(new SystemProcessRunner()).ApplyAsync(schedule, agentExe, CancellationToken.None);
            if (!WindowsSchedulerApplier.IsDisabledByEnvironment)
                await LegacyTaskMigration.MigrateAsync(new SystemProcessRunner(), schedule, AgentProcess.Locate(), CancellationToken.None);
        }
        catch (Exception ex) { LogCrash("Old Mailtresor registrations could not be removed: " + ex.Message); }
    }

    /// <summary>Crash and failure log: <c>%LOCALAPPDATA%\Mailgrove\logs\app-crash.log</c> (see <see cref="CrashLog"/>).</summary>
    private static void LogCrash(string text) => CrashLog.Write(text);

    /// <summary>The user-facing end of <see cref="SafeAsync"/>: one dialog on the main window. Never throws.</summary>
    private static void ShowUnexpectedError(string text)
    {
        var window = MainWindow;
        if (window?.Content?.XamlRoot is not { } root) return;
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await DialogLayout.Apply(new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    XamlRoot = root,
                    Title = L10n.Get("Error.Unexpected.Title"),
                    Content = text,
                    CloseButtonText = L10n.Get("Common.Ok"),
                }).ShowAsync();
            }
            catch (Exception ex) { LogCrash("The error dialog could not be shown (another dialog is open?): " + ex.Message); }
        });
    }
}
