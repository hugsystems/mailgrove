using System.Text;

namespace Mailgrove.Contracts;

/// <summary>
/// Atomic file writes: the content goes to a temp file in the same directory (flushed to disk), then replaces the target.
/// A reader sees either the old or the new file, never a half-written one. If the replace fails, the target stays untouched
/// and the temp file is removed.
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void WriteAllText(string path, string text) => WriteAllBytes(path, Utf8NoBom.GetBytes(text));

    public static async Task WriteAllTextAsync(string path, string text, CancellationToken ct) =>
        await WriteAllBytesAsync(path, Utf8NoBom.GetBytes(text), ct).ConfigureAwait(false);

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        var tmp = PrepareTemp(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            Replace(tmp, path);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    public static async Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var tmp = PrepareTemp(path);
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(true);
            }
            Replace(tmp, path);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    /// <summary>Moves an already written temp file over the target (retries on short sharing violations, then throws).</summary>
    public static void Replace(string tmp, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 5)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    /// <summary>Creates the directory and returns a unique temp path next to <paramref name="path"/>.</summary>
    public static string PrepareTemp(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        return path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
