namespace Mailgrove.App.Helpers;

/// <summary>
/// Central handling for the <c>async void</c> event handlers of the views: an exception that escapes a handler would otherwise
/// crash the process. <see cref="RunAsync"/> logs it (<see cref="CrashLog"/>) and tells the user once through <see cref="UserMessage"/>.
/// </summary>
public static class SafeAsync
{
    /// <summary>Shows a user-facing error text (the app wires this to a dialog). Null = log only (tests).</summary>
    public static Action<string>? UserMessage { get; set; }

    /// <summary>Runs <paramref name="action"/>; cancellation is ignored, any other exception is logged and reported, never rethrown.</summary>
    public static async Task RunAsync(Func<Task> action, string context)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(ex, context); }
    }

    /// <summary>Logs the exception and shows the message to the user. Never throws.</summary>
    public static void Report(Exception ex, string context)
    {
        CrashLog.Write($"Unhandled error in {context}: {ex}");
        try { UserMessage?.Invoke(L10n.Format("Error.Unexpected.Message", ex.Message)); }
        catch (Exception inner) { CrashLog.Write($"The error message for {context} could not be shown: {inner.Message}"); }
    }
}
