using Mailgrove.App.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Mailgrove.App.ViewModels;

/// <summary>
/// One retention setting for several accounts at once (settings page and onboarding): what is entered here is written into every
/// selected account. Differences per account ("Ausnahmen") are made by selecting only that account; <see cref="MixedText"/> tells
/// when the selected accounts currently differ.
/// </summary>
public sealed partial class RetentionEditor : ObservableObject
{
    private IReadOnlyList<AccountItem> _selection = [];
    private bool _loading;
    private readonly Action? _changed;

    /// <param name="changed">Called after the user changed a value (the settings page starts the auto-save).</param>
    public RetentionEditor(Action? changed = null) => _changed = changed;

    public IReadOnlyList<AccountItem> Selection => _selection;
    public bool HasSelection => _selection.Count > 0;

    /// <summary>"Applies to 3 accounts" / "Applies to "Example Mail"" / "Choose accounts".</summary>
    public string ScopeText => _selection.Count switch
    {
        0 => L10n.Get("Retention.ChooseAccounts"),
        1 => L10n.Format("Retention.AppliesOne", _selection[0].DisplayName),
        var n => L10n.Format("Retention.AppliesMany", n),
    };

    /// <summary>At least one selected account can delete from its source (a one-time PST import cannot).</summary>
    public bool CanDelete => _selection.Any(a => a.CanDeleteFromSource);

    [ObservableProperty] private double _archiveOlderThanDays;
    [ObservableProperty] private bool _deleteFromSource;
    [ObservableProperty] private double _deleteOlderThanDays = 365;
    [ObservableProperty] private bool _permanentDelete;

    /// <summary>Set when the selected accounts have different values; empty otherwise.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasMixed))] private string _mixedText = "";
    public bool HasMixed => MixedText.Length > 0;

    public void SetSelection(IEnumerable<AccountItem> accounts)
    {
        _selection = accounts.ToList();
        Load();
        OnPropertyChanged(nameof(Selection));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(ScopeText));
        OnPropertyChanged(nameof(CanDelete));
    }

    /// <summary>Shows the values of the selection (the first account's when they differ) and says so when they differ.</summary>
    public void Load()
    {
        _loading = true;
        try
        {
            if (_selection.Count == 0) { MixedText = ""; return; }
            var first = _selection[0];
            ArchiveOlderThanDays = first.ArchiveOlderThanDays;
            DeleteFromSource = first.CanDeleteFromSource && first.DeleteFromSource;
            DeleteOlderThanDays = first.DeleteOlderThanDays;
            PermanentDelete = first.PermanentDelete;
            var differs = _selection.Any(a =>
                a.ArchiveOlderThanDays != first.ArchiveOlderThanDays
                || (a.CanDeleteFromSource && a.DeleteFromSource) != (first.CanDeleteFromSource && first.DeleteFromSource)
                || a.DeleteOlderThanDays != first.DeleteOlderThanDays
                || a.PermanentDelete != first.PermanentDelete);
            MixedText = differs ? L10n.Get("Retention.Mixed") : "";
        }
        finally { _loading = false; }
    }

    partial void OnArchiveOlderThanDaysChanged(double value) => Apply(a => a.ArchiveOlderThanDays = double.IsNaN(value) ? 0 : Math.Max(0, value));
    partial void OnDeleteFromSourceChanged(bool value) => Apply(a => a.DeleteFromSource = value && a.CanDeleteFromSource);
    /// <summary>Deleting less than one day after the date would remove mail that was archived minutes ago (the engine clamps to this too).</summary>
    public const double MinDeleteOlderThanDays = 1;

    partial void OnDeleteOlderThanDaysChanged(double value) => Apply(a => a.DeleteOlderThanDays = double.IsNaN(value) ? 365 : Math.Max(MinDeleteOlderThanDays, value));

    /// <summary>
    /// How many copies of the archive confirm a mail before it is deleted from the source: the enabled required storage locations.
    /// <see cref="OnlyLocal"/>: every one of them is a folder on this PC.
    /// </summary>
    public sealed record CopySummary(int RequiredCount, bool OnlyLocal)
    {
        /// <summary>Deleting for good needs two copies; with fewer the engine moves to the trash anyway.</summary>
        public bool PermanentAllowed => RequiredCount >= 2;

        /// <summary>The user must be told that after deleting the mails exist once, or only on this PC.</summary>
        public bool NeedsWarning => RequiredCount <= 1 || OnlyLocal;
    }

    public static CopySummary SummarizeCopies(IEnumerable<StorageItem> storages)
    {
        var required = storages.Where(s => s.Enabled && s.Required).ToList();
        return new CopySummary(required.Count, required.All(s => s.Kind == Mailgrove.Contracts.StorageKind.LocalFolder));
    }

    /// <summary>The copy lines of the confirmation dialog: the count, and the warning when it applies.</summary>
    public static string CopyText(CopySummary copies)
    {
        var text = L10n.Plural("Retention.Copies", copies.RequiredCount);
        if (copies.NeedsWarning) text += " " + L10n.Get("Retention.OnlyCopyHere");
        return text;
    }

    /// <summary>
    /// Deleting for good needs two required copies (the same rule as the CLI: <c>ConfigurationRetention</c>/<c>ConfigurationEdits</c>).
    /// With fewer the option is greyed out and <see cref="PermanentBlockedText"/> says why.
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPermanentBlocked))] private bool _permanentAllowed = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPermanentBlocked))] private string _permanentBlockedText = "";
    public bool HasPermanentBlocked => PermanentBlockedText.Length > 0;

    public void SetCopies(CopySummary copies)
    {
        PermanentAllowed = copies.PermanentAllowed;
        PermanentBlockedText = copies.PermanentAllowed ? "" : L10n.Format("Retention.PermBlocked", copies.RequiredCount);
    }

    partial void OnPermanentDeleteChanged(bool value) => Apply(a => a.PermanentDelete = value);

    private void Apply(Action<AccountItem> set)
    {
        if (_loading) return;
        foreach (var a in _selection) set(a);
        MixedText = "";
        _changed?.Invoke();
    }
}
