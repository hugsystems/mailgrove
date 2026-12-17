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

    private async Task Page_LoadedAsync(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();
    private void Filter_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => ViewModel.ShowAudit = ReferenceEquals(sender.SelectedItem, AuditFilterItem);

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => Refresh_ClickAsync(sender, e), "Refresh_Click");

    private async Task Refresh_ClickAsync(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();
}
