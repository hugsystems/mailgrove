using System.Diagnostics;
using Xunit;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Live tests run only with MAILGROVE_OUTLOOK_LIVE=1 and a running classic Outlook.</summary>
internal static class LiveGate
{
    public const string EnvVar = "MAILGROVE_OUTLOOK_LIVE";

    /// <summary>Everything the tests create lives below this folder (and nowhere else).</summary>
    public static string ScratchDir => Path.Combine(Path.GetTempPath(), "mailgrove-outlook-test");

    public static string TestPstPath => Path.Combine(ScratchDir, "mt-test.pst");
    public static string ImportPstPath => Path.Combine(ScratchDir, "mt-import.pst");
    public const string TestStoreName = "Mailgrove-Test";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnvVar) == "1";

    public static bool OutlookRunning
    {
        get
        {
            var all = Process.GetProcessesByName("OUTLOOK");
            foreach (var p in all) p.Dispose();
            return all.Length > 0;
        }
    }

    public static string? SkipReason =>
        !Enabled ? $"Live-Test: nur mit {EnvVar}=1" :
        !OutlookRunning ? "Live-Test: es läuft kein klassisches Outlook" : null;
}

/// <summary>[Fact] that is skipped unless the live gate is open.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        var reason = LiveGate.SkipReason;
        if (reason is not null) Skip = reason;
    }
}

/// <summary>Thrown when a write/delete would not target the test PST. Aborts the test run immediately.</summary>
public sealed class StoreSafetyException(string message) : Exception(message);
