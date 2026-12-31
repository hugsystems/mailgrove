using Mailgrove.Localization;
using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Mailgrove.App.Views;

public sealed partial class ArchivePage : Page
{
    public ArchiveViewModel ViewModel { get; } = App.GetService<ArchiveViewModel>();

    public ArchivePage()
    {
        InitializeComponent();
        Reader.Initialize(ViewModel.Reader);
        ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ArchiveViewModel.SelectedFolder)) SyncTreeSelection(); };
        ViewModel.FolderRoots.CollectionChanged += (_, _) => DispatcherQueue.TryEnqueue(SyncTreeSelection);
        Loaded += (_, _) =>
        {
            SyncViewSwitch(); SyncTreeSelection();
            // --dialog merge (only with --demo): opens "Merge with another account" for the first account (screenshots).
            if (App.StartArgs.TryGetValue("dialog", out var which) && which == "merge")
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(800);
                    if (ViewModel.FolderRoots.FirstOrDefault(f => f.IsAccountRoot) is { } first) await MergeAsync(first);
                });
        };
        ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ArchiveViewModel.IsAddressView)) SyncViewSwitch(); };
        ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ArchiveViewModel.ShowNoResults)) AnnounceNoResults(); };
    }

    private bool _noResultsAnnounced;

    /// <summary>Tells the screen reader once per search that nothing was found; the focus stays in the search box.</summary>
    private void AnnounceNoResults()
    {
        var show = ViewModel.ShowNoResults;
        if (show && !_noResultsAnnounced && IsLoaded)
            FrameworkElementAutomationPeer.CreatePeerForElement(HitList)?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.MostRecent, ViewModel.NoResultsAnnouncement, "MailgroveNoResults");
        _noResultsAnnounced = show;
    }

    /// <summary>"Reset filters" or "Search all accounts" in the hint. The button goes away with the hint; without a new place the focus would land on "Archive now".</summary>
    private async void WidenSearch_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(async () =>
    {
        await ViewModel.WidenSearchAsync();
        UpdateLayout();   // the new rows (or the new hint) have to exist before they can take the focus
        if (ViewModel.Results is { Count: > 0 } && HitList.Focus(FocusState.Programmatic)) return;
        if (!WidenButton.Focus(FocusState.Programmatic)) FolderTree.Focus(FocusState.Programmatic);
    }, "WidenSearch_Click");

    private bool _syncingSwitch;

    /// <summary>The switch shows the view that is active (it is remembered in the settings).</summary>
    private void SyncViewSwitch()
    {
        _syncingSwitch = true;
        ViewSwitch.SelectedItem = ViewModel.IsAddressView ? ViewAddressesItem : ViewSourcesItem;
        _syncingSwitch = false;
    }

    private async void ViewSwitch_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var addresses = ReferenceEquals(sender.SelectedItem, ViewAddressesItem);
        if (_syncingSwitch || sender.SelectedItem is null || addresses == ViewModel.IsAddressView) return;
        await SafeAsync.RunAsync(() => ViewModel.SetAddressViewAsync(addresses), "ViewSwitch");
    }

    /// <summary>The tree always shows the folder whose mails are listed (initially "All accounts").</summary>
    private void SyncTreeSelection()
    {
        var target = ViewModel.SelectedFolder;
        if (!ReferenceEquals(FolderTree.SelectedItem, target) && ViewModel.FolderRoots.Count > 0)
            FolderTree.SelectedItem = target;
    }

    private void FolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is FolderItem f) ViewModel.SelectedFolder = f;
    }

    private async void HitList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => await SafeAsync.RunAsync(() => HitList_DoubleTappedAsync(sender, e), "HitList_DoubleTapped");

    private async Task HitList_DoubleTappedAsync(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Double click on a row = open in Outlook.
        if (ViewModel.SelectedMessage is not null && e.OriginalSource is FrameworkElement { DataContext: MessageListItem })
            await ViewModel.Reader.OpenInOutlookAsync();
    }

    // ---- Account groups: several sources of the same address as one account in the tree

    /// <summary>Right click (or the menu key) on an account: "Merge with another account…"; on a group also "Dissolve group".</summary>
    private void FolderTree_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if ((args.OriginalSource as FrameworkElement)?.DataContext is not FolderItem f || f.AccountId is null || !f.IsAccountRoot) return;
        args.Handled = true;
        FolderTree.SelectedItem = f;
        var menu = new MenuFlyout();
        var merge = new MenuFlyoutItem { Text = L10n.Get("Archive.Merge"), Icon = new FontIcon { Glyph = "\uE902" }, IsEnabled = ViewModel.GroupingAvailable };
        merge.Click += async (_, _) => await MergeAsync(f);
        menu.Items.Add(merge);
        if (f.IsGroup)
        {
            var dissolve = new MenuFlyoutItem { Text = L10n.Get("Archive.Dissolve"), Icon = new FontIcon { Glyph = "\uE8C6" }, IsEnabled = ViewModel.GroupingAvailable };
            dissolve.Click += async (_, _) => await DissolveAsync(f);
            menu.Items.Add(dissolve);
        }
        if (!ViewModel.GroupingAvailable)
            menu.Items.Add(new MenuFlyoutItem { Text = ArchiveViewModel.GroupingUnavailableText, IsEnabled = false });
        if (args.TryGetPosition(sender, out var point)) menu.ShowAt(sender, point);
        else menu.ShowAt((FrameworkElement)sender);
    }

    private async Task MergeAsync(FolderItem source)
    {
        var candidates = ViewModel.MergeCandidates(source);
        if (candidates.Count == 0)
        {
            await DialogLayout.Apply(new ContentDialog { XamlRoot = XamlRoot, Title = L10n.Get("Archive.MergeTitle"), Content = L10n.Get("Archive.NothingToMerge"), CloseButtonText = L10n.Get("Common.Ok") }).ShowAsync();
            return;
        }
        var list = new ListView { ItemsSource = candidates, DisplayMemberPath = nameof(FolderItem.Name), SelectionMode = ListViewSelectionMode.Single, MinWidth = 360, MaxHeight = 280 };
        var name = new TextBox { Header = L10n.Get("Archive.GroupName"), PlaceholderText = L10n.Get("Archive.GroupNamePlaceholder") };
        var info = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], Text = L10n.Get("Archive.MergeInfo"),
        };
        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot, Title = L10n.Format("Archive.MergeWith", source.Name), PrimaryButtonText = L10n.Get("Archive.MergeTitle"), CloseButtonText = L10n.Get("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Spacing = DialogLayout.FieldSpacing, Children = { new TextBlock { Text = L10n.Get("Archive.PickOther") }, list, name, info } },
        });
        list.SelectionChanged += (_, _) => dlg.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && list.SelectedItem is FolderItem other)
            await ViewModel.MergeAsync(source, other, string.IsNullOrWhiteSpace(name.Text) ? null : name.Text);
    }

    private async Task DissolveAsync(FolderItem group)
    {
        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot, Title = L10n.Format("Archive.DissolveTitle", group.Name), PrimaryButtonText = L10n.Get("Archive.Dissolve"), CloseButtonText = L10n.Get("Common.Cancel"), DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = L10n.Get("Archive.DissolveInfo") },
        });
        if (await dlg.ShowAsync() == ContentDialogResult.Primary) await ViewModel.DissolveAsync(group);
    }
}
