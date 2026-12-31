using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.App.ViewModels;

/// <summary>
/// The two recovery banners above the archive: "Deleting after the retention period is paused because the archive was restored" (RC1)
/// and "settings.json is damaged" with "Restore last working settings" (D-03). Reads small local files only.
/// </summary>
public sealed partial class RecoveryBannersViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IRunService? _run;
    private readonly SettingsService _file;
    private readonly UiContext _ui = new();

    public RecoveryBannersViewModel(ISettingsService settings, IRunService? run = null, SettingsService? file = null)
    {
        _settings = settings; _run = run; _file = file ?? new SettingsService(backupToStorages: false);
        _settings.Changed += (_, _) => _ui.Post(Refresh);
        if (_run is not null) _run.StatusChanged += (_, _) => _ui.Post(Refresh);
        Refresh();
    }

    [ObservableProperty] private bool _showDeletePaused;
    /// <summary>Turning deleting back on is offered after one normal run has finished since the restore.</summary>
    [ObservableProperty] private bool _canLiftDeletePause;
    [ObservableProperty] private string _deletePausedHint = "";
    [ObservableProperty] private bool _showSettingsDamaged;
    [ObservableProperty] private bool _canRestoreSettings;
    [ObservableProperty] private string _settingsMessage = "";
    [ObservableProperty] private string? _error;

    /// <summary>Screenshots (--demo): shows a banner without the real situation behind it. "restore" or "settings".</summary>
    public static string? ForcedBanner { get; set; }

    public void Refresh()
    {
        var dir = _settings.Current.LocalDataDir;
        var paused = DeletePause.IsActive(dir) || ForcedBanner == "restore";
        ShowDeletePaused = paused;
        if (paused)
        {
            // Notices do not make a run a failure; some come with every run (an import that has to be repeated).
            var last = _run?.Status.LastRun is { } r && !RunNotice.HasFailures(r.Errors) ? r.Finished : (DateTimeOffset?)null;
            CanLiftDeletePause = DeletePause.CanBeLifted(dir, last) || ForcedBanner == "restore";
            DeletePausedHint = CanLiftDeletePause ? L10n.Get("Restore.Banner.Ready") : L10n.Get("Restore.Banner.RunFirst");
        }

        var health = _file.Inspect();
        var damaged = health.State == SettingsHealthState.Damaged || ForcedBanner == "settings";
        ShowSettingsDamaged = damaged;
        CanRestoreSettings = damaged && (health.BackupUsable || ForcedBanner == "settings");
        SettingsMessage = !damaged ? "" : CanRestoreSettings ? L10n.Get("Restore.Banner.DamagedBackup") : L10n.Get("Restore.Banner.Damaged") + " " + L10n.Get("Restore.Banner.NoBackup");
    }

    /// <summary>"Turn it back on": deleting from the sources works again, as the retention settings say.</summary>
    public void LiftDeletePause()
    {
        if (!CanLiftDeletePause) return;
        DeletePause.Clear(_settings.Current.LocalDataDir);
        Refresh();
    }

    /// <summary>"Restore last working settings": settings.json.bak becomes settings.json (the damaged file stays next to it).</summary>
    public async Task RestoreSettingsAsync(CancellationToken ct = default)
    {
        Error = null;
        try
        {
            await Task.Run(() => _file.RestoreLastWorking(), ct);
            await _settings.LoadAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
        }
        Refresh();
    }
}
