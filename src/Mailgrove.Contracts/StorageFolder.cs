using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Mailgrove.Contracts;

/// <summary>
/// Creates folders inside a storage location, but never the location itself. <see cref="Directory.CreateDirectory(string)"/> creates every missing
/// parent: when a location was renamed or a share went away in the middle of a run, it would bring the old path back as a second, empty archive.
/// </summary>
public static class StorageFolder
{
    private const int AccessDenied = 5, PathNotFound = 3, AlreadyExists = 183;

    /// <summary>
    /// Makes sure <paramref name="root"/>\<paramref name="parts"/> exists and returns it. One level at a time, so a missing root is a
    /// <see cref="DirectoryNotFoundException"/> also when it disappears between two calls.
    /// </summary>
    public static string CreateBelow(string root, params string[] parts)
    {
        var path = root;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if (!Directory.Exists(path)) CreateOne(path);
        }
        return path;
    }

    private static void CreateOne(string path)
    {
        if (CreateDirectoryW(Long(Path.GetFullPath(path)), IntPtr.Zero)) return;
        var error = Marshal.GetLastWin32Error();
        if (error == AlreadyExists && Directory.Exists(path)) return;   // another machine was faster
        var text = new Win32Exception(error).Message;
        throw error switch
        {
            PathNotFound => new DirectoryNotFoundException($"{path}: {text}"),
            AccessDenied => new UnauthorizedAccessException($"{path}: {text}"),
            _ => new IOException($"{path}: {text}", unchecked((int)0x80070000 | error)),
        };
    }

    /// <summary>The form without the length limit of the plain Win32 path.</summary>
    private static string Long(string full) =>
        full.Length < 240 || full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
        : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
