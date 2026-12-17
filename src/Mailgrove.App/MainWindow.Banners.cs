using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;

namespace Mailgrove.App;

/// <summary>The recovery banners above the archive (RC1: "Deleting is paused after the restore", D-03: "settings.json is damaged").</summary>
public sealed partial class MainWindow
{
    public RecoveryBannersViewModel Banners { get; } = CreateBanners();

    private static RecoveryBannersViewModel CreateBanners()
    {
        // --banner restore|settings: shows one banner without the real situation behind it (screenshots with --demo).
        if (App.StartArgs.TryGetValue("banner", out var which)) RecoveryBannersViewModel.ForcedBanner = which;
        return new RecoveryBannersViewModel(App.GetService<ISettingsService>(), App.GetService<IRunService>());
    }

    /// <summary>Opens the assistant directly at "Restore an existing archive" (Settings › Advanced, and --restore for screenshots).</summary>
    public async Task ShowRestoreAsync()
    {
        await ShowOnboardingAsync();
        _onboarding?.StartRestore();
    }

    private async void RestoreSettings_Click(object sender, RoutedEventArgs e)
    {
        await Banners.RestoreSettingsAsync();
        // The settings are back: the tree and the status bar follow them.
        await ViewModel.Archive.InitializeAsync();
    }

    private void TurnDeletingOn_Click(object sender, RoutedEventArgs e) => Banners.LiftDeletePause();
}
