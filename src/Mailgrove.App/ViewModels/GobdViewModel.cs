using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;

namespace Mailgrove.App.ViewModels;

/// <summary>
/// The "GoBD mode" card of the settings page (W4/P4). Same rules as <c>mailgrove gobd on|off</c> (<see cref="GobdService"/>): 6, 8 or 10 years,
/// turning off only stops new protection, existing locks stay and the period cannot be shortened. It saves by itself with its own buttons:
/// turning on is a deliberate act (it cannot be undone for mails already archived), so it is not a toggle that flips by accident.
/// Mailgrove is not certified: the notice says so.
/// </summary>
public sealed partial class GobdViewModel : ObservableObject
{
    private readonly ISettingsService _settings;

    public GobdViewModel(ISettingsService settings)
    {
        _settings = settings;
        Refresh();
    }

    /// <summary>The choices of the period, in the order of <see cref="YearsIndex"/>.</summary>
    public IReadOnlyList<string> YearsChoices { get; } = GobdSettings.AllowedRetentionYears.Select(y => L10n.Format("Gobd.YearsItem", y)).ToList();

    public string Title => L10n.Get("Gobd.Title");
    public string Info => L10n.Get("Gobd.Info");
    public string Notice => L10n.Get("Gobd.Notice");
    public string YearsLabel => L10n.Get("Gobd.YearsLabel");
    public string TurnOnText => L10n.Get("Gobd.TurnOn");
    public string TurnOffText => L10n.Get("Gobd.TurnOff");

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _locksStay;
    [ObservableProperty] private int _yearsIndex = GobdSettings.AllowedRetentionYears.Count - 1;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isBusy;

    public bool CanTurnOn => !IsOn && !IsBusy;
    public bool CanTurnOff => IsOn && !IsBusy;
    /// <summary>The period can be chosen only while it is off (once on, it can be extended by turning on again after off; never shortened).</summary>
    public bool CanChooseYears => !IsOn && !IsBusy;
    public bool HasError => ErrorText.Length > 0;

    partial void OnIsOnChanged(bool value) { OnPropertyChanged(nameof(CanTurnOn)); OnPropertyChanged(nameof(CanTurnOff)); OnPropertyChanged(nameof(CanChooseYears)); }
    partial void OnIsBusyChanged(bool value) { OnPropertyChanged(nameof(CanTurnOn)); OnPropertyChanged(nameof(CanTurnOff)); OnPropertyChanged(nameof(CanChooseYears)); }
    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    public int SelectedYears => GobdSettings.AllowedRetentionYears[Math.Clamp(YearsIndex, 0, GobdSettings.AllowedRetentionYears.Count - 1)];

    /// <summary>Reads the current settings into the card.</summary>
    public void Refresh()
    {
        var g = _settings.Current.GobdMode;
        IsOn = g.Enabled;
        LocksStay = !g.Enabled && g.LockActive;
        var index = GobdSettings.AllowedRetentionYears.ToList().IndexOf(g.RetentionYears);
        YearsIndex = index >= 0 ? index : GobdSettings.AllowedRetentionYears.Count - 1;
        StatusText = g.Enabled ? L10n.Format("Gobd.StatusOn", g.RetentionYears)
            : g.LockActive ? L10n.Format("Gobd.StatusOffLocks", g.RetentionYears)
            : L10n.Get("Gobd.StatusOff");
    }

    /// <summary>Asks before turning on (the lock cannot be undone for archived mails). Set by the settings page; null (tests) means yes.</summary>
    public Func<string, Task<bool>>? ConfirmTurnOn { get; set; }

    [RelayCommand]
    private async Task TurnOnAsync()
    {
        if (ConfirmTurnOn is not null && !await ConfirmTurnOn(Mailgrove.Localization.Loc.Format("Gobd.ConfirmOn", SelectedYears))) return;
        await ApplyAsync(on: true);
    }

    [RelayCommand]
    private Task TurnOffAsync() => ApplyAsync(on: false);

    public async Task ApplyAsync(bool on)
    {
        ErrorText = "";
        IsBusy = true;
        try
        {
            var before = _settings.Current;
            AppSettings after;
            try { after = on ? GobdService.TurnOn(before, SelectedYears, DateTimeOffset.UtcNow) : GobdService.TurnOff(before, DateTimeOffset.UtcNow); }
            catch (GobdException ex) { ErrorText = ex.Message; return; }

            if (!on) await Task.Run(() => GobdService.RecordOff(before));
            await _settings.SaveAsync(after, CancellationToken.None);
            if (on) await Task.Run(() => GobdService.Activate(after));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = L10n.Format("Gobd.Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }
}
