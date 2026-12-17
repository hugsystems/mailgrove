using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>Texts of the import analysis, shared by the import dialog and the CLI.</summary>
public static class ImportTexts
{
    /// <summary>"about 10–15 minutes", "less than a minute", "about 1.5–3 hours", or "not known yet" without an estimate.</summary>
    public static string Estimate(ImportEstimate? e)
    {
        if (e is null) return Loc.Get("Import.Estimate.Unknown");
        if (e.High <= TimeSpan.FromMinutes(1)) return Loc.Get("Import.Estimate.LessThanMinute");
        if (e.High < TimeSpan.FromHours(2))
        {
            // "0–5 minutes" reads badly: a low end under a minute becomes "1".
            var low = Math.Max(1, (int)Math.Round(e.Low.TotalMinutes));
            return Loc.Format("Import.Estimate.Minutes", low, (int)Math.Round(e.High.TotalMinutes));
        }
        return Loc.Format("Import.Estimate.Hours", Hours(e.Low), Hours(e.High));
    }

    private static string Hours(TimeSpan t) => Math.Round(t.TotalHours * 2, MidpointRounding.AwayFromZero) / 2 is var h && h == Math.Floor(h)
        ? h.ToString("0", Loc.Culture) : h.ToString("0.0", Loc.Culture);

    /// <summary>Elapsed or remaining time as "m:ss" or "h:mm:ss".</summary>
    public static string Clock(TimeSpan t) => t.TotalHours >= 1
        ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
        : $"{t.Minutes}:{t.Seconds:00}";

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? v.ToString("0", Loc.Culture) : v.ToString(v >= 100 ? "0" : "0.0", Loc.Culture)) + " " + units[i];
    }

    public static string Analysis(PstAnalysis a, ImportEstimate? e) =>
        Loc.Format("Cli.ImportAnalysis", a.MailCount.ToString("N0", Loc.Culture), a.FolderCount.ToString("N0", Loc.Culture), Size(a.TotalBytes), Estimate(e));
}
