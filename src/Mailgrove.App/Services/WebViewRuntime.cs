using Mailgrove.App.ViewModels;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;

namespace Mailgrove.App.Services;

/// <summary>
/// Detects the WebView2 (Evergreen) runtime once. Without it the reading pane falls back to a text view (C-01).
/// Never throws; "not sure" counts as "not available" so the app never crashes on a PC without the runtime (LTSC, Server).
/// </summary>
public static class WebViewRuntime
{
    private static bool? _available;

    public static bool IsAvailable => _available ??= Detect();

    private static bool Detect()
    {
        // Test hook: pretend the runtime is missing (screenshots, tests of the text-only view).
        if (Environment.GetEnvironmentVariable("MAILGROVE_NO_WEBVIEW") == "1") return false;
        var key = @"Microsoft\EdgeUpdate\Clients\" + WebViewRuntimeCheck.ClientGuid;
        string?[] fromRegistry =
        [
            Read(RegistryHive.LocalMachine, RegistryView.Registry64, key),
            Read(RegistryHive.LocalMachine, RegistryView.Registry32, key),
            Read(RegistryHive.CurrentUser, RegistryView.Default, key),
        ];
        return WebViewRuntimeCheck.IsAvailable(fromRegistry, CoreWebView2Environment.GetAvailableBrowserVersionString);
    }

    private static string? Read(RegistryHive hive, RegistryView view, string key)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var k = baseKey.OpenSubKey(@"SOFTWARE\" + key);
            return k?.GetValue("pv") as string;
        }
        catch { return null; }
    }
}
