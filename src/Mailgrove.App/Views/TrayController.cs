using Mailgrove.Localization;
using Mailgrove.App.Helpers;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Mailgrove.App.Views;

/// <summary>
/// Tray icon with status line and the commands "Open", "Archive now", "Exit". When Windows refuses the icon, the app runs without it and tries
/// again: every <see cref="RetryInterval"/> and as soon as the taskbar was created again.
/// </summary>
public sealed class TrayController : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);

    private readonly MainWindow _window;
    private readonly TrayPresence _presence;
    private readonly DispatcherQueueTimer _retry;
    private readonly TaskbarIcon _icon;
    private readonly MainViewModel _vm;
    private readonly MenuFlyoutItem _status;

    public TrayController(MainWindow window, MainViewModel vm, Action? showQuickSearch = null, Action? checkForUpdates = null)
    {
        _window = window;
        _vm = vm;
        _status = new MenuFlyoutItem { Text = vm.StatusText, IsEnabled = false };
        var open = new MenuFlyoutItem { Text = L10n.Get("Tray.Open") };
        open.Click += (_, _) => window.ShowAndActivate();
        var quick = new MenuFlyoutItem { Text = Mailgrove.Links.AppIdentity.QuickSearchLabel, Icon = new FontIcon { Glyph = "\uE721" } };
        quick.Click += (_, _) => showQuickSearch?.Invoke();
        var run = new MenuFlyoutItem { Text = L10n.Get("Tray.ArchiveNow") };
        run.Click += (_, _) => { if (vm.StartRunCommand.CanExecute(null)) vm.StartRunCommand.Execute(null); };
        var update = new MenuFlyoutItem { Text = L10n.Get("Tray.CheckForUpdates") };
        update.Click += (_, _) => checkForUpdates?.Invoke();
        var exit = new MenuFlyoutItem { Text = L10n.Get("Tray.Exit") };
        exit.Click += (_, _) => window.ExitApp();

        var menu = new MenuFlyout();
        menu.Items.Add(_status);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(open);
        if (showQuickSearch is not null) menu.Items.Add(quick);
        menu.Items.Add(run);
        if (checkForUpdates is not null) menu.Items.Add(update);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(exit);

        _icon = new TaskbarIcon
        {
            ToolTipText = "Mailgrove – " + vm.StatusText,
            ContextFlyout = menu,
            NoLeftClickDelay = true,
            LeftClickCommand = new RelayCommand(window.ShowAndActivate),
            DoubleClickCommand = new RelayCommand(window.ShowAndActivate),
        };
        _presence = new TrayPresence(new ShellIcon(_icon), CrashLog.Write);
        _retry = window.DispatcherQueue.CreateTimer();
        _retry.Interval = RetryInterval;
        _retry.Tick += (_, _) => EnsureIcon();
        // Explorer restarted: the library has just tried to create the icon again (its handler comes first) and keeps a failure to itself.
        _icon.TrayIcon.MessageWindow.TaskbarCreated += OnTaskbarCreated;
        EnsureIcon();
        vm.PropertyChanged += OnVmChanged;
    }

    /// <summary>Whether closing the window may hide it (see <see cref="TrayPresence.HidesOnClose"/>).</summary>
    public bool HidesOnClose(bool minimizeToTray) => _presence.HidesOnClose(minimizeToTray);

    private void OnTaskbarCreated(object? sender, EventArgs e) => _window.DispatcherQueue.TryEnqueue(EnsureIcon);

    private void EnsureIcon()
    {
        if (_disposed) return;
        if (_presence.TryShow()) { _retry.Stop(); return; }
        if (!_retry.IsRunning) _retry.Start();
        if (_presence.NeedsWindow) _window.ShowInTaskbarIfHidden();
    }

    private sealed class ShellIcon(TaskbarIcon icon) : ITrayIcon
    {
        // --demo-no-tray [n] (only with --demo): the first n attempts fail (without n: all of them), as when Windows refuses the icon.
        private int _refuse = App.StartArgs.ContainsKey("demo") && App.StartArgs.TryGetValue("demo-no-tray", out var n) ? int.TryParse(n, out var count) ? count : int.MaxValue : 0;

        public bool IsCreated => icon.IsCreated;

        public void Create()
        {
            if (_refuse > 0) { _refuse--; throw new InvalidOperationException("Refused by --demo-no-tray."); }
            // Real app icon (16/24/32/48/256 px in one .ico); the shell picks the size matching the DPI.
            var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "mailgrove.ico");
            if (icon.Icon is null && File.Exists(ico)) icon.Icon = new System.Drawing.Icon(ico);
            icon.ForceCreate(false);
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.StatusText) or nameof(MainViewModel.IsRunning) or nameof(MainViewModel.ProgressText))
        {
            var text = _vm.IsRunning ? _vm.ProgressText : _vm.StatusText;
            _status.Text = text;
            _presence.Update(() => _icon.ToolTipText = "Mailgrove – " + text);
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retry.Stop();
        _icon.TrayIcon.MessageWindow.TaskbarCreated -= OnTaskbarCreated;
        _vm.PropertyChanged -= OnVmChanged;
        _icon.Dispose();
    }
}
