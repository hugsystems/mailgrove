using System.Runtime.InteropServices;

namespace Mailgrove.App.Helpers;

/// <summary>Maps a path on a connected network drive to its UNC name (the Windows call is behind this seam, so tests do not need a share).</summary>
public interface IUniversalNames
{
    /// <summary>UNC form of <paramref name="path"/> (e.g. Z:\Mail → \\nas\archive\Mail), or null if the path is not on a network drive.</summary>
    string? TryResolve(string path);
}

/// <summary><c>WNetGetUniversalName</c> (mpr.dll), with <c>WNetGetConnection</c> for the drive root as a fallback.</summary>
public sealed class Win32UniversalNames : IUniversalNames
{
    private const int UniversalNameInfoLevel = 1;
    private const int ErrorMoreData = 234;
    private const int InitialBuffer = 2048;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetUniversalNameW(string localPath, int infoLevel, IntPtr buffer, ref int bufferSize);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, System.Text.StringBuilder remoteName, ref int length);

    public string? TryResolve(string path)
    {
        // A real buffer from the start: with a null buffer the size query answers ERROR_INVALID_PARAMETER (87) instead of
        // ERROR_MORE_DATA on current Windows, and a mapped drive looked like a local path ("Z:\Folder" was refused).
        var size = InitialBuffer;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var rc = WNetGetUniversalNameW(path, UniversalNameInfoLevel, buffer, ref size);
                if (rc == 0)
                    // UNIVERSAL_NAME_INFO { LPWSTR lpUniversalName }: the first field points to the string inside the buffer
                    return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer));
                if (rc != ErrorMoreData) break;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return FromConnection(path);
    }

    /// <summary>"Z:\Folder" → remote name of "Z:" plus "\Folder"; null if the drive is not a network connection.</summary>
    private static string? FromConnection(string path)
    {
        if (path.Length < 2 || path[1] != ':') return null;
        var remote = new System.Text.StringBuilder(1024);
        var length = remote.Capacity;
        if (WNetGetConnectionW(path[..2], remote, ref length) != 0 || remote.Length == 0) return null;
        var rest = path.Length > 2 ? path[2..].TrimStart('\\') : "";
        return rest.Length == 0 ? remote.ToString() : remote.ToString().TrimEnd('\\') + "\\" + rest;
    }
}

/// <summary>
/// The agent runs without the drive mapping of the user session, so a share chosen as "Z:\Folder" must be stored as
/// "\\server\share\Folder". Local and UNC paths stay as they are.
/// </summary>
public static class UncPath
{
    /// <param name="Path">The path to store.</param>
    /// <param name="FromDrive">The drive letter that was replaced ("Z:"), or null if the path was not changed.</param>
    public sealed record Result(string Path, string? FromDrive)
    {
        public bool WasMappedDrive => FromDrive is not null;
    }

    public static Result Resolve(string? path, IUniversalNames? names = null)
    {
        var p = (path ?? "").Trim();
        if (p.Length < 3 || p.StartsWith(@"\\", StringComparison.Ordinal) || p[1] != ':' || !char.IsLetter(p[0]))
            return new Result(p, null);
        string? unc;
        try { unc = (names ?? new Win32UniversalNames()).TryResolve(p); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException) { unc = null; }
        return string.IsNullOrWhiteSpace(unc) || !unc.StartsWith(@"\\", StringComparison.Ordinal)
            ? new Result(p, null)
            : new Result(unc.TrimEnd('\\'), p[..2].ToUpperInvariant());
    }

    /// <summary>True for a path on a connected network drive or a UNC path (the folder dialog also returns "Netzwerk" entries as UNC).</summary>
    public static bool IsNetwork(string path, IUniversalNames? names = null)
    {
        var r = Resolve(path, names);
        return r.WasMappedDrive || r.Path.StartsWith(@"\\", StringComparison.Ordinal);
    }
}
