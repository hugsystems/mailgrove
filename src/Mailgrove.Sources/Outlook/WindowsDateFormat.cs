using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Short date and time as the region settings of Windows write them, which is how Outlook reads a date in a filter. Read from Windows itself and not from
/// <see cref="System.Globalization.CultureInfo.CurrentCulture"/>: that one is the language of Mailgrove (<c>Loc.Apply</c>), and the display language and the region of a PC can differ.
/// </summary>
/// <param name="Locale">Null: the region of the user, with everything the user has changed there.</param>
internal sealed record WindowsDateFormat(string? Locale, string ShortDate, string ShortTime)
{
    private const uint ShortDateInfo = 0x1F, ShortTimeInfo = 0x79, NoUserOverride = 0x80000000;

    /// <summary>What the user has set now.</summary>
    public static WindowsDateFormat OfUser() => new(null, Info(null, ShortDateInfo), Info(null, ShortTimeInfo));

    /// <summary>The usual format of a region ("de-DE"), whatever the user has set.</summary>
    public static WindowsDateFormat Of(string locale) => new(locale, Info(locale, ShortDateInfo | NoUserOverride), Info(locale, ShortTimeInfo | NoUserOverride));

    /// <summary>Null: there is no way to write the date that Windows itself reads as this date. Whoever would use it wrongly would miss emails without an error, so it is not used.</summary>
    public string? Write(DateTime local)
    {
        // Windows knows no date before 1601, and Outlook has no email from before.
        if (local.Year < 1601) local = new DateTime(1601, 1, 1);
        var time = new SystemTime
        {
            Year = (ushort)local.Year, Month = (ushort)local.Month, DayOfWeek = (ushort)local.DayOfWeek, Day = (ushort)local.Day,
            Hour = (ushort)local.Hour, Minute = (ushort)local.Minute, Second = (ushort)local.Second,
        };
        // A year with two digits would be guessed by whoever reads it.
        var date = Regex.Replace(ShortDate, "(?<!y)y{1,2}(?!y)", "yyyy");
        if (Text((buffer, size) => GetDateFormatEx(Locale, 0, time, date, buffer, size, null)) is { } day && Text((buffer, size) => GetTimeFormatEx(Locale, 0, time, ShortTime, buffer, size)) is { } hour
            && IsReadAs(day + " " + hour, local)) return day + " " + hour;
        return Digits(local) is var digits && IsReadAs(digits, local) ? digits : null;
    }

    /// <summary>In some regions the parser of Windows does not read what the region writes (a dot behind the year, another calendar, some names).</summary>
    private bool IsReadAs(string text, DateTime local) =>
        (Locale is null ? 0x0400 : LocaleNameToLCID(Locale, 0)) is > 0 and var region && VarDateFromStr(text, region, 0, out var date) == 0 && Math.Abs(DateTime.FromOADate(date).Subtract(local).TotalSeconds) < 60;

    /// <summary>Only digits, in the order of the region.</summary>
    private string Digits(DateTime local)
    {
        var (d, m, y) = (ShortDate.IndexOf('d'), ShortDate.IndexOf('M'), ShortDate.IndexOf('y'));
        return local.ToString(y < d && y < m ? "yyyy-MM-dd HH:mm" : m < d ? "MM/dd/yyyy HH:mm" : "dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Info(string? locale, uint what) => Text((buffer, size) => GetLocaleInfoEx(locale, what, buffer, size)) ?? "";

    /// <summary>The result is the number of characters with the end mark; 0 is an error, for example a format that Windows does not take: null.</summary>
    private static string? Text(Func<char[], int, int> read)
    {
        var buffer = new char[256];
        var length = read(buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length - 1) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private sealed class SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)]
    private static extern int VarDateFromStr(string text, uint lcid, uint flags, out double date);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint LocaleNameToLCID(string locale, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLocaleInfoEx(string? locale, uint type, [Out] char[] data, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetDateFormatEx(string? locale, uint flags, SystemTime date, string format, [Out] char[] text, int size, string? calendar);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetTimeFormatEx(string? locale, uint flags, SystemTime time, string format, [Out] char[] text, int size);
}
