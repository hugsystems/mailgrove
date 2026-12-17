using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Mailgrove.App.Helpers;

public static class VisualTreeExtensions
{
    /// <summary>All descendants of type <typeparamref name="T"/> in the visual tree, in document order.</summary>
    public static IEnumerable<T> FindDescendants<T>(this DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in child.FindDescendants<T>()) yield return nested;
        }
    }
}
