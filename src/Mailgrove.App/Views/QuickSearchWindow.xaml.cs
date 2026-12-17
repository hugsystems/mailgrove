using Mailgrove.App.Helpers;
using System.Runtime.InteropServices;
using Mailgrove.App.ViewModels;
using Mailgrove.Links;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
using WinUIEx;

namespace Mailgrove.App.Views;

/// <summary>
/// The quick search window: small, borderless, Mica, centered near the top of the screen with the cursor, above other windows.
/// Enter opens the hit in the main app, Ctrl+Enter in Outlook, Esc and a click elsewhere close it.
/// </summary>
public sealed partial class QuickSearchWindow : Window
{
    private const double WidthDip = 700;
    private readonly Action<MessageListItem, string> _openInApp;
    private bool _keepOpen;   // capture mode: stays open although it never gets the focus
    private bool _visible;

    public QuickSearchViewModel ViewModel { get; }
    public string PlaceholderText => AppIdentity.QuickSearchPlaceholder;

    public QuickSearchWindow(QuickSearchViewModel viewModel, Action<MessageListItem, string> openInApp)
    {
        ViewModel = viewModel;
        _openInApp = openInApp;
        InitializeComponent();
        Title = AppIdentity.QuickSearchLabel;
        SystemBackdrop = new MicaBackdrop();

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;   // no taskbar button, not in Alt+Tab
        RoundCorners();

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) { if (_visible && !_keepOpen) HideWindow(); }
            else if (_visible) FocusQuery();   // the box takes the keyboard as soon as the window is active
        };
        // The very first time the content only loads when the window is shown: focus then, too.
        Root.Loaded += (_, _) => { if (_visible) FocusQuery(); };
        ViewModel.Hits.CollectionChanged += (_, _) => FitHeightSoon();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QuickSearchViewModel.StatusText) or nameof(QuickSearchViewModel.HasHits)) FitHeightSoon();
        };
    }

    public bool IsShown => _visible;

    public Brush StatusBrush(bool isError) => (Brush)Application.Current.Resources[isError ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush"];

    // ---- show / hide

    public void ShowAtTop()
    {
        ViewModel.Reset();
        PlaceTopCenter();
        AppWindow.Show();
        Activate();
        Helpers.ForegroundWindow.BringToFront(WindowNative.GetWindowHandle(this));
        _visible = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusQuery);
    }

    private void FocusQuery()
    {
        QueryBox.Focus(FocusState.Programmatic);
        QueryBox.Select(QueryBox.Text.Length, 0);   // caret at the end (the box is empty after Reset, so this is the start)
    }

    public void HideWindow()
    {
        if (!_visible) return;
        _visible = false;
        AppWindow.Hide();
    }

    /// <summary>--quicksearch "text" [--capture file]: shows the window with a search and, for a screenshot, renders only its own content.</summary>
    public async Task ShowForStartAsync(string text, string? captureFile)
    {
        _keepOpen = captureFile is not null;
        ShowAtTop();
        if (text.Length > 0)
        {
            ViewModel.Query = text;
            await ViewModel.SearchNowAsync();
            QueryBox.Select(QueryBox.Text.Length, 0);
        }
        if (captureFile is null) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            FitHeight();
            await Task.Delay(TimeSpan.FromSeconds(1.0));
            await Helpers.WindowCapture.SaveAsync(Root, captureFile);
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(captureFile + ".error.txt", ex.ToString()); } catch { }
        }
        App.MainWindow?.ExitApp();
    }

    // ---- keys and clicks

    private async void QueryBox_KeyDown(object sender, KeyRoutedEventArgs e) => await SafeAsync.RunAsync(() => QueryBox_KeyDownAsync(sender, e), "QueryBox_KeyDown");

    private async Task QueryBox_KeyDownAsync(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down: ViewModel.MoveSelection(1); e.Handled = true; break;
            case VirtualKey.Up: ViewModel.MoveSelection(-1); e.Handled = true; break;
            case VirtualKey.Escape: e.Handled = true; HideWindow(); break;
            case VirtualKey.Enter:
                e.Handled = true;
                var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
                await ActivateSelectionAsync(inOutlook: ctrl);
                break;
        }
    }

    private void HitList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MessageListItem item) OpenInApp(item);
    }

    private async Task ActivateSelectionAsync(bool inOutlook)
    {
        // Enter right after typing: the debounced search may not have run yet.
        if (ViewModel.ShownQuery != ViewModel.Query.Trim()) await ViewModel.SearchNowAsync();
        if (ViewModel.Selected is not { } item) return;
        if (inOutlook)
        {
            if (await ViewModel.OpenSelectedInOutlookAsync()) HideWindow();
        }
        else OpenInApp(item);
    }

    private void OpenInApp(MessageListItem item)
    {
        var query = ViewModel.ShownQuery;
        HideWindow();
        _openInApp(item, query);
    }

    // ---- size and position

    private void FitHeightSoon() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FitHeight);

    /// <summary>Scale of the screen the window is on right now (read from the window, not from XAML: XAML learns it later).</summary>
    private double Scale => GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;

    /// <summary>The window is exactly as high as its content: search box only, or with up to 8 hits and the status line.</summary>
    private void FitHeight()
    {
        Root.Measure(new Windows.Foundation.Size(WidthDip, double.PositiveInfinity));
        var height = Math.Ceiling(Root.DesiredSize.Height * Scale);
        AppWindow.Resize(new SizeInt32((int)Math.Ceiling(WidthDip * Scale), (int)height));
    }

    private void PlaceTopCenter()
    {
        GetCursorPos(out var cursor);
        var area = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest);
        // Move to the target screen first: the window then takes that screen's scale, and the size below is computed with it.
        AppWindow.Move(new PointInt32(area.WorkArea.X + 40, area.WorkArea.Y + 40));
        FitHeight();
        var width = (int)Math.Ceiling(WidthDip * Scale);
        var x = area.WorkArea.X + (area.WorkArea.Width - width) / 2;
        var y = area.WorkArea.Y + (int)(area.WorkArea.Height * 0.14);
        AppWindow.Move(new PointInt32(x, y));
    }

    private void RoundCorners()
    {
        // Windows 11: round corners for a window without frame (DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2).
        var preference = 2;
        DwmSetWindowAttribute(WindowNative.GetWindowHandle(this), 33, ref preference, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
