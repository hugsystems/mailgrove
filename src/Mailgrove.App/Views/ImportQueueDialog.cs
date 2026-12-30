using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace Mailgrove.App.Views;

/// <summary>
/// The import queue (U6), opened from the status bar: the import that runs with its progress (done of total, size, time left) and the waiting
/// ones in order, each with Pause/Resume and Cancel or Remove. It reads the queue file once a second; the imports themselves run in the
/// background, also when this window is closed.
/// </summary>
public static class ImportQueueDialog
{
    private const string RowTemplate = """
        <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
          <Grid Padding='0,12' RowSpacing='4' ColumnSpacing='12'>
            <Grid.RowDefinitions>
              <RowDefinition Height='Auto' /><RowDefinition Height='Auto' /><RowDefinition Height='Auto' /><RowDefinition Height='Auto' /><RowDefinition Height='Auto' />
            </Grid.RowDefinitions>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width='Auto' /><ColumnDefinition Width='*' /><ColumnDefinition Width='Auto' />
            </Grid.ColumnDefinitions>
            <TextBlock Text='{Binding PlaceText}' Grid.RowSpan='2' VerticalAlignment='Top' Foreground='{ThemeResource TextFillColorSecondaryBrush}' MinWidth='16' />
            <TextBlock Text='{Binding Name}' Grid.Column='1' FontWeight='SemiBold' TextTrimming='CharacterEllipsis' />
            <TextBlock Text='{Binding StateText}' Grid.Column='2' FontSize='12' Foreground='{ThemeResource TextFillColorSecondaryBrush}' />
            <TextBlock Text='{Binding AddressText}' Grid.Row='1' Grid.Column='1' Grid.ColumnSpan='2' FontSize='12' Foreground='{ThemeResource TextFillColorSecondaryBrush}' TextTrimming='CharacterEllipsis' />
            <ProgressBar x:Name='Bar' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' Grid.Row='2' Grid.Column='1' Grid.ColumnSpan='2' Minimum='0' Maximum='100' Value='{Binding Percent}' Opacity='{Binding BarOpacity}' />
            <TextBlock Text='{Binding DetailText}' Grid.Row='3' Grid.Column='1' Grid.ColumnSpan='2' FontSize='12' Foreground='{ThemeResource TextFillColorSecondaryBrush}' TextWrapping='Wrap' />
            <StackPanel Grid.Row='4' Grid.Column='1' Grid.ColumnSpan='2' Orientation='Horizontal' Spacing='8' HorizontalAlignment='Right' Margin='0,4,0,0'>
              <Button Content='{Binding PauseResumeText}' Command='{Binding PauseOrResumeImportCommand}' />
              <Button Content='{Binding CancelText}' Command='{Binding CancelImportCommand}' />
            </StackPanel>
          </Grid>
        </DataTemplate>
        """;

    public static async Task ShowAsync(XamlRoot root)
    {
        var vm = App.GetService<ImportQueueViewModel>();
        vm.Refresh();
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        var list = new ListView { ItemsSource = vm.Items, SelectionMode = ListViewSelectionMode.None, MaxHeight = 420, ItemTemplate = (DataTemplate)XamlReader.Load(RowTemplate) };
        var empty = new TextBlock { Text = L10n.Get("Queue.Empty"), Foreground = secondary };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var note = new TextBlock { Text = L10n.Get("Queue.Note"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        var error = new TextBlock { Style = caption, Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var content = DialogLayout.Stack(status, list, empty, error, note);
        content.MinWidth = 480;

        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = root, Title = L10n.Get("Queue.Title"), Content = new ScrollViewer { Content = content, MaxHeight = 560 },
            CloseButtonText = L10n.Get("Import.Close"), DefaultButton = ContentDialogButton.Close,
        });

        void Sync()
        {
            status.Text = vm.StatusLine;
            status.FontWeight = vm.IsDamaged ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold;   // a notice of several lines, not a heading
            status.Visibility = vm.StatusLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = vm.HasItems ? Visibility.Collapsed : Visibility.Visible;
            list.Visibility = vm.HasItems ? Visibility.Visible : Visibility.Collapsed;
            error.Text = vm.ErrorText;
            error.Visibility = vm.ErrorText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        // The view model lives as long as the app: without the unsubscribe below it would keep every dialog that was ever opened.
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Sync();
        vm.PropertyChanged += OnChanged;
        Sync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => vm.Refresh();
        timer.Start();
        CaptureOverlay.Current = App.StartArgs.ContainsKey("queue-dialog") ? dlg : null;
        try { await dlg.ShowAsync(); }
        finally { timer.Stop(); vm.PropertyChanged -= OnChanged; CaptureOverlay.Current = null; }
    }
}
