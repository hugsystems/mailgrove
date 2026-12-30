using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.UI.Text;

namespace Mailgrove.App.Views;

/// <summary>The assistant (see <see cref="OnboardingViewModel"/>): file and folder dialogs are the only thing that lives here.</summary>
public sealed partial class OnboardingView : UserControl
{
    public OnboardingViewModel ViewModel { get; } = App.GetService<OnboardingViewModel>();

    public OnboardingView()
    {
        InitializeComponent();
        // Screenshots: --scroll 0..1 scrolls the content of the assistant; --onboarding-expand opens the details of the first account.
        Loaded += (_, _) =>
        {
            if (App.StartArgs.ContainsKey("onboarding-expand") && ViewModel.Accounts.FirstOrDefault() is { } first) first.IsExpanded = true;
        };
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingViewModel.Step) || e.PropertyName == nameof(OnboardingViewModel.Accounts)) DispatcherQueue.TryEnqueue(FocusFirstInput);
            if (e.PropertyName != nameof(OnboardingViewModel.Step) || !App.StartArgs.TryGetValue("scroll", out var s)
                || !double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var f)) return;
            DispatcherQueue.TryEnqueue(async () => { await Task.Delay(1200); Scroller.ChangeView(null, Scroller.ScrollableHeight * f, null, true); });
        };
    }

    /// <summary>
    /// The focus goes to the first input that matters in the current step, not to the global search box: in the accounts step the empty
    /// password field of the first account that needs one (otherwise the first button), in the storage step the path of the local folder.
    /// </summary>
    public void FocusFirstInput()
    {
        Control? target = null;
        switch (ViewModel.Step)
        {
            case OnboardingStep.Storage: target = LocalBox; break;
            case OnboardingStep.Accounts:
                // the password on the card itself comes first, then the details of the cards that hold the password in their form
                foreach (var box in AccountCards.FindDescendants<PasswordBox>())
                    if (box.Name == "InlinePassword" && box.ActualWidth > 0 && box.Password.Length == 0 && box.Focus(FocusState.Programmatic)) return;
                foreach (var form in AccountCards.FindDescendants<ImapAccountFormView>())
                    if (form.ActualWidth > 0 && form.FocusFirstEmptyField()) return;
                break;
        }
        target ??= Scroller.FindDescendants<Button>().FirstOrDefault(b => b.IsEnabled && b.ActualWidth > 0 && b.ActualHeight > 0);
        target?.Focus(FocusState.Programmatic);
    }

    public string StepText(int number) => L10n.Format("Onb.StepOf", number, OnboardingViewModel.StepCount);

    public Brush StepBrush(int current, int index) => (Brush)Application.Current.Resources[
        index == current ? "TextFillColorPrimaryBrush" : index < current ? "MailgroveSuccessBrush" : "TextFillColorSecondaryBrush"];

    public FontWeight StepWeight(int current, int index) => index == current ? FontWeights.SemiBold : FontWeights.Normal;

    private static IntPtr WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    /// <summary>The Windows folder dialog: "This PC" with the connected drives, "Network" in the navigation pane.</summary>
    private static async Task<string?> PickFolderAsync(PickerLocationId start)
    {
        var picker = new FolderPicker { SuggestedStartLocation = start };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private async void ChangeLocal_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync(PickerLocationId.DocumentsLibrary);
        if (path is null) return;
        // A folder on a network drive belongs under "Network share" (the agent runs without the drive mapping).
        if (Helpers.UncPath.IsNetwork(path)) await ViewModel.SetNetworkPathAsync(path);
        else ViewModel.LocalPath = path;
    }

    private async void PickNetwork_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync(PickerLocationId.ComputerFolder);
        if (path is not null) await ViewModel.SetNetworkPathAsync(path);
    }

    private async void NetworkBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.UseNetwork && ViewModel.NetworkPath.Trim().Length > 0 && ViewModel.ConnectionState == CheckState.None)
            await ViewModel.SetNetworkPathAsync(ViewModel.NetworkPath);
    }

    /// <summary>User name or password of the share left: the test runs again by itself (it was reset by the change).</summary>
    private async void ShareLogon_LostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.UseNetwork && ViewModel.NetworkPath.Trim().Length > 0 && ViewModel.ConnectionState == CheckState.None
            && (ViewModel.HasShareLogon || ViewModel.NetworkUser.Trim().Length + ViewModel.NetworkPassword.Length == 0))
            await ViewModel.TestNetworkAsync();
    }

    private async void LocalBox_LostFocus(object sender, RoutedEventArgs e) => await ViewModel.AdoptMappedLocalPathAsync();

    private async void NetworkBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        ViewModel.NetworkPath = ((TextBox)sender).Text;
        await ViewModel.SetNetworkPathAsync(ViewModel.NetworkPath);
    }

    private void AddImap_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AddManualImap();
        DispatcherQueue.TryEnqueue(() => Scroller.ChangeView(null, Scroller.ScrollableHeight, null, true));
    }

    private async void AddPstLive_Click(object sender, RoutedEventArgs e) => await AddPstAsync(once: false);
    private async void AddPstOnce_Click(object sender, RoutedEventArgs e) => await AddPstAsync(once: true);

    private async Task AddPstAsync(bool once)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pst");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var files = await picker.PickMultipleFilesAsync();       // several files at once
        if (files is { Count: > 0 }) ViewModel.AddPstFiles(files.Select(f => f.Path), once);
    }

    private void RemoveAccountCard_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is OnboardingAccount a) ViewModel.RemoveAccount(a);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        var before = ViewModel.Step;
        await ViewModel.NextAsync();
        if (ViewModel.Step != before) Scroller.ChangeView(null, 0, null, true);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.Back();
        Scroller.ChangeView(null, 0, null, true);
    }

    private async void Skip_Click(object sender, RoutedEventArgs e) => await ViewModel.SkipAsync();

    private async void FinishWithoutRun_Click(object sender, RoutedEventArgs e) => await ViewModel.FinishAsync(startFirstRun: false);
}
