using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailgrove.Store;

namespace Mailgrove.Engine.Gobd;

/// <summary>The kinds of audit entries (field <c>event</c>).</summary>
public static class AuditEvents
{
    public const string ArchiveRun = "archiveRun";
    public const string DeleteFromSource = "deleteFromSource";
    public const string Export = "export";
    public const string Verification = "verification";
    public const string SettingsChange = "settingsChange";
    public const string GobdOn = "gobdOn";
    public const string GobdOff = "gobdOff";
    public const string Restore = "restore";
    public const string ChainAnchor = "chainAnchor";
    public const string Dedup = "dedup";
    /// <summary>Written before the first change of a deduplication, or of undoing one: it is there also when the process is ended before <see cref="Dedup"/> or <see cref="DedupUndo"/>.</summary>
    public const string DedupStart = "dedupStart";
    public const string DedupUndo = "dedupUndo";
    /// <summary>A last line without line end (a cut-off write) was found; the entry records the hash of the leftover bytes.</summary>
    public const string TornTail = "tornTail";
}

/// <summary>An audit entry that could not be written: where, which kind (<see cref="AuditEvents"/>) and why.</summary>
public sealed record AuditFailure(string LocationPath, string Event, string Reason)
{
    public string Text => Localization.Loc.Format("Audit.EntryFailed", Event, LocationPath, Reason);
}

/// <summary>One line of <c>audit.jsonl</c>, parsed. <see cref="Raw"/> is the line exactly as stored (what the next entry's <c>prev</c> hashes).</summary>
public sealed record AuditEntry(long Seq, DateTimeOffset Time, string Machine, string User, string Event, JsonObject? Details, string Prev, string Raw);

/// <summary>
/// The audit log of GoBD mode: <c>audit.jsonl</c> in the root of a storage location, append-only, one JSON line per entry, chained like the
/// journal (<c>prev</c> = SHA-256 of the previous line, the first entry carries <see cref="Genesis"/>). Each entry records time (UTC), PC name and
/// Windows user. Format: docs/FORMAT.md. The chain makes changes and removals in the middle visible; it does not prevent them.
/// </summary>
public static class AuditLog
{
    public const string FileName = "audit.jsonl";
    /// <summary><c>prev</c> of the first entry: 64 zeros.</summary>
    public static readonly string Genesis = new('0', 64);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathIn(string locationPath) => Path.Combine(locationPath, FileName);

    /// <summary>For tests: replaces the PC name / Windows user / clock.</summary>
    public static Func<string> MachineName { get; set; } = () => Environment.MachineName;
    public static Func<string> UserName { get; set; } = () => Environment.UserName;
    public static Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>How long an entry waits for a file that somebody else holds (another writer, a backup, a virus scanner).</summary>
    public static readonly TimeSpan AppendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An entry that <see cref="TryAppend"/> could not write. The recorded action goes on, but the gap must not stay silent: the command line logs
    /// it, and a run adds it to its notices.
    /// </summary>
    public static event Action<AuditFailure>? Failed;

    /// <summary>Appends one entry. Throws on I/O errors (the caller decides whether that blocks anything). A location that is not there is never created.</summary>
    public static AuditEntry Append(string locationPath, string eventName, object? details = null)
    {
        if (!Directory.Exists(locationPath)) throw new DirectoryNotFoundException(Localization.Loc.Format("Store.TargetUnreachable", locationPath));
        var path = PathIn(locationPath);
        var deadline = DateTime.UtcNow + AppendTimeout;
        // One writer at a time across processes (agent, app, CLI): the named mutex avoids the sharing violation in the first place;
        // the retry below stays as a second line of defence (a share, or a writer that does not use the mutex).
        using var gate = NamedLock.Acquire("audit", path, AppendTimeout);
        for (var pause = 50; ; pause = Math.Min(pause * 2, 1000))
        {
            try { return AppendOnce(path, eventName, details); }
            catch (IOException) when (DateTime.UtcNow < deadline && Directory.Exists(locationPath)) { Thread.Sleep(pause); }   // another process is appending right now
        }
    }

    /// <summary>
    /// Appends one entry; false (and no exception) if it could not be written, for whatever reason (location offline, access denied, a
    /// damaged last line); <see cref="Failed"/> says so. Only a cancelled operation is passed on. An audit entry must never break the action it records.
    /// </summary>
    public static bool TryAppend(string locationPath, string eventName, object? details = null)
    {
        try { Append(locationPath, eventName, details); return true; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Failed?.Invoke(new AuditFailure(locationPath, eventName, ex.Message));
            return false;
        }
    }

    private static string BuildLine(long seq, string eventName, object? details, string prev)
    {
        var node = new JsonObject
        {
            ["seq"] = seq,
            ["time"] = Now().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["machine"] = MachineName(),
            ["user"] = UserName(),
            ["event"] = eventName,
        };
        if (details is not null) node["details"] = JsonSerializer.SerializeToNode(details, Options);
        node["prev"] = prev;
        return node.ToJsonString(Options);
    }

    private static AuditEntry AppendOnce(string path, string eventName, object? details)
    {
        // Exclusive while we read the tail and append: two writers cannot take the same sequence number.
        using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096);
        var tail = ReadTail(fs);
        var prev = tail.Line is null ? Genesis : JournalChainHash.OfLine(tail.Line);
        var seq = tail.Seq;
        var text = new StringBuilder();
        if (tail.Remnant is { } remnant)
        {
            // The last line has no line end: a write that was cut off (crash, power loss). Finish that line, chain to the last complete entry
            // and record what was found (with the hash of the leftover bytes), so the break is visible and explained, not silent.
            text.Append('\n');
            var torn = BuildLine(++seq, AuditEvents.TornTail, new { remnantSha256 = Convert.ToHexString(SHA256.HashData(remnant)).ToLowerInvariant(), remnantBytes = remnant.Length }, prev);
            text.Append(torn).Append('\n');
            prev = JournalChainHash.OfLine(torn);
        }
        var line = BuildLine(seq + 1, eventName, details, prev);
        text.Append(line).Append('\n');
        var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
        fs.Seek(0, SeekOrigin.End);
        fs.Write(bytes);
        fs.Flush(true);
        return Parse(line)!;
    }

    /// <param name="Line">The last complete (line-end terminated) line, null for an empty log.</param>
    /// <param name="Remnant">Bytes after the last line end (a torn write), null if the file ends with a line end.</param>
    internal sealed record TailInfo(string? Line, long Seq, byte[]? Remnant);

    internal static TailInfo ReadTail(FileStream fs)
    {
        if (fs.Length == 0) return new TailInfo(null, 0, null);
        var take = (int)Math.Min(fs.Length, 1 << 20);
        var buf = new byte[take];
        fs.Seek(-take, SeekOrigin.End);
        fs.ReadExactly(buf);
        byte[]? remnant = null;
        var completeEnd = take;
        if (buf[^1] != (byte)'\n')
        {
            var lastNl = Array.LastIndexOf(buf, (byte)'\n');
            if (lastNl < 0 && take < fs.Length) throw new InvalidDataException("audit.jsonl: last line is too long to read.");
            completeEnd = lastNl + 1;
            remnant = buf[completeEnd..];
        }
        var text = new UTF8Encoding(false).GetString(buf, 0, completeEnd);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return new TailInfo(null, 0, remnant);
        // A line cut at the start of the window is not complete: only trust it if the window holds the whole file.
        if (lines.Length == 1 && take < fs.Length) throw new InvalidDataException("audit.jsonl: last line is too long to read.");
        var line = lines[^1].TrimEnd('\r');
        var entry = Parse(line) ?? throw new InvalidDataException("audit.jsonl: last line is not readable.");
        return new TailInfo(line, entry.Seq, remnant);
    }

    /// <summary>Sequence number and line hash of the last complete entry (0 and null for no log). Reads only.</summary>
    public static (long Seq, string? LastLineSha256) Tail(string locationPath)
    {
        var path = PathIn(locationPath);
        if (!File.Exists(path)) return (0, null);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var t = ReadTail(fs);
        return (t.Seq, t.Line is null ? null : JournalChainHash.OfLine(t.Line));
    }

    public static AuditEntry? Parse(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o) return null;
            return new AuditEntry(
                o["seq"]?.GetValue<long>() ?? 0,
                DateTimeOffset.Parse(o["time"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal),
                o["machine"]?.GetValue<string>() ?? "", o["user"]?.GetValue<string>() ?? "", o["event"]?.GetValue<string>() ?? "",
                o["details"] as JsonObject, o["prev"]?.GetValue<string>() ?? "", line);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NullReferenceException) { return null; }
    }

    /// <summary>One line of the file as bytes. <see cref="Terminated"/> is false for a last line without line end (a torn write).</summary>
    public sealed record RawLine(long LineNo, byte[] Bytes, bool Terminated)
    {
        public string Text => new UTF8Encoding(false).GetString(Bytes).TrimEnd('\r');
    }

    /// <summary>All non-empty lines as stored (bytes), in file order.</summary>
    public static IReadOnlyList<RawLine> ReadRaw(string locationPath)
    {
        var path = PathIn(locationPath);
        var list = new List<RawLine>();
        if (!File.Exists(path)) return list;
        byte[] all;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            all = new byte[fs.Length];
            fs.ReadExactly(all);
        }
        var start = 0;
        long n = 0;
        while (start < all.Length)
        {
            var nl = Array.IndexOf(all, (byte)'\n', start);
            var end = nl < 0 ? all.Length : nl;
            n++;
            var len = end - start;
            if (len > 0 && !(len == 1 && all[start] == (byte)'\r')) list.Add(new RawLine(n, all[start..end], nl >= 0));
            start = end + 1;
        }
        return list;
    }

    /// <summary>All entries in file order; lines that cannot be parsed are returned as null so that the position stays visible.</summary>
    public static IEnumerable<(long LineNo, string Raw, AuditEntry? Entry)> ReadAll(string locationPath) =>
        ReadRaw(locationPath).Select(r => (r.LineNo, r.Text, Parse(r.Text)));

    /// <summary>The highest retention period any <c>gobdOn</c> entry of the log recorded (null: none). The lock must not depend on local settings alone.</summary>
    public static int? RecordedRetentionYears(string locationPath)
    {
        var path = PathIn(locationPath);
        FileInfo info;
        try { info = new FileInfo(path); if (!info.Exists) return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var key = (info.LastWriteTimeUtc.Ticks, info.Length);
        lock (YearsCache)
            if (YearsCache.TryGetValue(path, out var hit) && hit.Key == key) return hit.Years;
        int? years = null;
        try
        {
            foreach (var (_, _, entry) in ReadAll(locationPath))
                if (entry is { Event: AuditEvents.GobdOn } && entry.Details?["retentionYears"] is { } y && y.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                    years = Math.Max(years ?? 0, y.GetValue<int>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException) { return null; }
        lock (YearsCache) YearsCache[path] = ((info.LastWriteTimeUtc.Ticks, info.Length), years);
        return years;
    }

    private static readonly Dictionary<string, ((long Ticks, long Length) Key, int? Years)> YearsCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<AuditEntry> Read(string locationPath, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        ReadAll(locationPath).Where(x => x.Entry is not null).Select(x => x.Entry!)
            .Where(e => (from is null || e.Time >= from) && (to is null || e.Time <= to)).ToList();
}
