using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Microsoft.UI.Xaml;

namespace Mailgrove.App.Views;

/// <summary>Settings › About: the license files that ship next to the exe (C-02) and the update settings.</summary>
public sealed partial class SettingsPage
{
    private bool _updateTogglesReady;

    private void OpenNotices_Click(object sender, RoutedEventArgs e) => OpenDocument("THIRD-PARTY-NOTICES.md");
    private void OpenLicense_Click(object sender, RoutedEventArgs e) => OpenDocument("LICENSE.txt");

    private void OpenDocument(string fileName)
    {
        AboutStatus.Text = "";
        var path = AboutInfo.FindDocument(fileName);
        if (path is null) { AboutStatus.Text = L10n.Get("Settings.LicenseMissing"); return; }
        // Notepad on purpose: neither "LICENSE" nor ".md" has a registered program on most PCs.
        try { System.Diagnostics.Process.Start("notepad.exe", "\"" + path + "\""); }
        catch (Exception ex) { AboutStatus.Text = ex.Message; }
    }

    private void LoadUpdateSettings()
    {
        var prefs = App.GetService<UpdateController>().Preferences;
        AutoCheckToggle.IsOn = prefs.AutoCheck;
        AutoInstallToggle.IsOn = prefs.AutoInstall;
        AutoInstallToggle.IsEnabled = prefs.AutoCheck;
        _updateTogglesReady = true;
    }

    private void AutoCheck_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_updateTogglesReady) return;
        App.GetService<UpdateController>().SetAutoCheck(AutoCheckToggle.IsOn);
        AutoInstallToggle.IsEnabled = AutoCheckToggle.IsOn;
    }

    private void AutoInstall_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updateTogglesReady) App.GetService<UpdateController>().SetAutoInstall(AutoInstallToggle.IsOn);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        var updates = App.GetService<UpdateController>();
        CheckUpdatesButton.IsEnabled = false;
        UpdateStatus.Text = L10n.Get("Update.Checking");
        try
        {
            var outcome = await updates.CheckAsync(manual: true);   // an update opens the dialog
            UpdateStatus.Text = updates.DescribeOutcome(outcome) ?? "";
        }
        finally { CheckUpdatesButton.IsEnabled = true; }
    }
}
