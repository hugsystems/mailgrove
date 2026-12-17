using System.Runtime.InteropServices;

namespace Mailgrove.Agent;

internal static class ConsoleWindow
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>
    /// Hides the console window of a scheduled run. Only if this process owns the console (not when started from
    /// a terminal), so an interactive shell is never hidden. The window may still flash briefly at startup.
    /// </summary>
    public static void HideIfOwned()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var window = GetConsoleWindow();
            if (window == IntPtr.Zero) return;
            if (GetConsoleProcessList(new uint[2], 2) != 1) return;
            ShowWindow(window, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Cosmetic only.
        }
    }
}
