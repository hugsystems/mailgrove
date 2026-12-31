using Mailgrove.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;

namespace Mailgrove.App.ViewModels;

/// <summary>Shell state: status bar and tray text.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly IRunService _run;
    private readonly ISettingsService _settings;
    private readonly IStorageService _storage;
    private readonly IArchiveCountsReader? _counts;
    private readonly RecoveryBannersViewModel? _banners;
    private readonly UiContext _ui = new();
    private readonly System.Threading.Timer _storageTimer;
    private bool _storageKnown;

    private readonly System.Threading.Timer? _queueTimer;

    public MainViewModel(IRunService run, ArchiveViewModel archive, ISettingsService settings, IStorageService storage, IArchiveCountsReader? counts = null,
        ImportQueueViewModel? importQueue = null, RecoveryBannersViewModel? banners = null)
    {
        _counts = counts;
        ImportQueue = importQueue;
        _run = run;
        _settings = settings;
        _storage = storage;
        _banners = banners;
        Archive = archive;
        _run.StatusChanged += (_, s) => _ui.Post(() => Apply(s));
        _settings.Changed += (_, _) => { _ = RefreshStorageAsync(); _ui.Post(RefreshSchedule); };
        if (_banners is not null)
            _banners.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(RecoveryBannersViewModel.ShowDeletePaused) or nameof(RecoveryBannersViewModel.ShowSettingsDamaged)) StatusText = ComposeStatus();
            };
        ScheduleWarning = _settings.ScheduleProblem ?? "";
        Apply(_run.Status);
        RefreshCounts();
        // Reachability of the storage targets: now, after every settings change and then once a minute.
        _storageTimer = new System.Threading.Timer(_ => _ = RefreshStorageAsync(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        // U6: the import queue (status bar "Import 1 of 3 · 42 %") is read once a second; a queue that was left over goes on at the start of the app.
        if (importQueue is not null)
        {
            importQueue.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ImportQueueViewModel.StatusLine)) OnPropertyChanged(nameof(ShowProgressDetails));
                if (e.PropertyName == nameof(ImportQueueViewModel.IsDamaged)) StatusText = ComposeStatus();
            };
            _queueTimer = new System.Threading.Timer(_ => _ui.Post(importQueue.Refresh), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
            importQueue.EnsureWorker();
        }
    }

    /// <summary>Search box, "Advanced" and Ctrl+F: not during the setup, where there is nothing to search and the archive is covered.</summary>
    [ObservableProperty] private bool _showSearch = true;

    /// <summary>The setup opens (first start, or again from the settings): no search until it is finished or skipped.</summary>
    public void BeginSetup(OnboardingViewModel setup)
    {
        setup.Closed -= OnSetupClosed;   // the window reuses one view model for every run of the setup
        setup.Closed += OnSetupClosed;
        ShowSearch = false;
    }

    private void OnSetupClosed(object? sender, OnboardingResult result) => ShowSearch = true;

    /// <summary>The queue of the background imports; null in tests that do not need it.</summary>
    public ImportQueueViewModel? ImportQueue { get; }

    public void StopStorageChecks() { _storageTimer.Dispose(); _queueTimer?.Dispose(); }

    /// <summary>"2/2 storage locations reachable" (or "1/2 …"); a missing required target turns the status bar icon red.</summary>
    private async Task RefreshStorageAsync()
    {
        try
        {
            var settings = _settings.Current;
            var statuses = await _storage.GetStatusAsync(settings, CancellationToken.None);
            var enabled = statuses.Where(s => s.Target.Enabled).ToList();
            var reachable = enabled.Count(s => s.Reachable);
            var disabled = statuses.Count - enabled.Count;
            _ui.Post(() =>
            {
                _storageKnown = true;
                ShareReachable = enabled.Count > 0 && reachable == enabled.Count;
                ShareText = Formatting.StorageText(reachable, enabled.Count, disabled);
                StatusText = ComposeStatus();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ui.Post(() => { _storageKnown = true; ShareReachable = false; ShareText = L10n.Get("Main.StorageUnknown"); StatusText = ComposeStatus(); });
        }
    }

    /// <summary>The run phases of the engine ("Enumerate", "Flush", "Delete") in words.</summary>
    internal static string PhaseText(string phase) => phase switch
    {
        "Enumerate" => L10n.Get("Phase.Enumerate"), "Flush" => L10n.Get("Phase.Flush"), "Delete" => L10n.Get("Phase.Delete"), _ => phase,
    };

    /// <summary>
    /// "Hiding duplicates: 38 %". The engine writes the step into the current item and counts bytes there (journal entries while it reads, without a
    /// total), so the text shows a share and never a number of emails.
    /// </summary>
    private static string DedupProgressText(Mailgrove.Contracts.RunProgress p)
    {
        var text = L10n.Get(p.Phase == RunKinds.DedupUndo ? "Main.DedupUndo" : p.CurrentItem == "apply" ? "Main.DedupApply" : "Main.DedupFind");
        return p.Total is > 0 ? text + ": " + Percent(p) : text;
    }

    private static string Percent(Mailgrove.Contracts.RunProgress p) =>
        (100.0 * p.Processed / p.Total!.Value).ToString("0", Mailgrove.Localization.Loc.Culture) + " %";

    /// <summary>The warnings come first, the one about the schedule before the others: the status bar cuts the text off at its end, next to a running import quite early.</summary>
    private string ComposeStatus()
    {
        var check = CheckWarning();
        var archive = ArchiveWarning();
        var recovery = RecoveryWarning(check.Length > 0);
        HasStatusWarning = HasScheduleWarning || check.Length > 0 || archive.Length > 0 || ImportQueue?.IsDamaged == true
                           || _banners is { ShowDeletePaused: true } or { ShowSettingsDamaged: true };
        return string.Join(" · ", new[] { ScheduleWarning, check, recovery, archive, LastRunText, NewMailsText, ArchiveCountText, ShareText }.Where(x => x.Length > 0));
    }

    /// <summary>
    /// "990 emails (1,189 in the mailbox, 199 duplicates)": what the archive holds against what was read from the mailboxes. The archive
    /// number is the count of different emails (a mail in two accounts counts once); the other two are summed over the accounts. Empty
    /// until something is archived. Reads the source maps, so it is refreshed when a run ends, not on every progress step.
    /// </summary>
    public void RefreshCounts()
    {
        if (_counts is null) return;
        var settings = _settings.Current;
        var rows = settings.Accounts.Select(a => _counts.Read(settings, a.Id)).Where(c => c is { IsEmpty: false }).Select(c => c!).ToList();
        ArchiveCountText = rows.Count == 0 ? "" : CountTexts.Archive(Archive.TotalMails > 0 ? Archive.TotalMails : rows.Sum(r => r.Archived), rows.Sum(r => r.InMailbox), rows.Sum(r => r.Duplicates));
        StatusText = ComposeStatus();
    }

    /// <summary>W4 P3: a failed archive check is a warning in the status bar and the tray (deleting from the sources is paused until a check passes).</summary>
    private string CheckWarning()
    {
        try { return Mailgrove.Engine.VerificationGate.DeleteBlockedReason(_settings.Current) is not null ? L10n.Get("Main.CheckFailed") : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>The short form of the banners above the archive, so the sign in the status bar and the tray says what it means. A failed check already says that deleting is paused.</summary>
    private string RecoveryWarning(bool checkFailed) => string.Join(" · ", new[]
    {
        _banners?.ShowSettingsDamaged == true ? L10n.Get("Main.SettingsDamaged") : "",
        _banners?.ShowDeletePaused == true && !checkFailed ? L10n.Get("Main.DeletePaused") : "",
    }.Where(x => x.Length > 0));

    /// <summary>The archive was replaced or restored: the search can still show emails that only the old one holds.</summary>
    private string ArchiveWarning() => Mailgrove.Engine.ArchiveChangeNotice.Read(_settings.Current.LocalDataDir) is not null ? L10n.Get("Main.ArchiveChanged") : "";

    public ArchiveViewModel Archive { get; }

    [ObservableProperty] private string _statusText = "";
    /// <summary>The status text holds a warning (schedule, archive check, damaged settings, paused deleting, replaced archive) or the import queue was damaged: the status bar shows the warning sign instead of the green tick.</summary>
    [ObservableProperty] private bool _hasStatusWarning;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isProgressIndeterminate;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private bool _shareReachable = true;
    [ObservableProperty] private string _shareText = "";
    [ObservableProperty] private string _newMailsText = "";
    [ObservableProperty] private string _archiveCountText = "";
    [ObservableProperty] private string _lastRunText = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartRunCommand))] private bool _canStart = true;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartRunAsync() => _run.StartAsync(CancellationToken.None);

    [RelayCommand]
    private void CancelRun() => _run.Cancel();

    /// <summary>Set while the schedule is on but the Windows task is missing and could not be created again; shown in the status bar with a [Fix] button.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasScheduleWarning), nameof(ShowProgressDetails))] private string _scheduleWarning = "";

    public bool HasScheduleWarning => ScheduleWarning.Length > 0;

    /// <summary>
    /// Bar and counter of the running run. While an import from the queue runs and the schedule warning is shown, they give their room to the
    /// warning: the line of the queue says how far the import is.
    /// </summary>
    public bool ShowProgressDetails => !(HasScheduleWarning && ImportQueue?.Items.Any(i => i.IsRunning) == true);

    /// <summary>[Fix]: creates the Windows task again. On failure the settings service has put the reason and the hint into the warning.</summary>
    [RelayCommand]
    private async Task FixScheduleAsync()
    {
        try { await _settings.RepairScheduleAsync(CancellationToken.None); }
        finally { _ui.Post(RefreshSchedule); }
    }

    private void RefreshSchedule()
    {
        ScheduleWarning = _settings.ScheduleProblem ?? "";
        StatusText = ComposeStatus();
    }

    private bool _wasRunning;

    private void Apply(RunStatus s)
    {
        // The agent changed the index while running: reload folder tree and hit list when a run (also a scheduled one) ends.
        if (_wasRunning && !s.IsRunning) { _ = Archive.InitializeAsync().ContinueWith(_ => _ui.Post(RefreshCounts)); _ = RefreshStorageAsync(); }
        _wasRunning = s.IsRunning;
        IsRunning = s.IsRunning;
        CanStart = !s.IsRunning;
        // Until the storage check has answered, the last run's view of the share is shown.
        if (!_storageKnown)
        {
            ShareReachable = s.ShareReachable;
            ShareText = s.ShareReachable ? L10n.Get("Main.Reachable") : L10n.Get("Main.NotReachable");
        }
        LastRunText = s.LastRun is null ? L10n.Get("Main.NoRun") : L10n.Format("Main.LastRun", Formatting.RelativeDay(s.LastRun.Finished));
        NewMailsText = s.LastRun is null ? "" : L10n.Format("Main.NewCount", Formatting.Count(s.LastRun.Added));
        if (s.IsRunning && s.Progress is { } p)
        {
            IsProgressIndeterminate = p.Total is null or 0;
            ProgressValue = p.Total is > 0 ? 100.0 * p.Processed / p.Total.Value : 0;
            // A sync reports bytes: "Sync → Office NAS: 38 %".
            ProgressText = RunKinds.IsDedup(p.Phase) ? DedupProgressText(p)
                : p.Phase == RunKinds.Sync ? L10n.Format("Main.SyncTo", p.AccountId) + (p.Total is > 0 ? ": " + Percent(p) : "")
                : $"{p.AccountId}: {PhaseText(p.Phase)} {Formatting.Count(p.Processed)}" + (p.Total is { } t ? " " + L10n.Format("Main.OfTotal", Formatting.Count(t)) : "");
        }
        else if (s.IsRunning)
        {
            IsProgressIndeterminate = true;
            ProgressText = L10n.Get("Main.Starting");
        }
        StatusText = ComposeStatus();
    }
}
