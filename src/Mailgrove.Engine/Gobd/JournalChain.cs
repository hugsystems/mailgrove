using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Engine.Gobd;

/// <summary>Reads the journal of a storage location as raw lines, in the order the format defines (docs/FORMAT.md, section 4).</summary>
public static class JournalFiles
{
    public sealed record JournalFile(string FullPath, string Key);

    /// <summary>Journal files in order: UTC stamp in the file name, then name (same rule as the store). <c>Key</c> = "yyyy-MM/name.jsonl".</summary>
    public static List<JournalFile> List(string locationPath)
    {
        var root = Path.Combine(locationPath, "journal");
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            .Select(f => new JournalFile(f, Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(x => OrderKey(x.FullPath), StringComparer.Ordinal)
            .ToList();
    }

    public static string OrderKey(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('-');
        var stamp = parts.Length >= 3 ? parts[^2] : "";
        return stamp + "|" + name;
    }

    public static IEnumerable<(long LineNo, string Line)> Lines(JournalFile file)
    {
        using var fs = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
        using var reader = new StreamReader(fs, new UTF8Encoding(false));
        string? line;
        long n = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            n++;
            if (line.Length == 0) continue;
            yield return (n, line);
        }
    }

    /// <summary>The <c>prev</c> field of a line, or null (no field, or the line is not JSON).</summary>
    public static string? PrevOf(string line)
    {
        if (!line.Contains("\"prev\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("prev", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// The "chain anchor" (docs/FORMAT.md): written once when GoBD mode starts on a location that already has a journal. It hashes the whole existing
/// journal (per file and as a whole), so later edits of old entries are found. It lives in <c>gobd\anchors.jsonl</c>, not in the journal itself:
/// a new line type in the journal would break older readers, which must keep reading the archive.
/// </summary>
/// <param name="ChainOk">Result of the chain check that ran just before this anchor was made (null: older anchor, or the check could not run). An anchor made over a broken chain seals the break in; <c>verify</c> says so.</param>
/// <param name="ChainProblems">Number of problems that check found.</param>
/// <param name="AuditLength">Sequence number of the last audit entry when the anchor was made (0: no audit log yet).</param>
/// <param name="AuditLastSha256">Hash of that last audit line. <c>verify</c> compares it, so a removed or rewritten audit log is found.</param>
public sealed record ChainAnchor(DateTimeOffset CreatedAt, string Machine, string User, string? UpToFile, long Lines, string Sha256, IReadOnlyList<AnchorFile> Files,
    bool? ChainOk = null, int ChainProblems = 0, long? AuditLength = null, string? AuditLastSha256 = null);

public sealed record AnchorFile(string File, long Lines, string Sha256);

public static class ChainAnchors
{
    public const string RelativePath = "gobd/anchors.jsonl";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathIn(string locationPath) => Path.Combine(locationPath, "gobd", "anchors.jsonl");

    public static List<ChainAnchor> Read(string locationPath, List<string>? unreadable = null)
    {
        var list = new List<ChainAnchor>();
        var path = PathIn(locationPath);
        if (!File.Exists(path)) return list;
        long n = 0;
        foreach (var line in File.ReadLines(path, new UTF8Encoding(false)))
        {
            n++;
            if (line.Length == 0) continue;
            try { list.Add(JsonSerializer.Deserialize<ChainAnchor>(line, Options)!); }
            catch (Exception ex) when (ex is JsonException or NullReferenceException) { unreadable?.Add($"{RelativePath.Replace('/', '\\')} line {n}"); }
        }
        return list;
    }

    /// <summary>
    /// Checks the chain as it is, hashes the whole journal as it is now and appends the anchor. The result of the check goes into the anchor and
    /// into the audit entry, so an anchor over a broken chain can be told from a clean one. Returns the anchor (its <c>Sha256</c> is the
    /// <c>prev</c> of the next line).
    /// </summary>
    public static ChainAnchor Create(string locationPath)
    {
        if (!Directory.Exists(locationPath)) throw new DirectoryNotFoundException(Loc.Format("Store.TargetUnreachable", locationPath));
        // Before the new anchor seals everything in: is the chain intact right now? (Lines without prev are only a note here: that is the very
        // gap the new anchor exists to cover.)
        bool? chainOk = null;
        var chainProblems = 0;
        try
        {
            var before = GobdChainCheck.Instance.Check(locationPath, new IntegrityCheckOptions(false));
            chainOk = before.Ok;
            chainProblems = before.Problems.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }

        var (auditSeq, auditLast) = AuditTailOrNone(locationPath);
        var files = JournalFiles.List(locationPath);
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var per = new List<AnchorFile>();
        long total = 0;
        foreach (var f in files)
        {
            using var one = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long lines = 0;
            foreach (var (_, line) in JournalFiles.Lines(f))
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                one.AppendData(bytes);
                all.AppendData(bytes);
                lines++;
            }
            total += lines;
            per.Add(new AnchorFile(f.Key, lines, Convert.ToHexString(one.GetHashAndReset()).ToLowerInvariant()));
        }
        var anchor = new ChainAnchor(AuditLog.Now(), AuditLog.MachineName(), AuditLog.UserName(), files.Count > 0 ? files[^1].Key : null, total,
            Convert.ToHexString(all.GetHashAndReset()).ToLowerInvariant(), per, chainOk, chainProblems, auditSeq, auditLast);

        StorageFolder.CreateBelow(locationPath, "gobd");
        var text = JsonSerializer.Serialize(anchor, Options) + "\n";
        using (var fs = new FileStream(PathIn(locationPath), FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            fs.Write(bytes);
            fs.Flush(true);
        }
        AuditLog.TryAppend(locationPath, AuditEvents.ChainAnchor, new { anchor.UpToFile, anchor.Lines, sha256 = anchor.Sha256, chainOk, chainProblems });
        return anchor;
    }

    private static (long Seq, string? Last) AuditTailOrNone(string locationPath)
    {
        try { return AuditLog.Tail(locationPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return (0, null); }
    }
}

/// <summary>
/// The store's GoBD hook: chains new journal lines, creates the anchor when needed, sets the read-only attribute on finished files, and
/// refuses to tombstone a mail before its retention period ends.
/// </summary>
public sealed class GobdJournalChain(Func<GobdSettings> settings) : IJournalChain
{
    public bool ProtectFinishedFiles => settings().Enabled;

    public string? NextPrev(string locationPath)
    {
        if (!settings().Enabled) return null;
        var files = JournalFiles.List(locationPath);
        var anchors = ChainAnchors.Read(locationPath);

        if (files.Count > 0)
        {
            var last = TailLine(files);
            if (last is not null && JournalFiles.PrevOf(last) is not null) return JournalChainHash.OfLine(last);   // chain is running
        }
        // No chained tail: the new chain starts at an anchor over everything that is in the journal now. Reuse the last one if nothing came after it.
        var tailKey = files.Count > 0 ? files[^1].Key : null;
        if (anchors.Count > 0 && anchors[^1].UpToFile == tailKey) return anchors[^1].Sha256;
        return ChainAnchors.Create(locationPath).Sha256;
    }

    internal static string? TailLineOf(List<JournalFiles.JournalFile> files) => TailLine(files);

    private static string? TailLine(List<JournalFiles.JournalFile> files)
    {
        for (var i = files.Count - 1; i >= 0; i--)
        {
            string? last = null;
            foreach (var (_, line) in JournalFiles.Lines(files[i])) last = line;
            if (last is not null) return last;
        }
        return null;
    }

    public void BeforeTombstone(string locationPath, string sha256)
    {
        var g = settings();
        // The lock must not depend on this PC's settings alone (a reset or copied settings.json would lift it): the audit log on the location
        // records every "gobdOn" with its period. The higher period wins, and a recorded "on" activates the lock by itself.
        var recorded = AuditLog.RecordedRetentionYears(locationPath);
        if (!g.LockActive && recorded is null) return;
        var years = Math.Max(g.LockActive ? g.RetentionYears : 0, recorded ?? 0);
        var basis = GobdRetention.FindReceivedDate(locationPath, sha256);
        if (basis is null) return;   // not in this location's journal: nothing to protect
        var until = GobdRetention.LockedUntil(basis.Value, years);
        if (AuditLog.Now() < until) throw new ArchiveLockedException(sha256, until);
    }

    /// <summary>
    /// For many emails. The journal is read once per location; after that only the files that came since, because a deduplication asks again before every step and journal files never
    /// change.
    /// </summary>
    public void BeforeTombstones(string locationPath, IReadOnlyCollection<string> sha256)
    {
        var years = GobdService.EffectiveYears(locationPath, settings());
        if (years == 0) return;
        lock (_dates)
        {
            var files = JournalFiles.List(locationPath);
            var there = files.ToDictionary(f => f.Key, f => new FileInfo(f.FullPath).Length, StringComparer.OrdinalIgnoreCase);
            // A file that is gone or has another length: the location was replaced or restored. Then everything is read again.
            if (!_dates.TryGetValue(locationPath, out var known) || known.Files.Any(f => !there.TryGetValue(f.Key, out var length) || length != f.Value))
                _dates[locationPath] = known = new KnownDates([], new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
            foreach (var f in files.Where(f => !known.Files.ContainsKey(f.Key)))
            {
                foreach (var (_, line) in JournalFiles.Lines(f))
                    if (line.Contains("\"added\"", StringComparison.OrdinalIgnoreCase) && AddedHash(line) is { } sha && !known.Basis.ContainsKey(sha) && GobdRetention.BasisOfLine(line) is { } basis) known.Basis[sha] = basis;
                known.Files[f.Key] = there[f.Key];
                FilesRead++;
            }
            foreach (var sha in sha256)
                if (known.Basis.TryGetValue(sha, out var basis) && GobdRetention.LockedUntil(basis, years) is var until && AuditLog.Now() < until) throw new ArchiveLockedException(sha, until);
        }
    }

    private sealed record KnownDates(Dictionary<string, long> Files, Dictionary<string, DateTimeOffset> Basis);
    private readonly Dictionary<string, KnownDates> _dates = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>For tests: journal files that <see cref="BeforeTombstones"/> has read.</summary>
    internal int FilesRead { get; private set; }

    private static string? AddedHash(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var type) && string.Equals(type.GetString(), "added", StringComparison.OrdinalIgnoreCase)
                   && doc.RootElement.TryGetProperty("sha256", out var sha) ? sha.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}

/// <summary>
/// The GoBD settings as the store sees them: re-read from <c>settings.json</c> when that file changed, so turning GoBD mode on or off while a
/// store is open (the app keeps one) takes effect at once. Falls back to the settings the store was created with.
/// </summary>
public static class GobdSettingsSource
{
    public static Func<GobdSettings> Live(string settingsPath, GobdSettings captured)
    {
        var gate = new object();
        (long Ticks, long Length)? seen = null;
        var current = captured;
        return () =>
        {
            lock (gate)
            {
                try
                {
                    var info = new FileInfo(settingsPath);
                    if (!info.Exists) return current;
                    var stamp = (info.LastWriteTimeUtc.Ticks, info.Length);
                    if (seen == stamp) return current;
                    var live = new SettingsService(settingsPath, backupToStorages: false).Load().GobdMode;
                    // The lock only ever grows: never a shorter period or a lost start than the store knew.
                    current = live with
                    {
                        RetentionYears = Math.Max(live.RetentionYears, captured.RetentionYears),
                        EnabledAt = live.EnabledAt ?? captured.EnabledAt,
                    };
                    seen = stamp;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                return current;
            }
        };
    }
}

/// <summary>
/// The retention rule of GoBD mode (§ 147 Abs. 3 AO): the period runs from the end of the calendar year in which the mail was received or
/// sent. A mail is kept until 1 January of <c>year(basis) + period + 1</c>.
/// </summary>
public static class GobdRetention
{
    /// <summary>
    /// The date the period is counted from: the date in the mail, unless it lies later than the time of archiving (plus one day of tolerance
    /// for time zones). A date in the future would only push the lock out and is not trusted; the archive time is.
    /// </summary>
    public static DateTimeOffset Basis(DateTimeOffset? envelopeDate, DateTimeOffset archivedAt) =>
        envelopeDate is { } d && d <= archivedAt.AddDays(1) ? d : archivedAt;

    /// <summary>The first day the mail may be removed: 1 January of year(basis) + period + 1 (UTC).</summary>
    public static DateTimeOffset LockedUntil(DateTimeOffset basis, int years) =>
        new(basis.UtcDateTime.Year + years + 1, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The basis date of a journal line (see <see cref="Basis"/>), or null if the line has no usable date.</summary>
    public static DateTimeOffset? BasisOfLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            DateTimeOffset? date = null, stamp = null;
            if (root.TryGetProperty("envelope", out var env) && env.ValueKind == JsonValueKind.Object && env.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(d.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dd)) date = dd;
            if (root.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(t.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var ts)) stamp = ts;
            if (stamp is null) return date;
            return Basis(date, stamp.Value);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Basis date of <paramref name="sha256"/> from the journal; null if not found.</summary>
    public static DateTimeOffset? FindReceivedDate(string locationPath, string sha256)
    {
        foreach (var f in JournalFiles.List(locationPath))
            foreach (var (_, line) in JournalFiles.Lines(f))
            {
                if (!line.Contains(sha256, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (JsonNode.Parse(line) is not JsonObject o) continue;
                    if (!string.Equals(o["type"]?.GetValue<string>(), "added", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(o["sha256"]?.GetValue<string>(), sha256, StringComparison.OrdinalIgnoreCase)) continue;
                    if (BasisOfLine(line) is { } basis) return basis;
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
            }
        return null;
    }
}
