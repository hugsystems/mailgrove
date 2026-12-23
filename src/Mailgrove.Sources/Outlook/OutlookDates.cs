using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Which date an Outlook item gets. Not every archivable item class has <c>ReceivedTime</c> (a ReportItem does not), and Outlook
/// reports "no date" as year 4501. Order: ReceivedTime, PR_MESSAGE_DELIVERY_TIME, then (only when a fallback is allowed) SentOn and CreationTime.
/// </summary>
internal static class OutlookDates
{
    /// <summary>Outlook's "no date" is 4501-01-01; anything from this year on is not a real date.</summary>
    internal const int NoDateFromYear = 4000;

    /// <summary>The real receive date (ReceivedTime, else delivery time), or null.</summary>
    public static DateTimeOffset? PickReceived(DateTime? received, DateTime? delivery) =>
        Valid(received) ?? Valid(delivery);

    /// <summary>Like <see cref="PickReceived"/>, then the sent date and the creation date.</summary>
    public static DateTimeOffset? Pick(DateTime? received, DateTime? delivery, DateTime? sentOn, DateTime? created) =>
        PickReceived(received, delivery) ?? Valid(sentOn) ?? Valid(created);

    private static DateTimeOffset? Valid(DateTime? value)
    {
        if (value is not { } v || v.Year >= NoDateFromYear || v.Year < 1700) return null;
        try { return new DateTimeOffset(v); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

/// <summary>Recognises "Outlook is gone" errors (RPC server unavailable and friends).</summary>
internal static class OutlookRpc
{
    private const int ServerUnavailable = unchecked((int)0x800706BA);   // RPC_S_SERVER_UNAVAILABLE
    private const int Disconnected = unchecked((int)0x80010108);        // RPC_E_DISCONNECTED
    private const int CallFailed = unchecked((int)0x800706BE);          // RPC_S_CALL_FAILED

    public static bool IsServerGone(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is COMException { ErrorCode: ServerUnavailable or Disconnected or CallFailed }) return true;
            if (e is AggregateException agg && agg.InnerExceptions.Any(IsServerGone)) return true;
        }
        return false;
    }

    /// <summary>Is an Outlook process running? Only looks, never starts anything.</summary>
    public static bool IsOutlookRunning()
    {
        try
        {
            var all = Process.GetProcessesByName("OUTLOOK");
            try { return all.Length > 0; }
            finally { foreach (var p in all) p.Dispose(); }
        }
        catch (Exception) { return false; }
    }
}
