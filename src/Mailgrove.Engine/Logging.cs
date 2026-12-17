namespace Mailgrove.Engine;

/// <summary>Minimal logging abstraction. Never pass credentials or message content to it.</summary>
public interface ILog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? exception = null);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? exception = null) { }
}

/// <summary>One log file per day (agent-yyyyMMdd.log); files older than keepDays are deleted on startup.</summary>
public sealed class FileLog : ILog
{
    private readonly string _dir;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public FileLog(string directory, TimeProvider? clock = null, int keepDays = 14)
    {
        _dir = directory;
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(_dir);
        Cleanup(keepDays);
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);

    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message} ({exception.GetType().Name}: {exception.Message})");

    private void Write(string level, string message)
    {
        var now = _clock.GetUtcNow();
        var line = $"{now:yyyy-MM-dd HH:mm:ss}Z {level} {message}{Environment.NewLine}";
        try
        {
            lock (_gate)
                File.AppendAllText(Path.Combine(_dir, $"agent-{now:yyyyMMdd}.log"), line);
        }
        catch (IOException)
        {
            // Logging must never break a run.
        }
    }

    private void Cleanup(int keepDays)
    {
        var cutoff = _clock.GetUtcNow().UtcDateTime.AddDays(-keepDays);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "agent-*.log"))
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
