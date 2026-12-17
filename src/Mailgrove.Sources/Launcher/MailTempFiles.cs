using System.Collections.Concurrent;

namespace Mailgrove.Sources.Launcher;

/// <summary>
/// Files with mail content in %TEMP%\Mailgrove (unpacked mails for "open in Outlook", rendered HTML, Outlook exports) are
/// unencrypted. They are deleted when the app/agent ends (own files, if Outlook does not hold them) and, as a safety net for
/// crashes, everything older than a day is removed at start.
/// </summary>
public sealed class MailTempFiles
{
    /// <summary>Folders below <see cref="DefaultRoot"/> that hold mail content.</summary>
    public static readonly string[] Subfolders = ["open", "view", "outlook-export"];

    /// <summary>The tracker the app and the launcher share.</summary>
    public static MailTempFiles Shared { get; } = new();

    public static string DefaultRoot => Path.Combine(Path.GetTempPath(), "Mailgrove");

    private readonly ConcurrentDictionary<string, byte> _tracked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remembers a file this process created so it can be removed on exit.</summary>
    public void Track(string path) => _tracked[path] = 0;

    public int TrackedCount => _tracked.Count;

    /// <summary>
    /// Deletes the tracked files that are not in use (e.g. still open in Outlook); those stay tracked. Never throws.
    /// Returns the number of files deleted.
    /// </summary>
    public int DeleteTracked()
    {
        var deleted = 0;
        foreach (var path in _tracked.Keys)
        {
            if (TryDelete(path))
            {
                _tracked.TryRemove(path, out _);
                deleted++;
            }
        }
        return deleted;
    }

    /// <summary>
    /// Deletes files older than <paramref name="maxAge"/> in the mail-content folders below <paramref name="root"/> (default: the
    /// Mailgrove temp folder). Files that are in use are skipped. Never throws. Returns the number of files deleted.
    /// </summary>
    public static int DeleteOlderThan(TimeSpan maxAge, string? root = null, DateTime? nowUtc = null)
    {
        root ??= DefaultRoot;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - maxAge;
        var deleted = 0;
        foreach (var sub in Subfolders)
        {
            var dir = Path.Combine(root, sub);
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir))
                    if (File.GetLastWriteTimeUtc(file) < cutoff && TryDelete(file))
                        deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a folder that cannot be listed is left alone.
            }
        }
        return deleted;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;   // locked (Outlook still has it open) or no permission
        }
    }
}
