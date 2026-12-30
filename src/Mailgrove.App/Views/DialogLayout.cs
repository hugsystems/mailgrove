using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mailgrove.App.Views;

/// <summary>
/// One spacing scale for every dialog and flyout (brief U1, part 4): 24 px dialog padding, 12 px between fields, 8 px between label and
/// field, the primary button on the right, all buttons of equal width. Dialogs call <see cref="Apply"/> once; their content uses
/// <see cref="FieldSpacing"/> for stacks and the control's own header for the label (the default header gap is 8 px).
/// </summary>
public static class DialogLayout
{
    public const double Padding = 24;
    public const double FieldSpacing = 12;
    public const double LabelSpacing = 8;
    public const double ButtonWidth = 132;

    /// <summary>Lines of one block (the analysis, the result): one fixed line spacing.</summary>
    public const double LineSpacing = 4;

    /// <summary>A date field in the language of the app. By itself the control takes placeholder, calendar and format from the language of Windows.</summary>
    public static CalendarDatePicker DateField(string header) => new()
    {
        Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, Language = Mailgrove.Localization.Loc.Culture.Name,
        PlaceholderText = Helpers.L10n.Get("Archive_DateFrom.PlaceholderText"),
        DateFormat = Mailgrove.Localization.Loc.IsGerman ? "{day.integer}.{month.integer}.{year.full}" : "{month.integer}/{day.integer}/{year.full}",
    };

    public static StackPanel Lines(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = LineSpacing };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    /// <summary>A label above a field, like the header of a ComboBox (label spacing 8 px).</summary>
    public static StackPanel Labelled(string label, UIElement content) =>
        new() { Spacing = LabelSpacing, Children = { new TextBlock { Text = label }, content } };

    /// <summary>A vertical stack with the field spacing.</summary>
    public static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = FieldSpacing };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    /// <summary>Padding, equal button widths and the primary button on the right. Safe to call for every ContentDialog.</summary>
    public static ContentDialog Apply(ContentDialog dlg)
    {
        dlg.Resources["ContentDialogPadding"] = new Thickness(Padding);
        dlg.Resources["ContentDialogButtonSpacing"] = 8.0;
        // The template's visual states move the buttons again when the dialog is shown or resized: arrange after each layout until it holds.
        dlg.Opened += (_, _) => Arrange(dlg);
        dlg.SizeChanged += (_, _) => Arrange(dlg);
        dlg.LayoutUpdated += (_, _) => Arrange(dlg);
        // Screenshots (--dialog <name>): the dialog is open while the window is captured; the capture draws it over the page.
        if (App.StartArgs.ContainsKey("dialog") || App.StartArgs.ContainsKey("storage-dialog")) Helpers.CaptureOverlay.Current = dlg;
        return dlg;
    }

    private static void Arrange(ContentDialog dlg)
    {
        var primary = Find<Button>(dlg, "PrimaryButton");
        var secondary = Find<Button>(dlg, "SecondaryButton");
        var close = Find<Button>(dlg, "CloseButton");
        foreach (var b in new[] { primary, secondary, close })
            if (b is not null && b.MinWidth < ButtonWidth) { b.MinWidth = ButtonWidth; b.HorizontalAlignment = HorizontalAlignment.Stretch; }
        // WinUI puts the primary button first (left). The primary action belongs on the right, next to the window edge.
        if (primary is { Visibility: Visibility.Visible } && close is { Visibility: Visibility.Visible } && Grid.GetColumn(primary) < Grid.GetColumn(close))
        {
            var p = Grid.GetColumn(primary);
            Grid.SetColumn(primary, Grid.GetColumn(close));
            Grid.SetColumn(close, p);
        }
    }

    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t && t.Name == name) return t;
            if (Find<T>(child, name) is { } nested) return nested;
        }
        return null;
    }
}
