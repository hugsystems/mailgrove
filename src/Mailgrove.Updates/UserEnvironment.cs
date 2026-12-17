using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Mailgrove.Updates;

/// <summary>The user PATH (HKCU\Environment\Path): add and remove one folder, nothing else.</summary>
public static class UserEnvironment
{
    private const string PathValue = "Path";

    /// <summary>Returns <paramref name="path"/> with <paramref name="folder"/> appended; unchanged if it is already there (case, trailing slash ignored).</summary>
    public static string AddFolder(string path, string folder)
    {
        var parts = Split(path);
        if (parts.Any(p => Same(p, folder))) return path;
        parts.Add(folder.TrimEnd('\\'));
        return string.Join(';', parts);
    }

    public static string RemoveFolder(string path, string folder) =>
        string.Join(';', Split(path).Where(p => !Same(p, folder)));

    public static void AddToPath(RegistryKey userRoot, string folder) => Edit(userRoot, p => AddFolder(p, folder));

    public static void RemoveFromPath(RegistryKey userRoot, string folder) => Edit(userRoot, p => RemoveFolder(p, folder));

    private static void Edit(RegistryKey userRoot, Func<string, string> change)
    {
        using var env = userRoot.CreateSubKey("Environment")!;
        // Keep %VARIABLES% unexpanded and the value type as it was (usually REG_EXPAND_SZ).
        var current = env.GetValue(PathValue, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var kind = env.GetValue(PathValue) is null ? RegistryValueKind.ExpandString : env.GetValueKind(PathValue);
        var updated = change(current);
        if (updated == current) return;
        env.SetValue(PathValue, updated, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
    }

    private static List<string> Split(string path) =>
        path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    /// <summary>Tells running programs (Explorer, new terminals) that the environment changed.</summary>
    public static void Broadcast()
    {
        try { SendMessageTimeout((IntPtr)0xffff, 0x001A /* WM_SETTINGCHANGE */, UIntPtr.Zero, "Environment", 0x0002 /* SMTO_ABORTIFHUNG */, 2000, out _); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* cosmetic: new processes read the registry anyway */ }
    }
}
