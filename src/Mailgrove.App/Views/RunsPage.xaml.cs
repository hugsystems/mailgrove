using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mailgrove.App.Views;

public sealed partial class RunsPage : Page
{
    public RunsViewModel ViewModel { get; } = App.GetService<RunsViewModel>();
    public RunsPage() { InitializeComponent(); }
    private async void Page_Loaded(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => Page_LoadedAsync(sender, e), "Page_Loaded");

    private async Task Page_LoadedAsync(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshAsync();
        // --demo-audit (only with --demo): the GoBD log with example entries (screenshots)
        if (!App.StartArgs.ContainsKey("demo") || !App.StartArgs.ContainsKey("demo-audit")) return;
        FilterBar.SelectedItem = AuditFilterItem;
        var day = new DateTimeOffset(2026, 12, 28, 2, 14, 0, TimeSpan.Zero);
        foreach (var name in new[] { "archiveRun", "dedup", "verification", "settingsChange", "gobdOn" })
        {
            var key = "Audit.Event." + name;   // one key per event, as in RunsViewModel
            ViewModel.AuditLines.Add(new AuditRow(L10n.Format("Runs.AuditLine", day.ToString("g", Formatting.Culture), L10n.Get(key), "example", "OFFICE-PC"), ""));
            day = day.AddHours(-7);
        }
        ViewModel.AuditIsEmpty = false;
    }
    private void Filter_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => ViewModel.ShowAudit = ReferenceEquals(sender.SelectedItem, AuditFilterItem);

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => Refresh_ClickAsync(sender, e), "Refresh_Click");

    private async Task Refresh_ClickAsync(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();
}
