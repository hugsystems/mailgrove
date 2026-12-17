using Mailgrove.App.Services;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.UI.Dispatching;

namespace Mailgrove.App.Views;

/// <summary>
/// Owns the global hotkey and the quick search window. Applies the integration settings (hotkey, autostart) at start and on every
/// save, and reports what happened (conflict, errors) to the settings page.
/// </summary>
public sealed class QuickSearchController : IQuickSearchService, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly ShellIntegration _shell;
    private readonly ISearchIndex _index;
    private readonly IOutlookLauncher _launcher;
    private DispatcherQueue? _dispatcher;
    private Win32HotkeyApi? _api;
    private HotkeyManager? _hotkeys;
    private QuickSearchWindow? _window;

    public QuickSearchController(ISettingsService settings, ShellIntegration shell, ISearchIndex index, IOutlookLauncher launcher)
    {
        _settings = settings; _shell = shell; _index = index; _launcher = launcher;
    }

    public IntegrationStatus Status { get; private set; } = IntegrationStatus.None;
    public event EventHandler? StatusChanged;

    /// <summary>Call on the UI thread after the app started: registers the hotkey and applies the autostart setting.</summary>
    public void Start()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _api = new Win32HotkeyApi();
        _api.HotkeyPressed += id => { if (id == HotkeyManager.HotkeyId) Toggle(); };
        _hotkeys = new HotkeyManager(_api);
        _settings.Changed += (_, _) => _dispatcher.TryEnqueue(Apply);
        Apply();
    }

    private void Apply()
    {
        if (_hotkeys is null) return;
        var integration = _settings.Current.Integration ?? new IntegrationSettings();
        var hotkey = _hotkeys.Apply(integration.QuickSearchEnabled, integration.QuickSearchHotkey);
        var autostart = _shell.ApplyAutostart(integration);
        Status = new IntegrationStatus(hotkey, autostart);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Show() => Window().ShowAtTop();

    private void Toggle()
    {
        var w = Window();
        if (w.IsShown) w.HideWindow(); else w.ShowAtTop();
    }

    public Task ShowForStartArgsAsync(string text, string? captureFile) => Window().ShowForStartAsync(text, captureFile);

    private QuickSearchWindow Window() => _window ??= new QuickSearchWindow(
        new QuickSearchViewModel(_index, _launcher),
        (item, query) => _ = App.MainWindow?.ShowMessageAsync(query, item.Sha256));

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hotkeys?.Dispose();
        _api?.Dispose();
        _window?.Close();
    }
}
