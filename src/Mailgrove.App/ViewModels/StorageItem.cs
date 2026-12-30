using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>Editable copy of one storage target plus its last known status (dot, text). Converts back to the immutable StorageTarget.</summary>
public sealed partial class StorageItem : ObservableObject
{
    private StorageTarget _source;

    /// <summary>Accessible name of the list row.</summary>
    public override string ToString() => DisplayName;

    public StorageItem(StorageTarget s)
    {
        _source = s;
        _displayName = s.DisplayName;
        _path = s.Path;
        _required = s.Required;
        _enabled = s.Enabled;
        _credentialTarget = s.CredentialTarget;
        _kind = s.Kind;
        _statusText = s.Enabled ? L10n.Get("StorageItem.Checking") : L10n.Get("StorageItem.Disabled");
    }

    public string Id => _source.Id;

    [ObservableProperty] private string _displayName;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Detail))] private string _path;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(KindText), nameof(KindGlyph), nameof(Detail))] private StorageKind _kind;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Detail))] private string? _credentialTarget;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RequiredText))] private bool _required;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsOnline), nameof(IsOffline), nameof(IsUnknown))] private bool _enabled;

    // Status: null = not checked yet
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsOnline), nameof(IsOffline), nameof(IsUnknown))] private bool? _reachable;
    [ObservableProperty] private string _statusText;
    [ObservableProperty] private DateTimeOffset? _lastConfirmedAt;

    public bool IsOnline => Enabled && Reachable == true;
    public bool IsOffline => Enabled && Reachable == false;
    public bool IsUnknown => !IsOnline && !IsOffline;

    public string KindText => Kind switch { StorageKind.SmbShare => L10n.Get("StorageItem.KindSmb"), StorageKind.Imap => L10n.Get("StorageItem.KindImap"), _ => L10n.Get("StorageItem.KindLocal") };
    public string KindGlyph => Kind switch { StorageKind.SmbShare => "\uE8CE", StorageKind.Imap => "\uE715", _ => "\uE8B7" };
    public string RequiredText => Required ? L10n.Get("Storage.Required") : L10n.Get("Storage.Optional");

    /// <summary>Second line of the list row: path and, for SMB, how the logon works.</summary>
    public string Detail => Kind == StorageKind.SmbShare
        ? $"{Path} · {(string.IsNullOrEmpty(CredentialTarget) ? L10n.Get("StorageItem.WithWindowsLogon") : L10n.Get("StorageItem.WithSavedCredentials"))}"
        : Path;

    /// <summary>"last confirmed yesterday 02:14" or "never confirmed".</summary>
    public string LastConfirmedText => LastConfirmedAt is { } t ? L10n.Format("StorageItem.LastConfirmed", Formatting.RelativeDay(t)) : L10n.Get("StorageItem.NeverConfirmed");

    partial void OnLastConfirmedAtChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(LastConfirmedText));
        OnPropertyChanged(nameof(LastSyncText));
    }

    // ---- copy state (S2): what this target holds compared with the archive, space, and a running sync

    /// <summary>"letzter Abgleich gestern 02:14" (the last time a run or a sync confirmed this target).</summary>
    public string LastSyncText => StorageTexts.LastSync(LastConfirmedAt);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCopyInfo), nameof(CopyNotComplete))] private string _copyLine = "";
    [ObservableProperty] private string _copyStatus = "";
    [ObservableProperty] private string _spaceLine = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSync), nameof(SyncReason))] private bool _copyIncomplete;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSync), nameof(SyncReason))] private bool _copyReachable;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CopyNotComplete))] private bool _copyComplete;

    /// <summary>The copy state is known and not "complete" (missing packs, unreachable, foreign archive).</summary>
    public bool CopyNotComplete => HasCopyInfo && !CopyComplete;

    public bool HasCopyInfo => CopyLine.Length > 0;

    /// <summary>Another sync (of any target) is running: only one runs at a time (run lock).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSync), nameof(SyncReason))] private bool _syncBlocked;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSync), nameof(SyncReason))] [NotifyPropertyChangedFor(nameof(IsNotSyncing))] private bool _isSyncing;
    [ObservableProperty] private double _syncPercent;
    [ObservableProperty] private string _syncLine = "";
    [ObservableProperty] private string _syncPackLine = "";

    public bool IsNotSyncing => !IsSyncing;

    /// <summary>"Sync now" is possible: something is missing, the target is switched on and reachable, and nothing syncs right now.</summary>
    public bool CanSync => Enabled && CopyReachable && CopyIncomplete && !SyncBlocked && !IsSyncing;

    partial void OnEnabledChanged(bool value) { OnPropertyChanged(nameof(CanSync)); OnPropertyChanged(nameof(SyncReason)); }

    /// <summary>
    /// Why "Sync now" is not available (shown next to the grey button and as its tooltip), or null when it is:
    /// "complete", "already running", "not reachable" or "disabled".
    /// </summary>
    public string? SyncReason =>
        CanSync ? null
        : IsSyncing ? L10n.Get("StorageItem.AlreadyRunning")
        : SyncBlocked ? L10n.Get("StorageItem.BlockedBy")
        : !Enabled ? L10n.Get("StorageItem.IsDisabled")
        : !CopyReachable ? L10n.Get("Storage.StatusUnreachable")
        : !CopyIncomplete ? L10n.Get("Storage.StatusComplete")
        : null;

    public void ApplyCopyInfo(StorageCopyInfo? info)
    {
        if (info is null)
        {
            CopyLine = ""; CopyStatus = ""; SpaceLine = ""; CopyIncomplete = false; CopyReachable = false; CopyComplete = false;
            return;
        }
        var s = info.State;
        CopyLine = StorageTexts.CopyLine(s);
        CopyStatus = StorageTexts.CopyStatus(s);
        SpaceLine = s.Reachable ? StorageTexts.SpaceLine(info) : "";
        CopyReachable = s.Reachable && !s.ForeignArchive && s.Error is null;
        CopyIncomplete = s.MissingPacks > 0;
        CopyComplete = s.Complete;
    }

    /// <summary>Shows the progress of the sync that fills this target; null when it does not.</summary>
    public void ApplySync(Mailgrove.Engine.SyncProgressInfo? progress, bool starting = false)
    {
        IsSyncing = progress is not null || starting;
        if (progress is null)
        {
            SyncPercent = 0;
            SyncLine = starting ? L10n.Get("StorageItem.SyncStarting") : "";
            SyncPackLine = "";
            return;
        }
        SyncPercent = progress.Fraction * 100;
        SyncLine = StorageTexts.ProgressLine(progress);
        SyncPackLine = progress.PacksTotal > 0 && Kind != StorageKind.Imap ? L10n.Format("StorageItem.PackProgress", Math.Min(progress.PacksDone + 1, progress.PacksTotal), progress.PacksTotal) : "";
    }

    public void Apply(StorageStatus status)
    {
        Reachable = status.Reachable;
        LastConfirmedAt = status.LastConfirmedAt;
        StatusText = !Enabled ? L10n.Get("StorageItem.Disabled") : status.Reachable ? L10n.Get("StorageItem.Reachable") : (status.Message is { Length: > 0 } m ? m : L10n.Get("StorageItem.NotReachable"));
    }

    /// <summary>Takes over a target that was edited as a whole (IMAP server data in the dialog); status and copy state stay.</summary>
    public void ReplaceSource(StorageTarget target)
    {
        _source = target;
        DisplayName = target.DisplayName;
        Kind = target.Kind;
        Path = target.Path;
        CredentialTarget = target.CredentialTarget;
        Required = target.Required;
        Enabled = target.Enabled;
        OnPropertyChanged(string.Empty);
    }

    public StorageTarget ToSettings() => _source with
    {
        DisplayName = DisplayName.Trim(),
        Kind = Kind,
        Path = Path.Trim(),
        CredentialTarget = Kind is StorageKind.SmbShare or StorageKind.Imap && !string.IsNullOrWhiteSpace(CredentialTarget) ? CredentialTarget : null,
        Required = Required,
        Enabled = Enabled,
    };
}

/// <summary>One line of the storage test result (✓ / ! / ✗, name, measured value).</summary>
public sealed record StorageTestLine(string Symbol, StorageTestLevel Level, string Name, string Detail)
{
    public static StorageTestLine From(StorageTestStep s) => new(s.Symbol, s.Level, s.Name, s.Detail);
    /// <summary>The result is an icon on the screen; a screen reader hears it with the name of the step.</summary>
    public string AccessibleName => $"{Symbol} {Name}";
    public bool IsOk => Level == StorageTestLevel.Ok;
    public bool IsWarning => Level == StorageTestLevel.Warning;
    public bool IsFailed => Level == StorageTestLevel.Failed;
}
