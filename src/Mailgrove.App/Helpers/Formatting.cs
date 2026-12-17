using System.Globalization;
using Mailgrove.Localization;

namespace Mailgrove.App.Helpers;

public static class Formatting
{
    /// <summary>The culture of the current UI language: all dates, numbers and sizes follow it.</summary>
    public static CultureInfo Culture => Mailgrove.Localization.Loc.Culture;

    /// <summary>"Max Example &lt;max@x.example&gt;" -> "Max Mustermann"; plain address stays.</summary>
    public static string SenderName(string from)
    {
        if (string.IsNullOrWhiteSpace(from)) return L10n.Get("Format.Unknown");
        var lt = from.IndexOf('<');
        if (lt > 0)
        {
            var name = from[..lt].Trim().Trim('"');
            if (name.Length > 0) return name;
        }
        return from.Trim('<', '>', ' ');
    }

    /// <summary>Today: time; this year: day and month; older: the short date. All in the current culture.</summary>
    public static string ListDate(DateTimeOffset? date, DateTimeOffset? now = null)
    {
        if (date is null) return "";
        var d = date.Value.ToLocalTime();
        var n = (now ?? DateTimeOffset.Now).ToLocalTime();
        if (d.Date == n.Date) return d.ToString("t", Culture);
        if (d.Year == n.Year) return d.ToString("m", Culture);
        return d.ToString("d", Culture);
    }

    public static string LongDate(DateTimeOffset? date) =>
        date is null ? "" : date.Value.ToLocalTime().ToString("f", Culture);

    public static string RelativeDay(DateTimeOffset date, DateTimeOffset? now = null)
    {
        var d = date.ToLocalTime();
        var n = (now ?? DateTimeOffset.Now).ToLocalTime();
        if (d.Date == n.Date) return L10n.Format("Format.Today", d.ToString("t", Culture));
        if (d.Date == n.Date.AddDays(-1)) return L10n.Format("Format.Yesterday", d.ToString("t", Culture));
        return d.ToString("g", Culture);
    }

    /// <summary>
    /// Status bar and settings header: "2 storage locations reachable", or "1 of 2 storage locations reachable" when one is down.
    /// Switched-off locations are not counted and the text says so: "2 storage locations reachable · 1 off".
    /// </summary>
    public static string StorageText(int reachable, int total, int disabled = 0)
    {
        var note = disabled > 0 ? " " + L10n.Format("Format.Disabled", disabled) : "";
        var all = reachable == total;
        return total == 0 ? L10n.Get("Format.NoStorage") + note
            : total == 1 ? (all ? L10n.Get("Format.StorageAllOne") : L10n.Format("Format.StorageOne", reachable)) + note
            : (all ? L10n.Format("Format.StorageAllMany", total) : L10n.Format("Format.StorageMany", reachable, total)) + note;
    }

    public static string Count(long n) => n.ToString("N0", Culture);

    /// <summary>"476 KB", "90.0 MB", "3,566.4 GB" (bytes and KB without decimals, MB and GB with one).</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{(bytes / 1024.0).ToString("0", Culture)} KB",
        < 1024L * 1024 * 1024 => $"{(bytes / (1024.0 * 1024)).ToString("N1", Culture)} MB",
        _ => $"{(bytes / (1024.0 * 1024 * 1024)).ToString("N1", Culture)} GB",
    };

    /// <summary>Two byte counts in the unit of the second: ("12.4", "61.0 GB"). Used for "12.4 of 61.0 GB".</summary>
    public static (string Done, string Total) BytesPair(long done, long total)
    {
        var (divisor, unit) = total switch
        {
            < 1024 => (1.0, "B"),
            < 1024 * 1024 => (1024.0, "KB"),
            < 1024L * 1024 * 1024 => (1024.0 * 1024, "MB"),
            _ => (1024.0 * 1024 * 1024, "GB"),
        };
        var format = unit == "B" || unit == "KB" ? "N0" : "N1";
        return ((done / divisor).ToString(format, Culture), $"{(total / divisor).ToString(format, Culture)} {unit}");
    }

    public static string FileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0} KB";
        return $"{bytes / 1024.0 / 1024.0:0.0} MB";
    }
}
