using System.Globalization;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Builds the Items.Restrict filter on [ReceivedTime]. Outlook parses date literals in the user's
/// short date/time format ("g") with minute resolution and in local time.
/// </summary>
internal static class OutlookRestrictFilter
{
    public static string? Build(DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var parts = new List<string>();
        if (receivedFrom is { } from)
        {
            // Floor to the minute: the literal cannot express seconds, flooring only re-reads (store de-dups).
            parts.Add($"[ReceivedTime] >= '{Literal(from, culture)}'");
        }
        if (receivedBefore is { } before)
            parts.Add($"[ReceivedTime] < '{Literal(before, culture)}'");
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    private static string Literal(DateTimeOffset value, CultureInfo culture) =>
        value.ToLocalTime().DateTime.ToString("g", culture);
}
