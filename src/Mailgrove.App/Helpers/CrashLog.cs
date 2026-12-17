using Mailgrove.Contracts;

namespace Mailgrove.App.Helpers;

/// <summary>
/// The app's own log for crashes and failed background steps: <c>logs\app-crash.log</c> in the local data folder
/// (next to the agent's and the add-in's logs). Never holds mail content. A write failure is swallowed, logging must not crash the app.
/// </summary>
public static class CrashLog
{
    public const string FileName = "app-crash.log";
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>The folder of the log files (honours MAILGROVE_DATA_DIR).</summary>
    public static string Directory => Path.Combine(AppSettings.DefaultLocalDataDir, "logs");

    public static string FilePath => Path.Combine(Directory, FileName);

    public static void Write(string text) => Write(FilePath, text);

    internal static void Write(string path, string text)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // One generation of history: the log never grows without bound.
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:s} {text}{Environment.NewLine}");
            }
        }
        catch (Exception) { /* logging must never take the app down */ }
    }
}
