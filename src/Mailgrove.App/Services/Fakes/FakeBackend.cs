using System.Diagnostics;
using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.App.Services.Fakes;

/// <summary>In-memory search over FakeData. Mimics query syntax (phrase, from:, to:, subject:, has:attachment).</summary>
public sealed class FakeSearchIndex : ISearchIndex, IAccountGrouping
{
    private readonly FakeDataSet _data;

    /// <param name="data">The demo data set; the one that fits the UI language when omitted (tests pass a fixed set).</param>
    public FakeSearchIndex(FakeDataSet? data = null) { _data = data ?? FakeData.Current; }

    private IReadOnlyList<AccountGroupMapping> _groups = [];

    public Task SetAccountGroupsAsync(IReadOnlyList<AccountGroupMapping> mappings, CancellationToken ct) { _groups = mappings; return Task.CompletedTask; }

    /// <summary>Accounts of one group appear as one account; folders with the same name are united (like the real index does).</summary>
    public Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(CancellationToken ct) => GetGroupedFolderTreeAsync(false, ct);

    public Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(bool collapseDuplicates, CancellationToken ct)
    {
        var plain = _data.BuildFolderTree();
        var result = new List<FolderNode>();
        var done = new HashSet<string>();
        foreach (var root in plain)
        {
            var maps = _groups.Where(g => g.AccountId == root.AccountId).ToList();
            if (maps.Count == 0) { result.Add(root); continue; }
            // an account can be in several groups (an import with two addresses): one node per group
            foreach (var map in maps)
            {
                var members = _groups.Where(g => g.GroupId == map.GroupId).Select(g => g.AccountId).Distinct().ToList();
                // an address node (group id differs from the account id) shows even with one source: it carries the address as its name
                if (members.Count < 2 && map.GroupId == map.AccountId) { result.Add(root); continue; }
                if (!done.Add(map.GroupId)) continue;
                var nodes = plain.Where(n => members.Contains(n.AccountId)).ToList();
                result.Add(new FolderNode(map.GroupId, map.GroupName, "", nodes.Sum(n => n.MessageCount),
                    MergeChildren(map.GroupId, map.GroupName, nodes.SelectMany(n => n.Children)), nodes.Select(n => n.AccountId).ToList()));
            }
        }
        return Task.FromResult<IReadOnlyList<FolderNode>>(result);
    }

    private static IReadOnlyList<FolderNode> MergeChildren(string groupId, string groupName, IEnumerable<FolderNode> nodes) =>
        nodes.GroupBy(n => n.FolderPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => new FolderNode(groupId, groupName, g.First().FolderPath, g.Sum(n => n.MessageCount), MergeChildren(groupId, groupName, g.SelectMany(n => n.Children))))
            .ToList();

    public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct) => Task.CompletedTask;
    public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => Task.CompletedTask;
    public Task RemoveAsync(string sha256, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> ContainsAsync(string sha256, CancellationToken ct) => Task.FromResult(_data.Find(sha256) is not null);
    public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct) => Task.FromResult(_data.BuildFolderTree());
    public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct) => Task.FromResult(_data.Find(sha256)?.Message);
    public void Dispose() { }

    public async Task<SearchResult> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(15, ct); // simulated latency
        var (terms, from, to, subject, needsAttachment) = ParseQuery(q.Text);
        var (body, folder, after, before) = ParseExtras(q.Text);
        var hasAtt = q.HasAttachments == true || needsAttachment;

        IEnumerable<FakeMail> r = _data.All;
        if (q.AccountId is not null) r = r.Where(m => m.Message.Envelope.AccountId == q.AccountId);
        if (q.AccountGroupId is { } gid)
        {
            var members = _groups.Where(g => g.GroupId == gid).Select(g => g.AccountId).ToHashSet();
            r = r.Where(m => members.Contains(m.Message.Envelope.AccountId));
        }
        if (!string.IsNullOrEmpty(q.FolderPath))
            r = r.Where(m => m.Message.Envelope.FolderPath == q.FolderPath || m.Message.Envelope.FolderPath.StartsWith(q.FolderPath + "/", StringComparison.Ordinal));
        if (q.From is not null) r = r.Where(m => m.Message.Envelope.Date >= q.From);
        if (q.To is not null) r = r.Where(m => m.Message.Envelope.Date < q.To);
        if (hasAtt) r = r.Where(m => m.Message.Envelope.HasAttachments);
        if (folder is not null) r = r.Where(m => m.Message.Envelope.FolderPath.Contains(folder, StringComparison.OrdinalIgnoreCase));
        if (SearchOperators.InvalidDates(q.Text).Count > 0) r = [];
        if (after is { } a) r = r.Where(m => m.Message.Envelope.Date is { } d && DateOnly.FromDateTime(d.LocalDateTime) >= a);
        if (before is { } b) r = r.Where(m => m.Message.Envelope.Date is { } d && DateOnly.FromDateTime(d.LocalDateTime) <= b);
        if (body.Count > 0) r = r.Where(m => body.All(t => Has(m.Body, t)));
        if (from.Count > 0) r = r.Where(m => from.All(f => Has(m.Message.Envelope.From, f)));
        if (to.Count > 0) r = r.Where(m => to.All(t => m.Message.Envelope.To.Any(x => Has(x, t))));
        if (subject.Count > 0) r = r.Where(m => subject.All(s => Has(m.Message.Envelope.Subject, s)));
        if (terms.Count > 0)
            r = r.Where(m => terms.All(t => Has(m.Message.Envelope.Subject, t) || Has(m.Message.Envelope.From, t) || Has(m.Body, t)));
        if (q.Sort == SearchSort.DateAsc) r = r.Reverse();

        var all = r.ToList(); // FakeData.All is already sorted by date desc
        var page = all.Skip(q.Skip).Take(q.Take)
            .Select(m => new SearchHit(m.Message, Snippet(m, terms), 0)).ToList();
        sw.Stop();
        return new SearchResult(page, all.Count, sw.Elapsed);
    }

    private static bool Has(string haystack, string needle) => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>The U6 operators body:, folder:, after:, before: (the demo index knows no attachment names).</summary>
    private static (List<string> Body, string? Folder, DateOnly? After, DateOnly? Before) ParseExtras(string text)
    {
        var body = new List<string>(); string? folder = null; DateOnly? after = null, before = null;
        foreach (var t in TokenValues(text))
        {
            switch (t.Op)
            {
                case "body": body.Add(t.Value); break;
                case "folder": folder = t.Value; break;
                case "after" when SearchOperators.TryParsePeriod(t.Value, out var d, out _): after = d; break;
                case "before" when SearchOperators.TryParsePeriod(t.Value, out _, out var d): before = d; break;
            }
        }
        return (body, folder, after, before);
    }

    private static IEnumerable<(string Op, string Value)> TokenValues(string text)
    {
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "(?<op>[A-Za-z]+):(?:\"(?<q>[^\"]*)\"?|(?<v>\\S+))"))
            yield return (m.Groups["op"].Value.ToLowerInvariant(), m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["v"].Value);
    }

    private static (List<string> Terms, List<string> From, List<string> To, List<string> Subject, bool Att) ParseQuery(string text)
    {
        List<string> terms = [], from = [], to = [], subject = [];
        var att = false;
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            string? prefix = null;
            var colon = text.IndexOf(':', i);
            var space = text.IndexOf(' ', i);
            if (colon > i && (space < 0 || colon < space)) { prefix = text[i..colon].ToLowerInvariant(); i = colon + 1; }
            string tok;
            if (i < text.Length && text[i] == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0) end = text.Length;
                tok = text[(i + 1)..end]; i = Math.Min(end + 1, text.Length);
            }
            else
            {
                var end = text.IndexOf(' ', i);
                if (end < 0) end = text.Length;
                tok = text[i..end]; i = end;
            }
            if (tok.Length == 0) continue;
            switch (prefix)
            {
                case "from": from.Add(tok); break;
                case "to": case "cc": to.Add(tok); break;
                case "body": case "folder": case "attachment": case "before": case "after": break;   // read by ParseExtras
                case "subject": subject.Add(tok); break;
                case "has": att |= tok.StartsWith("attach", StringComparison.OrdinalIgnoreCase); break;
                default: terms.Add(tok); break;
            }
        }
        return (terms, from, to, subject, att);
    }

    /// <summary>
    /// Snippet like the real index delivers it: window around the first hit, plain text, hits between the snippet markers,
    /// "…" where the window was cut. Line breaks stay in the text (the UI normalizes them).
    /// </summary>
    private static string Snippet(FakeMail m, List<string> terms)
    {
        var body = m.Body;
        var pos = 0;
        foreach (var t in terms)
        {
            var p = body.IndexOf(t, StringComparison.OrdinalIgnoreCase);
            if (p >= 0) { pos = p; break; }
        }
        var start = Math.Max(0, pos - 40);
        var length = Math.Min(220, body.Length - start);
        var marked = Helpers.TextHighlighter.Mark(body.Substring(start, length), terms);
        return (start > 0 ? "…" : "") + marked + (start + length < body.Length ? "…" : "");
    }
}

/// <summary>Returns a small fake .eml that carries the SHA so FakeMessageParser can find the mail again.</summary>
public sealed class FakeArchiveStore : IArchiveStore
{
    private readonly FakeDataSet _data;
    public FakeArchiveStore(FakeDataSet? data = null) { _data = data ?? FakeData.Current; }

    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct) => throw new NotSupportedException();
    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct) => Task.FromResult(true);
    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(sha256));
    public Task<string?> GetArchiveIdAsync(CancellationToken ct) => Task.FromResult<string?>("fake-archive");
    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => Task.CompletedTask;
    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => Task.CompletedTask;
    public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => Task.FromResult(new VerifyReport(12, 5000, []));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task<Stream> OpenAsync(string sha256, CancellationToken ct)
    {
        var m = _data.Find(sha256) ?? throw new FileNotFoundException(sha256);
        var e = m.Message.Envelope;
        var text = $"X-Fake-Sha: {sha256}\r\nFrom: {e.From}\r\nTo: {string.Join(", ", e.To)}\r\nSubject: {e.Subject}\r\nDate: {e.Date:R}\r\n\r\n{m.Body}";
        return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)));
    }
}

public sealed class FakeMessageParser : IMessageParser
{
    private readonly FakeDataSet _data;
    public FakeMessageParser(FakeDataSet? data = null) { _data = data ?? FakeData.Current; }

    private FakeMail Lookup(Stream raw)
    {
        using var reader = new StreamReader(raw, Encoding.UTF8, leaveOpen: true);
        var first = reader.ReadLine() ?? "";
        var sha = first.Replace("X-Fake-Sha:", "").Trim();
        return _data.Find(sha) ?? throw new InvalidDataException("unknown fake mail");
    }

    public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null)
    {
        var m = Lookup(raw);
        return new ParsedMessage { Envelope = knownEnvelope ?? m.Message.Envelope, TextBody = m.Body, HtmlBody = null, Attachments = m.Attachments };
    }

    public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct)
    {
        var m = Lookup(raw);
        var a = m.Attachments[attachmentIndex];
        return destination.WriteAsync(Encoding.UTF8.GetBytes(_data.IsGerman ? $"Testanhang {a.FileName} (Fake-Daten)" : $"Test attachment {a.FileName} (fake data)"), ct).AsTask();   // L10N-DATA: German demo data set
    }

    public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false)
    {
        var m = Lookup(raw);
        var paragraphs = string.Join("", m.Body.Split("\n\n").Select(p => $"<p>{System.Net.WebUtility.HtmlEncode(p).Replace("\n", "<br>")}</p>"));
        // The fake deliberately leaves a remote image in newsletter mails so that the WebView2 blocking path is exercised.
        var img = m.HasRemoteImage ? "<p><img src=\"https://cdn.example.example/banner.png\" width=\"320\" height=\"60\" alt=\"Banner\"></p>" : "";
        var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>html{{background:#fff;color:#1b1b1b}}body{{font-family:'Segoe UI',Arial,sans-serif;font-size:14px;margin:16px;line-height:1.5}}</style></head><body>{img}{paragraphs}</body></html>";
        return new RenderedHtml(html, m.HasRemoteImage && !allowRemoteContent ? 1 : 0);
    }
}

public sealed class FakeOutlookLauncher : IOutlookLauncher
{
    public bool IsClassicOutlookAvailable => false;
    public Task OpenAsync(string sha256, CancellationToken ct) => Task.Delay(200, ct); // real impl: unpack + open in Outlook / default app
}

public sealed class FakeCredentialStore : ICredentialStore
{
    /// <summary>The demo accounts and the demo NAS have their logon (made-up values), so they are "complete" like in a working installation.</summary>
    private readonly Dictionary<string, (string, string)> _store = new()
    {
        ["Mailgrove/lima-info"] = ("info@example.example", "demo"),
        ["Mailgrove/storage/nas"] = ("demo", "demo"),
    };
    public (string User, string Secret)? Read(string target) => _store.TryGetValue(target, out var v) ? v : null;
    public void Write(string target, string user, string secret) => _store[target] = (user, secret);
    public void Delete(string target) => _store.Remove(target);
}
