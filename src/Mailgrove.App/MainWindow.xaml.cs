using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinUIEx;

namespace Mailgrove.App;

public sealed partial class MainWindow : WindowEx
{
    private readonly UiPreferences _prefs = App.GetService<UiPreferences>();
    private TrayController? _tray;
    private bool _exiting;

    public MainViewModel ViewModel { get; } = App.GetService<MainViewModel>();
    private OnboardingViewModel? _onboarding;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();                // Mica; follows system light/dark
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "mailgrove.ico");
        if (File.Exists(ico)) AppWindow.SetIcon(ico);        // window / taskbar / Alt+Tab icon
        AppWindow.Closing += OnClosing;
        ViewModel.Archive.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModel.Archive.SearchPlaceholder)) SearchBox.PlaceholderText = ViewModel.Archive.SearchPlaceholder;
            // U6: the advanced search panel writes its operators into the box (programmatic text does not raise a user-input search)
            if (e.PropertyName == nameof(ViewModel.Archive.SearchText) && SearchBox.Text != ViewModel.Archive.SearchText) SearchBox.Text = ViewModel.Archive.SearchText;
        };
        AdvancedButton.Flyout = AdvancedSearchFlyout.Create(ViewModel.Archive);
        ToolTipService.SetToolTip(SearchBox, L10n.Get("Adv.SearchTip"));
        ToolTipService.SetToolTip(ImportQueueButton, L10n.Get("Queue.OpenTip"));
        SizeChanged += (_, _) => UpdateRightInset();
        // "Check for updates…" only where there is something to update: a normal run of an installed copy.
        Action? checkForUpdates = App.IsIsolatedRun ? null : () => _ = App.GetService<UpdateController>().CheckFromTrayAsync();
        _tray = new TrayController(this, ViewModel, () => App.GetService<IQuickSearchService>().Show(), checkForUpdates);
    }

    // ---- Einrichtungsassistent

    /// <summary>
    /// Shows the first-start assistant over the archive: at the first start and while there is no account (until it was skipped), with
    /// --onboarding, and from the settings ("Einrichtungsassistent erneut starten"). <paramref name="step"/> jumps to a step (screenshots).
    /// </summary>
    public async Task ShowOnboardingAsync(OnboardingStep step = OnboardingStep.Storage)
    {
        _onboarding ??= App.GetService<OnboardingViewModel>();
        _onboarding.Closed -= OnOnboardingClosed;
        _onboarding.Closed += OnOnboardingClosed;
        ViewModel.BeginSetup(_onboarding);
        _onboarding.Reset();
        if (App.StartArgs.ContainsKey("demo")) _onboarding.LocalPath = Services.Fakes.FakeSettingsService.ExampleLocalPath;
        OnboardingHost.Visibility = Visibility.Visible;
        StatusBar.Visibility = Visibility.Collapsed;   // no "Last run … Archive now" behind the setup
        DispatcherQueue.TryEnqueue(async () => { await Task.Delay(250); OnboardingHost.FocusFirstInput(); });   // the focus belongs to the setup, not to the search box
        if (step != OnboardingStep.Storage)
        {
            // a later step needs what the earlier ones show (the account list)
            if (App.StartArgs.ContainsKey("onboarding-network")) await _onboarding.SetNetworkPathAsync(@"\\nas\archive\mailgrove");
            await _onboarding.LoadSuggestionsAsync();
            if (App.StartArgs.ContainsKey("onboarding-manual")) _onboarding.AddManualImap();
            if (App.StartArgs.ContainsKey("onboarding-expand") && _onboarding.Accounts.FirstOrDefault() is { } first) first.IsExpanded = true;
            _onboarding.GoTo(step);
        }
        else if (App.StartArgs.ContainsKey("onboarding-network")) _ = _onboarding.SetNetworkPathAsync(@"\\nas\archive\mailgrove");
    }

    private async void OnOnboardingClosed(object? sender, OnboardingResult result)
    {
        OnboardingHost.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Visible;
        if (Nav.SelectedItem != Nav.MenuItems[0]) Nav.SelectedItem = Nav.MenuItems[0];
        // Accounts and settings changed: reload the tree. A started first run shows its progress in the status bar.
        await ViewModel.Archive.InitializeAsync();
        // PST files chosen for a one-time import in the assistant: the import dialog for each (the setup is saved, so the storage is known).
        if (result.ImportPaths is { Count: > 0 } paths && Content?.XamlRoot is { } root)
            foreach (var path in paths)
            {
                await ImportDialog.ShowAsync(root, path);
                await ViewModel.Archive.InitializeAsync();
            }
    }

    public void ShowAndActivate()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        Helpers.ForegroundWindow.BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    /// <summary>The tray icon stays away while the window is hidden (started with --tray, or closed before the icon was lost): minimized in the taskbar it can be reached.</summary>
    public void ShowInTaskbarIfHidden()
    {
        if (!_exiting && !AppWindow.IsVisible && !App.StartArgs.ContainsKey("quicksearch") && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
    }

    /// <summary>Completed when the archive page has loaded its folder tree (needed to resolve the account of a link).</summary>
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// A link or --search arrived (start, or handed over by a later start): window to the front, archive page, search box and
    /// account filter filled from the link, search started. An empty link only brings the window forward and focuses the search box.
    /// </summary>
    public async Task ApplyActivationAsync(Mailgrove.Links.ActivationRequest request)
    {
        ShowAndActivate();
        await _ready.Task;
        if (Nav.SelectedItem != Nav.MenuItems[0]) Nav.SelectedItem = Nav.MenuItems[0];
        var link = request.ToSearchLink();
        if (link is null || link.IsEmpty)
        {
            FocusSearchBox();
            return;
        }
        SearchBox.Text = Mailgrove.Links.SearchLinks.ToSearchText(link);
        await ViewModel.Archive.ApplyLinkAsync(link);
    }

    /// <summary>Quick search "Enter": shows the hit in the main window (same search text, hit selected).</summary>
    public async Task ShowMessageAsync(string searchText, string sha256)
    {
        ShowAndActivate();
        await _ready.Task;
        if (Nav.SelectedItem != Nav.MenuItems[0]) Nav.SelectedItem = Nav.MenuItems[0];
        SearchBox.Text = searchText;
        await ViewModel.Archive.ShowMessageAsync(searchText, sha256);
    }

    private void FocusSearchBox()
    {
        SearchBox.Focus(FocusState.Programmatic);
        // Select the text so that typing replaces the old search.
        if (SearchBox.Text.Length > 0 && FindTextBox(SearchBox) is { } box) box.SelectAll();
    }

    private static TextBox? FindTextBox(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBox tb) return tb;
            if (FindTextBox(child) is { } nested) return nested;
        }
        return null;
    }

    public void ExitApp()
    {
        _exiting = true;
        _tray?.Dispose();
        ReleaseQuickSearch();
        ViewModel.StopStorageChecks();
        // Drops the SMB connections this app made for status checks (the user's own Windows connections stay).
        (App.GetService<IStorageService>() as IDisposable)?.Dispose();
        Application.Current.Exit();
    }

    private void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        // Without a tray icon a hidden window could not be reached any more: closing ends the app then.
        if (!_exiting && _tray?.HidesOnClose(_prefs.MinimizeToTrayOnClose) == true)
        {
            args.Cancel = true;
            AppWindow.Hide();
            return;
        }
        _exiting = true;
        _tray?.Dispose();
        ReleaseQuickSearch();
    }

    /// <summary>Releases the global hotkey and closes the (hidden) quick search window, which would otherwise keep the process alive.</summary>
    private static void ReleaseQuickSearch() => (App.GetService<IQuickSearchService>() as IDisposable)?.Dispose();

    private void UpdateRightInset()
    {
        // Keep the title bar content clear of the caption buttons.
        if (Content?.XamlRoot is { } root)
            RightInsetColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / root.RasterizationScale + 8);
    }

    private async void Nav_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateRightInset();
        var page = App.StartArgs.GetValueOrDefault("page", "archive");
        Nav.SelectedItem = page switch
        {
            "runs" => Nav.MenuItems[1],
            "settings" => Nav.SettingsItem,
            _ => Nav.MenuItems[0],
        };
        if (App.StartArgs.TryGetValue("search", out var s) && !App.StartRequest.HasWork) { SearchBox.Text = s; ViewModel.Archive.SearchText = s; }
        await ViewModel.Archive.InitializeAsync();
        _ready.TrySetResult();
        var settings = App.GetService<ISettingsService>();
        if (App.StartArgs.TryGetValue("onboarding", out _) || OnboardingViewModel.ShouldShow(settings.Current))
            await ShowOnboardingAsync(int.TryParse(App.StartArgs.GetValueOrDefault("onboarding-step"), out var n) && n is >= 0 and < OnboardingViewModel.StepCount ? (OnboardingStep)n : OnboardingStep.Storage);
        // --demo-restore (only with --demo): the assistant at "Restore an existing archive" with a found archive (screenshots)
        if (App.StartArgs.ContainsKey("demo") && App.StartArgs.ContainsKey("demo-restore")) { await ShowRestoreAsync(); _onboarding?.Restore.ShowDemo(); }
        // Started with a link (e.g. the first click in Outlook while the app was not running): apply it now that the tree is known.
        if (App.StartRequest.HasWork && App.StartRequest.ToSearchLink() is { } startLink && !startLink.IsEmpty)
        {
            SearchBox.Text = Mailgrove.Links.SearchLinks.ToSearchText(startLink);
            await ViewModel.Archive.ApplyLinkAsync(startLink);
        }
        if (App.StartArgs.TryGetValue("select", out var sel) && int.TryParse(sel, out var idx)
            && ViewModel.Archive.Results is { } r && idx < r.Count)
            ViewModel.Archive.SelectedMessage = r[idx];
        // --adv-search (demo, screenshots): the advanced search panel open; --queue-dialog: the import queue (the dialog sets itself up for the capture)
        if (App.StartArgs.ContainsKey("adv-search"))
            DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(1200);
                if (AdvancedButton.Flyout is Flyout flyout)
                {
                    flyout.ShowAt(AdvancedButton);
                    await Task.Delay(500);
                    CaptureOverlay.Dim = false;
                    CaptureOverlay.Current = flyout.Content as FrameworkElement;
                }
            });
        if (App.StartArgs.ContainsKey("queue-dialog") && Content?.XamlRoot is { } queueRoot)
            DispatcherQueue.TryEnqueue(async () => { await Task.Delay(900); await ImportQueueDialog.ShowAsync(queueRoot); });
        if (App.StartArgs.TryGetValue("capture", out var file) && file.Length > 0)
            _ = CaptureAndExitAsync(file);
    }

    /// <summary>--capture &lt;png&gt; [--capture-delay seconds]: render the window content to a PNG after loading, then exit (see WindowCapture).</summary>
    private async Task CaptureAndExitAsync(string file)
    {
        var seconds = App.StartArgs.TryGetValue("capture-delay", out var d) && double.TryParse(d, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 5;
        try
        {
            // 1400 x 900 device-independent pixels (AppWindow.Resize takes physical pixels): same layout on every display scale.
            var dpiScale = Content.XamlRoot?.RasterizationScale ?? 1.0;
            // --capture-size 1000x760: another window size, for layouts at the minimum width.
            var size = App.StartArgs.GetValueOrDefault("capture-size", "").Split('x');
            int width = 1400, height = 900;
            if (size.Length == 2 && int.TryParse(size[0], out var cw) && int.TryParse(size[1], out var ch)) (width, height) = (cw, ch);
            AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(width * dpiScale), (int)Math.Round(height * dpiScale)));
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            double? captureScale = App.StartArgs.TryGetValue("capture-scale", out var cs) && double.TryParse(cs, System.Globalization.CultureInfo.InvariantCulture, out var f) && f > 0 ? f : null;
            await Helpers.WindowCapture.SaveAsync((FrameworkElement)Content, file, captureScale);
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(file + ".error.txt", ex.ToString()); } catch { }
        }
        ExitApp();
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        Type page;
        if (args.IsSettingsSelected) page = typeof(SettingsPage);
        else page = (args.SelectedItemContainer?.Tag as string) switch { "runs" => typeof(RunsPage), _ => typeof(ArchivePage) };
        if (ContentFrame.CurrentSourcePageType != page) ContentFrame.Navigate(page);
    }

    private async void ImportQueue_Click(object sender, RoutedEventArgs e)
    {
        if (Content?.XamlRoot is { } root) await SafeAsync.RunAsync(() => ImportQueueDialog.ShowAsync(root), "ImportQueue_Click");
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        if (Nav.SelectedItem != Nav.MenuItems[0]) Nav.SelectedItem = Nav.MenuItems[0];
        ViewModel.Archive.SearchText = sender.Text; // debounced (250 ms) inside the view model
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _ = ViewModel.Archive.SearchNowAsync();
    }

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!ViewModel.ShowSearch) return;   // during the setup; it would also change the page behind it
        if (Nav.SelectedItem != Nav.MenuItems[0]) Nav.SelectedItem = Nav.MenuItems[0];
        SearchBox.Focus(FocusState.Keyboard);
    }
}
