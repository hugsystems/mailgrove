using Mailgrove.Localization;
using Mailgrove.App.Helpers;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Mailgrove.App.Views;

/// <summary>Tray icon with status line and the commands "Open", "Archive now", "Exit".</summary>
public sealed class TrayController : IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly MainViewModel _vm;
    private readonly MenuFlyoutItem _status;

    public TrayController(MainWindow window, MainViewModel vm, Action? showQuickSearch = null, Action? checkForUpdates = null)
    {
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
        // Real app icon (16/24/32/48/256 px in one .ico); the shell picks the size matching the DPI.
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "mailgrove.ico");
        if (File.Exists(ico)) _icon.Icon = new System.Drawing.Icon(ico);
        _icon.ForceCreate(false);
        vm.PropertyChanged += OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.StatusText) or nameof(MainViewModel.IsRunning) or nameof(MainViewModel.ProgressText))
        {
            var text = _vm.IsRunning ? _vm.ProgressText : _vm.StatusText;
            _status.Text = text;
            _icon.ToolTipText = "Mailgrove – " + text;
        }
    }

    public void Dispose()
    {
        _vm.PropertyChanged -= OnVmChanged;
        _icon.Dispose();
    }
}
