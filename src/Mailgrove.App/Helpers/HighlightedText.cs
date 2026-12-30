using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Mailgrove.App.Helpers;

/// <summary>
/// Attached property: shows text with <see cref="Mailgrove.Contracts.SnippetMarkers"/> in a TextBlock; hits get the
/// accent-derived background of <see cref="MarkColors"/> (same colors as in the mail view), in light and dark mode.
/// </summary>
public static class HighlightedText
{
    private static readonly Windows.UI.ViewManagement.AccessibilitySettings Contrast = new();

    public static readonly DependencyProperty MarkupProperty =
        DependencyProperty.RegisterAttached("Markup", typeof(string), typeof(HighlightedText), new PropertyMetadata(null, OnMarkupChanged));

    public static string? GetMarkup(DependencyObject o) => (string?)o.GetValue(MarkupProperty);
    public static void SetMarkup(DependencyObject o, string? v) => o.SetValue(MarkupProperty, v);

    private static void OnMarkupChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.ActualThemeChanged -= OnThemeChanged;
        tb.ActualThemeChanged += OnThemeChanged;
        Apply(tb, e.NewValue as string);
    }

    private static void OnThemeChanged(FrameworkElement sender, object args) => Apply((TextBlock)sender, GetMarkup(sender));

    private static void Apply(TextBlock tb, string? markup)
    {
        tb.TextHighlighters.Clear();
        var (plain, ranges) = MarkedText.Parse(markup);
        tb.Text = plain;
        if (ranges.Count == 0) return;
        var (bg, fg) = Current(tb.ActualTheme == ElementTheme.Dark);
        var highlighter = new Microsoft.UI.Xaml.Documents.TextHighlighter { Background = bg, Foreground = fg };
        foreach (var (start, length) in ranges)
            highlighter.Ranges.Add(new TextRange { StartIndex = start, Length = length });
        tb.TextHighlighters.Add(highlighter);
    }

    /// <summary>Mailgrove green from the logo (#06BE94), the base of the highlight color; independent of the Windows accent color.</summary>
    public static MarkColors.Rgb Accent() => MarkColors.Accent;

    /// <summary>Light green at about 28 % opacity (see <see cref="MarkColors.Tint"/>): the hit is visible, the text stays calm and readable.</summary>
    public static (Brush Background, Brush Foreground) Current(bool dark)
    {
        // High contrast: only the system pair for selected text is sure to be readable with every contrast theme.
        if (Contrast.HighContrast && Application.Current.Resources is { } r)
            return ((Brush)r["SystemColorHighlightColorBrush"], (Brush)r["SystemColorHighlightTextColorBrush"]);
        var (c, alpha, fg) = MarkColors.Tint(MarkColors.Accent, dark);
        return (new SolidColorBrush(Windows.UI.Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B)),
                new SolidColorBrush(Windows.UI.Color.FromArgb(255, fg.R, fg.G, fg.B)));
    }
}
