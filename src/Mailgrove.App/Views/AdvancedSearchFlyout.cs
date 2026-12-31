using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mailgrove.App.Views;

/// <summary>
/// The panel of the "Advanced" button next to the search box (U6): the fields of an advanced search, all combined with AND. Whatever is
/// entered is written into the search box as operators (so the user learns the syntax), and what is typed in the box is read back into the
/// fields the next time the panel opens. The fields are <see cref="AdvancedSearchFields"/>; the account and the folder come from the tree.
/// </summary>
public static class AdvancedSearchFlyout
{
    public static Flyout Create(ArchiveViewModel vm)
    {
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        var from = new TextBox { Header = L10n.Get("Adv.From") };
        var toCc = new TextBox { Header = L10n.Get("Adv.ToCc") };
        var subject = new TextBox { Header = L10n.Get("Adv.Subject") };
        var words = new TextBox { Header = L10n.Get("Adv.Words") };
        var exact = new CheckBox { Content = L10n.Get("Adv.Exact"), MinWidth = 0 };
        var dateFrom = DialogLayout.DateField(L10n.Get("Adv.DateFrom"));
        var dateTo = DialogLayout.DateField(L10n.Get("Adv.DateTo"));
        var hasAttachment = new CheckBox { Content = L10n.Get("Adv.HasAttachment"), MinWidth = 0, VerticalAlignment = VerticalAlignment.Bottom };   // on the line of the field next to it
        var attachmentName = new TextBox { Header = L10n.Get("Adv.AttachmentName") };
        var account = new ComboBox { Header = L10n.Get("Adv.Account"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var folder = new ComboBox { Header = L10n.Get("Adv.Folder"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true };
        var query = new TextBlock { Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var help = new TextBlock { Text = L10n.Get("Adv.Help"), Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var search = new Button { Content = L10n.Get("Adv.Apply"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], MinWidth = 120 };
        var reset = new Button { Content = L10n.Get("Adv.Reset"), MinWidth = 120 };

        Grid TwoColumns(FrameworkElement a, FrameworkElement b)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(a);
            Grid.SetColumn(b, 1); g.Children.Add(b);
            return g;
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(reset); buttons.Children.Add(search);
        var panel = new StackPanel { Spacing = 12, Width = 440 };
        foreach (FrameworkElement e in new FrameworkElement[]
                 {
                     TwoColumns(from, toCc), subject, words, exact, TwoColumns(dateFrom, dateTo), TwoColumns(hasAttachment, attachmentName),
                     TwoColumns(account, folder), DialogLayout.Lines(new TextBlock { Text = L10n.Get("Adv.QueryLabel"), Style = caption }, query), buttons, help,
                 })
            panel.Children.Add(e);

        var scopes = new List<FolderItem>();
        var loading = false;

        string other = "";

        AdvancedSearchFields Read() => new()
        {
            From = from.Text, ToCc = toCc.Text, Subject = subject.Text, Words = words.Text, ExactPhrase = exact.IsChecked == true,
            After = dateFrom.Date is { } a ? DateOnly.FromDateTime(a.Date) : null,
            Before = dateTo.Date is { } b ? DateOnly.FromDateTime(b.Date) : null,
            HasAttachment = hasAttachment.IsChecked == true, AttachmentName = attachmentName.Text,
            Folder = folder.Text ?? "",
            Other = other,
        };

        void ShowQuery() => query.Text = loading ? "" : Read().ToQueryText();

        void FillFolders()
        {
            var current = folder.Text ?? "";
            folder.Items.Clear();
            if (account.SelectedIndex is >= 0 and var i && i < scopes.Count)
                foreach (var p in vm.FolderSuggestions(scopes[i])) folder.Items.Add(p);
            folder.Text = current;
        }

        // Opening: the fields show what the search box says now, the account shows the node selected in the tree.
        void Load()
        {
            loading = true;
            var f = vm.ReadFields();
            other = f.Other;
            from.Text = f.From; toCc.Text = f.ToCc; subject.Text = f.Subject; words.Text = f.Words; exact.IsChecked = f.ExactPhrase;
            dateFrom.Date = f.After is { } a ? new DateTimeOffset(a.ToDateTime(TimeOnly.MinValue)) : null;
            dateTo.Date = f.Before is { } b ? new DateTimeOffset(b.ToDateTime(TimeOnly.MinValue)) : null;
            hasAttachment.IsChecked = f.HasAttachment; attachmentName.Text = f.AttachmentName;
            scopes = [.. vm.ScopeChoices()];
            account.Items.Clear();
            foreach (var n in scopes) account.Items.Add((vm.ScopeDepth(n) > 0 ? "    " : "") + n.Name);
            var sel = scopes.IndexOf(vm.SelectedFolder);
            // a folder is selected in the tree: its account is the scope, its path the folder
            if (sel < 0) sel = scopes.FindIndex(n => n.AccountId == vm.SelectedFolder.AccountId && n.FolderPath.Length == 0 && n.GroupId == vm.SelectedFolder.GroupId);
            account.SelectedIndex = sel < 0 ? 0 : sel;
            FillFolders();
            folder.Text = f.Folder.Length > 0 ? f.Folder : vm.SelectedFolder.FolderPath;
            loading = false;
            ShowQuery();
        }

        void Apply()
        {
            var fields = Read();
            var scope = account.SelectedIndex is >= 0 and var i && i < scopes.Count ? scopes[i] : null;
            // The folder chosen in the tree is part of the scope already; the panel's folder field writes the folder: operator.
            if (scope is not null && scope.FolderPath.Length > 0) scope = scopes.FirstOrDefault(n => n.AccountId == scope.AccountId && n.FolderPath.Length == 0) ?? scope;
            vm.ApplyFields(fields, scope);
        }

        foreach (var t in new[] { from, toCc, subject, words, attachmentName }) t.TextChanged += (_, _) => ShowQuery();
        folder.TextSubmitted += (_, _) => ShowQuery();
        folder.SelectionChanged += (_, _) => { if (!loading && folder.SelectedItem is string s) { folder.Text = s; ShowQuery(); } };
        foreach (var c in new[] { exact, hasAttachment }) { c.Checked += (_, _) => ShowQuery(); c.Unchecked += (_, _) => ShowQuery(); }
        dateFrom.DateChanged += (_, _) => ShowQuery();
        dateTo.DateChanged += (_, _) => ShowQuery();
        account.SelectionChanged += (_, _) => { if (!loading) { folder.Text = ""; FillFolders(); } ShowQuery(); };

        // The flyout has its own surface and padding. Only the capture (--adv-search) needs a background: it draws the content without the flyout.
        var content = new Border { Child = new ScrollViewer { Content = panel, MaxHeight = 700, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        if (App.StartArgs.ContainsKey("adv-search")) { content.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"]; content.Padding = new Thickness(16); }
        var flyout = new Flyout { Content = content, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (_, _) => Load();
        search.Click += (_, _) => { Apply(); flyout.Hide(); };
        reset.Click += (_, _) => { vm.SearchText = ""; Load(); };
        return flyout;
    }
}
