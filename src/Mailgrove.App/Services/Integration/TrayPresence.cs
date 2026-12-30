namespace Mailgrove.App.Services.Integration;

/// <summary>The tray icon as Windows sees it. <see cref="Create"/> throws when Windows refuses the icon (no taskbar yet, Explorer hangs).</summary>
public interface ITrayIcon
{
    bool IsCreated { get; }
    void Create();
}

/// <summary>
/// Whether the tray icon is there, and what that means for the window. Windows can refuse the icon, for example at sign-in before the taskbar
/// exists. That never stops the app: it is logged and tried again (see <c>TrayController</c>). Not thread-safe, for the UI thread only.
/// </summary>
public sealed class TrayPresence(ITrayIcon icon, Action<string> log)
{
    /// <summary>Failed attempts in a row after which a hidden window has to come back to the taskbar.</summary>
    public const int AttemptsBeforeWindow = 4;

    private int _failed;

    public bool IsVisible => icon.IsCreated;

    /// <summary>The icon stayed away for <see cref="AttemptsBeforeWindow"/> attempts: a window that is hidden cannot be reached without it.</summary>
    public bool NeedsWindow => !IsVisible && _failed >= AttemptsBeforeWindow;

    /// <summary>Creates the icon if it is not there. Never throws. Only the first failure in a row is logged, and the success that ends the row.</summary>
    public bool TryShow()
    {
        if (icon.IsCreated) { _failed = 0; return true; }
        try { icon.Create(); }
        catch (Exception ex)
        {
            if (_failed++ == 0) log("The tray icon could not be created, trying again later: " + ex.Message);
            return false;
        }
        if (_failed > 0) log($"The tray icon is there now (failed attempts before: {_failed}).");
        _failed = 0;
        return true;
    }

    /// <summary>
    /// Closing hides the window only when the user wants that and the icon can bring it back; otherwise closing ends the app. A missing icon gets
    /// one more attempt here.
    /// </summary>
    public bool HidesOnClose(bool minimizeToTray) => minimizeToTray && TryShow();

    /// <summary>A change of an icon that is there (its tooltip). Windows can refuse this too while Explorer restarts.</summary>
    public void Update(Action change)
    {
        try { change(); }
        catch (Exception ex) { log("The tray icon could not be changed: " + ex.Message); }
    }
}
