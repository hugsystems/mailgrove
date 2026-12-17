using Mailgrove.Contracts;
using Mailgrove.Sources.Launcher;
using Microsoft.Win32;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Looks for classic Outlook (the same registry check the launcher uses: the Outlook.Application ProgID and OUTLOOK.EXE under App Paths) and for the
/// new Outlook (the <c>olk.exe</c> alias or the package registration). No COM call, Outlook is never started; any failure counts as "not there".
/// The result is cached for the life of the process.
/// </summary>
public sealed class WindowsOutlookPresence : IOutlookPresence
{
    private readonly Func<bool> _classic;
    private readonly Func<bool> _newOutlook;
    private readonly object _gate = new();
    private OutlookPresenceState? _cached;

    public WindowsOutlookPresence() : this(DetectClassic, DetectNew) { }

    /// <summary>For tests: the two probes.</summary>
    public WindowsOutlookPresence(Func<bool> classic, Func<bool> newOutlook) { _classic = classic; _newOutlook = newOutlook; }

    public OutlookPresenceState State
    {
        get
        {
            lock (_gate)
                return _cached ??= Safe(_classic) ? OutlookPresenceState.Classic : Safe(_newOutlook) ? OutlookPresenceState.NewOnly : OutlookPresenceState.None;
        }
    }

    private static bool Safe(Func<bool> probe)
    {
        try { return probe(); }
        catch (Exception) { return false; }
    }

    private static bool DetectClassic() => ClassicOutlook.IsInstalled;

    private static bool DetectNew()
    {
        // The app execution alias of the new Outlook ("olk.exe") lives in %LOCALAPPDATA%\Microsoft\WindowsApps.
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "olk.exe");
        if (File.Exists(alias)) return true;
        // The package registration of the current user.
        using var packages = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return packages?.GetSubKeyNames().Any(n => n.StartsWith("Microsoft.OutlookForWindows_", StringComparison.OrdinalIgnoreCase)) == true;
    }
}
