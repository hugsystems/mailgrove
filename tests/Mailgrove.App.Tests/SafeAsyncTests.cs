using Mailgrove.App.Helpers;

namespace Mailgrove.App.Tests;

public class SafeAsyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-safe-" + Guid.NewGuid().ToString("N"));
    private readonly Action<string>? _before = SafeAsync.UserMessage;

    public void Dispose()
    {
        SafeAsync.UserMessage = _before;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task An_exception_is_reported_to_the_user_and_not_rethrown()
    {
        var messages = new List<string>();
        SafeAsync.UserMessage = messages.Add;

        await SafeAsync.RunAsync(() => throw new InvalidOperationException("boom"), "test handler");

        var message = Assert.Single(messages);
        Assert.Contains("boom", message);
    }

    [Fact]
    public async Task Cancellation_is_silent_and_success_runs_the_action()
    {
        var messages = new List<string>();
        SafeAsync.UserMessage = messages.Add;
        var ran = false;

        await SafeAsync.RunAsync(() => Task.FromCanceled(new CancellationToken(true)), "cancelled");
        await SafeAsync.RunAsync(() => { ran = true; return Task.CompletedTask; }, "fine");

        Assert.Empty(messages);
        Assert.True(ran);
    }

    [Fact]
    public async Task A_failing_message_hook_does_not_escape()
    {
        SafeAsync.UserMessage = _ => throw new InvalidOperationException("dialog failed");
        await SafeAsync.RunAsync(() => throw new InvalidOperationException("boom"), "test handler");
    }

    [Fact]
    public void The_crash_log_is_written_below_the_given_folder_and_rolls_over()
    {
        var path = Path.Combine(_dir, "logs", CrashLog.FileName);

        CrashLog.Write(path, "first");
        CrashLog.Write(path, new string('x', 1024 * 1024 + 10));
        CrashLog.Write(path, "after rollover");

        Assert.True(File.Exists(path + ".1"));
        var current = File.ReadAllText(path);
        Assert.Contains("after rollover", current);
        Assert.DoesNotContain("first", current);
    }

    [Fact]
    public void The_default_crash_log_lives_in_the_logs_folder_of_the_data_dir_not_in_temp()
    {
        Assert.EndsWith(Path.Combine("logs", CrashLog.FileName), CrashLog.FilePath);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(CrashLog.FilePath)!, StringComparison.OrdinalIgnoreCase);
    }
}
