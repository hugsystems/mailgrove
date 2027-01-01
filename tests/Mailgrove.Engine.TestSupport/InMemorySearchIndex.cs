using System.Diagnostics;
using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Engine.InMemory;

/// <summary>Trivial in-memory <see cref="ISearchIndex"/> (substring AND search) for tests and as placeholder.</summary>
public sealed class InMemorySearchIndex : ISearchIndex, IMarksIndex, IDuplicateLookup
{
    private sealed class Entry(ArchivedMessage message, string text)
    {
        public ArchivedMessage Message { get; } = message;
        public string Text { get; } = text;
        public Dictionary<string, MessageEnvelope> Locations { get; } = new();
        public Dictionary<string, MailMarks> Marks { get; } = new();
        public HashSet<(string AccountId, string Address)> Deliveries { get; } = [];
        public void Deliver(MessageEnvelope e) { foreach (var a in e.DeliveredTo ?? []) Deliveries.Add((e.AccountId, a)); }
    }

    private readonly object _gate = new();

    /// <summary>true: finds messages with the same Message-ID, or the same second and subject, like the real index. false: it cannot say anything about that.</summary>
    public bool FindsSimilar { get; init; }

    private static string Bare(string? id) => (id ?? "").Trim().Trim('<', '>').Trim();

    public Task<IReadOnlyList<string>> FindSimilarAsync(string? messageId, DateTimeOffset? date, string subject, long size, CancellationToken ct)
    {
        if (!FindsSimilar) return Task.FromResult<IReadOnlyList<string>>([]);
        lock (_gate)
            return Task.FromResult<IReadOnlyList<string>>(_entries.Values.Select(e => e.Message).Where(m => Bare(m.Envelope.MessageIdHeader) == Bare(messageId)
                && (Bare(messageId).Length > 0 || m.Envelope.Date?.ToUnixTimeSeconds() == date?.ToUnixTimeSeconds() && m.Envelope.Subject == subject)).Select(m => m.Sha256).ToList());
    }

    public Task<string?> GetItemIdAsync(string sha256, string accountId, string folderPath, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(FindsSimilar && _entries.TryGetValue(sha256, out var e) && e.Locations.TryGetValue(accountId + "|" + folderPath, out var at) ? at.SourceItemId : null);
    }

    public Task<bool> IsLocatedInAsync(string sha256, string accountId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(!FindsSimilar || _entries.TryGetValue(sha256, out var e) && e.Locations.Values.Any(l => l.AccountId == accountId));
    }
    private readonly Dictionary<string, Entry> _entries = new();

    public int Count { get { lock (_gate) return _entries.Count; } }
    public IReadOnlyCollection<string> AllHashes { get { lock (_gate) return _entries.Keys.ToList(); } }

    public IReadOnlyList<MessageEnvelope> LocationsOf(string sha256)
    {
        lock (_gate) return _entries.TryGetValue(sha256, out var e) ? e.Locations.Values.ToList() : [];
    }

    private static string Key(MessageEnvelope e) => e.AccountId + "|" + e.FolderPath;

    public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct)
    {
        lock (_gate)
            foreach (var d in docs)
            {
                var entry = new Entry(d.Message, d.BodyText + " " + d.AttachmentNamesAndText);
                entry.Locations[Key(d.Message.Envelope)] = d.Message.Envelope;
                entry.Deliver(d.Message.Envelope);
                if (_entries.TryGetValue(d.Message.Sha256, out var old))
                {
                    foreach (var (k, v) in old.Locations) entry.Locations.TryAdd(k, v);
                    foreach (var (k, v) in old.Marks) entry.Marks.TryAdd(k, v);
                    entry.Deliveries.UnionWith(old.Deliveries);
                }
                _entries[d.Message.Sha256] = entry;
            }
        return Task.CompletedTask;
    }

    public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct)
    {
        lock (_gate)
        {
            // Contract: no-op when the hash is not indexed.
            if (!_entries.TryGetValue(sha256, out var entry)) return Task.CompletedTask;
            entry.Locations[Key(envelope)] = envelope;
            entry.Deliver(envelope);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> GetDeliveredToAsync(string sha256, string accountId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<string>>(_entries.TryGetValue(sha256, out var e) ? e.Deliveries.Where(d => d.AccountId == accountId).Select(d => d.Address).ToList() : []);
    }

    public Task SetMarksAsync(string sha256, string accountId, string folderPath, MailMarks marks, CancellationToken ct)
    {
        lock (_gate) if (_entries.TryGetValue(sha256, out var entry)) entry.Marks[accountId + "|" + folderPath] = marks;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PlacedMarks>> GetMarksAsync(string sha256, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<PlacedMarks>>(!_entries.TryGetValue(sha256, out var entry) ? []
                : entry.Locations.Select(l => new PlacedMarks(l.Value.AccountId, l.Value.FolderPath, entry.Marks.GetValueOrDefault(l.Key))).ToList());
    }

    public Task RemoveAsync(string sha256, CancellationToken ct)
    {
        lock (_gate) _entries.Remove(sha256);
        return Task.CompletedTask;
    }

    public Task<bool> ContainsAsync(string sha256, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_entries.ContainsKey(sha256));
    }

    public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var terms = query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<SearchHit> hits;
        lock (_gate)
        {
            hits = _entries.Values
                .Where(e => query.AccountId is null || e.Locations.Values.Any(l => l.AccountId == query.AccountId))
                .Where(e =>
                {
                    var hay = new StringBuilder().Append(e.Message.Envelope.Subject).Append(' ')
                        .Append(e.Message.Envelope.From).Append(' ').Append(e.Text).ToString();
                    return terms.All(t => hay.Contains(t, StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(e => e.Message.Envelope.Date)
                .Select(e => new SearchHit(e.Message, "", 0))
                .ToList();
        }
        var page = hits.Skip(query.Skip).Take(query.Take).ToList();
        return Task.FromResult(new SearchResult(page, hits.Count, sw.Elapsed));
    }

    public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            var nodes = _entries.Values.SelectMany(e => e.Locations.Values)
                .GroupBy(l => (l.AccountId, l.FolderPath))
                .Select(g => new FolderNode(g.Key.AccountId, g.Key.AccountId, g.Key.FolderPath, g.Count(), []))
                .ToList();
            return Task.FromResult<IReadOnlyList<FolderNode>>(nodes);
        }
    }

    public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_entries.TryGetValue(sha256, out var e) ? e.Message : null);
    }

    public Task ClearAsync(CancellationToken ct)
    {
        lock (_gate) _entries.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
