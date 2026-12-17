using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;

namespace Mailgrove.App.Views;

/// <summary>"Restore an existing archive" (see <see cref="RestoreViewModel"/>): only the folder dialog and the password boxes live here.</summary>
public sealed partial class RestoreView : UserControl
{
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel), typeof(RestoreViewModel), typeof(RestoreView), new PropertyMetadata(null, (d, _) => ((RestoreView)d).Bindings?.Update()));

    public RestoreViewModel ViewModel
    {
        get => (RestoreViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public RestoreView() => InitializeComponent();

    private static IntPtr WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) await ViewModel.SetPathAsync(folder.Path);     // a network drive becomes its UNC name there
    }

    private async void PathBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await ViewModel.SetPathAsync(((TextBox)sender).Text);
    }

    private async void PathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Inspection is null && ViewModel.Path.Trim().Length > 0 && ViewModel.IsIdle) await ViewModel.SetPathAsync(ViewModel.Path);
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { Tag: RestorePasswordRow row } box) row.Password = box.Password;
    }

    private async void Restore_Click(object sender, RoutedEventArgs e) => await ViewModel.RestoreAsync();
}
