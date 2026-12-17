using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine.Gobd;

public sealed record GobdExportResult(string Folder, int Mails, int Problems, bool ChainOk, IReadOnlyList<string> ProblemList);

/// <summary>
/// "Z3" data handover for a tax audit (docs/gobd.md): plain files and CSV, readable without Mailgrove. Writes the original .eml/.msg files, an index
/// CSV, the audit log, the journal and a verification report. The target folder must be new or empty: an export never overwrites anything.
/// </summary>
public static class GobdExporter
{
    public const string IndexFile = "index.csv";
    public const string TombstonesFile = "tombstones.csv";
    public const string DescriptionFile = "index.xml";
    public const string FieldsFile = "FIELDS.txt";
    public const string ChecksumsFile = "SHA256SUMS.txt";
    private static readonly string[] Header = ["date", "from", "to", "subject", "message-id", "sha256", "pack", "account", "file"];
    private static readonly string[] TombstoneHeader = ["time", "sha256", "reason", "still-removed", "date", "from", "subject"];

    public static async Task<GobdExportResult> ExportAsync(AppSettings settings, IArchiveStore store, string locationPath, string folder,
        DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        if (Directory.EnumerateFileSystemEntries(folder).Any())
            throw new GobdException("not-empty", Loc.Format("Gobd.ExportNotEmpty", folder));

        // The state of each mail after replaying the journal (a later added/located cancels a tombstone, like the index rebuild).
        var mails = new Dictionary<string, JournalEvent>(StringComparer.OrdinalIgnoreCase);
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tombstones = new List<JournalEvent>();
        await foreach (var ev in store.ReadJournalAsync(ct))
        {
            switch (ev.Type)
            {
                case JournalEventType.Added:
                    mails.TryAdd(ev.Sha256, ev);
                    gone.Remove(ev.Sha256);
                    break;
                case JournalEventType.Located: gone.Remove(ev.Sha256); break;
                case JournalEventType.Tombstoned: gone.Add(ev.Sha256); tombstones.Add(ev); break;
            }
        }

        var problems = new List<string>();
        var rows = new List<string[]>();
        var count = 0;
        foreach (var (sha, ev) in mails.OrderBy(m => Received(m.Value)).ThenBy(m => m.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (gone.Contains(sha)) continue;
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit)) { problems.Add(Loc.Format("Gobd.ExportMailFailed", sha, "invalid hash in journal")); continue; }   // never a path from the journal
            var received = Received(ev);
            if (from is not null && received < from) continue;
            if (to is not null && received > to) continue;
            var env = ev.Envelope;
            var ext = env?.Format == MessageFormat.Msg ? "msg" : "eml";
            var rel = Path.Combine("mails", received.UtcDateTime.Year.ToString(CultureInfo.InvariantCulture), sha + "." + ext);
            var target = Path.Combine(folder, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var src = await store.OpenAsync(sha, ct))
                await using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buf = new byte[1 << 16];
                    int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0) { hash.AppendData(buf, 0, n); await dst.WriteAsync(buf.AsMemory(0, n), ct); }
                }
                if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), sha, StringComparison.OrdinalIgnoreCase))
                    problems.Add(Loc.Format("Gobd.ExportHashMismatch", sha));
            }
            catch (Exception ex) when (ex is IOException or FileNotFoundException or InvalidDataException or ArgumentException)
            {
                problems.Add(Loc.Format("Gobd.ExportMailFailed", sha, ex.Message));
                continue;
            }
            rows.Add([received.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                env?.From ?? "", string.Join(", ", env?.To ?? []), env?.Subject ?? "", env?.MessageIdHeader ?? "", sha, ev.PackId ?? "", env?.AccountId ?? "",
                rel.Replace('\\', '/')]);
            count++;
        }
        WriteCsv(Path.Combine(folder, IndexFile), Header, rows);
        // Every removal from the archive that the journal records (a mail is gone from index.csv, but never without a trace here).
        var tombRows = tombstones.OrderBy(t => t.Timestamp).Select(t =>
        {
            mails.TryGetValue(t.Sha256, out var known);
            return new[]
            {
                t.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), t.Sha256, t.Reason ?? "",
                gone.Contains(t.Sha256) ? "yes" : "no",
                known is null ? "" : Received(known).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                known?.Envelope?.From ?? "", known?.Envelope?.Subject ?? "",
            };
        }).ToList();
        WriteCsv(Path.Combine(folder, TombstonesFile), TombstoneHeader, tombRows);
        File.WriteAllText(Path.Combine(folder, DescriptionFile), IndexXml(settings, from, to), new UTF8Encoding(false));

        // Audit log, journal and anchors as they are on the location (plain copies, no conversion).
        var auditDir = Path.Combine(folder, "audit");
        Directory.CreateDirectory(auditDir);
        if (File.Exists(AuditLog.PathIn(locationPath))) File.Copy(AuditLog.PathIn(locationPath), Path.Combine(auditDir, AuditLog.FileName));
        if (File.Exists(ChainAnchors.PathIn(locationPath))) File.Copy(ChainAnchors.PathIn(locationPath), Path.Combine(auditDir, "anchors.jsonl"));
        foreach (var f in JournalFiles.List(locationPath))
        {
            var dest = Path.Combine(folder, "journal", f.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f.FullPath, dest);
        }

        var check = GobdChainCheck.Instance.Check(locationPath, new IntegrityCheckOptions(settings.GobdMode.Enabled), ct);
        var all = problems.Concat(check.Problems.Select(p => p.ToString())).ToList();
        File.WriteAllText(Path.Combine(folder, "verification-report.txt"), Report(settings, locationPath, count, check, problems, from, to), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, "README.txt"), GobdTemplates.Get("export-readme", Loc.IsGerman), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, FieldsFile), GobdTemplates.Get("export-fields", Loc.IsGerman), new UTF8Encoding(true));
        WriteChecksums(folder, ct);

        GobdService.Record(settings, AuditEvents.Export, new { folder, from, to, mails = count, problems = all.Count });
        return new GobdExportResult(folder, count, all.Count, check.Ok, all);
    }

    private static DateTimeOffset Received(JournalEvent ev) => ev.Envelope?.Date ?? ev.Timestamp;

    private static string Report(AppSettings s, string location, int mails, IntegrityCheckResult check, List<string> exportProblems, DateTimeOffset? from, DateTimeOffset? to)
    {
        var sb = new StringBuilder();
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine(Loc.Get("Gobd.ReportTitle"));
        sb.AppendLine(new string('=', 60));
        sb.AppendLine(Loc.Format("Gobd.ReportCreated", DateTimeOffset.UtcNow.ToString("u", ci), Environment.MachineName, Environment.UserName));
        sb.AppendLine(Loc.Format("Gobd.ReportSource", location));
        sb.AppendLine(Loc.Format("Gobd.ReportRange", from?.ToString("yyyy-MM-dd", ci) ?? "-", to?.ToString("yyyy-MM-dd", ci) ?? "-"));
        sb.AppendLine(Loc.Format("Gobd.ReportMails", mails));
        sb.AppendLine(Loc.Format("Gobd.ReportMode", s.GobdMode.Enabled ? Loc.Get("Gobd.On") : Loc.Get("Gobd.Off"), s.GobdMode.RetentionYears));
        sb.AppendLine(Loc.Format("Gobd.ReportLines", check.JournalLines, check.AuditLines));
        sb.AppendLine();
        var all = exportProblems.Concat(check.Problems.Select(p => p.ToString())).ToList();
        sb.AppendLine(all.Count == 0 && check.Applicable ? Loc.Get("Gobd.ReportOk") : all.Count == 0 ? Loc.Get("Gobd.ReportNoChain") : Loc.Plural("Gobd.ReportProblems", all.Count));
        foreach (var p in all) sb.AppendLine("  - " + p);
        foreach (var n in check.Notes) sb.AppendLine("  * " + n);
        sb.AppendLine();
        sb.AppendLine(Loc.Get("Gobd.NotCertified"));
        return sb.ToString();
    }

    /// <summary>index.csv: UTF-8 with BOM, separator ";", all fields in double quotes (quotes doubled), line end CRLF. Described in README.txt of the export.</summary>
    private static void WriteCsv(string path, string[] header, List<string[]> rows)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true)) { NewLine = "\r\n" };
        w.WriteLine(string.Join(';', header.Select(Quote)));
        foreach (var r in rows) w.WriteLine(string.Join(';', r.Select(Quote)));
    }

    /// <summary>SHA256SUMS.txt: one line per file of the export (all but this file), "hash *relative/path", LF; checkable with <c>sha256sum -c</c> or by hand.</summary>
    private static void WriteChecksums(string folder, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
                     .Where(f => !string.Equals(f, ChecksumsFile, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            using var fs = new FileStream(Path.Combine(folder, file.Replace('/', Path.DirectorySeparatorChar)), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            sb.Append(Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant()).Append(" *").Append(file).Append('\n');
        }
        File.WriteAllText(Path.Combine(folder, ChecksumsFile), sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>
    /// index.xml: the description of the two CSV tables in the structure of the "Beschreibungsstandard" of the data access of the tax audit
    /// (so audit software can read the CSV files). The DTD file the standard names is not part of the export. Mailgrove is not certified.
    /// </summary>
    internal static string IndexXml(AppSettings settings, DateTimeOffset? from, DateTimeOffset? to)
    {
        using var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
        {
            w.WriteStartDocument();
            w.WriteDocType("DataSet", null, "gdpdu-01-09-2004.dtd", null);
            w.WriteStartElement("DataSet");
            w.WriteElementString("Version", "1.0");
            w.WriteStartElement("DataSupplier");
            w.WriteElementString("Name", "Mailgrove " + (typeof(GobdExporter).Assembly.GetName().Version?.ToString(3) ?? ""));
            w.WriteElementString("Location", Environment.MachineName);
            w.WriteElementString("Comment", Loc.Get("Gobd.XmlSupplierComment"));
            w.WriteEndElement();
            w.WriteStartElement("Media");
            w.WriteElementString("Name", "Mailgrove");
            Table(w, IndexFile, Loc.Get("Gobd.XmlIndexName"), Loc.Get("Gobd.XmlIndexDescription"),
                Header, null, from, to);   // every column in file order; no key declared (the order of key and plain columns would have to match the file)
            Table(w, TombstonesFile, Loc.Get("Gobd.XmlTombstonesName"), Loc.Get("Gobd.XmlTombstonesDescription"),
                TombstoneHeader, null, null, null);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void Table(System.Xml.XmlWriter w, string url, string name, string description, string[] columns, string? primaryKey, DateTimeOffset? from, DateTimeOffset? to)
    {
        w.WriteStartElement("Table");
        w.WriteElementString("URL", url);
        w.WriteElementString("Name", name);
        w.WriteElementString("Description", description);
        if (from is not null || to is not null)
        {
            w.WriteStartElement("Validity");
            w.WriteStartElement("Range");
            if (from is { } f) w.WriteElementString("From", f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (to is { } t) w.WriteElementString("To", t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteStartElement("UTF8"); w.WriteEndElement();
        w.WriteElementString("DecimalSymbol", ",");
        w.WriteElementString("DigitGroupingSymbol", ".");
        w.WriteStartElement("Range"); w.WriteElementString("From", "2"); w.WriteEndElement();   // line 1 is the header
        w.WriteStartElement("VariableLength");
        w.WriteElementString("ColumnDelimiter", ";");
        w.WriteElementString("RecordDelimiter", "\r\n");
        w.WriteElementString("TextEncapsulator", "\"");
        if (primaryKey is not null)
        {
            w.WriteStartElement("VariablePrimaryKey");
            w.WriteElementString("Name", primaryKey);
            w.WriteStartElement("AlphaNumeric"); w.WriteEndElement();
            w.WriteEndElement();
        }
        foreach (var c in columns.Where(c => c != primaryKey))
        {
            w.WriteStartElement("VariableColumn");
            w.WriteElementString("Name", c);
            w.WriteStartElement("AlphaNumeric"); w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static string Quote(string v) => "\"" + v.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
}
