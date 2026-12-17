using Mailgrove.Localization;
using System.Collections.Specialized;
using System.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Pickers;

namespace Mailgrove.App.Views;

/// <summary>Reading pane: header, buttons and a locked-down WebView2 (no scripts, no network).</summary>
public sealed partial class ReadingPane : UserControl
{
    private const int InlineLimit = 1_500_000;     // NavigateToString is limited to ~2 MB
    private CoreWebView2? _core;
    private string? _tempFile;
    private string? _tempUri;
    private bool _initStarted;
    private int _lastVersion = -1;

    public ReadingPaneViewModel ViewModel { get; private set; } = null!;

    public ReadingPane() { InitializeComponent(); }

    public void Initialize(ReadingPaneViewModel vm)
    {
        ViewModel = vm;
        Bindings.Update();
        vm.PropertyChanged += OnVmChanged;
        vm.Attachments.CollectionChanged += (_, _) => UpdateAttachmentMenu();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initStarted) return;
        _initStarted = true;
        if (!WebViewRuntime.IsAvailable)
        {
            await EnterTextOnlyAsync(L10n.Get("Reading.TextOnlyNotice"));
            return;
        }
        try
        {
            await Web.EnsureCoreWebView2Async();
            _core = Web.CoreWebView2;
            var s = _core.Settings;
            s.IsScriptEnabled = false;                    // no scripts at all
            s.IsWebMessageEnabled = false;
            s.AreDefaultScriptDialogsEnabled = false;
            s.AreDevToolsEnabled = false;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsZoomControlEnabled = true;
            _core.NavigationCompleted += OnNavigationCompleted;
            // Block every network request unless the user explicitly clicked "Laden".
            _core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            _core.WebResourceRequested += OnWebResourceRequested;
            _core.NavigationStarting += OnNavigationStarting;
            _core.NewWindowRequested += (_, a) => a.Handled = true;
            Render();
        }
        catch (Exception ex)
        {
            // Runtime present but not startable (broken install, policy): same fallback, with the reason.
            await EnterTextOnlyAsync(L10n.Format("Reading.WebViewFailed", ex.Message) + " " + L10n.Get("Reading.TextOnlyNotice"));
        }
    }

    private async Task EnterTextOnlyAsync(string notice)
    {
        try
        {
            WebFrame.Child = null;                         // no WebView2 control in the tree without a runtime
            WebFrame.Visibility = Visibility.Collapsed;
            TextFallback.Visibility = Visibility.Visible;
            await ViewModel.EnterTextOnlyAsync(notice);
        }
        catch (Exception ex) { ViewModel.ErrorText = ex.Message; }   // the pane must never crash
    }

    /// <summary>Fallback button: hands the original mail to the default app for .eml/.msg (a temp copy, removed at exit).</summary>
    private async void OpenDefaultApp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var ext = ViewModel.CurrentFormat == MessageFormat.Msg ? ".msg" : ".eml";
            var dir = Path.Combine(Mailgrove.Sources.Launcher.MailTempFiles.DefaultRoot, "open");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
            await using (var fs = File.Create(path)) await ViewModel.ExportRawAsync(fs);
            Mailgrove.Sources.Launcher.MailTempFiles.Shared.Track(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ViewModel.ErrorText = L10n.Format("Reading.OpenFailed", ex.Message); }
    }

    private bool IsLocal(string uri) =>
        uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
        uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || (_tempUri is not null && uri.Equals(_tempUri, StringComparison.OrdinalIgnoreCase));

    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = e.Request.Uri;
        if (IsLocal(uri)) return;
        if (ViewModel.RemoteContentAllowed && (uri.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http:", StringComparison.OrdinalIgnoreCase))) return;
        e.Response = _core!.Environment.CreateWebResourceResponse(null, 403, "Blocked", "Content-Type: text/plain");
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!IsLocal(e.Uri)) e.Cancel = true; // links in mails do not navigate
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ReadingPaneViewModel.HasMessage):
                MessageGrid.Visibility = ViewModel.HasMessage ? Visibility.Visible : Visibility.Collapsed;
                EmptyState.Visibility = ViewModel.HasMessage ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(ReadingPaneViewModel.RenderVersion):
                Render();
                break;
        }
    }

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        // System light/dark switch: render the current mail again with the matching treatment.
        _lastVersion = -1;
        Render();
    }

    /// <summary>After loading: highlight the search words in the mail text (own script via ExecuteScriptAsync, text nodes only).</summary>
    private async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess || !ViewModel.HasMessage || ViewModel.HighlightTerms.Count == 0) return;
        try
        {
            // Same accent-derived colors as the hit list and the subject (HighlightedText), for the page theme in use.
            var pageIsDark = _core?.Profile.PreferredColorScheme == CoreWebView2PreferredColorScheme.Dark;
            var (color, alpha, fg) = MarkColors.Tint(MarkColors.Accent, pageIsDark);
            await sender.ExecuteScriptAsync(MailTheming.BuildHighlightScript(ViewModel.HighlightTerms, MarkColors.ToCssRgba(color, alpha), fg.ToCss()));
        }
        catch { /* highlighting is cosmetic */ }
    }

    private void Render()
    {
        if (_core is null || ViewModel.RenderVersion == _lastVersion) return;
        _lastVersion = ViewModel.RenderVersion;
        DeleteTemp();
        var html = ViewModel.Html;
        // Dark app: plain mails are shown dark; mails with their own colors stay light so author-chosen colors remain readable.
        var (themed, dark) = MailTheming.Apply(html, ActualTheme == ElementTheme.Dark);
        html = themed;
        _core.Profile.PreferredColorScheme = dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        var frame = dark ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20) : Windows.UI.Color.FromArgb(255, 255, 255, 255);
        WebFrame.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(frame);
        Web.DefaultBackgroundColor = frame;
        if (string.IsNullOrEmpty(html)) { _core.NavigateToString("<html><body></body></html>"); return; }
        if (html.Length <= InlineLimit) { _core.NavigateToString(html); return; }
        // Large mails: write to a temp file (deleted on the next render) and navigate to it.
        var dir = Path.Combine(Mailgrove.Sources.Launcher.MailTempFiles.DefaultRoot, "view");
        Directory.CreateDirectory(dir);
        _tempFile = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".html");
        File.WriteAllText(_tempFile, html);
        Mailgrove.Sources.Launcher.MailTempFiles.Shared.Track(_tempFile);   // removed at exit even if the pane is never rendered again
        _tempUri = new Uri(_tempFile).AbsoluteUri;
        _core.Navigate(_tempUri);
    }

    private void DeleteTemp()
    {
        if (_tempFile is null) return;
        try { File.Delete(_tempFile); } catch { }
        _tempFile = null; _tempUri = null;
    }

    private async void LoadRemote_Click(object sender, RoutedEventArgs e) => await ViewModel.LoadRemoteContentAsync();
    private async void OpenOutlook_Click(object sender, RoutedEventArgs e) => await ViewModel.OpenInOutlookAsync();

    // ---- attachments / export ----

    private static IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    private async Task<Windows.Storage.StorageFile?> PickSaveFileAsync(string suggestedName, string extension, string typeLabel)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName };
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        picker.FileTypeChoices.Add(typeLabel, [ext]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        return await picker.PickSaveFileAsync();
    }

    private async Task SaveAttachmentAsync(AttachmentItem item)
    {
        var ext = Path.GetExtension(item.FileName);
        var file = await PickSaveFileAsync(Path.GetFileNameWithoutExtension(item.FileName), ext.Length > 0 ? ext : ".bin", "Anhang");
        if (file is null) return;
        await using var stream = await file.OpenStreamForWriteAsync();
        stream.SetLength(0);
        await ViewModel.SaveAttachmentAsync(item, stream);
    }

    private async void AttachmentChip_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is AttachmentItem item) await SaveAttachmentAsync(item);
    }

    private async void SaveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Attachments.Count == 1) await SaveAttachmentAsync(ViewModel.Attachments[0]);
    }

    /// <summary>More than one attachment: the button opens a menu with all of them.</summary>
    private void UpdateAttachmentMenu()
    {
        if (ViewModel.Attachments.Count <= 1) { SaveAttachmentButton.Flyout = null; return; }
        var menu = new MenuFlyout();
        foreach (var a in ViewModel.Attachments)
        {
            var mi = new MenuFlyoutItem { Text = a.Display };
            var captured = a;
            mi.Click += async (_, _) => await SaveAttachmentAsync(captured);
            menu.Items.Add(mi);
        }
        SaveAttachmentButton.Flyout = menu;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var ext = ViewModel.CurrentFormat == MessageFormat.Msg ? ".msg" : ".eml";
        var file = await PickSaveFileAsync(ViewModel.SuggestedExportName, ext, ext == ".msg" ? L10n.Get("Reading.FileTypeMsg") : L10n.Get("Reading.FileTypeEml"));
        if (file is null) return;
        await using var stream = await file.OpenStreamForWriteAsync();
        stream.SetLength(0);
        await ViewModel.ExportRawAsync(stream);
    }
}
