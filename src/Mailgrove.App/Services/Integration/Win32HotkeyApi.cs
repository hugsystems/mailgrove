using System.Runtime.InteropServices;

namespace Mailgrove.App.Services.Integration;

/// <summary>
/// RegisterHotKey on a hidden message-only window of the UI thread: WM_HOTKEY arrives through the normal message loop
/// of the app, also while the main window is hidden in the notification area. Create and dispose on the UI thread.
/// </summary>
public sealed class Win32HotkeyApi : IHotkeyApi, IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WNDCLASSEX c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClassW(string name, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr hInstance, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);

    private readonly WndProc _proc;   // kept in a field: the native window calls it
    private readonly string _className = "MailgroveHotkeyWindow_" + Guid.NewGuid().ToString("N");
    private IntPtr _hwnd;
    private IntPtr _hInstance;

    /// <summary>Raised on the UI thread with the hotkey id.</summary>
    public event Action<int>? HotkeyPressed;

    public Win32HotkeyApi()
    {
        _proc = OnMessage;
        _hInstance = GetModuleHandleW(null);
        var cls = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = _hInstance,
            lpszClassName = _className,
        };
        if (RegisterClassExW(ref cls) == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        _hwnd = CreateWindowExW(0, _className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, _hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            UnregisterClassW(_className, _hInstance);
            throw new System.ComponentModel.Win32Exception(err);
        }
    }

    private IntPtr OnMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY)
        {
            try { HotkeyPressed?.Invoke((int)wParam); } catch { /* never let an exception cross the native boundary */ }
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public HotkeyRegisterResult TryRegister(int id, HotkeyModifiers modifiers, int virtualKey)
    {
        if (RegisterHotKey(_hwnd, id, (uint)modifiers | MOD_NOREPEAT, (uint)virtualKey)) return new(true, 0);
        return new(false, Marshal.GetLastWin32Error());
    }

    public void Unregister(int id) => UnregisterHotKey(_hwnd, id);

    public void Dispose()
    {
        if (_hwnd == IntPtr.Zero) return;
        UnregisterHotKey(_hwnd, HotkeyManager.HotkeyId);
        DestroyWindow(_hwnd);
        UnregisterClassW(_className, _hInstance);
        _hwnd = IntPtr.Zero;
    }
}
