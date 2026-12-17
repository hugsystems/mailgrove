using System.Security.Cryptography;
using System.Text;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Engine.Gobd;

/// <summary>The one interface P3's <c>verify</c> calls for the GoBD chain check (docs/briefs/W4-interfaces.md).</summary>
public interface IIntegrityCheck
{
    /// <summary>Short name for reports, e.g. "gobd-chain".</summary>
    string Name { get; }

    /// <summary>
    /// Reads only. Never throws for a tampered archive: it reports it. Returns <c>Applicable = false</c> (and no problems) when GoBD mode was
    /// never used on this location.
    /// </summary>
    Task<IntegrityCheckResult> CheckAsync(string locationPath, IntegrityCheckOptions options, CancellationToken ct);
}

/// <param name="GobdEnabled">Settings: GoBD mode is on now. Then a journal line without <c>prev</c> after the chain started is a problem; when off it is only a note.</param>
public sealed record IntegrityCheckOptions(bool GobdEnabled);

/// <param name="Kind">journal-prev, journal-anchor, journal-unchained, journal-missing-line, audit-prev, audit-seq, audit-unreadable, ...</param>
/// <param name="File">Path relative to the location root, with backslashes.</param>
/// <param name="Line">1-based line number; 0 = the whole file.</param>
public sealed record IntegrityProblem(string Kind, string File, long Line, string Message)
{
    public override string ToString() => Line > 0 ? Loc.Format("Gobd.ProblemAt", File, Line, Message) : Loc.Format("Gobd.ProblemIn", File, Message);
}

public sealed record IntegrityCheckResult(bool Applicable, IReadOnlyList<IntegrityProblem> Problems, IReadOnlyList<string> Notes, long JournalLines, long AuditLines)
{
    public bool Ok => Problems.Count == 0;
    public static IntegrityCheckResult NotApplicable { get; } = new(false, [], [], 0, 0);
}

/// <summary>
/// Checks the hash chain of the journal and of <c>audit.jsonl</c> on one storage location: any edit, gap, removal or inserted line is reported with
/// its position. Anchored part (before the newest anchor): every file is compared with the anchor's hash. After it: every line's <c>prev</c> must be
/// the hash of the line before. Also the newest journal end the audit log recorded must still be in the journal (finds removed tail files).
/// Tamper-evident, not tamper-proof: someone who rewrites journal, anchors and audit log together cannot be found by hashes alone.
/// </summary>
public sealed class GobdChainCheck : IIntegrityCheck
{
    public static GobdChainCheck Instance { get; } = new();
    public string Name => "gobd-chain";

    public Task<IntegrityCheckResult> CheckAsync(string locationPath, IntegrityCheckOptions options, CancellationToken ct) =>
        Task.Run(() => Check(locationPath, options, ct), ct);

    public IntegrityCheckResult Check(string locationPath, IntegrityCheckOptions options, CancellationToken ct = default)
    {
        var problems = new List<IntegrityProblem>();
        var notes = new List<string>();
        var files = JournalFiles.List(locationPath);
        var unreadable = new List<string>();
        var anchors = ChainAnchors.Read(locationPath, unreadable);
        var auditExists = File.Exists(AuditLog.PathIn(locationPath));
        foreach (var u in unreadable) problems.Add(new("anchor-unreadable", u.Split(' ')[0], 0, Loc.Get("Gobd.AnchorUnreadable")));

        var chainedSomewhere = false;
        if (anchors.Count == 0)
            foreach (var f in files.Take(50))   // a chain without anchor file (anchor deleted) shows in the first files or at the tail
                if (JournalFiles.Lines(f).Any(l => JournalFiles.PrevOf(l.Line) is not null)) { chainedSomewhere = true; break; }
        if (!chainedSomewhere && anchors.Count == 0 && files.Count > 0)
            chainedSomewhere = JournalFiles.Lines(files[^1]).Any(l => JournalFiles.PrevOf(l.Line) is not null);
        if (anchors.Count == 0 && !auditExists && !chainedSomewhere && unreadable.Count == 0) return IntegrityCheckResult.NotApplicable;

        // The newest journal end the audit log knows (field details.journalHead); it must still be a line of the journal.
        var audit = CheckAudit(locationPath, problems, notes);
        var auditLines = audit.Lines;
        var auditHead = audit.Head;
        var headFound = auditHead is null;
        CheckAuditAgainstAnchors(anchors, auditExists, audit, problems);

        var lastAnchor = anchors.Count > 0 ? anchors[^1] : null;
        string? lastAnchorOrder = lastAnchor?.UpToFile is { } upTo ? JournalFiles.OrderKey(upTo) : null;
        if (lastAnchor is null && chainedSomewhere)
            problems.Add(new("anchor-missing", RelAnchor(), 0, Loc.Get("Gobd.AnchorMissing")));
        // Files that appear inside the anchored range but are not in the newest anchor's list.
        var anchoredKeys = lastAnchor?.Files.Select(f => f.File).ToHashSet(StringComparer.Ordinal) ?? [];

        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string? expectedPrev = lastAnchor?.Sha256;   // for the first line after the anchored range
        var inChain = false;                         // without an anchor the first chained line has no expectation
        string? previousLine = null, previousHash = null;
        long lineCount = 0, unchained = 0;
        var anchorShas = anchors.Select(a => a.Sha256).ToHashSet(StringComparer.Ordinal);
        var rangePrev = new List<(string Key, long Line)>();   // prev links inside the anchored range that do not fit (reported if the file itself looks unchanged)
        var anchorIdx = 0;
        var withFile = anchors.Where(a => a.UpToFile is not null).ToList();
        var cumulative = new List<(ChainAnchor Anchor, string Sha)>();
        var perFileResults = new Dictionary<string, (long Lines, string Sha)>(StringComparer.Ordinal);

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var inAnchoredRange = lastAnchorOrder is not null && string.CompareOrdinal(JournalFiles.OrderKey(f.FullPath), lastAnchorOrder) <= 0;
            using var one = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long fileLines = 0;
            foreach (var (lineNo, line) in JournalFiles.Lines(f))
            {
                lineCount++; fileLines++;
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                one.AppendData(bytes);
                all.AppendData(bytes);
                var lineHash = JournalChainHash.OfLine(line);
                if (!headFound && lineHash == auditHead) headFound = true;

                if (inAnchoredRange)
                {
                    // Inside the anchored range the file hashes decide, but every prev link that exists is checked too: it either continues from the
                    // line before, or starts a chain at one of the anchors. This finds an edit that the anchor list was rewritten to hide.
                    var p = JournalFiles.PrevOf(line);
                    if (p is not null && previousHash is not null && p != previousHash && !anchorShas.Contains(p)) rangePrev.Add((f.Key, lineNo));
                    previousLine = line; previousHash = lineHash;
                    continue;
                }
                // After the newest anchor: chain per line.
                var prev = JournalFiles.PrevOf(line);
                if (prev is null)
                {
                    if (lastAnchor is not null || inChain)
                    {
                        if (options.GobdEnabled)
                            problems.Add(new("journal-unchained", Rel("journal", f.Key), lineNo, Loc.Get("Gobd.NoPrev")));
                        else unchained++;
                    }
                    expectedPrev = lineHash;
                    previousLine = line; previousHash = lineHash;
                    continue;
                }
                if (expectedPrev is not null && prev != expectedPrev)
                    problems.Add(new("journal-prev", Rel("journal", f.Key), lineNo, Loc.Get("Gobd.PrevMismatch")));
                expectedPrev = lineHash;   // continue from what is really there: one break is reported once, not for every following line
                inChain = true;
                previousLine = line; previousHash = lineHash;
            }
            // Per-file hash is compared with the anchor's list for every file inside the anchored range.
            var fileSha = Convert.ToHexString(one.GetHashAndReset()).ToLowerInvariant();
            perFileResults[f.Key] = (fileLines, fileSha);
            // Cumulative hash at every anchor boundary.
            while (anchorIdx < withFile.Count && withFile[anchorIdx].UpToFile == f.Key)
            {
                cumulative.Add((withFile[anchorIdx], Convert.ToHexString(all.GetCurrentHash()).ToLowerInvariant()));
                anchorIdx++;
            }
        }
        _ = previousLine;

        // Anchors before the first file (empty journal at that time): the hash of nothing.
        foreach (var a in anchors.Where(a => a.UpToFile is null))
            if (a.Lines != 0) problems.Add(new("journal-anchor", RelAnchor(), 0, Loc.Get("Gobd.AnchorInconsistent")));

        if (lastAnchor is not null)
        {
            // Localise: which file in the anchored range changed, vanished, or appeared.
            foreach (var af in lastAnchor.Files)
            {
                if (!perFileResults.TryGetValue(af.File, out var now))
                    problems.Add(new("journal-missing-file", Rel("journal", af.File), 0, Loc.Get("Gobd.FileMissing")));
                else if (now.Sha != af.Sha256)
                    problems.Add(new("journal-anchor", Rel("journal", af.File), 0, Loc.Format("Gobd.FileChanged", af.Lines, now.Lines)));
            }
            if (lastAnchorOrder is not null)
                foreach (var f in files)
                    if (string.CompareOrdinal(JournalFiles.OrderKey(f.FullPath), lastAnchorOrder) <= 0 && !anchoredKeys.Contains(f.Key))
                        problems.Add(new("journal-extra-file", Rel("journal", f.Key), 0, Loc.Get("Gobd.FileExtra")));
            foreach (var (key, no) in rangePrev)
                if (problems.All(p => p.File != Rel("journal", key) || p.Kind is not ("journal-anchor" or "journal-missing-file")))
                    problems.Add(new("journal-prev", Rel("journal", key), no, Loc.Get("Gobd.PrevMismatch")));
            // Each anchor against the cumulative hash at its boundary (catches an edit the per-file list was changed to hide: that needs the anchors changed too).
            foreach (var (a, sha) in cumulative)
                if (sha != a.Sha256 && problems.All(p => p.Kind != "journal-anchor" && p.Kind != "journal-missing-file" && p.Kind != "journal-extra-file"))
                    problems.Add(new("journal-anchor", RelAnchor(), 0, Loc.Get("Gobd.AnchorHashMismatch")));
        }

        if (!headFound)
            problems.Add(new("journal-truncated", "audit.jsonl", 0, Loc.Get("Gobd.HeadMissing")));
        foreach (var a in anchors.Where(a => a.ChainOk == false))
            notes.Add(Loc.Plural("Gobd.NoteAnchorBroken", a.ChainProblems, a.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
        if (unchained > 0) notes.Add(Loc.Format("Gobd.NoteUnchained", unchained));
        notes.Add(Loc.Format("Gobd.NoteChecked", lineCount, auditLines, anchors.Count));
        return new IntegrityCheckResult(true, problems, notes, lineCount, auditLines);
    }

    private static string Rel(string root, string key) => (root + "/" + key).Replace('/', '\\');
    private static string RelAnchor() => ChainAnchors.RelativePath.Replace('/', '\\');

    private sealed record AuditScan(long Lines, string? Head, int ChainAnchorEntries, Dictionary<long, string> HashBySeq);

    /// <summary>The audit log against the anchors: it must exist, hold one "chainAnchor" entry per anchor, and still hold the entry each anchor saw at its end.</summary>
    private static void CheckAuditAgainstAnchors(List<ChainAnchor> anchors, bool auditExists, AuditScan audit, List<IntegrityProblem> problems)
    {
        if (anchors.Count == 0) return;
        if (!auditExists)
        {
            problems.Add(new("audit-missing", AuditLog.FileName, 0, Loc.Get("Gobd.AuditMissing")));
            return;
        }
        if (audit.ChainAnchorEntries < anchors.Count)
            problems.Add(new("audit-anchors-missing", AuditLog.FileName, 0, Loc.Format("Gobd.AuditAnchorsMissing", anchors.Count, audit.ChainAnchorEntries)));
        foreach (var a in anchors)
        {
            if (a.AuditLength is not { } n || n <= 0 || a.AuditLastSha256 is null) continue;   // an anchor from before this check existed
            if (!audit.HashBySeq.TryGetValue(n, out var hash))
                problems.Add(new("audit-truncated", AuditLog.FileName, 0, Loc.Format("Gobd.AuditTruncated", n)));
            else if (!string.Equals(hash, a.AuditLastSha256, StringComparison.Ordinal))
                problems.Add(new("audit-anchor", AuditLog.FileName, n, Loc.Get("Gobd.AuditAnchorMismatch")));
        }
    }

    private static AuditScan CheckAudit(string locationPath, List<IntegrityProblem> problems, List<string> notes)
    {
        long count = 0, expectedSeq = 1;
        string? prevLine = null, head = null;
        var anchorEntries = 0;
        var hashes = new Dictionary<long, string>();
        var raws = AuditLog.ReadRaw(locationPath);
        for (var i = 0; i < raws.Count; i++)
        {
            var r = raws[i];
            var raw = r.Text;
            var entry = AuditLog.Parse(raw);
            if (!r.Terminated)
            {
                // The last line has no line end: a write that was cut off. The next write records it (tornTail); until then it is not part of the chain.
                notes.Add(Loc.Format("Gobd.NoteTornPending", r.LineNo));
                continue;
            }
            if (entry is null)
            {
                // A recorded torn write: unreadable bytes that the next entry (tornTail) accounts for with their hash.
                var next = i + 1 < raws.Count ? AuditLog.Parse(raws[i + 1].Text) : null;
                var sha = Convert.ToHexString(SHA256.HashData(r.Bytes)).ToLowerInvariant();
                var sha2 = Convert.ToHexString(SHA256.HashData(r.Bytes.Where(b => b != (byte)'\r').ToArray())).ToLowerInvariant();
                if (next is { Event: AuditEvents.TornTail } && next.Details?["remnantSha256"]?.GetValue<string>() is { } recorded
                    && (string.Equals(recorded, sha, StringComparison.OrdinalIgnoreCase) || string.Equals(recorded, sha2, StringComparison.OrdinalIgnoreCase)))
                    continue;   // reported as a note when the tornTail entry itself is reached
                count++;
                problems.Add(new("audit-unreadable", AuditLog.FileName, r.LineNo, Loc.Get("Gobd.AuditUnreadable")));
                prevLine = raw;
                continue;
            }
            count++;
            var expectedPrev = prevLine is null ? AuditLog.Genesis : JournalChainHash.OfLine(prevLine);
            if (entry.Prev != expectedPrev)
                problems.Add(new("audit-prev", AuditLog.FileName, r.LineNo, Loc.Get("Gobd.AuditPrev")));
            if (entry.Seq != expectedSeq)
                problems.Add(new("audit-seq", AuditLog.FileName, r.LineNo, Loc.Format("Gobd.AuditSeq", expectedSeq, entry.Seq)));
            expectedSeq = entry.Seq + 1;
            hashes[entry.Seq] = JournalChainHash.OfLine(raw);
            if (entry.Event == AuditEvents.ChainAnchor) anchorEntries++;
            if (entry.Event == AuditEvents.TornTail)
                notes.Add(Loc.Format("Gobd.NoteTornTail", entry.Seq, entry.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    entry.Details?["remnantBytes"]?.ToString() ?? "?"));
            if (entry.Event == AuditEvents.ArchiveRun && entry.Details?["journalHead"]?.GetValue<string>() is { Length: > 0 } h) head = h;
            prevLine = raw;
        }
        return new AuditScan(count, head, anchorEntries, hashes);
    }
}
