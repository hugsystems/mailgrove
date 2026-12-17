using System.Reflection;
using Mailgrove.App.Helpers;

namespace Mailgrove.App.Services;

/// <summary>Texts and files of the Settings › About card.</summary>
public static class AboutInfo
{
    public static string VersionText
    {
        get
        {
            var v = typeof(AboutInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? typeof(AboutInfo).Assembly.GetName().Version?.ToString() ?? "";
            var plus = v.IndexOf('+');                    // drop the source revision suffix
            return L10n.Format("Settings.AboutVersion", plus > 0 ? v[..plus] : v);
        }
    }

    /// <summary>Full path of a document that ships next to the exe (LICENSE, THIRD-PARTY-NOTICES.md), or null when it is missing.</summary>
    public static string? FindDocument(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        return File.Exists(path) ? path : null;
    }
}
