using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.App.ViewModels;

/// <summary>An account or IMAP storage location that needs its password again (the settings backup never holds one).</summary>
public sealed partial class RestorePasswordRow : ObservableObject
{
    public RestorePasswordRow(string credentialTarget, string name, string kindText, bool needsServerData)
    {
        CredentialTarget = credentialTarget; Name = name; KindText = kindText; NeedsServerData = needsServerData;
    }

    public string CredentialTarget { get; }
    public string Name { get; }
    public string KindText { get; }
    /// <summary>Created from the archive only: the server details have to be added in Settings › Accounts afterwards.</summary>
    public bool NeedsServerData { get; }
    [ObservableProperty] private string _user = "";
    [ObservableProperty] private string _password = "";
    public bool HasInput => Password.Length > 0 && User.Trim().Length > 0;
}

public sealed record RestoreStorageRow(string Name, string Path, string StateText, bool IsProblem);

/// <summary>
/// "Restore an existing archive" (RC1): pick the folder or share, look at what is in it, press Restore. All logic is here (no UI types);
/// the heavy lifting is <see cref="RestoreService"/>, the same code the agent command <c>restore</c> runs.
/// </summary>
public sealed partial class RestoreViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ICredentialStore _credentials;
    private readonly IUniversalNames? _names;
    private readonly Func<RestoreService> _serviceFactory;
    private RestoreService? _service;
    private CancellationTokenSource? _cts;

    public RestoreViewModel(ISettingsService settings, ICredentialStore credentials, IUniversalNames? names = null, Func<RestoreService>? serviceFactory = null)
    {
        _settings = settings; _credentials = credentials; _names = names;
        _serviceFactory = serviceFactory ?? (() => RestoreServiceFactory.Create(_settings.Current, _settings.SaveAsync, _credentials));
    }

    private RestoreService Service => _service ??= _serviceFactory();

    /// <summary>The restore ran (also with problems): the assistant closes.</summary>
    public event EventHandler<RestoreResult>? Finished;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRestore))] private string _path = "";
    /// <summary>"Drive Z: was entered as \\nas\archive …"</summary>
    [ObservableProperty] private string? _pathNote;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRestore), nameof(CanInspect), nameof(IsIdle))] private bool _isInspecting;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRestore), nameof(CanInspect), nameof(IsIdle), nameof(ShowProgress))] private bool _isRestoring;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasInspection), nameof(CanRestore), nameof(SummaryLines), nameof(HasProblem))] private ArchiveInspection? _inspection;
    [ObservableProperty] private string? _message;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasProblem))] private bool _messageIsError;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRestore), nameof(ShowProgress))] private bool _done;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRestore))] private bool _replaceConfirmed;

    public ObservableCollection<RestorePasswordRow> Passwords { get; } = [];
    public ObservableCollection<RestoreStorageRow> Storages { get; } = [];

    public bool HasInspection => Inspection is { State: ArchiveInspectionState.Ok };
    public bool HasProblem => Inspection is { State: not ArchiveInspectionState.Ok } || MessageIsError;
    public bool IsIdle => !IsInspecting && !IsRestoring;
    public bool ShowProgress => IsRestoring || Done;
    public bool CanInspect => IsIdle && Path.Trim().Length > 0;
    /// <summary>This PC already has accounts: the restore replaces that setup and needs a confirmation.</summary>
    public bool NeedsReplaceConfirmation => _settings.Current.Accounts.Count > 0;
    public bool HasPasswords => Passwords.Count > 0;
    public bool CanRestore => HasInspection && IsIdle && !Done && (!NeedsReplaceConfirmation || ReplaceConfirmed);

    public void Reset()
    {
        _cts?.Cancel();
        Path = ""; PathNote = null; Inspection = null; Message = null; MessageIsError = false; Done = false; ReplaceConfirmed = false;
        ProgressValue = 0; ProgressText = "";
        Passwords.Clear(); Storages.Clear();
        OnPropertyChanged(nameof(HasPasswords));
        OnPropertyChanged(nameof(NeedsReplaceConfirmation));
        OnPropertyChanged(nameof(SummaryLines));
    }

    /// <summary>The folder dialog or the text box returned a path: a drive letter becomes its UNC name, then the folder is looked at.</summary>
    public async Task SetPathAsync(string path, CancellationToken ct = default)
    {
        var resolved = UncPath.Resolve(path, _names);
        Path = resolved.Path;
        PathNote = resolved.WasMappedDrive ? L10n.Format("Onb.DriveMapped", resolved.FromDrive!, resolved.Path) : null;
        await InspectAsync(ct);
    }

    /// <summary>Reads the folder (writes nothing): archive ID, emails, period, accounts, last settings backup, and what the restore would do.</summary>
    public async Task InspectAsync(CancellationToken ct = default)
    {
        if (!CanInspect) return;
        _cts?.Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        IsInspecting = true;
        Message = null; MessageIsError = false; Inspection = null; Passwords.Clear(); Storages.Clear();
        try
        {
            var inspection = await Task.Run(() => Service.InspectAsync(Path, null, token), token);
            Inspection = inspection;
            if (!inspection.CanRestore)
            {
                Message = inspection.Message;
                MessageIsError = true;
                return;
            }
            var plan = await Task.Run(() => Service.Plan(inspection), token);
            Fill(plan);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Message = L10n.Format("Restore.InspectFailed", ex.Message);
            MessageIsError = true;
        }
        finally
        {
            IsInspecting = false;
            OnPropertyChanged(nameof(HasPasswords));
            OnPropertyChanged(nameof(NeedsReplaceConfirmation));
            OnPropertyChanged(nameof(CanRestore));
        }
    }

    private void Fill(RestorePlan plan)
    {
        foreach (var a in plan.Accounts.Where(a => a.NeedsPassword))
            Passwords.Add(new RestorePasswordRow(a.Account.CredentialTarget ?? "Mailgrove/" + a.Account.Id, a.Account.DisplayName,
                RestoreText.KindName(a.Account.Kind), a.NeedsServerData));
        foreach (var c in plan.Storages)
        {
            Storages.Add(new RestoreStorageRow(c.Target.DisplayName, c.Target.Path, RestoreText.StateText(c),
                c.State is StorageCheckState.NotReachable or StorageCheckState.ForeignArchive));
            if (c.State == StorageCheckState.NeedsPassword && !string.IsNullOrWhiteSpace(c.Target.CredentialTarget))
                Passwords.Add(new RestorePasswordRow(c.Target.CredentialTarget!, c.Target.DisplayName, "IMAP", false));
        }
        OnPropertyChanged(nameof(SummaryLines));
    }

    /// <summary>The facts of the archive, as in the summary before "Restore".</summary>
    public IReadOnlyList<SummaryLine> SummaryLines
    {
        get
        {
            if (Inspection is not { State: ArchiveInspectionState.Ok } i) return [];
            var accounts = i.Accounts.Count == 0 ? L10n.Get("Restore.NoAccounts")
                : string.Join("\n", i.Accounts.Select(a => $"{a.DisplayName} · {RestoreText.KindName(a.Kind)} · {L10n.Plural("Restore.Mails", a.Messages)}"));
            var period = i.OldestMessage is { } from && i.NewestMessage is { } to
                ? L10n.Format("Restore.Period", from.ToLocalTime().ToString("d", Loc.Culture), to.ToLocalTime().ToString("d", Loc.Culture)) : "–";
            return
            [
                new(L10n.Get("Restore.LabelArchive"), i.ArchiveId ?? "–"),
                new(L10n.Get("Restore.LabelEmails"), L10n.Plural("Restore.Mails", i.MessageCount)),
                new(L10n.Get("Restore.LabelPeriod"), period),
                new(L10n.Get("Restore.LabelAccounts"), accounts),
                new(L10n.Get("Restore.LabelBackup"), i.LastBackupAt is { } at
                    ? at.ToLocalTime().ToString("g", Loc.Culture) : L10n.Get("Restore.NoBackup")),
            ];
        }
    }

    /// <summary>"Restore": settings, accounts, index from the journal with progress. Deleting stays off afterwards.</summary>
    public async Task RestoreAsync(CancellationToken ct = default)
    {
        if (!CanRestore) return;
        _cts?.Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IsRestoring = true;
        Message = null; MessageIsError = false;
        ProgressValue = 0; ProgressText = L10n.Get("Restore.Starting");
        try
        {
            var options = new RestoreOptions
            {
                ReplaceExisting = ReplaceConfirmed,
                Credentials = Passwords.Where(p => p.HasInput).Select(p => new RestoreCredential(p.CredentialTarget, p.User.Trim(), p.Password)).ToList(),
            };
            var progress = new Progress<RestoreProgress>(p =>
            {
                ProgressValue = p.Total is > 0 ? Math.Min(100, p.Processed * 100.0 / p.Total.Value) : 0;
                ProgressText = L10n.Format(p.Phase == "RebuildIndex" ? "Restore.ProgressIndex" : "Restore.ProgressInspect",
                    p.Processed.ToString("N0", Loc.Culture), (p.Total ?? 0).ToString("N0", Loc.Culture));
            });
            var result = await Service.RestoreAsync(Path, options, progress, _cts.Token);
            Message = result.Message;
            MessageIsError = !result.Ok;
            if (result.Ok)
            {
                Done = true;
                ProgressValue = 100;
                ProgressText = L10n.Plural("Restore.Searchable", result.IndexedMessages);
                Finished?.Invoke(this, result);
            }
        }
        catch (OperationCanceledException)
        {
            Message = Loc.Get("Restore.Cancelled");
        }
        finally
        {
            IsRestoring = false;
            OnPropertyChanged(nameof(CanRestore));
        }
    }

    public void Cancel() => _cts?.Cancel();
}
