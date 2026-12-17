using System.Globalization;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine.Gobd;

/// <summary>
/// "mailgrove gobd procedure-doc": a Markdown template for the procedure documentation (Verfahrensdokumentation), filled with the real settings
/// (sources, storage locations, schedule, period, checks). What only the operator can say stays a <c>[TODO: ...]</c> placeholder.
/// The text is a help for the operator, not legal advice, and Mailgrove is not certified. The fixed text of the template is in
/// <see cref="GobdTemplates"/>; the pieces that are filled in come from the message resources (<c>Gobd.Doc.*</c>).
/// </summary>
public static class GobdProcedureDoc
{
    public const string Todo = "[TODO";

    public static string Render(AppSettings s, bool german, DateTimeOffset now)
    {
        // The document language is the caller's choice, whatever the language of the running program is.
        using var _ = Loc.Scope(german ? "de" : "en");
        var template = GobdTemplates.Get("procedure", german);
        var ci = CultureInfo.InvariantCulture;
        var g = s.GobdMode;
        var v = s.Schedule.Verification;
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["date"] = now.ToString("yyyy-MM-dd", ci),
            ["gobdState"] = g.Enabled ? Loc.Get("Gobd.On") : g.LockActive ? Loc.Get("Gobd.OffLocksStay") : Loc.Get("Gobd.Off"),
            ["retentionYears"] = g.RetentionYears.ToString(ci),
            ["enabledAt"] = g.EnabledAt?.ToString("yyyy-MM-dd", ci) ?? "-",
            ["disabledAt"] = g.DisabledAt?.ToString("yyyy-MM-dd", ci) ?? "-",
            ["sources"] = Table(
                ["Id", Loc.Get("Gobd.Doc.Name"), Loc.Get("Gobd.Doc.Kind"), Loc.Get("Gobd.Doc.Active"), Loc.Get("Gobd.Doc.Retention")],
                s.Accounts.Select(a => new[]
                {
                    a.Id, a.DisplayName, a.Kind.ToString(), Yes(a.Enabled),
                    Loc.Format("Gobd.Doc.RetentionLine", a.Retention.ArchiveOlderThanDays, Yes(a.Retention.DeleteFromSourceAfterArchive))
                        + (a.Retention.DeleteFromSourceAfterArchive ? Loc.Format("Gobd.Doc.DeleteAfter", a.Retention.DeleteOlderThanDays) : ""),
                })),
            ["storages"] = Table(
                ["Id", Loc.Get("Gobd.Doc.Name"), Loc.Get("Gobd.Doc.Kind"), Loc.Get("Gobd.Doc.Location"), Loc.Get("Gobd.Doc.Required"), Loc.Get("Gobd.Doc.Active")],
                s.Storages.Select(t => new[] { t.Id, t.DisplayName, t.Kind.ToString(), t.IsImap ? $"imap://{t.ImapHost}/{t.ImapBaseFolder}" : t.Path, Yes(t.Required), Yes(t.Enabled) })),
            ["schedule"] = Loc.Format("Gobd.Doc.Schedule", s.Schedule.Mode, s.Schedule.Mode == ScheduleMode.Daily ? Loc.Format("Gobd.Doc.DailyAt", s.Schedule.DailyAt.ToString("HH':'mm", ci)) : "",
                Yes(s.Schedule.IsActive), Yes(s.Schedule.RunAtLogon)),
            ["checks"] = Loc.Format("Gobd.Doc.Checks", Yes(v.Enabled), v.SampleEveryDays, v.SamplePercent, v.SampleRecentDays, v.FullEveryDays),
            ["version"] = typeof(GobdProcedureDoc).Assembly.GetName().Version?.ToString(3) ?? "",
        };
        var sb = new StringBuilder(template);
        foreach (var (k, val) in map) sb.Replace("{{" + k + "}}", val);
        return sb.ToString();
    }

    private static string Yes(bool b) => Loc.Get(b ? "Gobd.Yes" : "Gobd.No");

    private static string Table(string[] header, IEnumerable<string[]> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return Loc.Get("Gobd.Doc.None");
        var sb = new StringBuilder();
        sb.AppendLine("| " + string.Join(" | ", header) + " |");
        sb.AppendLine("|" + string.Join("|", header.Select(_ => "---")) + "|");
        foreach (var r in list) sb.AppendLine("| " + string.Join(" | ", r.Select(c => (c ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " "))) + " |");
        return sb.ToString().TrimEnd();
    }
}
