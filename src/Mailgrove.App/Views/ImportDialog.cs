using System.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Mailgrove.App.Views;

/// <summary>
/// The import dialog (U6) for "Import PST file…" in the settings and after the setup assistant: file, analysis with the estimated time, the
/// addresses found in the PST (selected, changeable), and an optional time range. <i>Add to queue</i> closes the dialog; the import runs in the
/// background (see <see cref="ImportQueueDialog"/>). It is no account: see <see cref="ImportViewModel"/>.
/// </summary>
public static class ImportDialog
{
    /// <summary>Shows the dialog. <paramref name="path"/> (a file chosen earlier) is analysed at once; otherwise the file picker opens first.</summary>
    /// <param name="demoStage">Screenshots (--import-dialog): "analysis" analyses a demo file and keeps the dialog open.</param>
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

        // ---- file
        var fileName = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var choose = new Button { Content = L10n.Get("Import.ChooseOther") };
        var fileRow = new Grid { ColumnSpacing = DialogLayout.FieldSpacing };
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fileRow.Children.Add(fileName);
        Grid.SetColumn(choose, 1); fileRow.Children.Add(choose);

        // ---- addresses: the ones found in the PST are selected; others can be ticked or added
        var addressList = new StackPanel { Spacing = 2 };
        var addressScroll = new ScrollViewer { Content = addressList, MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var addressHint = new TextBlock { Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        var addBox = new TextBox { PlaceholderText = L10n.Get("Import.AddAddressPlaceholder"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var addButton = new Button { Content = L10n.Get("Import.AddAddressButton") };
        var addRow = new Grid { ColumnSpacing = DialogLayout.FieldSpacing };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addRow.Children.Add(addBox);
        Grid.SetColumn(addButton, 1); addRow.Children.Add(addButton);
        var addresses = DialogLayout.Labelled(L10n.Get("Import.Address"), DialogLayout.Stack(addressHint, addressScroll, DialogLayout.Labelled(L10n.Get("Import.AddAddressLabel"), addRow)));

        // ---- analysis
        var mails = new TextBlock(); var size = new TextBlock(); var folders = new TextBlock();
        var estimate = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var analysis = DialogLayout.Labelled(L10n.Get("Import.AnalysisLabel"), DialogLayout.Lines(mails, size, folders, estimate));

        // ---- time range: collapsed, the whole file is the default
        var from = DialogLayout.DateField(L10n.Get("Import.RangeFrom"));
        var to = DialogLayout.DateField(L10n.Get("Import.RangeTo"));
        var rangeGrid = new Grid { ColumnSpacing = DialogLayout.FieldSpacing };
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rangeGrid.Children.Add(from);
        Grid.SetColumn(to, 1); rangeGrid.Children.Add(to);
        var rangeError = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = critical, Style = caption };
        var range = new Expander
        {
            Header = L10n.Get("Import.RangeExpander"), IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = DialogLayout.Stack(rangeGrid, new TextBlock { Text = L10n.Get("Import.RangeHint"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap }, rangeError),
        };

        ExpanderChevron.SetStaticGlyph(range, true);   // like every other expander of the app

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = secondary };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = critical };
        var note = new TextBlock { Text = L10n.Get("Import.QueueNote"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap };

        var content = DialogLayout.Stack(DialogLayout.Labelled(L10n.Get("Import.FileLabel"), fileRow), status, analysis, addresses, range, error, note);
        content.MinWidth = 480;   // the dialog is 548 px wide at most; 24 px padding on both sides leaves about 500

        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = root, Title = L10n.Get("Import.Title"), Content = new ScrollViewer { Content = content, MaxHeight = 600 },
            PrimaryButtonText = L10n.Get("Import.Start"), SecondaryButtonText = "", CloseButtonText = L10n.Get("Import.Cancel"), DefaultButton = ContentDialogButton.Primary,
        });

        var rebuilding = false;
        void RebuildAddresses()
        {
            rebuilding = true;
            addressList.Children.Clear();
            foreach (var o in vm.AddressOptions)
            {
                var box = new CheckBox { Content = o.Address, IsChecked = o.IsSelected, MinWidth = 0 };
                box.Checked += (_, _) => { if (!rebuilding) o.IsSelected = true; };
                box.Unchecked += (_, _) => { if (!rebuilding) o.IsSelected = false; };
                addressList.Children.Add(box);
            }
            rebuilding = false;
        }

        void Sync()
        {
            fileName.Text = vm.FileName;
            choose.Visibility = vm.IsBusy ? Visibility.Collapsed : Visibility.Visible;
            choose.Content = vm.Stage == ImportStage.Choose ? L10n.Get("Import.ChooseFile") : L10n.Get("Import.ChooseOther");
            var ready = vm.ShowAnalysis;
            analysis.Visibility = addresses.Visibility = range.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            mails.Text = vm.AnalysisMails; size.Text = vm.AnalysisSize; folders.Text = vm.AnalysisFolders; estimate.Text = vm.AnalysisEstimate;
            addressHint.Text = vm.AddressHintText;
            status.Text = vm.IsBusy ? L10n.Get("Import.Analyzing") : "";
            status.Visibility = vm.IsBusy ? Visibility.Visible : Visibility.Collapsed;
            error.Text = vm.ErrorText ?? ""; error.Visibility = string.IsNullOrEmpty(vm.ErrorText) ? Visibility.Collapsed : Visibility.Visible;
            rangeError.Text = vm.RangeProblem ?? ""; rangeError.Visibility = vm.RangeProblem is null ? Visibility.Collapsed : Visibility.Visible;
            dlg.PrimaryButtonText = vm.StartText;
            dlg.IsPrimaryButtonEnabled = vm.CanStart;
        }
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ImportViewModel.AddressHintText) || e.PropertyName == nameof(ImportViewModel.DetectedAddresses)) RebuildAddresses(); Sync(); };
        vm.AddressOptions.CollectionChanged += (_, _) => RebuildAddresses();
        RebuildAddresses();
        Sync();

        // "Add to queue" closes the dialog: the import runs in the background.
        dlg.PrimaryButtonClick += async (_, a) =>
        {
            a.Cancel = true;
            await SafeAsync.RunAsync(vm.StartAsync, "ImportStart");
            if (vm.Enqueued) dlg.Hide();
        };
        choose.Click += async (_, _) => { if (await PickFileAsync() is { } p) await vm.SetFileAsync(p); };
        void AddAddress() { if (vm.TryAddAddress(addBox.Text)) { addBox.Text = ""; } Sync(); }
        addButton.Click += (_, _) => AddAddress();
        addBox.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; AddAddress(); } };
        from.DateChanged += (_, a) => { vm.RangeFrom = a.NewDate; Sync(); };
        to.DateChanged += (_, a) => { vm.RangeTo = a.NewDate; Sync(); };

        if (path is not null) _ = vm.SetFileAsync(path);
        if (demoStage is not null) _ = RunDemoAsync(vm);
        CaptureOverlay.Current = demoStage is null ? null : dlg;
        try { await dlg.ShowAsync(); }
        finally { CaptureOverlay.Current = null; }
    }

    /// <summary>--import-dialog analysis (only with --demo): analyses a stand-in file, so the dialog is photographed with its addresses.</summary>
    private static async Task RunDemoAsync(ImportViewModel vm)
    {
        // a small stand-in file; the demo service never reads it
        var demoDir = Path.Combine(Path.GetTempPath(), "mailgrove-demo");
        Directory.CreateDirectory(demoDir);
        var demoFile = Path.Combine(demoDir, "archive-2019.pst");
        if (!File.Exists(demoFile)) File.WriteAllText(demoFile, "demo");
        await vm.SetFileAsync(demoFile);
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
