using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.Services.Real;
using Mailgrove.Links;
using Mailgrove.Composition;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Mailgrove.App.Services;

public static class ServiceRegistration
{
    /// <summary>
    /// Demo backend (start parameter --demo): in-memory data for screenshots and UI work, nothing is read or written.
    /// </summary>
    public static IServiceCollection AddFakeBackend(this IServiceCollection s)
    {
        s.AddSingleton<ISearchIndex, FakeSearchIndex>();
        s.AddSingleton<IMessageParser, FakeMessageParser>();
        s.AddSingleton<IArchiveStore, FakeArchiveStore>();
        s.AddSingleton<IOutlookLauncher, FakeOutlookLauncher>();
        s.AddSingleton<ICredentialStore, FakeCredentialStore>();
        s.AddSingleton<ISettingsService, FakeSettingsService>();
        s.AddSingleton<IRunService, FakeRunService>();
        s.AddSingleton<IStorageService, FakeStorageService>();
        s.AddSingleton<ISyncService, FakeSyncService>();
        s.AddSingleton<IImportService, FakeImportService>();
        s.AddSingleton<IMaintenanceService, FakeMaintenanceService>();
        s.AddSingleton<IOutlookStoreCatalog, FakeOutlookStoreCatalog>();
        s.AddSingleton<IOutlookAccountDiscovery, FakeOutlookAccountDiscovery>();
        s.AddSingleton<IImapConnectionTester, FakeImapConnectionTester>();
        // "--outlook classic|new|none" decides which Outlook the demo pretends to find (screenshots of the setup without Outlook).
        s.AddSingleton<IOutlookPresence>(_ => App.StartArgs.TryGetValue("outlook", out var o)
            ? new FixedOutlookPresence(o.ToLowerInvariant() switch { "none" => OutlookPresenceState.None, "new" => OutlookPresenceState.NewOnly, _ => OutlookPresenceState.Classic })
            : AssumeClassicOutlook.Instance);
        // The demo drives the real add-in logic against an in-memory stand-in of the Register tool: nothing reaches the registry.
        s.AddSingleton<IOutlookAddinService>(_ => new OutlookAddinService(
            new FakeAddinRunner { Delay = TimeSpan.FromMilliseconds(700) }, () => true, @"C:\Program Files\Mailgrove\Mailgrove.exe"));
        return s;
    }

    /// <summary>The Velopack installation, not the portable zip or a build from source: only it takes the scheduled task over by itself.</summary>
    private static bool RunsFromInstallation()
    {
        try { return Mailgrove.Updates.UpdateClientFactory.Create() is { IsInstalled: true, IsPortable: false }; }
        catch (Exception) { return false; }   // Velopack cannot tell
    }

    /// <summary>
    /// The real backend: SQLite index and archive store from the settings, MimeKit/MsgReader parser, Windows Credential Manager,
    /// Outlook launcher, and the services that start the agent process. The store follows changes of the share path.
    /// </summary>
    public static IServiceCollection AddRealBackend(this IServiceCollection s)
    {
        s.AddSingleton<ISchedulerApplier>(_ => new WindowsSchedulerApplier(isInstallation: RunsFromInstallation));
        s.AddSingleton<ISettingsService>(p => new RealSettingsService(p.GetRequiredService<ISchedulerApplier>(), null, Mailgrove.App.Helpers.CrashLog.Write));
        s.AddSingleton<ISearchIndex>(p => RealBackend.CreateIndex(p.GetRequiredService<ISettingsService>().Current));
        s.AddSingleton<IArchiveStore>(p =>
        {
            var settings = p.GetRequiredService<ISettingsService>();
            return new SettingsBoundArchiveStore(() => settings.Current);
        });
        s.AddSingleton<IMessageParser>(_ => RealBackend.CreateParser());
        s.AddSingleton<ICredentialStore>(_ => RealBackend.CreateCredentialStore());
        s.AddSingleton<IOutlookLauncher>(p => new Mailgrove.Sources.Launcher.OutlookLauncher(p.GetRequiredService<IArchiveStore>()));
        s.AddSingleton<IRunService, RealRunService>();
        s.AddSingleton<IStorageService>(p => new RealStorageService(p.GetRequiredService<ICredentialStore>()));
        s.AddSingleton<IArchiveCountsReader, SourceMapCountsReader>();
        s.AddSingleton<ISyncService, RealSyncService>();
        s.AddSingleton<IImportService, RealImportService>();
        s.AddSingleton<IMaintenanceService, RealMaintenanceService>();
        s.AddSingleton<IOutlookStoreCatalog, RealOutlookStoreCatalog>();
        s.AddSingleton<IOutlookAccountDiscovery>(_ => new Mailgrove.Sources.Outlook.OutlookAccountDiscovery());
        s.AddSingleton<IImapConnectionTester, MailKitImapConnectionTester>();
        s.AddSingleton<IOutlookPresence, Mailgrove.Sources.Outlook.WindowsOutlookPresence>();
        s.AddSingleton<IOutlookAddinService>(p => new OutlookAddinService(
            new ProcessAddinRunner(), () => p.GetRequiredService<IOutlookPresence>().State == OutlookPresenceState.Classic, Environment.ProcessPath!));
        return s;
    }

    public static IServiceCollection AddAppViewModels(this IServiceCollection s)
    {
        s.AddSingleton<UiPreferences>();
        // Registry access only in a normal run: --demo and runs with their own data directory leave the user's registry alone.
        s.AddSingleton(_ => App.IsIsolatedRun
            ? new ShellIntegration(null, null, Environment.ProcessPath!)
            : new ShellIntegration(ProtocolRegistration.ForCurrentUser(), AutostartRegistration.ForCurrentUser(), Environment.ProcessPath!));
        s.AddSingleton<Mailgrove.App.Views.QuickSearchController>();
        s.AddSingleton(_ => new Mailgrove.App.Views.UpdateController(new Mailgrove.Updates.VelopackUpdateClient(), new Mailgrove.Updates.UpdatePreferencesStore(), () => App.MainWindow));
        s.AddSingleton<IQuickSearchService>(p => p.GetRequiredService<Mailgrove.App.Views.QuickSearchController>());
        s.AddSingleton<ReadingPaneViewModel>();
        s.AddSingleton<ArchiveViewModel>();
        s.AddSingleton<ImportQueueViewModel>(p => new ImportQueueViewModel(p.GetRequiredService<IImportService>()));
        // --banner restore|settings: shows one banner without the real situation behind it (screenshots with --demo).
        s.AddSingleton(p =>
        {
            if (App.StartArgs.TryGetValue("banner", out var which)) RecoveryBannersViewModel.ForcedBanner = which;
            return new RecoveryBannersViewModel(p.GetRequiredService<ISettingsService>(), p.GetRequiredService<IRunService>());
        });
        s.AddSingleton<MainViewModel>();
        // The demo has no storage locations of its own: without the settings the GoBD log never reads the example paths on the real PC.
        s.AddSingleton(p => new RunsViewModel(p.GetRequiredService<IRunService>(), App.StartArgs.ContainsKey("demo") ? null : p.GetRequiredService<ISettingsService>()));
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton(p => new OnboardingViewModel(p.GetRequiredService<ISettingsService>(), p.GetRequiredService<IStorageService>(),
            p.GetRequiredService<ICredentialStore>(), p.GetRequiredService<IOutlookAccountDiscovery>(), p.GetRequiredService<IRunService>(),
            p.GetRequiredService<IImapConnectionTester>(), presence: p.GetRequiredService<IOutlookPresence>()));
        return s;
    }
}
