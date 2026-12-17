using CommunityToolkit.Mvvm.ComponentModel;

namespace Mailgrove.App.Services;

/// <summary>UI-only preferences. In-memory for now; the integrator may persist them.</summary>
public sealed partial class UiPreferences : ObservableObject
{
    /// <summary>Closing the window hides it in the tray instead of exiting.</summary>
    [ObservableProperty] private bool _minimizeToTrayOnClose = true;
}
