using System.Reflection;
using XstReader;

namespace Mailgrove.Sources.Pst;

/// <summary>
/// Owns an <see cref="XstFile"/> and closes it safely.
/// XstReader 1.0.6: XstFile.Dispose() closes the stream and then runs RootFolder.ClearContents() on a NEW background
/// thread, which re-reads the (already closed) file and throws an unhandled exception -> the whole process dies.
/// We therefore detach the cached root folder before disposing, so only the stream is closed.
/// </summary>
internal sealed class XstFileHandle : IDisposable
{
    private static readonly FieldInfo? RootFolderField =
        typeof(XstFile).GetField("_RootFolder", BindingFlags.Instance | BindingFlags.NonPublic);

    private bool _disposed;

    public XstFileHandle(string path)
    {
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException("PST/OST file not found.", path);
        File = new XstFile(path);
    }

    public XstFile File { get; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (RootFolderField is null)
        {
            // Library layout changed: leaking the file handle until GC is safer than crashing the process.
            return;
        }
        RootFolderField.SetValue(File, null);
        File.Dispose();
    }
}
