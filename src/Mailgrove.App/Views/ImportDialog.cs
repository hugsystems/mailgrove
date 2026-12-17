using System.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Mailgrove.App.Views;

/// <summary>
/// The import dialog (U1) for "Import PST file…" in the settings and after the setup assistant: file and address, analysis with the
/// estimated time, progress with pause and cancel, result. It is no account: see <see cref="ImportViewModel"/>.
/// </summary>
public static class ImportDialog
{
    /// <summary>Shows the dialog. <paramref name="path"/> (a file chosen earlier) is analysed at once; otherwise the file picker opens first.</summary>
    /// <param name="demoStage">Screenshots (--import-dialog): "analysis", "progress" or "result" runs the demo service that far and keeps the dialog open.</param>
    public static async Task ShowAsync(XamlRoot root, string? path = null, string? demoStage = null)
    {
        var vm = new ImportViewModel(App.GetService<IImportService>(), App.GetService<ISettingsService>());
        if (path is null && demoStage is null)
        {
            path = await PickFileAsync();
            if (path is null) return;
        }

        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var critical = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        // ---- file and address
        var fileName = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var choose = new Button { Content = L10n.Get("Import.ChooseOther") };
        var fileRow = new Grid { ColumnSpacing = DialogLayout.FieldSpacing };
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fileRow.Children.Add(fileName);
        Grid.SetColumn(choose, 1); fileRow.Children.Add(choose);

        var address = new ComboBox
        {
            Header = L10n.Get("Import.Address"), IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = vm.Addresses, SelectedItem = vm.SelectedAddress,
        };
        var addressHint = new TextBlock { Text = L10n.Get("Import.AddressHint"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap };

        // ---- analysis
        var mails = new TextBlock(); var size = new TextBlock(); var folders = new TextBlock();
        var estimate = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        // labelled like the dropdown above (label, 8 px, content) and with the same line spacing as the other blocks
        var analysis = DialogLayout.Labelled(L10n.Get("Import.AnalysisLabel"),
            DialogLayout.Lines(mails, size, folders, estimate));

        // ---- progress
        var bar = new ProgressBar { Minimum = 0, Maximum = 100 };
        var progressText = new TextBlock(); var sizeText = new TextBlock { Style = caption, Foreground = secondary };
        var timeRow = new Grid { ColumnSpacing = DialogLayout.FieldSpacing };
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var elapsed = new TextBlock { Style = caption, Foreground = secondary };
        var remaining = new TextBlock { Style = caption, Foreground = secondary };
        timeRow.Children.Add(elapsed); Grid.SetColumn(remaining, 1); timeRow.Children.Add(remaining);
        var progress = DialogLayout.Stack(bar, new StackPanel { Spacing = 2, Children = { progressText, sizeText } }, timeRow);

        // ---- result
        var resultNew = new TextBlock(); var resultAlready = new TextBlock(); var resultSkipped = new TextBlock();
        var skippedList = new ListView { ItemsSource = vm.Skipped, SelectionMode = ListViewSelectionMode.None, MaxHeight = 140 };
        // what was skipped and why: the item, and the reason in small text below
        skippedList.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><StackPanel Margin='0,4' Spacing='2'>" +
            "<TextBlock Text='{Binding Item}' TextWrapping='Wrap' />" +
            "<TextBlock Text='{Binding Reason}' TextWrapping='Wrap' FontSize='12' Opacity='0.7' />" +
            "</StackPanel></DataTemplate>");
        var result = DialogLayout.Stack(DialogLayout.Lines(resultNew, resultAlready, resultSkipped), skippedList);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = secondary };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = critical };
        var note = new TextBlock { Text = L10n.Get("Import.Note"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap };

        var content = DialogLayout.Stack(DialogLayout.Labelled(L10n.Get("Import.FileLabel"), fileRow), address, addressHint, status, analysis, progress, result, error, note);
        content.MinWidth = 480;   // the dialog is 548 px wide at most; 24 px padding on both sides leaves about 500

        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = root, Title = L10n.Get("Import.Title"), Content = new ScrollViewer { Content = content, MaxHeight = 560 },
            PrimaryButtonText = L10n.Get("Import.Start"), SecondaryButtonText = "", CloseButtonText = L10n.Get("Import.Cancel"), DefaultButton = ContentDialogButton.Primary,
        });

        void Sync()
        {
            fileName.Text = vm.FileName;
            choose.Visibility = vm.IsBusy || vm.Stage is ImportStage.Paused ? Visibility.Collapsed : Visibility.Visible;
            choose.Content = vm.Stage == ImportStage.Choose ? L10n.Get("Import.ChooseFile") : L10n.Get("Import.ChooseOther");
            address.IsEnabled = vm.Stage is ImportStage.Choose or ImportStage.Ready;
            analysis.Visibility = vm.ShowAnalysis && vm.HasMails ? Visibility.Visible : Visibility.Collapsed;
            mails.Text = vm.AnalysisMails; size.Text = vm.AnalysisSize; folders.Text = vm.AnalysisFolders; estimate.Text = vm.AnalysisEstimate;
            progress.Visibility = vm.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            bar.Value = vm.Percent; progressText.Text = vm.ProgressText; sizeText.Text = vm.SizeText; elapsed.Text = vm.ElapsedText; remaining.Text = vm.RemainingText;
            result.Visibility = vm.ShowResult && vm.Stage != ImportStage.Failed ? Visibility.Visible : Visibility.Collapsed;
            resultNew.Text = L10n.Format("Import.ResultNew", vm.NewCount.ToString("N0", Mailgrove.Localization.Loc.Culture));
            resultAlready.Text = L10n.Format("Import.ResultAlready", vm.AlreadyCount.ToString("N0", Mailgrove.Localization.Loc.Culture));
            resultSkipped.Text = L10n.Format("Import.ResultSkipped.Other", vm.Skipped.Count.ToString("N0", Mailgrove.Localization.Loc.Culture));
            resultSkipped.Visibility = skippedList.Visibility = vm.HasSkipped ? Visibility.Visible : Visibility.Collapsed;
            status.Text = vm.StatusText; status.Visibility = vm.StatusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            error.Text = vm.ErrorText ?? ""; error.Visibility = string.IsNullOrEmpty(vm.ErrorText) ? Visibility.Collapsed : Visibility.Visible;
            dlg.PrimaryButtonText = vm.StartText;
            dlg.IsPrimaryButtonEnabled = vm.CanStart;
            dlg.SecondaryButtonText = vm.CanPause ? L10n.Get("Import.Pause") : "";
            dlg.CloseButtonText = vm.CanCancel ? L10n.Get("Import.Cancel") : L10n.Get("Import.Close");
        }
        vm.PropertyChanged += (_, _) => Sync();
        vm.Skipped.CollectionChanged += (_, _) => Sync();
        Sync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => vm.Tick();
        timer.Start();

        // The buttons do not close the dialog while an import is going on; Primary starts, Pause stops (Continue resumes), Cancel stops.
        dlg.PrimaryButtonClick += async (_, a) => { a.Cancel = true; await SafeAsync.RunAsync(vm.StartAsync, "ImportStart"); };
        dlg.SecondaryButtonClick += (_, a) => { a.Cancel = true; vm.Pause(); };
        dlg.CloseButtonClick += (_, a) => { if (vm.CanCancel) { a.Cancel = true; vm.Cancel(); } };
        choose.Click += async (_, _) => { if (await PickFileAsync() is { } p) await vm.SetFileAsync(p); };
        address.SelectionChanged += (_, _) => { if (address.SelectedItem is AddressChoice c) vm.SelectedAddress = c; };
        address.TextSubmitted += (_, a) => { if (vm.TrySetCustomAddress(a.Text)) { address.SelectedItem = vm.SelectedAddress; a.Handled = true; } else Sync(); };

        if (path is not null) _ = vm.SetFileAsync(path);
        if (demoStage is not null) _ = RunDemoAsync(vm, demoStage);
        CaptureOverlay.Current = demoStage is null ? null : dlg;
        try { await dlg.ShowAsync(); }
        finally
        {
            timer.Stop();
            CaptureOverlay.Current = null;
            if (vm.IsBusy) vm.Cancel();   // the window was closed during a run: stop it, it continues next time
        }
    }

    /// <summary>--import-dialog analysis|progress|result (only with --demo): drives the demo service to the state that is photographed.</summary>
    private static async Task RunDemoAsync(ImportViewModel vm, string stage)
    {
        // a small stand-in file, so that the entry can be made; the demo service never reads it
        var demoDir = Path.Combine(Path.GetTempPath(), "mailgrove-demo");
        Directory.CreateDirectory(demoDir);
        var demoFile = Path.Combine(demoDir, "archive-2016.pst");
        if (!File.Exists(demoFile)) File.WriteAllText(demoFile, "demo");
        await vm.SetFileAsync(demoFile);
        vm.TrySetCustomAddress(Mailgrove.App.Services.Fakes.FakeData.OwnAddress);
        if (stage == "analysis") return;
        _ = vm.StartAsync();
    }

    private static async Task<string?> PickFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pst");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }
}
