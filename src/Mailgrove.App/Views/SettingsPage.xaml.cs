using Mailgrove.Localization;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Mailgrove.App.Views;

public sealed partial class SettingsPage : Page
{
    private bool _suppress;
    public SettingsViewModel ViewModel { get; } = App.GetService<SettingsViewModel>();

    public SettingsPage()
    {
        InitializeComponent();
        PstImportHint.Text = SettingsViewModel.PstImportHint;
        OutlookHint.Text = SettingsViewModel.OutlookHint;
        ViewModel.Gobd.ConfirmTurnOn = async text =>
            await ConfirmAsync(ViewModel.Gobd.Title, text, ViewModel.Gobd.TurnOnText) == ContentDialogResult.Primary;
        Loaded += (_, _) =>
        {
            LoadUpdateSettings();
            RetentionList.SelectAll();                    // the common setting starts with all accounts selected
            SyncDeleteMode();
            ViewModel.Retention.PropertyChanged += (_, _) => SyncDeleteMode();
            ViewModel.Accounts.CollectionChanged += (_, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (e.NewItems is not null) foreach (AccountItem a in e.NewItems) RetentionList.SelectedItems.Add(a);
            });
            _ = ViewModel.RefreshStorageStatusAsync();
            // --storage-test [id]: starts the test of one storage target right after loading (screenshots, UI checks).
            if (App.StartArgs.TryGetValue("storage-test", out var id))
            {
                var item = ViewModel.Storages.FirstOrDefault(s => s.Id == id) ?? ViewModel.Storages.FirstOrDefault(s => s.Enabled);
                if (item is not null) { StorageAdvanced.IsExpanded = true; _ = RunStartupTestAsync(item); }
            }
            // --sync-demo [id] (only with --demo): starts the fake sync of a target, so that the progress bar is visible (screenshots).
            if (App.StartArgs.TryGetValue("sync-demo", out var syncId))
            {
                var item = ViewModel.Storages.FirstOrDefault(t => t.Id == syncId) ?? ViewModel.Storages.FirstOrDefault(t => t.Enabled && t.Id != "lokal");
                if (item is not null) _ = ViewModel.SyncStorageAsync(item);
            }
            // --storage-dialog (only with --demo): opens "Add storage location" and runs test and analysis (screenshots).
            if (App.StartArgs.ContainsKey("storage-dialog")) _ = ShowStorageDialogAsync(null, demo: true);
            // --dialog imap|imap-edit|remove-account|remove-import|remove-storage|retention-confirm|retention-permanent|retention-one-copy|choose-store|update (only with --demo): opens that dialog (screenshots).
            if (App.StartArgs.TryGetValue("dialog", out var demoDialog)) _ = ShowDemoDialogAsync(demoDialog);
            // --import-dialog analysis|progress|result (only with --demo): opens the import dialog in that state (screenshots).
            if (App.StartArgs.TryGetValue("import-dialog", out var importStage))
                _ = ImportDialog.ShowAsync(XamlRoot, null, string.IsNullOrEmpty(importStage) ? "analysis" : importStage);
            if (App.StartArgs.TryGetValue("scroll", out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var f))
                DispatcherQueue.TryEnqueue(() => Scroller.ChangeView(null, Scroller.ScrollableHeight * f, null, true));
        };
    }

    private XamlRoot Root => XamlRoot;

    /// <summary>The hotkey box records the pressed combination (modifiers + key) instead of letting the user type text.</summary>
    private void HotkeyBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        var key = e.Key;
        if (key == Windows.System.VirtualKey.Tab) return;   // keep keyboard navigation
        e.Handled = true;
        if (key is Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Menu
            or Windows.System.VirtualKey.LeftShift or Windows.System.VirtualKey.RightShift
            or Windows.System.VirtualKey.LeftControl or Windows.System.VirtualKey.RightControl
            or Windows.System.VirtualKey.LeftMenu or Windows.System.VirtualKey.RightMenu
            or Windows.System.VirtualKey.LeftWindows or Windows.System.VirtualKey.RightWindows)
            return;   // a modifier alone: wait for the key

        static bool Down(Windows.System.VirtualKey k) =>
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var mods = HotkeyModifiers.None;
        if (Down(Windows.System.VirtualKey.LeftWindows) || Down(Windows.System.VirtualKey.RightWindows)) mods |= HotkeyModifiers.Win;
        if (Down(Windows.System.VirtualKey.Control)) mods |= HotkeyModifiers.Control;
        if (Down(Windows.System.VirtualKey.Menu)) mods |= HotkeyModifiers.Alt;
        if (Down(Windows.System.VirtualKey.Shift)) mods |= HotkeyModifiers.Shift;
        ViewModel.QuickSearchHotkey = new Hotkey(mods, (int)key).ToDisplayString();
    }

    /// <summary>Test started by --storage-test; afterwards the page scrolls to --scroll so that the result is in view.</summary>
    private async Task RunStartupTestAsync(StorageItem item)
    {
        await ViewModel.TestStorageAsync(item);
        if (App.StartArgs.TryGetValue("scroll", out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var f))
        {
            await Task.Delay(500);
            Scroller.ChangeView(null, Scroller.ScrollableHeight * f, null, true);
        }
    }

    // ---- Retention: several accounts, one shared setting

    private void SyncDeleteMode()
    {
        _suppress = true;
        DeleteToggle.IsOn = ViewModel.Retention.DeleteFromSource;
        DeleteMode.SelectedIndex = ViewModel.Retention.PermanentDelete ? 1 : 0;
        _suppress = false;
    }

    private void RetentionList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.SetRetentionSelection(RetentionList.SelectedItems.Cast<AccountItem>().ToList());

    private void SelectAllRetention_Click(object sender, RoutedEventArgs e) => RetentionList.SelectAll();
    private void SelectNoRetention_Click(object sender, RoutedEventArgs e) => RetentionList.SelectedItems.Clear();

    private async Task<ContentDialogResult> ConfirmAsync(string title, string text, string primary)
    {
        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = Root, Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary, CloseButtonText = L10n.Get("Common.Cancel"), DefaultButton = ContentDialogButton.Close,
        });
        return await dlg.ShowAsync();
    }

    // Enabling delete-from-source needs an explicit confirmation with the estimated number of affected mails (all selected accounts together).
    private async void DeleteToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var editor = ViewModel.Retention;
        if (_suppress || DeleteToggle.IsOn == editor.DeleteFromSource) return;
        if (!DeleteToggle.IsOn) { editor.DeleteFromSource = false; return; }

        var accounts = editor.Selection.Where(a => a.CanDeleteFromSource).ToList();
        long n = 0;
        foreach (var a in accounts) n += await ViewModel.EstimateDeletionAsync(a);
        var names = accounts.Count == 1 ? L10n.Format("Common.Quoted", accounts[0].DisplayName) : L10n.Format("Common.AccountsCount", accounts.Count);
        var copies = RetentionEditor.SummarizeCopies(ViewModel.Storages);
        // Permanent delete needs two copies: with fewer, the engine moves to the trash, and the dialog says so.
        var permanent = editor.PermanentDelete && copies.PermanentAllowed;
        var text = L10n.Format("Retention.ConfirmBody", n.ToString("N0", Loc.Culture), names, editor.DeleteOlderThanDays.ToString("0", Loc.Culture)) + " " +
                   (permanent ? L10n.Get("Retention.ConfirmPermanent") : L10n.Get("Retention.ConfirmMove")) +
                   (editor.PermanentDelete && !permanent ? " " + L10n.Get("Retention.PermNeedsTwoCopies") : "") +
                   "\n\n" + RetentionEditor.CopyText(copies);
        var r = copies.NeedsWarning
            ? await ConfirmWithSecondAsync(L10n.Get("Retention.ConfirmTitle"), text, L10n.Get("Retention.ConfirmButton"), L10n.Get("Retention.AddSecondLocation"))
            : await ConfirmAsync(L10n.Get("Retention.ConfirmTitle"), text, L10n.Get("Retention.ConfirmButton"));
        if (r == ContentDialogResult.Primary) editor.DeleteFromSource = true;
        else { _suppress = true; DeleteToggle.IsOn = false; _suppress = false; }
        // "Add a second storage location": the switch stays off, the storage dialog opens.
        if (r == ContentDialogResult.Secondary) await ShowStorageDialogAsync(null);
    }

    /// <summary>Confirmation with a third choice (secondary button) next to confirm and cancel.</summary>
    private async Task<ContentDialogResult> ConfirmWithSecondAsync(string title, string text, string primary, string secondary)
    {
        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = Root, Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary, SecondaryButtonText = secondary, CloseButtonText = L10n.Get("Common.Cancel"),
            DefaultButton = ContentDialogButton.Secondary,
        });
        // wide enough for the full text of the longest of the three equal buttons ("Add a second storage location")
        dlg.Resources["ContentDialogMaxWidth"] = 800.0;
        ((TextBlock)dlg.Content).MinWidth = 720;
        return await dlg.ShowAsync();
    }

    private async void DeleteMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var editor = ViewModel.Retention;
        if (_suppress || !editor.HasSelection) return;
        var permanent = DeleteMode.SelectedIndex == 1;
        if (permanent && !editor.PermanentDelete)
        {
            // Deleting for good leaves no second chance in the source: it needs at least two required copies of the archive.
            if (!RetentionEditor.SummarizeCopies(ViewModel.Storages).PermanentAllowed)
            {
                _suppress = true; DeleteMode.SelectedIndex = 0; _suppress = false;
                // Two buttons only: an "OK" below the question "Delete permanently?" would read like a consent, and it did nothing.
                var add = await ConfirmAsync(L10n.Get("Retention.PermTitle"), L10n.Get("Retention.PermNeedsTwoCopiesBody"), L10n.Get("Retention.AddSecondLocation"));
                if (add == ContentDialogResult.Primary) await ShowStorageDialogAsync(null);
                return;
            }
            var r = await ConfirmAsync(L10n.Get("Retention.PermTitle"), L10n.Get("Retention.PermBody"), L10n.Get("Retention.PermButton"));
            if (r != ContentDialogResult.Primary) { _suppress = true; DeleteMode.SelectedIndex = 0; _suppress = false; return; }
        }
        editor.PermanentDelete = permanent;
    }

    /// <summary>
    /// Starts Mailgrove again and ends this process. The new process waits for this one (<c>--wait-for-pid</c>), because a second instance would
    /// otherwise hand its start to the running one and end at once (single instance).
    /// </summary>
    private async void RestartNow_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => RestartNow_ClickAsync(sender, e), "RestartNow_Click");

    private async Task RestartNow_ClickAsync(object sender, RoutedEventArgs e)
    {
        await ViewModel.FlushSaveAsync();   // the language is stored in settings.json before the new process reads it
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var a in Environment.GetCommandLineArgs().Skip(1).Where(a => a != "--wait-for-pid")) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--wait-for-pid"); psi.ArgumentList.Add(Environment.ProcessId.ToString());
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception) { return; }
        App.MainWindow?.ExitApp();
    }

    private void RestartOnboarding_Click(object sender, RoutedEventArgs e) => _ = App.MainWindow?.ShowOnboardingAsync();

    // ---- Storage locations ----

    private async void TestSelected_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => TestSelected_ClickAsync(sender, e), "TestSelected_Click");

    private async Task TestSelected_ClickAsync(object sender, RoutedEventArgs e)
    {
        if ((TestTargetBox.SelectedItem ?? ViewModel.Storages.FirstOrDefault()) is StorageItem item) { StorageAdvanced.IsExpanded = true; await ViewModel.TestStorageAsync(item); }
    }

    private void UseSuggestion_Click(object sender, RoutedEventArgs e) => ViewModel.ApplyTestSuggestion();

    /// <summary>"Sync now": the agent copies the missing archive files of this target; the progress bar in its row follows it.</summary>
    private async void SyncStorage_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => SyncStorage_ClickAsync(sender, e), "SyncStorage_Click");

    private async Task SyncStorage_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not StorageItem item) return;
        await ViewModel.SaveNowAsync();      // the agent reads settings.json
        await ViewModel.SyncStorageAsync(item);
    }

    private void CancelSync_Click(object sender, RoutedEventArgs e) => ViewModel.CancelSyncCommand.Execute(null);

    private async void RemoveStorage_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => RemoveStorage_ClickAsync(sender, e), "RemoveStorage_Click");

    private async Task RemoveStorage_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not StorageItem item) return;
        var r = await ConfirmAsync(StorageTexts.RemoveTitle, StorageTexts.RemoveText(item.DisplayName, !string.IsNullOrEmpty(item.CredentialTarget)),
            L10n.Get("Storage.RemoveButton"));
        if (r == ContentDialogResult.Primary) ViewModel.RemoveStorage(item);
    }

    private async void AddStorage_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => AddStorage_ClickAsync(sender, e), "AddStorage_Click");

    private async Task AddStorage_ClickAsync(object sender, RoutedEventArgs e) => await ShowStorageDialogAsync(null);

    private async void EditStorage_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => EditStorage_ClickAsync(sender, e), "EditStorage_Click");

    private async Task EditStorage_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is StorageItem item) await ShowStorageDialogAsync(item);
    }

    /// <summary>
    /// Add/edit dialog: type, name, path (folder picker or UNC), optional logon (Credential Manager), required yes/no.
    /// When adding, "Check connection" runs a short test and an analysis (archive size, free space, time, existing archive); the buttons
    /// then offer "Add and copy now", "Add only (copy at the next run)" and "Cancel".
    /// </summary>
    private async Task ShowStorageDialogAsync(StorageItem? existing, bool demo = false)
    {
        var editing = existing is not null;
        var kind = new RadioButtons { Header = L10n.Get("Dialog.Kind"), SelectedIndex = existing?.Kind switch { StorageKind.SmbShare => 1, StorageKind.Imap => 2, _ => demo ? 1 : 0 } };
        kind.Items.Add(new RadioButton { Content = L10n.Get("StorageItem.KindLocal") });
        kind.Items.Add(new RadioButton { Content = L10n.Get("StorageItem.KindSmb") });
        kind.Items.Add(new RadioButton { Content = L10n.Get("Dialog.KindImap") });
        // IMAP server as a storage target (package A3): all server fields like an IMAP account, plus the base folder.
        var imapForm = existing is { Kind: StorageKind.Imap } ? ViewModel.EditFormFor(existing) : new ImapAccountForm();
        var imapView = new ImapAccountFormView { Form = imapForm, ShowBaseFolder = true, RequirePassword = existing is null || ViewModel.StoredUser(existing) is null };
        var imapHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        void SyncImapHint() => imapHint.Text = L10n.Format("Dialog.ImapHint", imapForm.BaseFolder.Trim().Length > 0 ? imapForm.BaseFolder.Trim() : "Mailgrove");
        SyncImapHint();
        var imapPanel = new StackPanel { Spacing = DialogLayout.FieldSpacing, Children = { imapView, imapHint } };
        var name = new TextBox { Header = L10n.Get("Dialog.DisplayName"), PlaceholderText = L10n.Get("Dialog.NamePlaceholder"), Text = existing?.DisplayName ?? (demo ? L10n.Get("Dialog.DemoName") : "") };
        var path = new TextBox { Header = L10n.Get("Dialog.Path"), Text = existing?.Path ?? (demo ? @"\\nas\archive\mail2" : "") };
        var pick = new Button { Content = L10n.Get("Dialog.Browse"), VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Visible };
        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(path);
        Grid.SetColumn(pick, 1);
        pathRow.Children.Add(pick);
        var pathHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        var useCred = new CheckBox { Content = L10n.Get("Dialog.UseCredentials"), IsChecked = !string.IsNullOrEmpty(existing?.CredentialTarget) };
        var user = new TextBox { Header = L10n.Get("Dialog.User"), PlaceholderText = L10n.Get("Dialog.UserPlaceholder"), Text = existing is null ? "" : ViewModel.StoredUser(existing) ?? "" };
        var pass = new PasswordBox { Header = L10n.Get("Dialog.Password"), PlaceholderText = editing && !string.IsNullOrEmpty(existing!.CredentialTarget) ? L10n.Get("Dialog.PasswordSaved") : "" };
        var credNote = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = L10n.Get("Dialog.CredNote") };
        var credPanel = new StackPanel { Spacing = DialogLayout.FieldSpacing, Children = { user, pass, credNote } };
        var required = new CheckBox { Content = L10n.Get("Dialog.Required"), IsChecked = existing?.Required ?? existing is null };
        var requiredNote = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Text = L10n.Get("Dialog.RequiredNote") };
        var enabled = new CheckBox { Content = L10n.Get("Dialog.Active"), IsChecked = existing?.Enabled ?? true, Visibility = editing ? Visibility.Visible : Visibility.Collapsed };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

        // ---- connection test and analysis (only when adding)
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        // The connection test runs by itself when adding (see PrimaryButtonClick and the folder dialog); no extra button.
        var testButton = new Button { Content = L10n.Get("Dialog.TestConnection"), Visibility = Visibility.Collapsed };
        var testBar = new ProgressBar { Maximum = 100, Visibility = Visibility.Collapsed };
        var testStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Visibility = Visibility.Collapsed };
        var analysisPanel = new Border
        {
            Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(4), Padding = new Thickness(16), BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
        };
        var analysisHeading = new TextBlock { Text = L10n.Get("Dialog.Analysis"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var analysisGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        analysisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        analysisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var warning = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"], Visibility = Visibility.Collapsed };
        var confirmSpace = new CheckBox { Content = StorageAnalysisViewModel.ConfirmSpaceText, Visibility = Visibility.Collapsed };
        var suggestion = new HyperlinkButton { Visibility = Visibility.Collapsed, Padding = new Thickness(0) };
        analysisPanel.Child = new StackPanel { Spacing = 8, Children = { analysisHeading, analysisGrid, warning, confirmSpace, suggestion } };

        var scroller = new ScrollViewer { MaxHeight = 760 };
        StorageAnalysisViewModel? analysis = null;
        StorageTarget? candidate = null;
        CancellationTokenSource? testCts = null;
        ContentDialog? dlgRef = null;

        void Row(int row, string label, string value, bool wrap = true)
        {
            analysisGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
            var v = new TextBlock { Text = value, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, IsTextSelectionEnabled = true };
            Grid.SetRow(l, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
            analysisGrid.Children.Add(l); analysisGrid.Children.Add(v);
        }

        void ApplyButtons()
        {
            if (dlgRef is null || editing) return;
            if (analysis is null)
            {
                dlgRef.PrimaryButtonText = StorageAnalysisViewModel.AddText;
                dlgRef.IsPrimaryButtonEnabled = true;
                dlgRef.SecondaryButtonText = "";
                return;
            }
            dlgRef.PrimaryButtonText = analysis.PrimaryText;
            dlgRef.IsPrimaryButtonEnabled = analysis.PrimaryEnabled;
            dlgRef.SecondaryButtonText = analysis.ShowSecondary ? analysis.SecondaryText : "";
            dlgRef.IsSecondaryButtonEnabled = analysis.SecondaryEnabled;
        }

        void ResetAnalysis()
        {
            analysis = null;
            analysisPanel.Visibility = Visibility.Collapsed;
            testStatus.Visibility = Visibility.Collapsed;
            if (candidate is not null) { ViewModel.DiscardCandidate(candidate); candidate = null; }
            ApplyButtons();
        }

        void ShowAnalysis(StorageAnalysisViewModel vm)
        {
            analysis = vm;
            analysisGrid.Children.Clear();
            analysisGrid.RowDefinitions.Clear();
            var r = 0;
            Row(r++, L10n.Get("Dialog.RowArchive"), vm.ArchiveText);
            if (vm.ShowFreeSpace) Row(r++, L10n.Get("Dialog.RowFree"), vm.FreeSpaceText);        // an IMAP server has none that could be read
            Row(r++, L10n.Get("Dialog.RowDuration"), vm.DurationText);
            Row(r++, L10n.Get("Dialog.RowTarget"), vm.StateText);
            if (vm.ShowMissing) Row(r++, L10n.Get("Dialog.RowMissing"), vm.MissingText);
            warning.Text = vm.SpaceWarning ?? "";
            warning.Visibility = vm.HasSpaceWarning ? Visibility.Visible : Visibility.Collapsed;
            confirmSpace.Visibility = vm.NeedsConfirmation ? Visibility.Visible : Visibility.Collapsed;
            confirmSpace.IsChecked = false;
            suggestion.Visibility = vm.SuggestedPath is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            suggestion.Content = vm.SuggestedPath is { Length: > 0 } sp ? L10n.Format("Dialog.UseSubfolder", sp) : "";
            analysisPanel.Visibility = Visibility.Visible;
            ApplyButtons();
            scroller.UpdateLayout();
            analysisPanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        }

        confirmSpace.Checked += (_, _) => { if (analysis is not null) { analysis.ConfirmedAddWithoutSpace = true; ApplyButtons(); } };
        confirmSpace.Unchecked += (_, _) => { if (analysis is not null) { analysis.ConfirmedAddWithoutSpace = false; ApplyButtons(); } };
        suggestion.Click += (_, _) => { if (analysis?.SuggestedPath is { Length: > 0 } sp) path.Text = sp; };

        // Typed "Z:\Folder" (as local folder or as share) → share \\server\share\Folder, with the note why.
        void NormalizeTypedPath()
        {
            if (kind.SelectedIndex == 2) return;
            var chosen = ViewModel.NormalizeStoragePath(kind.SelectedIndex == 1 ? StorageKind.SmbShare : StorageKind.LocalFolder, path.Text);
            if (chosen.Kind == StorageKind.SmbShare && kind.SelectedIndex != 1) kind.SelectedIndex = 1;
            if (chosen.Path != path.Text) path.Text = chosen.Path;
            if (chosen.Note is not null) pathHint.Text = chosen.Note;
        }

        async Task RunAnalysisAsync()
        {
            NormalizeTypedPath();
            var smb = kind.SelectedIndex == 1;
            var imap = kind.SelectedIndex == 2;
            var useLogon = smb && useCred.IsChecked == true;
            var problem = imap ? imapForm.ValidateAsStorage()
                : SettingsViewModel.ValidateStorage(smb ? StorageKind.SmbShare : StorageKind.LocalFolder, path.Text, useLogon, user.Text, pass.Password, hasStoredLogon: false);
            if (problem is not null)
            {
                error.Text = problem; error.Visibility = Visibility.Visible;
                return;
            }
            error.Visibility = Visibility.Collapsed;
            ResetAnalysis();
            candidate = imap
                ? ViewModel.CreateImapCandidate(imapForm, name.Text, required.IsChecked == true)
                : ViewModel.CreateCandidate(name.Text, smb ? StorageKind.SmbShare : StorageKind.LocalFolder, path.Text, required.IsChecked == true,
                    useLogon ? user.Text : null, useLogon ? pass.Password : null);
            // The set must stay valid: at least one local folder or share as a required target, unique ids, every target complete.
            if (StorageValidation.ValidateSet([.. ViewModel.Storages.Select(s => s.ToSettings()), candidate]).FirstOrDefault() is { } setProblem)
            {
                error.Text = setProblem; error.Visibility = Visibility.Visible;
                ViewModel.DiscardCandidate(candidate); candidate = null;
                return;
            }
            testCts = new CancellationTokenSource();
            testButton.IsEnabled = false;
            testBar.Value = 0; testBar.Visibility = Visibility.Visible;
            testStatus.Visibility = Visibility.Visible;
            testStatus.Foreground = secondary;
            testStatus.Text = L10n.Get("Dialog.Testing");
            try
            {
                var progress = new Progress<Mailgrove.Composition.StorageTestProgress>(p => { if (testButton.IsEnabled) return; testBar.Value = p.Fraction * 100; testStatus.Text = L10n.Format("Dialog.TestingPhase", p.Phase, (p.Fraction * 100).ToString("0", Loc.Culture)); });
                var result = await ViewModel.AnalyzeCandidateAsync(candidate, progress, testCts.Token);
                if (!result.TestOk)
                {
                    var failed = result.Test.Steps.FirstOrDefault(s => s.Level == Mailgrove.Composition.StorageTestLevel.Failed);
                    testStatus.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
                    testStatus.Text = L10n.Get("Onb.ConnectionFailed") + (failed is null ? "." : $": {failed.Name}: {failed.Detail}");
                }
                else if (result.Analysis is { } a)
                {
                    testStatus.Foreground = (Brush)Application.Current.Resources["MailgroveSuccessBrush"];
                    testStatus.Text = L10n.Get("Onb.ConnectionOk");
                    ShowAnalysis(new StorageAnalysisViewModel(a));
                }
                else
                {
                    testStatus.Text = L10n.Get("Onb.ConnectionOk") + " " + L10n.Get("Dialog.NoAnalysis");
                }
            }
            catch (OperationCanceledException) { testStatus.Visibility = Visibility.Collapsed; }
            catch (Exception ex)
            {
                testStatus.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
                testStatus.Text = L10n.Format("Dialog.TestFailed", ex.Message);
            }
            finally
            {
                testBar.Visibility = Visibility.Collapsed;
                testButton.IsEnabled = true;
                testCts?.Dispose(); testCts = null;
            }
        }
        testButton.Click += async (_, _) => await RunAnalysisAsync();

        void Sync()
        {
            var smb = kind.SelectedIndex == 1;
            var imap = kind.SelectedIndex == 2;
            pathRow.Visibility = pathHint.Visibility = imap ? Visibility.Collapsed : Visibility.Visible;
            imapPanel.Visibility = imap ? Visibility.Visible : Visibility.Collapsed;
            if (!editing) required.IsChecked = !imap;            // an IMAP server is an optional extra copy by default
            path.PlaceholderText = smb ? @"\\nas\archive\mailgrove" : @"C:\Users\…\Documents\Mailgrove";
            pathHint.Text = smb ? L10n.Get("Dialog.HintShare") : L10n.Get("Dialog.HintLocal");
            useCred.Visibility = smb ? Visibility.Visible : Visibility.Collapsed;
            credPanel.Visibility = smb && useCred.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        // A changed target invalidates the analysis: it has to be tested again.
        kind.SelectionChanged += (_, _) => { Sync(); ResetAnalysis(); };
        useCred.Checked += (_, _) => { Sync(); ResetAnalysis(); };
        useCred.Unchecked += (_, _) => { Sync(); ResetAnalysis(); };
        path.TextChanged += (_, _) => { if (analysis is not null) ResetAnalysis(); };
        user.TextChanged += (_, _) => { if (analysis is not null) ResetAnalysis(); };
        pass.PasswordChanged += (_, _) => { if (analysis is not null) ResetAnalysis(); };
        imapForm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ImapAccountForm.BaseFolder)) SyncImapHint();
            if (e.PropertyName is nameof(ImapAccountForm.Host) or nameof(ImapAccountForm.Port) or nameof(ImapAccountForm.User)
                or nameof(ImapAccountForm.Password) or nameof(ImapAccountForm.Security) or nameof(ImapAccountForm.BaseFolder) && analysis is not null)
                ResetAnalysis();
        };
        Sync();

        pick.Click += async (_, _) =>
        {
            // The Windows folder dialog; for a share it opens at "This PC" (connected drives, "Network" in the navigation pane).
            var picker = new FolderPicker { SuggestedStartLocation = kind.SelectedIndex == 1 ? PickerLocationId.ComputerFolder : PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var chosen = ViewModel.NormalizeStoragePath(kind.SelectedIndex == 1 ? StorageKind.SmbShare : StorageKind.LocalFolder, folder.Path);
            if (UncPath.IsNetwork(folder.Path) && kind.SelectedIndex != 1) kind.SelectedIndex = 1;    // a network folder is a share
            path.Text = chosen.Path;
            if (chosen.Note is not null) pathHint.Text = chosen.Note;
            if (!editing) _ = RunAnalysisAsync();            // the test starts by itself
        };

        var panel = new StackPanel
        {
            Spacing = DialogLayout.FieldSpacing, MinWidth = 880,
            Children = { kind, name, pathRow, pathHint, imapPanel, useCred, credPanel, required, requiredNote, enabled, testButton, testBar, testStatus, analysisPanel, error },
        };
        var dlg = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = Root, Title = editing ? L10n.Get("Dialog.EditStorage") : L10n.Get("Dialog.AddStorage"), Content = scroller,
            PrimaryButtonText = editing ? L10n.Get("Dialog.Apply") : StorageAnalysisViewModel.AddText, CloseButtonText = L10n.Get("Common.Cancel"), DefaultButton = ContentDialogButton.Primary,
        });
        scroller.Content = panel;
        // wide enough for the three buttons of the analysis with their full texts
        dlg.Resources["ContentDialogMaxWidth"] = 1000.0;
        dlgRef = dlg;
        dlg.Closing += (_, _) => testCts?.Cancel();
        dlg.PrimaryButtonClick += (sender, a) =>
        {
            NormalizeTypedPath();
            var smb = kind.SelectedIndex == 1;
            var imap = kind.SelectedIndex == 2;
            var problem = imap ? imapForm.ValidateAsStorage(passwordRequired: !editing)
                : SettingsViewModel.ValidateStorage(smb ? StorageKind.SmbShare : StorageKind.LocalFolder, path.Text,
                    smb && useCred.IsChecked == true, user.Text, pass.Password, hasStoredLogon: editing && !string.IsNullOrEmpty(existing!.CredentialTarget));
            if (problem is not null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                a.Cancel = true;
                return;
            }
            // Adding runs the connection test by itself: the dialog stays open until it succeeded (then the analysis with the copy options
            // shows) or names the problem. Nothing is added before.
            if (!editing && analysis is null) { a.Cancel = true; _ = RunAnalysisAsync(); }
        };
        // Screenshots (--storage-dialog): the dialog is open while the window is captured; the capture draws it over the page.
        if (demo)
        {
            CaptureOverlay.Current = dlg;
            dlg.Opened += (_, _) => _ = RunAnalysisAsync();
        }
        var result = await dlg.ShowAsync();
        CaptureOverlay.Current = null;
        if (result == ContentDialogResult.None)
        {
            if (candidate is not null) ViewModel.DiscardCandidate(candidate);   // cancelled: the logon stored for the test goes again
            return;
        }

        if (kind.SelectedIndex == 2)
        {
            if (existing is null)
            {
                var copyNowImap = result == ContentDialogResult.Primary && analysis is { } an && an.PrimaryText == StorageAnalysisViewModel.CopyNowText;
                if (copyNowImap) await ViewModel.AddImapStorageAndSyncAsync(imapForm, name.Text, required.IsChecked == true);
                else ViewModel.AddImapStorage(imapForm, name.Text, required.IsChecked == true);
            }
            else ViewModel.UpdateImapStorage(existing, imapForm, name.Text, required.IsChecked == true, enabled.IsChecked == true);
            return;
        }
        var k = kind.SelectedIndex == 1 ? StorageKind.SmbShare : StorageKind.LocalFolder;
        var wantsCred = k == StorageKind.SmbShare && useCred.IsChecked == true;
        if (existing is null)
        {
            var copyNow = result == ContentDialogResult.Primary && analysis is { } an && an.PrimaryText == StorageAnalysisViewModel.CopyNowText;
            if (copyNow)
                await ViewModel.AddStorageAndSyncAsync(name.Text, k, path.Text, required.IsChecked == true, wantsCred ? user.Text : null, wantsCred ? pass.Password : null);
            else
                ViewModel.AddStorage(name.Text, k, path.Text, required.IsChecked == true, wantsCred ? user.Text : null, wantsCred ? pass.Password : null);
        }
        else
        {
            ViewModel.UpdateStorage(existing, name.Text, k, path.Text, required.IsChecked == true, enabled.IsChecked == true, wantsCred,
                wantsCred ? user.Text : null, wantsCred ? pass.Password : null);
        }
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => RemoveAccount_ClickAsync(sender, e), "RemoveAccount_Click");

    private async Task RemoveAccount_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountItem a) return;
        var r = await ConfirmAsync(L10n.Get("Account.RemoveTitle"), L10n.Format("Account.RemoveBody", a.DisplayName), L10n.Get("Account.RemoveButton"));
        if (r == ContentDialogResult.Primary) ViewModel.RemoveAccount(a);
    }

    /// <summary>
    /// "Add IMAP account" / "Edit account": all fields (name, server, port, SSL/TLS or STARTTLS, user, password) with "Check connection".
    /// Returns the form on "Add"/"Apply", otherwise null.
    /// </summary>
    private async Task<ImapAccountForm?> ShowImapDialogAsync(ImapAccountForm form, bool editing)
    {
        var view = new ImapAccountFormView { Form = form, MinWidth = 480, RequirePassword = !editing || form.User.Length == 0 };   // a dialog is 548 px wide at most; 24 px padding on each side leaves about 500. When editing, the user name comes from the stored sign-in: without one the password is missing.
        // "Take over from Outlook": the IMAP accounts of the Outlook profile, everything is filled in except the password. Manual entry stays.
        ComboBox? takeOver = null;
        IReadOnlyList<DiscoveredAccount> discovered = [];
        if (!editing && ViewModel.HasOutlook)
        {
            discovered = await ViewModel.DiscoverImapAccountsAsync();
            if (discovered.Count > 0)
            {
                takeOver = new ComboBox { Header = L10n.Get("Settings.TakeOverFromOutlook"), HorizontalAlignment = HorizontalAlignment.Stretch };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(takeOver, "TakeOverFromOutlook");
                takeOver.Items.Add(L10n.Get("Settings.TakeOverNone"));
                foreach (var d in discovered) takeOver.Items.Add(string.IsNullOrWhiteSpace(d.EmailAddress) ? d.DisplayName : d.EmailAddress);
                takeOver.SelectedIndex = 0;
            }
        }
        var error = new TextBlock { Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var note = new TextBlock
        {
            Text = editing ? L10n.Get("Dialog.PwdKeep") : L10n.Get("Dialog.PwdStored"),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], TextWrapping = TextWrapping.Wrap,
        };
        var dlg = new ContentDialog
        {
            XamlRoot = Root, Title = editing ? L10n.Get("Dialog.EditImap") : L10n.Get("Dialog.AddImap"), PrimaryButtonText = editing ? L10n.Get("Dialog.Apply") : StorageAnalysisViewModel.AddText,
            CloseButtonText = L10n.Get("Common.Cancel"), DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 700, Content = new StackPanel { Spacing = DialogLayout.FieldSpacing } },
        };
        DialogLayout.Apply(dlg);
        var stack = (StackPanel)((ScrollViewer)dlg.Content).Content;
        if (takeOver is not null)
        {
            stack.Children.Add(takeOver);
            stack.Children.Add(new TextBlock { Text = L10n.Get("Settings.TakeOverHint"), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            takeOver.SelectionChanged += (_, _) =>
            {
                if (takeOver.SelectedIndex <= 0) return;
                var d = ImapAccountForm.FromDiscovered(discovered[takeOver.SelectedIndex - 1]);
                form.DisplayName = d.DisplayName; form.Host = d.Host; form.Security = d.Security; form.Port = d.Port; form.User = d.User; form.EmailAddress = d.EmailAddress;
                view.Form = form; view.FocusFirstEmptyField();   // only the password is left
            };
        }
        stack.Children.Add(view); stack.Children.Add(error); stack.Children.Add(note);
        dlg.PrimaryButtonClick += (_, a) =>
        {
            if (form.Validate(passwordRequired: !editing) is { } problem)
            {
                error.Text = problem; error.Visibility = Visibility.Visible; a.Cancel = true;
            }
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary ? form : null;
    }

    private async void AddImap_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => AddImap_ClickAsync(sender, e), "AddImap_Click");

    private async Task AddImap_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (await ShowImapDialogAsync(new ImapAccountForm(), editing: false) is { } form) ViewModel.AddImapAccount(form);
    }

    private async void EditAccount_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => EditAccount_ClickAsync(sender, e), "EditAccount_Click");

    private async Task EditAccount_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountItem item || !item.IsImap) return;
        if (await ShowImapDialogAsync(ViewModel.EditFormFor(item), editing: true) is { } form) ViewModel.UpdateImapAccount(item, form);
    }

    private async void AddOutlook_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => AddOutlook_ClickAsync(sender, e), "AddOutlook_Click");

    private async Task AddOutlook_ClickAsync(object sender, RoutedEventArgs e)
    {
        var stores = await ViewModel.ListOutlookStoresAsync();
        var list = new ListView { ItemsSource = stores, SelectionMode = ListViewSelectionMode.Single, MinWidth = 380, MaxHeight = 260 };
        // long paths wrap instead of being cut off at the dialog edge
        list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><TextBlock Text='{Binding Description}' TextWrapping='Wrap' Margin='0,4' /></DataTemplate>");
        var panel = new StackPanel { Spacing = DialogLayout.FieldSpacing, Children = { new TextBlock { Text = L10n.Get("Dialog.StoresIntro"), TextWrapping = TextWrapping.Wrap }, list } };
        var dlg = DialogLayout.Apply(new ContentDialog { XamlRoot = Root, Title = L10n.Get("Dialog.ChooseStore"), Content = panel, PrimaryButtonText = StorageAnalysisViewModel.AddText, CloseButtonText = L10n.Get("Common.Cancel"), IsPrimaryButtonEnabled = false });
        list.SelectionChanged += (_, _) => dlg.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && list.SelectedItem is OutlookStoreInfo s)
            ViewModel.AddOutlookStore(s);
    }

    private async void AddPst_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => AddPst_ClickAsync(sender, e), "AddPst_Click");

    private async Task AddPst_ClickAsync(object sender, RoutedEventArgs e)
    {
        foreach (var path in await PickPstFilesAsync()) ViewModel.AddPstFile(path);
    }

    private async Task ShowDemoDialogAsync(string which)
    {
        await Task.Delay(400);
        switch (which)
        {
            case "imap": await ShowImapDialogAsync(new ImapAccountForm(), editing: false); break;
            case "imap-edit":
                if (ViewModel.Accounts.FirstOrDefault(a => a.IsImap) is { } imap) await ShowImapDialogAsync(ViewModel.EditFormFor(imap), editing: true);
                break;
            case "remove-account":
                if (ViewModel.Accounts.FirstOrDefault() is { } a) await ConfirmAsync(L10n.Get("Account.RemoveTitle"), L10n.Format("Account.RemoveBody", a.DisplayName), L10n.Get("Account.RemoveButton"));
                break;
            case "remove-import":
                if (ViewModel.Imports.FirstOrDefault() is { } i) await ConfirmAsync(L10n.Get("Import.RemoveTitle"), SettingsViewModel.RemoveImportText(i), L10n.Get("Import.RemoveButton"));
                break;
            case "retention-confirm":
                await ConfirmAsync(L10n.Get("Retention.ConfirmTitle"), L10n.Format("Retention.ConfirmBody", (1284).ToString("N0", Loc.Culture), L10n.Format("Common.Quoted", "Example Mail"), "365") + " " + L10n.Get("Retention.ConfirmMove"), L10n.Get("Retention.ConfirmButton"));
                break;
            case "choose-store": await AddOutlook_ClickAsync(this, new RoutedEventArgs()); break;
            case "remove-storage":
                if (ViewModel.Storages.FirstOrDefault() is { } st) await ConfirmAsync(StorageTexts.RemoveTitle, StorageTexts.RemoveText(st.DisplayName, false), L10n.Get("Storage.RemoveButton"));
                break;
            case "retention-permanent": await ConfirmAsync(L10n.Get("Retention.PermTitle"), L10n.Get("Retention.PermBody"), L10n.Get("Retention.PermButton")); break;
            case "retention-one-copy": await ConfirmAsync(L10n.Get("Retention.PermTitle"), L10n.Get("Retention.PermNeedsTwoCopiesBody"), L10n.Get("Retention.AddSecondLocation")); break;
            case "update": await App.GetService<UpdateController>().ShowDemoAsync(); break;
        }
    }

    private async void ImportPst_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => ImportDialog.ShowAsync(Root), "ImportPst_Click");

    private async void RemoveImport_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => RemoveImport_ClickAsync(sender, e), "RemoveImport_Click");

    private async Task RemoveImport_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not ImportItem item) return;
        // The text says exactly what happens: only the entry goes, the emails stay, the PST file is not changed.
        var r = await ConfirmAsync(L10n.Get("Import.RemoveTitle"), SettingsViewModel.RemoveImportText(item), L10n.Get("Import.RemoveButton"));
        if (r == ContentDialogResult.Primary) ViewModel.RemoveImport(item);
    }

    /// <summary>"Add this account directly via IMAP" under a mailbox in Outlook that is an IMAP OST: the IMAP dialog, prefilled from Outlook. The OST source stays.</summary>
    private async void AddImapFromOst_Click(object sender, RoutedEventArgs e) => await SafeAsync.RunAsync(() => AddImapFromOst_ClickAsync(sender, e), "AddImapFromOst_Click");

    private async Task AddImapFromOst_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountItem item) return;
        var form = await ViewModel.ImapFormForOstAsync(item) ?? new ImapAccountForm { EmailAddress = item.EmailAddress, User = item.EmailAddress };
        if (await ShowImapDialogAsync(form, editing: false) is { } done) ViewModel.AddImapAccount(done);
    }

    private static async Task<IReadOnlyList<string>> PickPstFilesAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pst");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var files = await picker.PickMultipleFilesAsync();       // several files at once
        return files is null ? [] : files.Select(f => f.Path).ToList();
    }
}
