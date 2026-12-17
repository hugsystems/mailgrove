using Microsoft.UI.Xaml;

namespace Mailgrove.App.Helpers;

/// <summary>Function bindings for x:Bind (visibility helpers).</summary>
public static class Vis
{
    public static Visibility Show(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility Hide(bool b) => b ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility NotNull(object? o) => o is null ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility NotEmpty(string? s) => string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;
    public static bool Not(bool b) => !b;
    public static bool HasText(string? s) => !string.IsNullOrEmpty(s);
    public static Microsoft.UI.Xaml.Controls.InfoBarSeverity Severity(bool isError) =>
        isError ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success;
    public static Microsoft.UI.Xaml.Controls.InfoBarSeverity OkOrError(bool ok) =>
        ok ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error;
    public static double Num(double d) => d;
}
