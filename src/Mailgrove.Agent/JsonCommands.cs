using Mailgrove.Localization;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailgrove.Contracts;

namespace Mailgrove.Agent;

/// <summary>
/// Stable machine interface for callers without the app (the Outlook add-in):
/// <c>search --json [--limit N] [--account id] [--folder pfad] [--from yyyy-MM-dd] [--to yyyy-MM-dd] "&lt;abfrage&gt;"</c>
/// and <c>extract &lt;sha256&gt; --out &lt;file&gt;</c>. Both write exactly one JSON object (UTF-8, one line) to stdout.
/// Schema version 1; fields are only ever added. Errors: <c>{"version":1,"error":{"code":"...","message":"..."}}</c>
/// with exit code 1 (4 = share unreachable, 2 = usage).
/// </summary>
public static class JsonCommands
{
    public const int Version = 1;
    public const int DefaultLimit = 50;
    public const int MaxLimit = 1000;
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // umlauts stay readable; still valid JSON
        WriteIndented = false,
    };

    public static class Codes
    {
        public const string Usage = "usage";
        public const string IndexMissing = "index-missing";
        public const string SearchFailed = "search-failed";
        public const string ShareUnreachable = "share-unreachable";
        public const string NotFound = "not-found";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    /// <summary>Validates the options of <c>search</c> (shared by the text and the JSON form). Returns an error text or null.</summary>
    public static string? TryBuildQuery(ParsedCommand cmd, int defaultLimit, out SearchQuery query)
    {
        query = new SearchQuery();
        var limit = defaultLimit;
        if (cmd.Option("limit") is { } l && (!int.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MaxLimit))
            return Loc.Format("Cli.LimitRange", MaxLimit);
        if (!TryDate(cmd.Option("from"), false, out var from)) return Loc.Get("Cli.FromDate");
        if (!TryDate(cmd.Option("to"), true, out var to)) return Loc.Get("Cli.ToDate");
        if (SearchOperators.InvalidDates(cmd.Positional) is { Count: > 0 } bad) return Loc.Format("Search.BadDate", bad[0]);
        query = new SearchQuery
        {
            Text = cmd.Positional ?? "",
            AccountId = string.IsNullOrWhiteSpace(cmd.Option("account")) ? null : cmd.Option("account"),
            FolderPath = string.IsNullOrWhiteSpace(cmd.Option("folder")) ? null : cmd.Option("folder"),
            From = from,
            To = to,
            Sort = SearchSort.DateDesc,
            Take = limit,
        };
        return null;
    }

    /// <summary>Same day rules as the app: the end date is inclusive (up to its last second, local time).</summary>
    private static bool TryDate(string? text, bool endInclusive, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!SearchOperators.TryParseDay(text, out var d)) return false;
        value = endInclusive ? SearchOperators.DayEnd(d) : SearchOperators.DayStart(d);
        return true;
    }

    /// <summary>
    /// <paramref name="indexProblem"/>: non-null text when the index cannot be used (file missing); it is reported as
    /// <c>index-missing</c> without opening (and thereby creating) the database.
    /// </summary>
    public static async Task<int> SearchAsync(ParsedCommand cmd, Func<ISearchIndex> openIndex, string? indexProblem, TextWriter output, CancellationToken ct, string? note = null)
    {
        var problem = TryBuildQuery(cmd, DefaultLimit, out var query);
        if (problem is not null) return Fail(output, Codes.Usage, problem, 2);
        if (indexProblem is not null) return Fail(output, Codes.IndexMissing, indexProblem, 1);
        try
        {
            using var index = openIndex();
            var result = await index.SearchAsync(query, ct).ConfigureAwait(false);
            var hits = result.Hits.Select(h => new
            {
                sha256 = h.Message.Sha256,
                date = h.Message.Envelope.Date,
                accountId = h.Message.Envelope.AccountId,
                folder = h.Message.Envelope.FolderPath,
                from = h.Message.Envelope.From,
                subject = h.Message.Envelope.Subject,
                hasAttachments = h.Message.Envelope.HasAttachments,
                format = h.Message.Envelope.Format == MessageFormat.Msg ? "msg" : "eml",
                messageId = h.Message.Envelope.MessageIdHeader,
                // U1: where the mail came from and its id there (the Outlook EntryID for Outlook sources): the pane can select it in Outlook.
                source = h.Message.Envelope.Source switch { SourceKind.OutlookStore => "outlook", SourceKind.PstFile => "pst", _ => "imap" },
                itemId = h.Message.Envelope.SourceItemId,
                snippet = h.Snippet,
            }).ToList();
            output.WriteLine(JsonSerializer.Serialize(new
            {
                version = Version,
                total = result.TotalCount,
                shown = hits.Count,
                elapsedMs = (long)Math.Round(result.Elapsed.TotalMilliseconds),
                note,   // something to know about the hits (the archive was replaced, the index still has the old one), or null
                hits,
            }, Json));
            return 0;
        }
        catch (OperationCanceledException) { return Fail(output, Codes.Cancelled, Loc.Get("Cli.Cancelled"), 130); }
        catch (Exception ex)
        {
            return Fail(output, Codes.SearchFailed, Loc.Format("Cli.SearchFailed", ex.Message), 1);
        }
    }

    /// <summary>"accounts --json": the accounts of the archive with display name and number of mails (for the account filter of the Outlook pane).</summary>
    public static async Task<int> AccountsAsync(Func<ISearchIndex> openIndex, Func<IReadOnlyList<FolderNode>, IReadOnlyList<FolderNode>> applyNames,
        string? indexProblem, TextWriter output, CancellationToken ct, AppSettings? settings = null)
    {
        if (indexProblem is not null) return Fail(output, Codes.IndexMissing, indexProblem, 1);
        try
        {
            using var index = openIndex();
            var tree = applyNames(await index.GetFolderTreeAsync(ct).ConfigureAwait(false));
            AccountSettings? Described(string id) => settings?.Accounts.FirstOrDefault(a => a.Id == id)
                                                    ?? settings?.Imports.Where(i => i.Id == id).Select(i => i.ToAccount()).FirstOrDefault();
            output.WriteLine(JsonSerializer.Serialize(new
            {
                version = Version,
                // kind, address and storeId (the Outlook store id of an Outlook source) let the pane find a mail in Outlook; null when unknown.
                accounts = tree.Select(n =>
                {
                    var a = Described(n.AccountId);
                    return new
                    {
                        id = n.AccountId, name = n.AccountName, count = n.MessageCount,
                        kind = a is null ? null : a.Kind switch { SourceKind.OutlookStore => "outlook", SourceKind.PstFile => "pst", _ => "imap" },
                        address = a is null ? null : AddressGroups.AddressOf(a),
                        storeId = a is { Kind: SourceKind.OutlookStore } ? a.OutlookStoreId : null,
                    };
                }).ToList(),
            }, Json));
            return 0;
        }
        catch (OperationCanceledException) { return Fail(output, Codes.Cancelled, Loc.Get("Cli.Cancelled"), 130); }
        catch (Exception ex) { return Fail(output, Codes.SearchFailed, Loc.Format("Cli.AccountsFailed", ex.Message), 1); }
    }

    /// <param name="shareReachable">Called only after a read error: tells "share not reachable" from "mail not in the archive".</param>
    public static async Task<int> ExtractAsync(ParsedCommand cmd, Func<IArchiveStore> openStore, Func<bool> shareReachable, TextWriter output, CancellationToken ct)
    {
        var sha = (cmd.Positional ?? "").Trim().ToLowerInvariant();
        if (!Sha256Pattern.IsMatch(sha)) return Fail(output, Codes.Usage, Loc.Get("Cli.BadSha"), 2);
        var outPath = cmd.Option("out");
        if (string.IsNullOrWhiteSpace(outPath)) return Fail(output, Codes.Usage, Loc.Get("Cli.OutMissing"), 2);
        string full;
        try { full = Path.GetFullPath(outPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(output, Codes.Usage, Loc.Format("Cli.BadTarget", ex.Message), 2);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await using var store = openStore();
            await using var source = await store.OpenAsync(sha, ct).ConfigureAwait(false);
            long size;
            string format;
            await using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var header = new byte[OleMagic.Length];
                var read = 0;
                while (read < header.Length)
                {
                    var n = await source.ReadAsync(header.AsMemory(read), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }
                format = read == OleMagic.Length && header.AsSpan().SequenceEqual(OleMagic) ? "msg" : "eml";
                await target.WriteAsync(header.AsMemory(0, read), ct).ConfigureAwait(false);
                await source.CopyToAsync(target, 81920, ct).ConfigureAwait(false);
                size = target.Length;
            }
            try
            {
                File.Move(tmp, full, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ExistingFileHasHash(full, sha))
            {
                // The target is held open (Outlook shows the mail from it) and already is exactly this message: nothing to do.
                TryDelete(tmp);
            }
            output.WriteLine(JsonSerializer.Serialize(new { version = Version, path = full, format, size, sha256 = sha }, Json));
            return 0;
        }
        catch (OperationCanceledException) { TryDelete(tmp); return Fail(output, Codes.Cancelled, Loc.Get("Cli.Cancelled"), 130); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(tmp);
            if (!shareReachable())
                return Fail(output, Codes.ShareUnreachable, Loc.Get("Cli.StorageUnreachable"), 4);
            return ex is FileNotFoundException
                ? Fail(output, Codes.NotFound, Loc.Get("Cli.NotFound"), 1)
                : Fail(output, Codes.Failed, Loc.Format("Cli.ReadFailed", ex.Message), 1);
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            return Fail(output, Codes.Failed, Loc.Format("Cli.Error", ex.Message), 1);
        }
    }

    /// <summary>Longest plain text / sanitized HTML delivered by <c>preview</c> (characters); longer content is cut and flagged.</summary>
    public const int PreviewMaxChars = 200_000;

    /// <summary>
    /// <c>preview &lt;sha256&gt; --json</c>: what the reading preview of the Outlook pane shows. One JSON object (schema 1):
    /// header (date, from, to, cc, subject), plain text, sanitized HTML (no scripts, no remote content, cid images inlined),
    /// attachment list. Nothing is written to disk. Errors like <c>extract</c> (not-found 1, share-unreachable 4, usage 2).
    /// </summary>
    public static async Task<int> PreviewAsync(ParsedCommand cmd, Func<IArchiveStore> openStore, Func<IMessageParser> createParser,
        Func<bool> shareReachable, TextWriter output, CancellationToken ct, Func<ISearchIndex>? openIndex = null)
    {
        var sha = (cmd.Positional ?? "").Trim().ToLowerInvariant();
        if (!Sha256Pattern.IsMatch(sha)) return Fail(output, Codes.Usage, Loc.Get("Cli.BadSha"), 2);
        try
        {
            byte[] raw;
            await using (var store = openStore())
            await using (var source = await store.OpenAsync(sha, ct).ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await source.CopyToAsync(buffer, 81920, ct).ConfigureAwait(false);
                raw = buffer.ToArray();
            }
            var format = raw.Length >= OleMagic.Length && raw.AsSpan(0, OleMagic.Length).SequenceEqual(OleMagic) ? MessageFormat.Msg : MessageFormat.Eml;
            var parser = createParser();
            var marks = await ShownMarks.ReadAsync(sha, () => new MemoryStream(raw, false), format, parser, openIndex, ct).ConfigureAwait(false);
            var parsed = parser.Parse(new MemoryStream(raw, false), format);
            var rendered = cmd.Flag("text-only") ? new RenderedHtml("", 0) : parser.RenderSafeHtml(new MemoryStream(raw, false), format, allowRemoteContent: false);

            var text = parsed.TextBody ?? "";
            var textCut = text.Length > PreviewMaxChars;
            if (textCut) text = text[..PreviewMaxChars];
            var html = rendered.Html ?? "";
            var htmlCut = html.Length > PreviewMaxChars * 4;
            if (htmlCut) html = "";   // a cut HTML document is worse than none: the text is still there
            var env = parsed.Envelope;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                version = Version,
                sha256 = sha,
                format = format == MessageFormat.Msg ? "msg" : "eml",
                date = env.Date,
                from = env.From,
                to = env.To,
                cc = env.Cc,
                subject = env.Subject,
                text,
                textTruncated = textCut,
                html,
                htmlOmitted = htmlCut,
                blockedRemote = rendered.BlockedRemoteCount,
                attachments = parsed.Attachments.Select(a => new { name = a.FileName, contentType = a.ContentType, size = a.Size, inline = a.IsInline }).ToList(),
                marks = marks.IsEmpty ? null : new { flag = marks.Flag, text = marks.Text, start = marks.Start, due = marks.Due, completedAt = marks.CompletedAt, categories = marks.Categories,
                    otherFlags = (marks.OtherFlags ?? []).Select(f => new { flag = f.Flag, text = f.Text, start = f.Start, due = f.Due, completedAt = f.CompletedAt }).ToList(), seenAt = marks.SeenAt },
            }, Json));
            return 0;
        }
        catch (OperationCanceledException) { return Fail(output, Codes.Cancelled, Loc.Get("Cli.Cancelled"), 130); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!shareReachable())
                return Fail(output, Codes.ShareUnreachable, Loc.Get("Cli.StorageUnreachable"), 4);
            return ex is FileNotFoundException
                ? Fail(output, Codes.NotFound, Loc.Get("Cli.NotFound"), 1)
                : Fail(output, Codes.Failed, Loc.Format("Cli.ReadFailed", ex.Message), 1);
        }
        catch (Exception ex)
        {
            return Fail(output, Codes.Failed, Loc.Format("Cli.Error", ex.Message), 1);
        }
    }

    private static int Fail(TextWriter output, string code, string message, int exit)
    {
        output.WriteLine(JsonSerializer.Serialize(new { version = Version, error = new { code, message } }, Json));
        return exit;
    }

    private static bool ExistingFileHasHash(string path, string sha256)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
