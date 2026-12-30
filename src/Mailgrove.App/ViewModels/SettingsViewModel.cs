using Mailgrove.Localization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Integration;
using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IStorageService _storage;
    private readonly IMaintenanceService _maintenance;
    private readonly ICredentialStore _credentials;
    private readonly IOutlookStoreCatalog _stores;
    private readonly IOutlookAccountDiscovery? _discovery;
    private AppSettings _loaded;
    private CancellationTokenSource? _testCts;

    private readonly IOutlookPresence _presence;
    private readonly IOutlookAddinService? _addin;
    private readonly IQuickSearchService? _quickSearch;
    private readonly UiContext _ui = new();
    private bool _addinSync;
    private readonly Mailgrove.App.Helpers.IUniversalNames? _names;
    private readonly IArchiveCountsReader? _counts;

    private readonly ISyncService? _sync;
    private readonly IImapConnectionTester _imapTester;
    private readonly AutoSaver _autoSaver;
    private System.Threading.Timer? _savedTimer;
    private AppSettings? _lastSaved;
    /// <summary>true while the form is filled from settings: changes then do not start a save.</summary>
    private bool _loading = true;

    public SettingsViewModel(ISettingsService settings, IStorageService storage, IMaintenanceService maintenance,
        ICredentialStore credentials, IOutlookStoreCatalog stores, UiPreferences prefs,
        IOutlookAddinService? addin = null, IQuickSearchService? quickSearch = null, ISyncService? sync = null,
        IImapConnectionTester? imapTester = null, IOutlookPresence? presence = null, IOutlookAccountDiscovery? discovery = null,
        Mailgrove.App.Helpers.IUniversalNames? names = null, IArchiveCountsReader? counts = null)
    {
        _names = names;
        _counts = counts;
        _discovery = discovery;
        _presence = presence ?? AssumeClassicOutlook.Instance;
        _settings = settings; _storage = storage; _maintenance = maintenance; _credentials = credentials; _stores = stores;
        _addin = addin; _quickSearch = quickSearch; _sync = sync;
        _imapTester = imapTester ?? new FakeImapConnectionTester();
        Prefs = prefs;
        Retention = new RetentionEditor(RequestSave);
        Gobd = new GobdViewModel(settings);
        _autoSaver = new AutoSaver(SaveNowAsync, TimeSpan.FromMilliseconds(700), a => _ui.Post(a));
        _loaded = settings.Current;
        Load(_loaded);
        Accounts.CollectionChanged += OnAccountsChanged;
        Imports.CollectionChanged += OnImportsChanged;
        Storages.CollectionChanged += (_, e) => { HookStorages(e); UpdateStorageSummary(); ApplySync(); RequestSave(); };
        foreach (var st in Storages) st.PropertyChanged += OnStorageChanged;
        _settings.Changed += OnSettingsChanged;
        UpdateStorageSummary();
        if (_sync is not null)
        {
            _sync.Changed += (_, _) => _ui.Post(ApplySync);
            _sync.Refresh();
            ApplySync();
        }
        if (_quickSearch is not null)
        {
            _quickSearch.StatusChanged += (_, _) => _ui.Post(ShowIntegrationStatus);
            ShowIntegrationStatus();
        }
        _addinTask = addin is null ? Task.CompletedTask : RefreshAddinAsync();
        _loading = false;
    }

    // ---- auto-save: no "Save" button. A change starts a short delay; then it is checked and saved atomically.

    /// <summary>Delay between the last change and the save (tests set it short).</summary>
    public TimeSpan AutoSaveDelay { get => _autoSaver.Delay; set => _autoSaver.Delay = value; }

    /// <summary>Saves what is pending right now (closing the page, tests).</summary>
    public Task FlushSaveAsync() => _autoSaver.FlushAsync();

    /// <summary>Something changed that belongs into settings.json.</summary>
    public void RequestSave()
    {
        if (_loading) return;
        SaveState = SaveState.Pending;
        _autoSaver.Touch();
    }

    private static readonly HashSet<string> PersistedProperties =
    [
        nameof(RegisterProtocolOnStart), nameof(QuickSearchEnabled), nameof(QuickSearchHotkey), nameof(AutostartInTray),
        nameof(ScheduleModeIndex), nameof(DailyAt), nameof(RunAtLogon), nameof(RunOnIdle), nameof(CatchUpMissedRuns), nameof(MinHoursBetweenRuns),
        nameof(VerificationEnabled), nameof(VerifySampleEveryDays), nameof(VerifySampleRecentDays), nameof(VerifySamplePercent), nameof(VerifyFullEveryDays),
        nameof(PstImportIndex), nameof(LanguageIndex),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not null && PersistedProperties.Contains(e.PropertyName)) RequestSave();
    }

    private void OnAccountsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (AccountItem a in e.OldItems) a.PropertyChanged -= OnAccountChanged;
        if (e.NewItems is not null) foreach (AccountItem a in e.NewItems) a.PropertyChanged += OnAccountChanged;
        RequestSave();
    }

    private void OnImportsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (ImportItem i in e.OldItems) i.PropertyChanged -= OnImportChanged;
        if (e.NewItems is not null) foreach (ImportItem i in e.NewItems) i.PropertyChanged += OnImportChanged;
        OnPropertyChanged(nameof(HasImports));
        RequestSave();
    }

    private void OnImportChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImportItem.EmailAddress)) RequestSave();
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccountItem.DisplayName) or nameof(AccountItem.EmailAddress) or nameof(AccountItem.Enabled) or nameof(AccountItem.IncludeTrash) or nameof(AccountItem.ArchiveOlderThanDays)
            or nameof(AccountItem.DeleteFromSource) or nameof(AccountItem.DeleteOlderThanDays) or nameof(AccountItem.PermanentDelete))
            RequestSave();
    }

    private void HookStorages(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (StorageItem s in e.OldItems) s.PropertyChanged -= OnStorageChanged;
        if (e.NewItems is not null) foreach (StorageItem s in e.NewItems) s.PropertyChanged += OnStorageChanged;
    }

    private void OnStorageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StorageItem.DisplayName) or nameof(StorageItem.Path) or nameof(StorageItem.Kind)
            or nameof(StorageItem.CredentialTarget) or nameof(StorageItem.Required) or nameof(StorageItem.Enabled))
        {
            if (e.PropertyName is nameof(StorageItem.Required) or nameof(StorageItem.Enabled)) UpdateStorageSummary();
            RequestSave();
        }
    }

    /// <summary>The archive tree merged or split accounts and saved: take the new groups over so the next save does not undo them.</summary>
    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var current = _settings.Current;
        if (ReferenceEquals(current, _lastSaved)) return;     // our own save
        _ui.Post(() =>
        {
            _loading = true;
            try
            {
                foreach (var item in Accounts) item.SetGroup(current.Accounts.FirstOrDefault(a => a.Id == item.Id)?.AccountGroupId);
                // the archive page remembers its view, the import dialog adds imports: take both over so the next save does not undo them
                _loaded = _loaded with { AccountGroups = current.AccountGroups, Ui = _loaded.Ui with { ArchiveView = current.Ui.ArchiveView } };
                foreach (var entry in current.Imports.Where(c => Imports.All(i => i.Id != c.Id))) Imports.Add(new ImportItem(entry));
            }
            finally { _loading = false; }
        });
    }

    // ---- Windows integration: link protocol, quick search, autostart

    [ObservableProperty] private bool _registerProtocolOnStart = true;
    [ObservableProperty] private bool _quickSearchEnabled = true;
    /// <summary>Shown and edited with the key names of the UI language ("Win+Shift+F" or "Win+Umschalt+F"); stored in the canonical form.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HotkeyInputError))] private string _quickSearchHotkey = "";
    [ObservableProperty] private bool _autostartInTray;
    [ObservableProperty] private string? _hotkeyStatusText;
    [ObservableProperty] private bool _hotkeyStatusIsProblem;
    [ObservableProperty] private string? _hotkeySuggestion;
    [ObservableProperty] private string? _autostartError;

    /// <summary>Why the typed hotkey cannot be used, or null. Only checked while the quick search is on.</summary>
    public string? HotkeyInputError =>
        QuickSearchEnabled && !Hotkey.TryParse(QuickSearchHotkey, out _, out var error) ? error : null;

    partial void OnQuickSearchEnabledChanged(bool value) => OnPropertyChanged(nameof(HotkeyInputError));

    private void ShowIntegrationStatus()
    {
        if (_quickSearch is null) return;
        var st = _quickSearch.Status;
        HotkeyStatusText = st.Hotkey.State == HotkeyState.Disabled ? null : st.Hotkey.Message;
        HotkeyStatusIsProblem = st.Hotkey.IsProblem;
        HotkeySuggestion = st.Hotkey.Suggestion is { } s && Hotkey.TryParse(s, out var h, out _) ? h.ToDisplayString() : null;
        AutostartError = st.AutostartError;
    }

    /// <summary>Takes over the free alternative that was suggested after a conflict (auto-save stores it).</summary>
    [RelayCommand]
    private void UseSuggestedHotkey()
    {
        if (HotkeySuggestion is { Length: > 0 } s) QuickSearchHotkey = s;
    }

    [RelayCommand]
    private void ResetHotkey() => QuickSearchHotkey = Hotkey.Default.ToDisplayString();

    // ---- Outlook: everything that needs classic Outlook is hidden or disabled without it

    /// <summary>Classic Outlook is installed.</summary>
    public bool HasOutlook => _presence.State == OutlookPresenceState.Classic;
    public bool NoOutlook => !HasOutlook;
    /// <summary>The one-line reason shown where an Outlook-only choice is disabled or left out.</summary>
    public string OutlookMissingText => _presence.State == OutlookPresenceState.NewOnly ? L10n.Get("Settings.NewOutlookOnly") : L10n.Get("Settings.RequiresOutlook");

    // ---- UI language: 0 = system default, 1 = English, 2 = Deutsch (ui.language: "system", "en", "de")

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RestartRequired))] private int _languageIndex;

    /// <summary>The language the running process was started with: a different choice needs a restart.</summary>
    private readonly bool _startedGerman = Loc.IsGerman;

    public static string LanguageSetting(int index) => index switch { 1 => UiLanguage.English, 2 => UiLanguage.German, _ => UiLanguage.System };
    public static int LanguageIndexOf(string? setting) => UiLanguage.Normalize(setting) switch { UiLanguage.English => 1, UiLanguage.German => 2, _ => 0 };

    /// <summary>The chosen language differs from the one in use: the window texts change at the next start.</summary>
    public bool RestartRequired => UiLanguage.IsGerman(UiLanguage.Resolve(LanguageSetting(LanguageIndex))) != _startedGerman;

    // ---- Outlook add-in (classic Outlook only)

    public static string OutlookHint => L10n.Get("Settings.OutlookHint");

    public bool AddinAvailable => _addin is not null;
    [ObservableProperty] private string _addinStatusText = L10n.Get("Addin.Reading");
    [ObservableProperty] private bool _addinInstalled;
    [ObservableProperty] private bool _addinBusy;
    [ObservableProperty] private bool _addinCanToggle;
    [ObservableProperty] private string? _addinMessage;
    [ObservableProperty] private bool _addinMessageIsError;
    [ObservableProperty] private AddinState _addinState;

    private Task _addinTask = Task.CompletedTask;
    /// <summary>The running (or last) add-in operation; tests await it.</summary>
    public Task AddinOperation => _addinTask;

    partial void OnAddinInstalledChanged(bool value)
    {
        if (_addinSync || _addin is null) return;
        _addinTask = ApplyAddinAsync(value);
    }

    public async Task RefreshAddinAsync()
    {
        if (_addin is null) return;
        AddinStatus status;
        try { status = await _addin.GetStatusAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { status = new AddinStatus(AddinState.Error, false, L10n.Format("Settings.StatusUnreadable", ex.Message)); }
        _addinSync = true;
        try
        {
            AddinState = status.State;
            AddinStatusText = status.Text;
            AddinInstalled = status.IsInstalled;
            // Removing stays possible when Outlook is gone; installing without Outlook is pointless, and without the tool impossible.
            AddinCanToggle = !AddinBusy && status.State is AddinState.Installed or AddinState.NotInstalled or AddinState.Incomplete;
            // Without classic Outlook installing is pointless: the switch says so. Removing a leftover registration stays possible.
            if (!HasOutlook && !status.IsInstalled) { AddinStatusText = OutlookMissingText; AddinCanToggle = false; }
        }
        finally { _addinSync = false; }
    }

    private async Task ApplyAddinAsync(bool install)
    {
        if (_addin is null) return;
        AddinBusy = true; AddinCanToggle = false; AddinMessage = null;
        try
        {
            var result = install ? await _addin.InstallAsync(CancellationToken.None) : await _addin.UninstallAsync(CancellationToken.None);
            AddinMessage = result.Message;
            AddinMessageIsError = !result.Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddinMessage = L10n.Format("Addin.ActionFailed", L10n.Get(install ? "Addin.ActionInstall" : "Addin.ActionRemove"), ex.Message);
            AddinMessageIsError = true;
        }
        finally { AddinBusy = false; }
        await RefreshAddinAsync();   // shows what is really registered; a failed switch jumps back
    }

    public UiPreferences Prefs { get; }
    public ObservableCollection<AccountItem> Accounts { get; } = [];

    /// <summary>One-time PST imports (U1). Not accounts: no retention, nothing runs by itself.</summary>
    public ObservableCollection<ImportItem> Imports { get; } = [];
    public bool HasImports => Imports.Count > 0;

    // ---- storage targets
    public ObservableCollection<StorageItem> Storages { get; } = [];
    public ObservableCollection<StorageTestLine> TestLines { get; } = [];

    /// <summary>Shown while no enabled required target exists: nothing counts as durable, deleting from sources stays blocked.</summary>
    public static string NoRequiredText => L10n.Get("Settings.NoRequired");

    [ObservableProperty] private bool _noRequiredTarget;
    [ObservableProperty] private string _storageSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTestPanel))] private bool _isTestingStorage;
    [ObservableProperty] private string _testTitle = "";
    [ObservableProperty] private double _testProgress;
    [ObservableProperty] private string _testPhase = "";
    [ObservableProperty] private string? _testAssessment;
    [ObservableProperty] private string? _testSuggestion;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTestPanel))] private bool _testHasResult;
    [ObservableProperty] private bool _testFailed;
    [ObservableProperty] private double _testMegabytes = 256;

    public bool ShowTestPanel => IsTestingStorage || TestHasResult;

    /// <summary>The target the shown result belongs to (for "Use the suggested subfolder").</summary>
    private StorageItem? _testedItem;

    /// <summary>The test found foreign files in the folder: uses the suggested own subfolder as the path of the tested target.</summary>
    public void ApplyTestSuggestion()
    {
        if (_testedItem is null || string.IsNullOrEmpty(TestSuggestion)) return;
        _testedItem.Path = TestSuggestion;
        TestSuggestion = null;
        _ = RefreshStorageStatusAsync();
    }

    private void UpdateStorageSummary()
    {
        var enabled = Storages.Where(s => s.Enabled).ToList();
        NoRequiredTarget = !enabled.Any(s => s.Required);
        Retention.SetCopies(RetentionEditor.SummarizeCopies(Storages));
        StorageSummary = Formatting.StorageText(enabled.Count(s => s.IsOnline), enabled.Count, Storages.Count - enabled.Count);
    }

    // PST import (under "Advanced"): index of Contracts.PstImportMode (0 = Auto, 1 = Outlook, 2 = Reconstruct)
    [ObservableProperty] private int _pstImportIndex;
    public static string PstImportHint => L10n.Get("Settings.PstHint");

    // Schedule: 0 = hourly, 1 = daily, 2 = manual only
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDailyMode), nameof(ScheduleExplanation), nameof(ScheduleIsActive))] private int _scheduleModeIndex;
    [ObservableProperty] private TimeSpan _dailyAt;
    [ObservableProperty] private bool _runAtLogon;
    [ObservableProperty] private bool _runOnIdle;
    [ObservableProperty] private bool _catchUpMissedRuns;
    [ObservableProperty] private double _minHoursBetweenRuns;

    public bool IsDailyMode => ScheduleModeIndex == 1;
    public bool ScheduleIsActive => ScheduleModeIndex != 2;
    public string ScheduleExplanation => ScheduleTexts.Explanation(ScheduleModeIndex);

    // Verification of the archive copies (the agent runs it by itself): weekly sample, monthly everything
    [ObservableProperty] private bool _verificationEnabled = true;
    [ObservableProperty] private double _verifySampleEveryDays = 7;
    [ObservableProperty] private double _verifySampleRecentDays = 7;
    [ObservableProperty] private double _verifySamplePercent = 2;
    [ObservableProperty] private double _verifyFullEveryDays = 30;

    // Retention: several accounts selected at once, one shared setting, exceptions by selecting single accounts
    public RetentionEditor Retention { get; }

    /// <summary>The list selection of the retention card (the view passes it on).</summary>
    public void SetRetentionSelection(IEnumerable<AccountItem> selected) => Retention.SetSelection(selected);

    /// <summary>The account shown in the account list.</summary>
    [ObservableProperty] private AccountItem? _selectedAccount;

    // Maintenance ("Check archive" by hand: thorough by default, the hashes of all mails)
    [ObservableProperty] private bool _deepVerify = true;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _maintenanceText;
    [ObservableProperty] private bool _maintenanceIsError;

    // Auto-save state: "Saved" appears briefly after a save; errors stay inline until the next successful save.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSaving))] private SaveState _saveState;
    [ObservableProperty] private string? _saveText;
    [ObservableProperty] private string? _saveWarning;
    [ObservableProperty] private bool _saveFailed;
    [ObservableProperty] private bool _showSaved;
    public bool IsSaving => SaveState is SaveState.Pending or SaveState.Saving;

    private void Load(AppSettings s)
    {
        var wasLoading = _loading;
        _loading = true;
        Storages.Clear();
        foreach (var t in s.Storages.Count > 0 || s.SharePath.Length == 0 ? s.Storages : s.ActiveStorages()) Storages.Add(new StorageItem(t));
        PstImportIndex = (int)s.PstImport;
        LanguageIndex = LanguageIndexOf(s.Ui?.Language);
        var integration = s.Integration ?? new IntegrationSettings();
        RegisterProtocolOnStart = integration.RegisterProtocolOnStart;
        QuickSearchEnabled = integration.QuickSearchEnabled;
        QuickSearchHotkey = Hotkey.TryParse(integration.QuickSearchHotkey, out var hk, out _) ? hk.ToDisplayString() : integration.QuickSearchHotkey;
        AutostartInTray = integration.AutostartInTray;
        ScheduleModeIndex = !s.Schedule.IsActive ? 2 : (int)s.Schedule.Mode;
        DailyAt = s.Schedule.DailyAt.ToTimeSpan();
        RunAtLogon = s.Schedule.RunAtLogon;
        RunOnIdle = s.Schedule.RunOnIdle;
        CatchUpMissedRuns = s.Schedule.CatchUpMissedRuns;
        MinHoursBetweenRuns = s.Schedule.MinHoursBetweenRuns;
        RefreshCheckStatus(s);
        var v = s.Schedule.Verification;
        VerificationEnabled = v.Enabled;
        VerifySampleEveryDays = v.SampleEveryDays;
        VerifySampleRecentDays = v.SampleRecentDays;
        VerifySamplePercent = v.SamplePercent;
        VerifyFullEveryDays = v.FullEveryDays;
        Accounts.Clear();
        foreach (var a in s.Accounts) { var item = new AccountItem(a); Revalidate(item); Accounts.Add(item); }
        RefreshCounts();
        SelectedAccount = Accounts.FirstOrDefault();
        Imports.Clear();
        foreach (var i in s.Imports) Imports.Add(new ImportItem(i));
        _loading = wasLoading;
    }

    /// <summary>
    /// The line under each account: what the archive holds for it, how much was read from the mailbox, and how many of those are duplicates.
    /// Read from the account's source map (never written); empty while nothing was archived. Call again when a run has finished.
    /// </summary>
    public void RefreshCounts()
    {
        var settings = _settings.Current;
        foreach (var item in Accounts)
            item.CountText = _counts?.Read(settings, item.Id) is { IsEmpty: false } c ? CountTexts.Archive(c.Archived, c.InMailbox, c.Duplicates) : "";
    }

    /// <summary>Marks accounts whose required fields or credential are missing: they stay in the list but are not saved yet.</summary>
    private void Revalidate(AccountItem item)
    {
        var missing = AccountItem.MissingPart(item.ToSettings(), t => _credentials.Read(t) is not null);
        item.IsComplete = missing is null;
        item.IncompleteReason = missing;
    }

    /// <summary>GoBD mode card (W4/P4). It saves itself; <see cref="BuildSettings"/> always takes the GoBD part from the saved settings so that a form save never undoes it.</summary>
    public GobdViewModel Gobd { get; }

    public AppSettings BuildSettings() => _loaded with
    {
        Gobd = _settings.Current.Gobd,
        Storages = Storages.Select(s => s.ToSettings()).ToList(),
        SharePath = "",
        PstImport = Enum.IsDefined(typeof(PstImportMode), PstImportIndex) ? (PstImportMode)PstImportIndex : PstImportMode.Auto,
        Ui = _loaded.Ui with { Language = LanguageSetting(LanguageIndex) },
        Imports = Imports.Select(i => i.ToSettings()).ToList(),
        Schedule = _loaded.Schedule with
        {
            Enabled = ScheduleModeIndex != 2,
            Mode = ScheduleModeIndex switch { 1 => ScheduleMode.Daily, 2 => ScheduleMode.Manual, _ => ScheduleMode.Hourly },
            DailyAt = TimeOnly.FromTimeSpan(DailyAt),
            RunAtLogon = RunAtLogon,
            RunOnIdle = RunOnIdle,
            CatchUpMissedRuns = CatchUpMissedRuns,
            MinHoursBetweenRuns = (int)Math.Max(0, double.IsNaN(MinHoursBetweenRuns) ? 20 : MinHoursBetweenRuns),
            Verification = new VerificationSettings
            {
                Enabled = VerificationEnabled,
                SampleEveryDays = Days(VerifySampleEveryDays, 7),
                SampleRecentDays = Days(VerifySampleRecentDays, 7),
                SamplePercent = (int)Math.Clamp(double.IsNaN(VerifySamplePercent) ? 2 : VerifySamplePercent, 0, 100),
                FullEveryDays = Days(VerifyFullEveryDays, 30),
            },
        },
        // An account is saved only when its required fields and credential are complete; until then it stays in the list, marked.
        Accounts = Accounts.Where(a => a.IsComplete).Select(a => a.ToSettings()).ToList(),
        Integration = new IntegrationSettings
        {
            RegisterProtocolOnStart = RegisterProtocolOnStart,
            QuickSearchEnabled = QuickSearchEnabled,
            QuickSearchHotkey = Hotkey.Normalize(QuickSearchHotkey),
            AutostartInTray = AutostartInTray,
        },
    };

    private static int Days(double value, int fallback) => (int)Math.Max(1, double.IsNaN(value) ? fallback : value);

    /// <summary>What prevents saving right now, or null: an invalid hotkey or storage target. Shown inline next to the heading.</summary>
    public string? FirstProblem()
    {
        if (HotkeyInputError is { } hotkeyError) return hotkeyError;
        var storages = Storages.Select(s => s.ToSettings()).ToList();
        return StorageValidation.ValidateSet(storages).FirstOrDefault();
    }

    /// <summary>
    /// Saves the settings (the agent reads settings.json): checked first, written atomically by the service. False if something in the
    /// form prevents it; then the problem is shown inline and nothing is written. Called by the auto-save after the delay.
    /// </summary>
    public async Task<bool> SaveNowAsync()
    {
        if (FirstProblem() is { } problem)
        {
            SaveFailed = true; SaveState = SaveState.Failed; ShowSaved = false;
            SaveText = L10n.Format("Settings.NotSaved", problem);
            return false;
        }
        SaveState = SaveState.Saving;
        try
        {
            var settings = BuildSettings();
            _loaded = settings;
            _lastSaved = settings;
            await _settings.SaveAsync(settings, CancellationToken.None);
            SaveFailed = false; SaveState = SaveState.Saved;
            SaveText = L10n.Get("Settings.Saved");
            SaveWarning = _settings.LastWarning is { Length: > 0 } w ? w : null;
            ShowSavedBriefly();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SaveFailed = true; SaveState = SaveState.Failed; ShowSaved = false;
            SaveText = L10n.Format("Settings.NotSaved", ex.Message);
            return false;
        }
    }

    private void ShowSavedBriefly()
    {
        ShowSaved = true;
        _savedTimer?.Dispose();
        _savedTimer = new System.Threading.Timer(_ => _ui.Post(() => { if (SaveState == SaveState.Saved) ShowSaved = false; }), null, 3000, Timeout.Infinite);
    }

    // ---- storage targets ----

    /// <summary>Credential Manager target for the logon of a storage target; only this name goes into settings.json.</summary>
    public static string StorageCredentialTarget(string id) => "Mailgrove/storage/" + id;

    private string UniqueStorageId(string name)
    {
        var baseId = Slug(name);
        var id = baseId;
        for (var i = 2; Storages.Any(a => a.Id == id); i++) id = $"{baseId}-{i}";
        return id;
    }

    /// <summary>
    /// Adds a storage target. With <paramref name="user"/>/<paramref name="password"/> (SMB only) the logon is stored in the
    /// Windows Credential Manager and the target refers to it by name; without them the Windows logon of the user is used.
    /// </summary>
    public StorageItem AddStorage(string displayName, StorageKind kind, string path, bool required, string? user = null, string? password = null)
    {
        var name = displayName.Trim().Length > 0 ? displayName.Trim() : DefaultStorageName(kind, path);
        var id = UniqueStorageId(name);
        string? credential = null;
        if (kind == StorageKind.SmbShare && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(password))
        {
            credential = StorageCredentialTarget(id);
            _credentials.Write(credential, user.Trim(), password);
        }
        var item = new StorageItem(new StorageTarget
        {
            Id = id, DisplayName = name, Kind = kind, Path = path.Trim(), CredentialTarget = credential, Required = required,
        });
        Storages.Add(item);
        _ = RefreshStorageStatusAsync();
        return item;
    }

    /// <summary>Credential Manager target of an IMAP storage target: user and password of the server (never in settings.json).</summary>
    public static string ImapStorageCredentialTarget(string id) => "Mailgrove/storage-" + id;

    private StorageTarget BuildImapTarget(string id, string displayName, ImapAccountForm form, bool required, bool enabled = true)
    {
        var name = displayName.Trim().Length > 0 ? displayName.Trim() : form.Host.Trim();
        return StorageTarget.CreateImap(id, name, form.Host, ImapStorageCredentialTarget(id), form.User, form.PortNumber,
            form.Security != ImapSecurity.None, form.BaseFolder, required) with { Enabled = enabled };
    }

    /// <summary>
    /// The IMAP target as the add dialog describes it, for the test before it is added. User and password are stored in the Credential Manager
    /// under the name the target will use (so the test can log in); <see cref="DiscardCandidate"/> removes them if the dialog is cancelled.
    /// </summary>
    public StorageTarget CreateImapCandidate(ImapAccountForm form, string displayName, bool required)
    {
        var id = UniqueStorageId(displayName.Trim().Length > 0 ? displayName : form.Host);
        if (form.User.Trim().Length > 0 && form.Password.Length > 0) _credentials.Write(ImapStorageCredentialTarget(id), form.User.Trim(), form.Password);
        return BuildImapTarget(id, displayName, form, required);
    }

    /// <summary>Adds an IMAP server as a storage target (created with <see cref="StorageTarget.CreateImap"/>; the password goes to the credential store).</summary>
    public StorageItem AddImapStorage(ImapAccountForm form, string displayName, bool required)
    {
        var target = CreateImapCandidate(form, displayName, required);
        var item = new StorageItem(target);
        Storages.Add(item);
        _ = RefreshStorageStatusAsync();
        return item;
    }

    public async Task<StorageItem> AddImapStorageAndSyncAsync(ImapAccountForm form, string displayName, bool required)
    {
        var item = AddImapStorage(form, displayName, required);
        await SaveNowAsync();
        _ = SyncStorageAsync(item);
        return item;
    }

    /// <summary>Form for editing an IMAP target (user from the credential store; the password stays empty = unchanged).</summary>
    public ImapAccountForm EditFormFor(StorageItem item)
    {
        var t = item.ToSettings();
        var user = t.ImapUser is { Length: > 0 } u ? u : string.IsNullOrEmpty(t.CredentialTarget) ? null : _credentials.Read(t.CredentialTarget)?.User;
        return new ImapAccountForm
        {
            DisplayName = t.DisplayName, Host = t.ImapHost ?? "", User = user ?? "", BaseFolder = t.ImapBaseFolder,
            Security = !t.ImapSsl ? ImapSecurity.None : t.ImapPort == 993 ? ImapSecurity.SslTls : ImapSecurity.StartTls,
            Port = t.ImapPort,
        };
    }

    /// <summary>Saves an edited IMAP target: all server fields, a new password replaces the stored one. Nothing else of the target is lost.</summary>
    public void UpdateImapStorage(StorageItem item, ImapAccountForm form, string displayName, bool required, bool enabled)
    {
        var old = item.ToSettings();
        var target = old.CredentialTarget is { Length: > 0 } t ? t : ImapStorageCredentialTarget(item.Id);
        if (form.User.Trim().Length > 0 && form.Password.Length > 0) _credentials.Write(target, form.User.Trim(), form.Password);
        else if (form.User.Trim().Length > 0 && _credentials.Read(target) is { } stored && stored.User != form.User.Trim()) _credentials.Write(target, form.User.Trim(), stored.Secret);
        var name = displayName.Trim().Length > 0 ? displayName.Trim() : form.Host.Trim();
        item.ReplaceSource(StorageTarget.CreateImap(item.Id, name, form.Host, target, form.User, form.PortNumber, form.Security != ImapSecurity.None, form.BaseFolder, required) with { Enabled = enabled });
        UpdateStorageSummary();
        _ = RefreshStorageStatusAsync();
    }

    /// <summary>Changes a target. A new password replaces the stored logon, a cleared "use credentials" removes it.</summary>
    public void UpdateStorage(StorageItem item, string displayName, StorageKind kind, string path, bool required, bool enabled,
        bool useCredentials, string? user = null, string? password = null)
    {
        item.DisplayName = displayName.Trim().Length > 0 ? displayName.Trim() : DefaultStorageName(kind, path);
        item.Kind = kind;
        item.Path = path.Trim();
        item.Required = required;
        item.Enabled = enabled;
        if (kind != StorageKind.SmbShare || !useCredentials)
        {
            if (!string.IsNullOrEmpty(item.CredentialTarget)) _credentials.Delete(item.CredentialTarget);
            item.CredentialTarget = null;
        }
        else if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(password))
        {
            var target = item.CredentialTarget ?? StorageCredentialTarget(item.Id);
            _credentials.Write(target, user.Trim(), password);
            item.CredentialTarget = target;
        }
        UpdateStorageSummary();
        _ = RefreshStorageStatusAsync();
    }

    /// <summary>The stored user name of a target (never the password), for the edit dialog.</summary>
    public string? StoredUser(StorageItem item) =>
        string.IsNullOrEmpty(item.CredentialTarget) ? null : _credentials.Read(item.CredentialTarget)?.User;

    /// <summary>Removes only the configuration (and the stored logon); the archive data on the target is never touched.</summary>
    public void RemoveStorage(StorageItem item)
    {
        if (!string.IsNullOrEmpty(item.CredentialTarget)) _credentials.Delete(item.CredentialTarget);
        Storages.Remove(item);
        UpdateStorageSummary();
    }

    /// <summary>What the add/edit dialog stores for a typed or picked path: kind, path and an optional note.</summary>
    public sealed record StoragePathChoice(StorageKind Kind, string Path, string? Note);

    /// <summary>
    /// A path on a connected drive ("Z:\Folder", typed or picked, as local folder or as share) is a share: it is stored as "\\server\share\Folder",
    /// because the agent runs without the drive mapping. Everything else stays as it is.
    /// </summary>
    public StoragePathChoice NormalizeStoragePath(StorageKind kind, string? path)
    {
        var typed = path?.Trim() ?? "";
        if (kind == StorageKind.Imap) return new(kind, typed, null);
        var r = Mailgrove.App.Helpers.UncPath.Resolve(typed, _names);
        return r.WasMappedDrive
            ? new(StorageKind.SmbShare, r.Path, L10n.Format("Onb.DriveMapped", r.FromDrive!, r.Path))
            : new(kind, typed, null);
    }

    /// <summary>Checks the add/edit dialog input; returns a message for the first problem, otherwise null.</summary>
    public static string? ValidateStorage(StorageKind kind, string? path, bool useCredentials, string? user, string? password, bool hasStoredLogon)
    {
        var p = path?.Trim() ?? "";
        if (p.Length == 0) return L10n.Get("Settings.EnterPath");
        if (kind == StorageKind.SmbShare)
        {
            if (Mailgrove.Composition.StorageConnections.ShareRoot(p) is null)
                return L10n.Get("Settings.ShareFormat");
        }
        else
        {
            if (p.StartsWith(@"\\", StringComparison.Ordinal))
                return L10n.Get("Settings.UseSmbKind");
            if (!System.IO.Path.IsPathRooted(p) || !System.IO.Path.IsPathFullyQualified(p))
                return L10n.Get("Settings.FullPath");
        }
        if (useCredentials)
        {
            if (string.IsNullOrWhiteSpace(user)) return L10n.Get("Settings.NeedUser");
            if (string.IsNullOrEmpty(password) && !hasStoredLogon) return L10n.Get("Settings.NeedPassword");
        }
        return null;
    }

    private static string DefaultStorageName(StorageKind kind, string path)
    {
        var last = System.IO.Path.GetFileName(path.Trim().TrimEnd('\\', '/'));
        return kind == StorageKind.SmbShare ? L10n.Format("Settings.DefaultNameNetwork", last.Length > 0 ? last : L10n.Get("Settings.DefaultShare")) : L10n.Format("Settings.DefaultNameLocal", last.Length > 0 ? last : L10n.Get("Settings.DefaultFolder"));
    }

    [RelayCommand]
    public async Task RefreshStorageStatusAsync()
    {
        try
        {
            var statuses = await _storage.GetStatusAsync(BuildSettings(), CancellationToken.None);
            foreach (var st in statuses)
                Storages.FirstOrDefault(i => i.Id == st.Target.Id)?.Apply(st);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var i in Storages) { i.Reachable = null; i.StatusText = L10n.Format("Settings.StatusNotAvailable", ex.Message); }
        }
        UpdateStorageSummary();
        await RefreshCopyInfoAsync();
    }

    // ---- copy state, "Sync now", analysis of a new target (S2) ----

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SyncInfoText), nameof(SyncErrorText))] private string? _syncMessage;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SyncInfoText), nameof(SyncErrorText))] private bool _syncMessageIsError;

    /// <summary>Result of the last sync as information (done, cancelled), or null.</summary>
    public string? SyncInfoText => SyncMessageIsError ? null : SyncMessage;
    /// <summary>Result of the last sync as an error, or null.</summary>
    public string? SyncErrorText => SyncMessageIsError ? SyncMessage : null;

    /// <summary>A sync runs (started from this page, an earlier visit or another place).</summary>
    public bool IsSyncRunning => _sync?.IsRunning == true;
    public bool SyncAvailable => _sync is not null;

    /// <summary>Id of the target a sync was just started for (until its first progress arrives).</summary>
    private string? _startingId;

    /// <summary>Reads the quick copy state of every enabled target (journal and pack list; no deep check, no polling).</summary>
    public async Task RefreshCopyInfoAsync()
    {
        IReadOnlyList<StorageCopyInfo> infos;
        try { infos = await _storage.GetCopyInfoAsync(BuildSettings(), CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var i in Storages) { i.ApplyCopyInfo(null); i.CopyLine = L10n.Format("Storage.CopyUnavailable", ex.Message); }
            return;
        }
        foreach (var item in Storages) item.ApplyCopyInfo(infos.FirstOrDefault(i => i.State.Target.Id == item.Id));
        ApplySync();
    }

    private void ApplySync()
    {
        var running = _sync?.IsRunning == true;
        var progress = running && _sync!.Progress is { IsRunning: true } p ? p : null;
        foreach (var item in Storages)
        {
            var mine = progress is not null && progress.TargetId == item.Id;
            item.SyncBlocked = running;
            item.ApplySync(mine ? progress : null, starting: !mine && _startingId == item.Id && running);
        }
        OnPropertyChanged(nameof(IsSyncRunning));
    }

    /// <summary>"Sync now": copies what this target lacks, in the agent; follows the progress; reads the copy state again at the end.</summary>
    public async Task SyncStorageAsync(StorageItem item)
    {
        if (_sync is null || _sync.IsRunning) return;
        SyncMessage = null; SyncMessageIsError = false;
        _startingId = item.Id;
        SyncRunResult result;
        try { result = await _sync.RunAsync(item.Id, CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new SyncRunResult(-1, ex.Message);
        }
        finally { _startingId = null; }

        (SyncMessage, SyncMessageIsError) = result.ExitCode switch
        {
            0 => (L10n.Format("Sync.Done", item.DisplayName), false),
            130 => (L10n.Format(item.Kind == StorageKind.Imap ? "Sync.CancelledMails" : "Sync.CancelledFiles"), false),
            3 => (result.Message is { Length: > 0 } m ? m : Loc.Get("Run.AlreadyRunningAny"), true),
            4 => (L10n.Format("Sync.Unreachable", item.DisplayName) + (result.Message is { Length: > 0 } n ? " " + n : ""), true),
            _ => (L10n.Get("Sync.Errors") + (result.Message is { Length: > 0 } e ? ": " + e : "."), true),
        };
        ApplySync();
        await RefreshStorageStatusAsync();   // copy state and "last sync" after the run
    }

    [RelayCommand]
    private void CancelSync() => _sync?.Cancel();

    /// <summary>Adds the target, saves the settings (the agent reads them) and starts the copy at once ("Add and copy now").</summary>
    public async Task<StorageItem> AddStorageAndSyncAsync(string displayName, StorageKind kind, string path, bool required, string? user = null, string? password = null)
    {
        var item = AddStorage(displayName, kind, path, required, user, password);
        await SaveNowAsync();
        _ = SyncStorageAsync(item);
        return item;
    }

    /// <summary>Probe size of the test in the add dialog: small, the time estimate comes from its rate.</summary>
    public const int AnalysisProbeMegabytes = 32;

    public sealed record CandidateAnalysis(StorageTestReport Test, StorageAnalysis? Analysis)
    {
        public bool TestOk => Test.Ok;
    }

    /// <summary>
    /// "Check connection" of the add dialog: a short test (probe file written, read back, deleted), and, if it passed, the analysis
    /// of what adding this target means. Nothing is added or created.
    /// </summary>
    public async Task<CandidateAnalysis> AnalyzeCandidateAsync(StorageTarget candidate, IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        var report = await _storage.TestAsync(candidate, AnalysisProbeMegabytes, progress, ct);
        if (!report.Ok) return new CandidateAnalysis(report, null);
        var analysis = await _storage.AnalyzeAsync(candidate, BuildSettings(), report, ct);
        return new CandidateAnalysis(report, analysis);
    }

    /// <summary>
    /// The target as the add dialog describes it, for the test before it is added. A typed logon is stored in the Credential Manager
    /// under the name the target will use (so the test can connect); <see cref="DiscardCandidate"/> removes it again if the dialog is cancelled.
    /// </summary>
    public StorageTarget CreateCandidate(string displayName, StorageKind kind, string path, bool required, string? user, string? password)
    {
        var name = displayName.Trim().Length > 0 ? displayName.Trim() : DefaultStorageName(kind, path);
        var id = UniqueStorageId(name);
        string? credential = null;
        if (kind == StorageKind.SmbShare && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(password))
        {
            credential = StorageCredentialTarget(id);
            _credentials.Write(credential, user.Trim(), password);
        }
        return new StorageTarget { Id = id, DisplayName = name, Kind = kind, Path = path.Trim(), CredentialTarget = credential, Required = required };
    }

    public void DiscardCandidate(StorageTarget candidate)
    {
        if (!string.IsNullOrEmpty(candidate.CredentialTarget) && Storages.All(s => s.CredentialTarget != candidate.CredentialTarget))
            _credentials.Delete(candidate.CredentialTarget);
    }

    /// <summary>"Test storage location": runs the measurement for one target, shows the list with ✓/!/✗ and the values.</summary>
    public async Task TestStorageAsync(StorageItem item)
    {
        if (IsTestingStorage) return;
        _testCts = new CancellationTokenSource();
        IsTestingStorage = true; TestHasResult = false; TestFailed = false; TestAssessment = null; TestSuggestion = null;
        TestProgress = 0; TestPhase = L10n.Get("Settings.Preparing"); TestLines.Clear();
        TestTitle = $"Test: {item.DisplayName}";
        _testedItem = item;
        var progress = new Progress<StorageTestProgress>(p => { TestProgress = p.Fraction * 100; TestPhase = $"{p.Phase} {p.Fraction * 100:0} %"; });
        try
        {
            var mb = (int)Math.Clamp(double.IsNaN(TestMegabytes) ? 256 : TestMegabytes, 1, 100_000);
            var report = await _storage.TestAsync(item.ToSettings(), mb, progress, _testCts.Token);
            foreach (var s in report.Steps) TestLines.Add(StorageTestLine.From(s));
            TestAssessment = report.Assessment;
            TestSuggestion = report.SuggestedPath;
            TestFailed = !report.Ok;
            TestHasResult = true;
        }
        catch (OperationCanceledException)
        {
            TestLines.Add(new StorageTestLine("!", StorageTestLevel.Warning, Loc.Get("Test.Cancelled"), Loc.Get("Test.CancelledFiles")));
            TestHasResult = true;
        }
        catch (Exception ex)
        {
            TestLines.Add(new StorageTestLine("✗", StorageTestLevel.Failed, Loc.Get("Test.Generic"), ex.Message));
            TestFailed = true; TestHasResult = true;
        }
        finally
        {
            IsTestingStorage = false;
            _testCts?.Dispose();
            _testCts = null;
        }
    }

    [RelayCommand]
    private void CancelStorageTest() => _testCts?.Cancel();

    // ---- accounts ----

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "account" : s;
    }

    private string UniqueId(string name)
    {
        var baseId = Slug(name);
        var id = baseId;
        for (var i = 2; Accounts.Any(a => a.Id == id); i++) id = $"{baseId}-{i}";
        return id;
    }

    /// <summary>
    /// Adds an IMAP account typed in by hand (all fields: name, server, port, encryption, user, password). The password goes into the
    /// credential store, only its target name into settings. Without a password (or server) the account stays in the list as
    /// "incomplete" and is not written to settings.json until it is complete.
    /// </summary>
    public AccountItem AddImapAccount(ImapAccountForm form)
    {
        var id = UniqueId(form.DisplayName.Trim().Length > 0 ? form.DisplayName : form.Host.Length > 0 ? form.Host : form.User);
        var target = "Mailgrove/" + id;
        if (form.User.Trim().Length > 0 && form.Password.Length > 0) _credentials.Write(target, form.User.Trim(), form.Password);
        var item = new AccountItem(form.ToAccount(id, target));
        Revalidate(item);
        Accounts.Add(item); SelectedAccount = item;
        return item;
    }

    /// <summary>Short form for tests and callers that have all values: SSL = SSL/TLS on 993 or STARTTLS on other ports.</summary>
    public AccountItem AddImapAccount(string displayName, string host, int port, bool ssl, string user, string password) =>
        AddImapAccount(new ImapAccountForm
        {
            DisplayName = displayName, Host = host, Port = port, User = user, Password = password,
            Security = !ssl ? ImapSecurity.None : port == 993 ? ImapSecurity.SslTls : ImapSecurity.StartTls,
        });

    /// <summary>Form for editing an IMAP account (server data, user from the credential store; the password stays empty = unchanged).</summary>
    public ImapAccountForm EditFormFor(AccountItem item)
    {
        var s = item.ToSettings();
        var user = string.IsNullOrEmpty(s.CredentialTarget) ? null : _credentials.Read(s.CredentialTarget)?.User;
        return ImapAccountForm.FromAccount(s, user);
    }

    /// <summary>Saves the edited IMAP data. A new password replaces the stored one; the account becomes complete when everything is there.</summary>
    public void UpdateImapAccount(AccountItem item, ImapAccountForm form)
    {
        var target = item.ToSettings().CredentialTarget is { Length: > 0 } t ? t : "Mailgrove/" + item.Id;
        if (form.User.Trim().Length > 0 && form.Password.Length > 0) _credentials.Write(target, form.User.Trim(), form.Password);
        else if (form.User.Trim().Length > 0 && _credentials.Read(target) is { } old && old.User != form.User.Trim()) _credentials.Write(target, form.User.Trim(), old.Secret);
        var edited = form.ToAccount(item.Id, target) with { AccountGroupId = item.AccountGroupId };
        item.ReplaceSource(edited);
        Revalidate(item);
        RequestSave();
    }

    /// <summary>"Check connection" of the IMAP dialog: connects, logs in, names the problem.</summary>
    public Task CheckImapAsync(ImapAccountForm form, CancellationToken ct = default) => form.CheckAsync(_imapTester, ct);

    public AccountItem AddOutlookStore(OutlookStoreInfo store)
    {
        var item = new AccountItem(new AccountSettings
        {
            Id = UniqueId(store.DisplayName), DisplayName = "Outlook: " + store.DisplayName, Kind = SourceKind.OutlookStore,
            OutlookStoreDisplayName = store.DisplayName, OutlookStoreFilePath = string.IsNullOrEmpty(store.FilePath) ? null : store.FilePath,
            OutlookStoreId = store.StoreId, EmailAddress = store.Account,
        });
        Revalidate(item);
        Accounts.Add(item); SelectedAccount = item;
        return item;
    }

    /// <summary>"Archive PST file (ongoing)": the file is archived with every run like any other account; retention and deleting work for it too.</summary>
    public AccountItem AddPstFile(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var item = new AccountItem(new AccountSettings
        {
            Id = UniqueId("pst-" + name), DisplayName = "PST " + name, Kind = SourceKind.PstFile, PstFilePath = path,
        });
        Revalidate(item);
        Accounts.Add(item); SelectedAccount = item;
        return item;
    }

    /// <summary>
    /// "Remove import entry": only the entry goes. The archived emails stay (the archive is append-only) and the PST file is never changed;
    /// the confirmation says exactly that (<see cref="RemoveImportText"/>).
    /// </summary>
    public void RemoveImport(ImportItem item)
    {
        Imports.Remove(item);
        OnPropertyChanged(nameof(HasImports));
    }

    public static string RemoveImportText(ImportItem item) => Loc.Format("Cfg.RemoveImportReason", item.DisplayName);

    /// <summary>
    /// The IMAP accounts of the Outlook profile for "Take over from Outlook" (server, port, encryption, user and address are known; the password is not).
    /// Empty without Outlook or without discovery.
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredAccount>> DiscoverImapAccountsAsync(CancellationToken ct = default)
    {
        if (_discovery is null) return [];
        try
        {
            var all = await Task.Run(() => _discovery.DiscoverAsync(ct), ct);
            return all.Where(d => d.Imap is not null && d.Type == OutlookAccountType.Imap).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    /// <summary>The prefilled IMAP form for a discovered account (everything except the password, all editable).</summary>
    public static ImapAccountForm FormFromDiscovered(DiscoveredAccount d) => ImapAccountForm.FromDiscovered(d);

    /// <summary>"Add this account directly via IMAP" for a mailbox in Outlook that is an IMAP OST: the discovered account with the same address, or null.</summary>
    public async Task<ImapAccountForm?> ImapFormForOstAsync(AccountItem item, CancellationToken ct = default)
    {
        var address = AddressGroups.Normalize(item.EmailAddress);
        var storeId = item.ToSettings().OutlookStoreId;
        var match = (await DiscoverImapAccountsAsync(ct)).FirstOrDefault(d =>
            (storeId is not null && d.Store?.StoreId == storeId) || (address is not null && AddressGroups.Normalize(d.EmailAddress) == address));
        return match is null ? null : ImapAccountForm.FromDiscovered(match);
    }

    public Task<IReadOnlyList<OutlookStoreInfo>> ListOutlookStoresAsync() => _stores.ListStoresAsync(CancellationToken.None);

    public void RemoveAccount(AccountItem item)
    {
        var target = _loaded.Accounts.FirstOrDefault(a => a.Id == item.Id)?.CredentialTarget;
        Accounts.Remove(item);
        if (target is not null && _loaded.Accounts.Any(a => a.Id == item.Id)) _credentials.Delete(target);
        if (ReferenceEquals(SelectedAccount, item)) SelectedAccount = Accounts.FirstOrDefault();
    }

    public Task<long> EstimateDeletionAsync(AccountItem a) =>
        _maintenance.EstimateDeletionAsync(a.Id, (int)Math.Max(0, a.DeleteOlderThanDays), CancellationToken.None);

    // ---- maintenance ----

    /// <summary>Last archive check, its result and the next due date (the agent runs the checks; W4 P3).</summary>
    [ObservableProperty] private string _checkStatusText = "";
    [ObservableProperty] private bool _checkStatusIsError;
    /// <summary>No storage location has a check result yet: the status box is informational, not green.</summary>
    [ObservableProperty] private bool _checkStatusNoResult;

    private void RefreshCheckStatus(AppSettings s) => (CheckStatusText, CheckStatusIsError, CheckStatusNoResult) = ReadCheckStatus(s);

    private static (string Text, bool IsError, bool NoResult) ReadCheckStatus(AppSettings s)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            return (string.Join("\n", Mailgrove.Engine.VerificationStatus.Lines(s, now)),
                Mailgrove.Engine.VerificationStatus.AnyFailed(s, now), Mailgrove.Engine.VerificationStatus.NoResultYet(s, now));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ("", false, false); }
    }

    [RelayCommand]
    private async Task RebuildIndexAsync()
    {
        IsBusy = true; MaintenanceIsError = false; MaintenanceText = L10n.Get("Maint.Rebuilding");
        try
        {
            await _maintenance.RebuildIndexAsync(new Progress<string>(t => MaintenanceText = t), CancellationToken.None);
            MaintenanceText = L10n.Get("Maint.Rebuilt");
        }
        catch (Exception ex) { MaintenanceIsError = true; MaintenanceText = L10n.Format("Maint.RebuildFailed", ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task VerifyArchiveAsync()
    {
        var deep = DeepVerify;
        IsBusy = true; MaintenanceIsError = false; MaintenanceText = deep ? L10n.Get("Maint.VerifyingDeep") : L10n.Get("Maint.Verifying");
        try
        {
            // Per copy and the number of different mails; the sum over the copies would look like duplicates.
            if (await _maintenance.VerifyPerTargetAsync(deep, CancellationToken.None) is { } checkedReport)
            {
                // The GoBD chain check counts like a hash mismatch; a manual check is recorded so that a failed one can be cleared by checking again.
                // In the background: the file with the check results may be locked, and recording waits for it. What is shown is set here again.
                var settings = _settings.Current;
                var (perTarget, status) = await Task.Run(async () =>
                {
                    var report = await Mailgrove.Engine.VerificationTools.WithExtraChecksAsync(settings, checkedReport, CancellationToken.None);
                    Mailgrove.Engine.VerificationTools.RecordManual(settings, report, deep, DateTimeOffset.UtcNow);
                    return (report, ReadCheckStatus(settings));
                });
                (CheckStatusText, CheckStatusIsError, CheckStatusNoResult) = status;
                MaintenanceIsError = !perTarget.Ok;
                MaintenanceText = perTarget.Ok
                    ? L10n.Format("Maint.VerifyOk", StorageTexts.VerifyLine(perTarget))
                    : L10n.Format("Maint.VerifyProblems", StorageTexts.VerifyLine(perTarget)) + " " + string.Join(" | ", perTarget.Targets.SelectMany(t => t.Problems.Select(p => $"[{t.Target.DisplayName}] {p}")).Take(3));
                return;
            }
            var r = await _maintenance.VerifyArchiveAsync(deep, CancellationToken.None);
            MaintenanceIsError = !r.Ok;
            MaintenanceText = r.Ok
                ? L10n.Format("Maint.VerifyOk", StorageTexts.Plural(r.PacksChecked, "Unit.File") + ", " + StorageTexts.Plural(r.MessagesChecked, "Unit.Mail"))
                : L10n.Plural("Maint.ProblemsFound", r.Problems.Count) + " " + string.Join(" | ", r.Problems.Take(3));
        }
        catch (Exception ex) { MaintenanceIsError = true; MaintenanceText = L10n.Format("Maint.VerifyFailed", ex.Message); }
        finally { IsBusy = false; }
    }
}
