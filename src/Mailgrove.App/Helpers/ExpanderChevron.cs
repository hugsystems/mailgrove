using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.AnimatedVisuals;

namespace Mailgrove.App.Helpers;

/// <summary>
/// The chevron of an <see cref="Expander"/> is an animated icon. Without a frame clock (disconnected session, capture, remote desktop in the
/// background) the animation stops halfway: a collapsed expander then shows the "open" chevron. This attached property swaps the animation for
/// a static glyph that follows <see cref="Expander.IsExpanded"/>: down when collapsed, up when expanded (the standard chevron states).
/// </summary>
public static class ExpanderChevron
{
    public static readonly DependencyProperty StaticGlyphProperty = DependencyProperty.RegisterAttached(
        "StaticGlyph", typeof(bool), typeof(ExpanderChevron), new PropertyMetadata(false, OnChanged));

    public static bool GetStaticGlyph(DependencyObject d) => (bool)d.GetValue(StaticGlyphProperty);
    public static void SetStaticGlyph(DependencyObject d, bool value) => d.SetValue(StaticGlyphProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Expander expander || e.NewValue is not true) return;
        expander.Loaded += (_, _) => Apply(expander);
        expander.Expanding += (_, _) => Apply(expander, expanded: true);
        expander.Collapsed += (_, _) => Apply(expander, expanded: false);
    }

    private static void Apply(Expander expander, bool? expanded = null)
    {
        foreach (var icon in expander.FindDescendants<AnimatedIcon>())
        {
            icon.Source = null;
            icon.FallbackIconSource = new FontIconSource { Glyph = (expanded ?? expander.IsExpanded) ? "\uE70E" : "\uE70D", FontSize = 12 };
        }
    }
}
