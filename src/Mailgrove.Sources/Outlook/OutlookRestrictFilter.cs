using System.Globalization;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Builds the Items.Restrict filter on [ReceivedTime]. Outlook parses date literals in the short date and time format
/// of the user's Windows region, with minute resolution and in local time. A bound that cannot be written that way is left out:
/// Outlook then gives more items than asked for, and the source applies the mark of the folder and the limit itself.
/// </summary>
internal static class OutlookRestrictFilter
{
    /// <param name="culture">A region ("de-DE") instead of the one of the user.</param>
    public static string? Build(DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore, CultureInfo? culture = null) =>
        Build(receivedFrom, receivedBefore, culture is null ? WindowsDateFormat.OfUser() : WindowsDateFormat.Of(culture.Name));

    public static string? Build(DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore, WindowsDateFormat dates)
    {
        var parts = new List<string>();
        if (receivedFrom is { } from && Literal(from, dates) is { } first)
        {
            // Floor to the minute: the literal cannot express seconds, flooring only re-reads (store de-dups).
            parts.Add($"[ReceivedTime] >= '{first}'");
        }
        if (receivedBefore is { } before && Literal(before, dates) is { } last)
            parts.Add($"[ReceivedTime] < '{last}'");
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    private static string? Literal(DateTimeOffset value, WindowsDateFormat dates) => dates.Write(value.ToLocalTime().DateTime);
}
