using Mailgrove.Localization;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public enum OnboardingStep { Storage = 0, Accounts = 1, Schedule = 2, Start = 3, Done = 4 }

public enum OnboardingOrigin { Outlook, ManualImap, PstLive, PstOnce }

/// <summary>One line of the summary ("Schedule" / "Hourly, while the PC is on …").</summary>
public sealed record SummaryLine(string Label, string Value);

/// <summary>How the assistant was closed: skipped, or finished (and whether the first run was started).</summary>
/// <param name="ImportPaths">PST files the user chose for a one-time import: no account is made for them; the import dialog opens for each once the setup is saved.</param>
public sealed record OnboardingResult(bool Skipped, bool FirstRunStarted, IReadOnlyList<string>? ImportPaths = null);

/// <summary>One account in the "Accounts" step: a proposal from Outlook, an IMAP account typed in by hand, or a PST file.</summary>
public sealed partial class OnboardingAccount : ObservableObject
{
    public OnboardingAccount(OnboardingOrigin origin, AccountItem item, string title, string subtitle, ImapAccountForm? form = null,
        DiscoveredAccount? discovered = null, AccountSettings? ostFallback = null)
    {
        Origin = origin; Item = item; Title = title; Subtitle = subtitle; Form = form; Discovered = discovered; OstFallback = ostFallback;
        _isSelected = true;
        // Server and user known (the usual Outlook case): only the password is missing, and it is asked on the card itself.
        // More than the password missing, or typed in by hand: the details open by themselves and hold the password too.
        HasInlinePassword = origin != OnboardingOrigin.ManualImap && form is not null && form.Validate(passwordRequired: false) is null;
        _isExpanded = origin == OnboardingOrigin.ManualImap || (form is not null && !HasInlinePassword);
        // Editing a field changes whether the card is ready (the password is the usual missing piece).
        if (form is not null) form.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ShowNotReady));
    }

    public OnboardingOrigin Origin { get; }
    /// <summary>Editable copy used by the retention settings and for the final account.</summary>
    public AccountItem Item { get; }
    public string Title { get; }
    public string Subtitle { get; }
    /// <summary>IMAP accounts: all fields (prefilled from Outlook, always editable; the password is the only thing Outlook does not give).</summary>
    public ImapAccountForm? Form { get; }
    public DiscoveredAccount? Discovered { get; }
    /// <summary>"More options": the account's OST in Outlook, only as a fallback (e.g. without the IMAP password).</summary>
    public AccountSettings? OstFallback { get; }
    public bool HasFallback => OstFallback is not null;
    public bool IsImap => Form is not null;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    /// <summary>The user set this account's retention by hand ("Customize"); the common setting no longer overwrites it.</summary>
    public bool Customized { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsesImap), nameof(ShowForm), nameof(ShowNotReady), nameof(NotReadyReason), nameof(ShowPasswordInline))] private bool _useFallback;
    /// <summary>Decided once when the card is made: only the password was missing, so the card has its own password field.</summary>
    public bool HasInlinePassword { get; }
    /// <summary>The password field sits directly on the card (the "Server and sign-in" details stay collapsed and hold no second one).</summary>
    public bool ShowPasswordInline => HasInlinePassword && UsesImap;
    /// <summary>The details form shows its own password field (only when the card has none).</summary>
    public bool FormShowsPassword => !HasInlinePassword;
    /// <summary>"Password for alex.meyer@…"</summary>
    public string PasswordLabel => L10n.Format("Onb.PasswordFor", Title);
    public bool UsesImap => IsImap && !UseFallback;
    /// <summary>The IMAP details (server, port, encryption, user, password) are shown.</summary>
    public bool ShowForm => IsImap && !UseFallback;
    public bool IsManualOrPst => Origin is OnboardingOrigin.ManualImap or OnboardingOrigin.PstLive or OnboardingOrigin.PstOnce;
    /// <summary>The amber line under the title; not when the inline password field already asks for the only missing part.</summary>
    public bool ShowNotReady => IsSelected && NotReadyReason is not null && !ShowPasswordInline;
    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(ShowNotReady));

    /// <summary>Why this account is not ready yet, or null. A selected account that is not ready blocks "Next".</summary>
    public string? NotReadyReason => UseFallback || Form is null ? null : Form.Validate() is { } p ? p : null;
}

/// <summary>
/// The first-start setup: storage locations → accounts (with retention) → schedule → start → done. All logic is here (no UI types);
/// the page only shows it. Nothing is written before "Done": then settings, credentials and (optionally) the first run follow.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    public const int StepCount = 5;
    /// <summary>Small probe for the automatic connection test of a network share.</summary>
    public const int ConnectionTestMegabytes = 4;

    private readonly ISettingsService _settings;
    private readonly IStorageService _storage;
    private readonly ICredentialStore _credentials;
    private readonly IOutlookAccountDiscovery _discovery;
    private readonly IRunService _run;
    private readonly IImapConnectionTester _imapTester;
    private readonly IUniversalNames? _names;
    private readonly IOutlookPresence _presence;
    private readonly UiContext _ui = new();
    private CancellationTokenSource? _testCts;

    public OnboardingViewModel(ISettingsService settings, IStorageService storage, ICredentialStore credentials,
        IOutlookAccountDiscovery discovery, IRunService run, IImapConnectionTester imapTester, IUniversalNames? names = null,
        IOutlookPresence? presence = null, RestoreViewModel? restore = null)
    {
        _settings = settings; _storage = storage; _credentials = credentials; _discovery = discovery; _run = run;
        _imapTester = imapTester; _names = names; _presence = presence ?? AssumeClassicOutlook.Instance;
        Restore = restore ?? new RestoreViewModel(settings, credentials, names);
        Restore.Finished += (_, _) => Closed?.Invoke(this, new OnboardingResult(false, false));
        Accounts.CollectionChanged += (_, _) => RefreshAccounts();
        Reset();
    }

    /// <summary>"Restore an existing archive" (RC1): the other first choice next to "Set up a new archive".</summary>
    public RestoreViewModel Restore { get; }

    /// <summary>The first choice of the assistant: false = set up a new archive, true = restore an existing one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartChoiceIndex), nameof(IsNewMode), nameof(ShowStorageCards), nameof(ShowRestorePanel), nameof(ShowStepProgress),
        nameof(Title), nameof(Subtitle), nameof(CanGoNext), nameof(NextHint))]
    private bool _isRestoreMode;

    public bool IsNewMode => !IsRestoreMode;
    public bool ShowStorageCards => IsStorageStep && !IsRestoreMode;
    public bool ShowRestorePanel => IsStorageStep && IsRestoreMode;
    public bool ShowStepProgress => !IsRestoreMode;

    /// <summary>For the two radio buttons at the top of step 1: 0 = new archive, 1 = restore.</summary>
    public int StartChoiceIndex
    {
        get => IsRestoreMode ? 1 : 0;
        set { if (value is 0 or 1) IsRestoreMode = value == 1; }
    }

    /// <summary>Opens the assistant directly in restore mode (Settings › Advanced).</summary>
    public void StartRestore()
    {
        Reset();
        IsRestoreMode = true;
    }

    /// <summary>Shown at the first start and whenever there is no account (and the user did not skip it before).</summary>
    public static bool ShouldShow(AppSettings s) => !s.OnboardingSkipped && s.Accounts.Count == 0;

    public event EventHandler<OnboardingResult>? Closed;

    // ---------------------------------------------------------------- navigation

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepIndex), nameof(StepNumber), nameof(Progress), nameof(Title), nameof(Subtitle), nameof(CanGoBack),
        nameof(IsLastStep), nameof(NextText), nameof(IsStorageStep), nameof(IsAccountsStep), nameof(IsScheduleStep), nameof(IsStartStep), nameof(IsDoneStep),
        nameof(ShowStorageCards), nameof(ShowRestorePanel))]
    private OnboardingStep _step;

    public int StepIndex => (int)Step;
    public int StepNumber => StepIndex + 1;
    /// <summary>0..100 for the progress bar: step 1 of 5 = 20 %.</summary>
    public double Progress => StepNumber * 100.0 / StepCount;
    public bool CanGoBack => Step != OnboardingStep.Storage && !IsBusy;
    public bool IsLastStep => Step == OnboardingStep.Done;
    public string NextText => IsLastStep ? L10n.Get("Onb.StartFirstRun") : L10n.Get("Onb.Next");
    public bool IsStorageStep => Step == OnboardingStep.Storage;
    public bool IsAccountsStep => Step == OnboardingStep.Accounts;
    public bool IsScheduleStep => Step == OnboardingStep.Schedule;
    public bool IsStartStep => Step == OnboardingStep.Start;
    public bool IsDoneStep => Step == OnboardingStep.Done;

    public string Title => IsRestoreMode ? L10n.Get("Restore.Title") : Step switch
    {
        OnboardingStep.Storage => L10n.Get("Onb.StorageTitle"),
        OnboardingStep.Accounts => L10n.Get("Onb.AccountsTitle"),
        OnboardingStep.Schedule => L10n.Get("Onb.ScheduleTitle"),
        OnboardingStep.Start => L10n.Get("Onb.StartTitle"),
        _ => L10n.Get("Onb.DoneTitle"),
    };

    public string Subtitle => IsRestoreMode ? L10n.Get("Restore.Subtitle") : Step switch
    {
        OnboardingStep.Storage => L10n.Get("Onb.StorageSub"),
        OnboardingStep.Accounts => HasOutlook ? L10n.Get("Onb.AccountsSubOutlook") : L10n.Get("Onb.AccountsSubNoOutlook"),
        OnboardingStep.Schedule => L10n.Get("Onb.ScheduleSub"),
        OnboardingStep.Start => L10n.Get("Onb.StartSub"),
        _ => L10n.Get("Onb.DoneSub"),
    };

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoNext))] private bool _isBusy;

    /// <summary>Back to the first step with the defaults (also used when the assistant is started again from the settings).</summary>
    public void Reset()
    {
        var current = _settings.Current;
        Step = OnboardingStep.Storage;
        IsRestoreMode = false;
        Restore.Reset();
        UseLocal = true;
        // First setup: the default folder. Started again later (accounts exist): shows the local folder that is in use.
        LocalPath = current.Accounts.Count > 0 && current.Storages.FirstOrDefault(t => t.Kind == StorageKind.LocalFolder)?.Path is { Length: > 0 } p
            ? p : StorageTarget.DefaultLocalPath;
        UseNetwork = false; NetworkPath = ""; NetworkUser = ""; NetworkPassword = ""; NetworkNote = null; ConnectionState = CheckState.None; ConnectionText = "";
        UseImapServer = false; ImapStorage = new ImapAccountForm { DisplayName = L10n.Get("StorageItem.KindImap") };
        ScheduleModeIndex = 0; DailyAt = new TimeSpan(1, 0, 0);
        AutostartInTray = true;
        Accounts.Clear();
        DeleteFromSource = false; DeleteOlderThanDays = 365;
        Discovered = false;
        Message = null;
    }

    /// <summary>Forces a step (start argument --onboarding-step for screenshots and tests).</summary>
    public void GoTo(OnboardingStep step) => Step = step;

    public bool CanGoNext => !IsBusy && !IsRestoreMode && Step switch
    {
        OnboardingStep.Storage => StorageProblem is null,
        OnboardingStep.Accounts => AccountsProblem is null,
        _ => true,
    };

    [ObservableProperty] private string? _message;

    /// <summary>"Next": checks the step (the connection test of a network share runs here if it has not run yet), then goes on.</summary>
    public async Task<bool> NextAsync(CancellationToken ct = default)
    {
        if (IsLastStep) { await FinishAsync(startFirstRun: true, ct); return true; }
        Message = null;
        if (Step == OnboardingStep.Storage)
        {
            await AdoptMappedLocalPathAsync(ct);
            if (StorageProblem is { } p) { Message = p; return false; }
            if (UseNetwork && ConnectionState != CheckState.Ok && !await TestNetworkAsync(ct)) return false;
            if (UseImapServer && ImapStorage.CheckState != CheckState.Ok)
            {
                await ImapStorage.CheckAsync(_imapTester, ct);
                if (ImapStorage.CheckState != CheckState.Ok) { Message = L10n.Format("Onb.ImapServerPrefix", ImapStorage.CheckText); return false; }
            }
        }
        if (Step == OnboardingStep.Accounts && AccountsProblem is { } a) { Message = a; return false; }
        Step = (OnboardingStep)((int)Step + 1);
        if (Step == OnboardingStep.Accounts && !Discovered && !Discovering) _ = LoadSuggestionsAsync(CancellationToken.None);
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(SummaryLines));
        return true;
    }

    public void Back()
    {
        if (Step == OnboardingStep.Storage) return;
        Message = null;
        Step = (OnboardingStep)((int)Step - 1);
        OnPropertyChanged(nameof(CanGoNext));
    }

    partial void OnStepChanged(OnboardingStep value)
    {
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(NextHint));
        if (value == OnboardingStep.Done) OnPropertyChanged(nameof(SummaryLines));
    }

    // ---------------------------------------------------------------- 1. Storage locations

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private bool _useLocal = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private string _localPath = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private bool _useNetwork;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private string _networkPath = "";
    /// <summary>"Drive Z: was entered as \\nas\archive because the archive run does not know the drive mapping."</summary>
    [ObservableProperty] private string? _networkNote;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private bool _useImapServer;
    /// <summary>The IMAP server as an additional storage target (package A3): an optional extra copy, never the only one.</summary>
    [ObservableProperty] private ImapAccountForm _imapStorage = new();

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ConnectionOk), nameof(ConnectionFailed), nameof(ConnectionRunning))] private CheckState _connectionState;
    [ObservableProperty] private string _connectionText = "";
    public bool ConnectionOk => ConnectionState == CheckState.Ok;
    public bool ConnectionFailed => ConnectionState == CheckState.Failed;
    public bool ConnectionRunning => ConnectionState == CheckState.Checking;

    /// <summary>Optional sign-in for the share. Both empty = the Windows sign-in of the user. The password only goes to the credential store, never to settings.json.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private string _networkUser = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StorageProblem), nameof(CanGoNext), nameof(NextHint))] private string _networkPassword = "";

    /// <summary>User name and password of the share are both entered.</summary>
    public bool HasShareLogon => NetworkUser.Trim().Length > 0 && NetworkPassword.Length > 0;

    partial void OnNetworkPathChanged(string value) => ResetConnection();
    partial void OnNetworkUserChanged(string value) => ResetConnection();
    partial void OnNetworkPasswordChanged(string value) => ResetConnection();

    private void ResetConnection() { if (ConnectionState != CheckState.Checking) { ConnectionState = CheckState.None; ConnectionText = ""; } }

    /// <summary>Credential Manager name used only while the connection test runs; removed afterwards.</summary>
    private const string TestCredentialTarget = "Mailgrove/storage/onboarding-test";

    /// <summary>Why the storage step cannot go on, or null.</summary>
    public string? StorageProblem
    {
        get
        {
            // An IMAP server alone does not make an archive: a local folder or a share is mandatory.
            if (!UseLocal && !UseNetwork)
                return UseImapServer ? L10n.Get("Onb.ImapAlone") : L10n.Get("Onb.NeedOne");
            if (UseLocal)
            {
                var p = LocalPath.Trim();
                if (p.Length == 0) return L10n.Get("Onb.NeedLocalFolder");
                if (p.StartsWith(@"\\", StringComparison.Ordinal)) return L10n.Get("Onb.NetworkPathHere");
                if (!System.IO.Path.IsPathFullyQualified(p)) return L10n.Get("Onb.FullPath");
            }
            if (UseNetwork && NetworkProblem is { } networkProblem) return networkProblem;
            if (UseImapServer && ImapStorage.ValidateAsStorage() is { } imapProblem) return L10n.Format("Onb.ImapServerPrefix", imapProblem);
            return null;
        }
    }

    /// <summary>What is wrong with the share entries (path, or half a sign-in), or null.</summary>
    private string? NetworkProblem
    {
        get
        {
            var n = NetworkPath.Trim();
            if (n.Length == 0) return L10n.Get("Onb.NeedShare");
            if (StorageConnections.ShareRoot(UncPath.Resolve(n, _names).Path) is null) return L10n.Get("Onb.ShareFormat");
            if (NetworkUser.Trim().Length > 0 && NetworkPassword.Length == 0) return L10n.Get("Settings.NeedPassword");
            if (NetworkUser.Trim().Length == 0 && NetworkPassword.Length > 0) return L10n.Get("Settings.NeedUser");
            return null;
        }
    }

    /// <summary>
    /// A drive letter typed into the local folder box ("Z:\Archive" on a mapped drive) is a share: it moves to the network share card as its UNC name
    /// (the local folder goes back to the default). Returns true if it moved.
    /// </summary>
    public async Task<bool> AdoptMappedLocalPathAsync(CancellationToken ct = default)
    {
        if (!UseLocal || !UncPath.Resolve(LocalPath, _names).WasMappedDrive) return false;
        var typed = LocalPath;
        LocalPath = StorageTarget.DefaultLocalPath;
        await SetNetworkPathAsync(typed, ct);
        return true;
    }

    /// <summary>
    /// The folder dialog returned a path (or the user typed one): a connected drive letter becomes its UNC name, because the agent runs
    /// without the drive mapping; then the connection test runs by itself.
    /// </summary>
    public async Task SetNetworkPathAsync(string path, CancellationToken ct = default)
    {
        var resolved = UncPath.Resolve(path, _names);
        NetworkPath = resolved.Path;
        NetworkNote = resolved.WasMappedDrive
            ? L10n.Format("Onb.DriveMapped", resolved.FromDrive, resolved.Path)
            : null;
        UseNetwork = true;
        await TestNetworkAsync(ct);
    }

    /// <summary>The automatic connection test: only success or one clear error.</summary>
    public async Task<bool> TestNetworkAsync(CancellationToken ct = default)
    {
        var resolved = UncPath.Resolve(NetworkPath, _names);
        if (!string.Equals(resolved.Path, NetworkPath.Trim(), StringComparison.Ordinal)) { NetworkPath = resolved.Path; }
        if (UseNetwork && NetworkProblem is { } problem)
        {
            ConnectionState = CheckState.Failed; ConnectionText = problem;
            return false;
        }
        _testCts?.Cancel();
        _testCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _testCts.Token;
        ConnectionState = CheckState.Checking; ConnectionText = L10n.Get("Imap.Checking");
        var withLogon = HasShareLogon;
        try
        {
            // A typed logon is in the credential store only for the duration of the test (the test reads it from there, like the agent will).
            if (withLogon) _credentials.Write(TestCredentialTarget, NetworkUser.Trim(), NetworkPassword);
            var target = NetworkTarget() with { CredentialTarget = withLogon ? TestCredentialTarget : null };
            var report = await _storage.TestAsync(target, ConnectionTestMegabytes, null, token);
            if (report.Ok)
            {
                ConnectionState = CheckState.Ok; ConnectionText = L10n.Get("Onb.ConnectionOk");
                return true;
            }
            var failed = report.Steps.FirstOrDefault(s => s.Level == StorageTestLevel.Failed);
            ConnectionState = CheckState.Failed;
            ConnectionText = L10n.Get("Onb.ConnectionFailed") + (failed is null ? "." : $": {failed.Name}: {failed.Detail}");
            // Without a logon an access problem usually means the share wants one: say where to enter it.
            if (!withLogon && failed is not null && IsAccessProblem(failed.Detail, target.Path)) ConnectionText += " " + L10n.Get("Onb.EnterShareLogon");
            return false;
        }
        catch (OperationCanceledException) { ConnectionState = CheckState.None; ConnectionText = ""; return false; }
        catch (Exception ex)
        {
            ConnectionState = CheckState.Failed; ConnectionText = L10n.Get("Onb.ConnectionFailed") + ": " + ex.Message;
            return false;
        }
        finally { if (withLogon) _credentials.Delete(TestCredentialTarget); }
    }

    /// <summary>The failure text is one of the sign-in / access texts of <see cref="SmbErrors"/> (access denied, wrong password, unknown user …).</summary>
    private static bool IsAccessProblem(string detail, string path)
    {
        var root = StorageConnections.ShareRoot(path) ?? path;
        return new[] { 5, 86, 1219, 1326, 2220 }.Any(code => string.Equals(detail, SmbErrors.Translate(code, root), StringComparison.Ordinal));
    }

    private StorageTarget NetworkTarget() => new()
    {
        Id = UniqueStorageId("netzwerk"), DisplayName = L10n.Get("StorageItem.KindSmbShort"), Kind = StorageKind.SmbShare, Path = UncPath.Resolve(NetworkPath, _names).Path,
    };

    private string UniqueStorageId(string baseId)
    {
        var existing = _settings.Current.Storages.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var id = baseId;
        for (var i = 2; existing.Contains(id); i++) id = $"{baseId}-{i}";
        return id;
    }

    // ---------------------------------------------------------------- 2. Accounts

    public ObservableCollection<OnboardingAccount> Accounts { get; } = [];

    [ObservableProperty] private bool _discovering;
    [ObservableProperty] private bool _discovered;
    /// <summary>The common retention: "Delete from source after N days". Applies to all selected accounts that were not customized.</summary>
    [ObservableProperty] private bool _deleteFromSource;
    [ObservableProperty] private double _deleteOlderThanDays = 365;
    /// <summary>The "Customize" list of single accounts is open.</summary>
    [ObservableProperty] private bool _customizeRetention;

    public static string RetentionHint => L10n.Get("Onb.RetentionHint");

    partial void OnDeleteFromSourceChanged(bool value) { ApplyCommonRetention(); OnPropertyChanged(nameof(SummaryLines)); }
    partial void OnDeleteOlderThanDaysChanged(double value) { ApplyCommonRetention(); OnPropertyChanged(nameof(SummaryLines)); }

    private bool _applyingCommon;

    /// <summary>Writes the common retention into every selected account that was not customized (and can delete from its source).</summary>
    private void ApplyCommonRetention()
    {
        _applyingCommon = true;
        try
        {
            foreach (var a in SelectedAccounts.Where(a => !a.Customized))
            {
                a.Item.DeleteFromSource = DeleteFromSource && a.Item.CanDeleteFromSource && !a.UseFallback;
                a.Item.DeleteOlderThanDays = double.IsNaN(DeleteOlderThanDays) ? 365 : DeleteOlderThanDays;
                a.Item.PermanentDelete = false;
            }
        }
        finally { _applyingCommon = false; }
    }

    public IEnumerable<OnboardingAccount> SelectedAccounts => Accounts.Where(a => a.IsSelected);
    public bool HasAccounts => Accounts.Count > 0;
    /// <summary>"Nothing found in Outlook": only with classic Outlook; without it there is nothing to look for and nothing to say.</summary>
    public bool NoAccountsFound => HasOutlook && Discovered && Accounts.Count == 0;

    /// <summary>Classic Outlook is installed: its accounts are offered and the Outlook-only choices are shown.</summary>
    public bool HasOutlook => _presence.State == OutlookPresenceState.Classic;   // also drives the step texts and the buttons
    /// <summary>The reason why "Next" is disabled, shown under the button; null when it is enabled.</summary>
    public string? NextHint => IsRestoreMode ? null : Step switch
    {
        OnboardingStep.Storage => StorageProblem,
        OnboardingStep.Accounts => AccountsProblem,
        _ => null,
    };

    /// <summary>The Outlook-only parts of the accounts step (reading Outlook, OST, PST through Outlook) are hidden.</summary>
    public bool NoOutlook => !HasOutlook;
    /// <summary>One neutral line for the accounts step without classic Outlook, or null with classic Outlook.</summary>
    public string? OutlookHint => _presence.State switch
    {
        OutlookPresenceState.Classic => null,
        OutlookPresenceState.NewOnly => L10n.Get("Onb.HintNewOutlook"),
        _ => L10n.Get("Onb.HintNoOutlook"),
    };

    /// <summary>Reads the Outlook profile (suggestions). Safe to call again; accounts typed in by hand stay.</summary>
    public async Task LoadSuggestionsAsync(CancellationToken ct = default)
    {
        // Without classic Outlook there is nothing to read: no COM call, no "nothing found" text.
        if (!HasOutlook) { Discovered = true; RefreshAccounts(); return; }
        Discovering = true;
        try
        {
            IReadOnlyList<DiscoveredAccount> found;
            try { found = await _discovery.DiscoverAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { found = []; Message = L10n.Format("Onb.OutlookReadFailed", ex.Message); }
            foreach (var old in Accounts.Where(a => a.Origin == OnboardingOrigin.Outlook).ToList()) Accounts.Remove(old);
            foreach (var d in found.Where(d => d.Suggestion is not null)) Add(FromDiscovered(d));   // an account without a proposal (nothing to archive) is not offered
        }
        finally { Discovering = false; Discovered = true; RefreshAccounts(); }
    }

    private OnboardingAccount FromDiscovered(DiscoveredAccount d)
    {
        var title = string.IsNullOrWhiteSpace(d.EmailAddress) ? d.DisplayName : d.EmailAddress;
        var s = d.Suggestion!;
        var typeText = d.Type switch { OutlookAccountType.Imap => "IMAP", OutlookAccountType.Pop3 => "POP3", OutlookAccountType.Exchange => "Exchange", _ => L10n.Get("Archive.Account") };
        var subtitle = $"{typeText} · {s.Text}";   // the missing password is said once, under the card (NotReadyReason)
        var id = UniqueAccountId(string.IsNullOrWhiteSpace(s.Account.Id) ? title : s.Account.Id);
        if (s.Kind == SourceKind.Imap)
        {
            var form = ImapAccountForm.FromDiscovered(d);
            var item = new AccountItem(form.ToAccount(id, "Mailgrove/" + id));
            AccountSettings? ost = null;
            if (d.Store is { Type: OutlookStoreType.OstImap } store)
                ost = new AccountSettings
                {
                    Id = id, DisplayName = title + " (" + L10n.Get("Account.KindOutlookStore") + ")", Kind = SourceKind.OutlookStore, OutlookStoreId = store.StoreId,
                    OutlookStoreFilePath = store.FilePath, OutlookStoreDisplayName = store.DisplayName, EmailAddress = d.EmailAddress,
                };
            return new OnboardingAccount(OnboardingOrigin.Outlook, item, title, subtitle, form, d, ost);
        }
        var account = s.Account with { Id = id, EmailAddress = s.Account.EmailAddress ?? (d.EmailAddress.Length > 0 ? d.EmailAddress : null) };
        var kindOrigin = account.Kind == SourceKind.PstFile ? OnboardingOrigin.PstLive : OnboardingOrigin.Outlook;
        return new OnboardingAccount(kindOrigin, new AccountItem(account), title, subtitle, discovered: d);
    }

    /// <summary>"Add IMAP account": an empty form, all fields by hand. Returns the card so that the page can open it.</summary>
    public OnboardingAccount AddManualImap()
    {
        var form = new ImapAccountForm();
        var id = UniqueAccountId("imap-account");
        var item = new AccountItem(form.ToAccount(id, "Mailgrove/" + id));
        var account = new OnboardingAccount(OnboardingOrigin.ManualImap, item, L10n.Get("Onb.ManualTitle"), L10n.Get("Onb.ManualSub"), form);
        Add(account);
        return account;
    }

    /// <summary>"Archive PST file (ongoing)": the file is archived at every run (through Outlook, losslessly, if it is installed).</summary>
    public IReadOnlyList<OnboardingAccount> AddPstFiles(IEnumerable<string> paths, bool once)
    {
        var added = new List<OnboardingAccount>();
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            var id = UniqueAccountId((once ? "pst-import-" : "pst-") + name);
            var item = new AccountItem(new AccountSettings
            {
                Id = id, DisplayName = (once ? L10n.Get("Onb.PstImportName") : "PST ") + name, Kind = SourceKind.PstFile, PstFilePath = path, OneTimeImport = once,
            });
            var account = new OnboardingAccount(once ? OnboardingOrigin.PstOnce : OnboardingOrigin.PstLive, item,
                item.DisplayName, (once ? L10n.Get("Onb.PstOnceSub") : HasOutlook ? L10n.Get("Onb.PstLiveSubOutlook") : L10n.Get("Onb.PstLiveSub")) + path);
            Add(account);
            added.Add(account);
        }
        return added;
    }

    private void Add(OnboardingAccount a)
    {
        a.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OnboardingAccount.IsSelected) or nameof(OnboardingAccount.UseFallback)) RefreshAccounts();
            else if (e.PropertyName == nameof(OnboardingAccount.ShowNotReady)) NotifyAccountEdited();
        };
        a.Item.PropertyChanged += (_, e) =>
        {
            if (!_applyingCommon && e.PropertyName is nameof(AccountItem.DeleteFromSource) or nameof(AccountItem.DeleteOlderThanDays)) a.Customized = true;
        };
        Accounts.Add(a);
    }

    public void RemoveAccount(OnboardingAccount a) => Accounts.Remove(a);

    private string UniqueAccountId(string name)
    {
        var baseId = AccountIds.Slug(name);
        var taken = _settings.Current.Accounts.Select(a => a.Id).Concat(Accounts.Select(a => a.Item.Id)).ToHashSet(StringComparer.Ordinal);
        var id = baseId;
        for (var i = 2; taken.Contains(id); i++) id = $"{baseId}-{i}";
        return id;
    }

    private void RefreshAccounts()
    {
        ApplyCommonRetention();
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(NoAccountsFound));
        OnPropertyChanged(nameof(AccountsProblem));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(NextHint));
        OnPropertyChanged(nameof(SelectedAccounts));
        OnPropertyChanged(nameof(DeleteSupportedForSelection));
        OnPropertyChanged(nameof(SummaryLines));
    }

    /// <summary>At least one selected account can delete from its source.</summary>
    public bool DeleteSupportedForSelection => SelectedAccounts.Any(a => a.Item.CanDeleteFromSource && !a.UseFallback);

    /// <summary>Why "Next" is blocked in the accounts step, or null: a selected account is not ready (usually the password is missing).</summary>
    public string? AccountsProblem
    {
        get
        {
            var open = SelectedAccounts.Select(a => (a, why: a.NotReadyReason)).FirstOrDefault(x => x.why is not null);
            return open.a is null ? null : L10n.Format("Onb.NotReady", open.a.Title, open.why!);
        }
    }

    /// <summary>Call after the user edited a form or chose the OST fallback, so that "Next" follows.</summary>
    public void NotifyAccountEdited()
    {
        OnPropertyChanged(nameof(AccountsProblem));
        OnPropertyChanged(nameof(NextHint));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(DeleteSupportedForSelection));
    }

    // ---------------------------------------------------------------- 3. Schedule, 4. Start

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDailyMode), nameof(ScheduleExplanation))] private int _scheduleModeIndex;
    [ObservableProperty] private TimeSpan _dailyAt = new(1, 0, 0);
    public bool IsDailyMode => ScheduleModeIndex == 1;
    public string ScheduleExplanation => ScheduleTexts.Explanation(ScheduleModeIndex);

    [ObservableProperty] private bool _autostartInTray = true;

    // ---------------------------------------------------------------- 5. Done

    public IReadOnlyList<SummaryLine> SummaryLines
    {
        get
        {
            var storages = new List<string>();
            if (UseLocal) storages.Add(L10n.Format("Onb.SumLocal", LocalPath.Trim()));
            if (UseNetwork) storages.Add(L10n.Format("Onb.SumNetwork", UncPath.Resolve(NetworkPath, _names).Path));
            if (UseImapServer) storages.Add(L10n.Format("Onb.ImapServerPrefix", ImapStorage.Host.Trim()));
            var selected = SelectedAccounts.ToList();
            var accounts = selected.Count == 0 ? L10n.Get("Onb.SumNoAccounts")
                : L10n.Plural("Onb.SumAccounts", selected.Count) + " " + string.Join(", ", selected.Select(a => a.Title));
            var canDelete = DeleteFromSource && DeleteSupportedForSelection;
            return
            [
                new(L10n.Get("Onb.LabelStorage"), string.Join("\n", storages)),
                new(L10n.Get("Onb.LabelAccounts"), accounts),
                new(L10n.Get("Onb.LabelRetention"), canDelete
                    ? L10n.Format("Onb.SumDelete", DeleteOlderThanDays.ToString("0", Loc.Culture))
                    : L10n.Get("Onb.SumNoDelete")),
                new(L10n.Get("Onb.LabelSchedule"), ScheduleTexts.Name(ScheduleModeIndex) + (IsDailyMode ? " " + L10n.Format("Onb.SumDailyAt", DateTime.Today.Add(DailyAt).ToString("t", Loc.Culture)) : "")),
                new(L10n.Get("Onb.LabelStart"), AutostartInTray ? L10n.Get("Onb.SumAutostart") : L10n.Get("Onb.SumNoAutostart")),
            ];
        }
    }

    // ---------------------------------------------------------------- finish

    /// <summary>The settings the assistant would write on top of <paramref name="current"/> (pure; credentials are written by <see cref="FinishAsync"/>).</summary>
    public AppSettings BuildSettings(AppSettings current, out IReadOnlyList<(string Target, string User, string Password)> secrets)
    {
        var creds = new List<(string, string, string)>();
        var wanted = new List<StorageTarget>();
        if (UseLocal)
            wanted.Add((current.Storages.FirstOrDefault(t => t.Kind == StorageKind.LocalFolder && SamePath(t.Path, LocalPath))
                        ?? StorageTarget.CreateDefaultLocal(LocalPath.Trim())));
        if (UseNetwork)
        {
            var path = UncPath.Resolve(NetworkPath, _names).Path;
            var share = current.Storages.FirstOrDefault(t => t.Kind == StorageKind.SmbShare && SamePath(t.Path, path))
                        ?? new StorageTarget { Id = UniqueStorageId("netzwerk"), DisplayName = L10n.Get("StorageItem.KindSmbShort"), Kind = StorageKind.SmbShare, Path = path };
            if (HasShareLogon)
            {
                // The logon goes to the credential store; the target only carries its name (same name the settings dialog uses).
                var target = SettingsViewModel.StorageCredentialTarget(share.Id);
                creds.Add((target, NetworkUser.Trim(), NetworkPassword));
                share = share with { CredentialTarget = target };
            }
            wanted.Add(share);
        }
        if (UseImapServer)
        {
            var id = UniqueStorageId("imap-server");
            var target = SettingsViewModel.ImapStorageCredentialTarget(id);
            creds.Add((target, ImapStorage.User.Trim(), ImapStorage.Password));
            wanted.Add(StorageTarget.CreateImap(id, ImapStorage.DisplayName.Trim().Length > 0 ? ImapStorage.DisplayName.Trim() : L10n.Get("StorageItem.KindImap"),
                ImapStorage.Host, target, ImapStorage.User, ImapStorage.PortNumber, ImapStorage.Security != ImapSecurity.None, ImapStorage.BaseFolder));
        }

        // First setup (no account yet): the targets are exactly what was chosen. Started again later: existing targets stay, new ones are added.
        IReadOnlyList<StorageTarget> storages = current.Accounts.Count == 0
            ? MakeUnique(wanted)
            : [.. current.Storages, .. wanted.Where(w => !current.Storages.Any(t => t.Id == w.Id))];

        var accounts = new List<AccountSettings>(current.Accounts);
        foreach (var a in SelectedAccounts.Where(a => a.Origin != OnboardingOrigin.PstOnce))   // a one-time PST import is no account (U1): see ImportPaths
        {
            var retention = a.Item.ToSettings().Retention;
            AccountSettings final;
            if (a.UsesImap)
            {
                var target = "Mailgrove/" + a.Item.Id;
                final = a.Form!.ToAccount(a.Item.Id, target);
                creds.Add((target, a.Form.User.Trim(), a.Form.Password));
            }
            else if (a.UseFallback && a.OstFallback is { } ost) final = ost;
            else final = a.Item.ToSettings();
            if (a.UseFallback || !a.Item.CanDeleteFromSource) retention = retention with { DeleteFromSourceAfterArchive = false };   // OST / one-time import: deleting is blocked
            accounts.Add(final with { Retention = retention });
        }

        secrets = creds;
        return current with
        {
            Storages = storages,
            Accounts = accounts,
            Schedule = current.Schedule with
            {
                Enabled = ScheduleModeIndex != 2,
                Mode = ScheduleModeIndex switch { 1 => ScheduleMode.Daily, 2 => ScheduleMode.Manual, _ => ScheduleMode.Hourly },
                DailyAt = TimeOnly.FromTimeSpan(DailyAt),
                RunAtLogon = true,
                CatchUpMissedRuns = true,
            },
            Integration = current.Integration with { AutostartInTray = AutostartInTray },
            // The assistant has run: it does not come up again by itself, even without accounts.
            OnboardingSkipped = true,
        };
    }

    private static IReadOnlyList<StorageTarget> MakeUnique(List<StorageTarget> targets)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<StorageTarget>();
        foreach (var t in targets)
        {
            var id = t.Id;
            for (var i = 2; !used.Add(id); i++) id = $"{t.Id}-{i}";
            result.Add(id == t.Id ? t : t with { Id = id });
        }
        return result;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.Trim().TrimEnd('\\'), b.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The PST files chosen for a one-time import (U1). They are imported with the import dialog after the setup is saved.</summary>
    public IReadOnlyList<string> ImportPaths => SelectedAccounts.Where(a => a.Origin == OnboardingOrigin.PstOnce)
        .Select(a => a.Item.ToSettings().PstFilePath).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToList();

    /// <summary>Writes credentials and settings, optionally starts the first run, and closes the assistant.</summary>
    public async Task FinishAsync(bool startFirstRun, CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            var settings = BuildSettings(_settings.Current, out var secrets);
            foreach (var (target, user, password) in secrets)
                if (user.Length > 0 && password.Length > 0) _credentials.Write(target, user, password);
            await _settings.SaveAsync(settings, ct);
            var started = false;
            if (startFirstRun && settings.Accounts.Count > 0)
            {
                _ = Task.Run(() => _run.StartAsync(CancellationToken.None));
                started = true;
            }
            Closed?.Invoke(this, new OnboardingResult(false, started, ImportPaths));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Message = L10n.Format("Onb.SaveFailed", ex.Message);
        }
        finally { IsBusy = false; }
    }

    /// <summary>"Skip": nothing is set up; the assistant stays away until the user starts it from the settings.</summary>
    public async Task SkipAsync(CancellationToken ct = default)
    {
        try { await _settings.SaveAsync(_settings.Current with { OnboardingSkipped = true }, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Message = L10n.Format("Onb.SaveFailedShort", ex.Message); }
        Closed?.Invoke(this, new OnboardingResult(true, false));
    }
}
