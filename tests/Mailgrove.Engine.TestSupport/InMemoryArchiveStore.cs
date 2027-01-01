using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Mailgrove.Contracts;

namespace Mailgrove.Engine.InMemory;

/// <summary>
/// In-memory <see cref="IArchiveStore"/> for tests and as placeholder until the real store is wired.
/// Put() stages, FlushAsync() makes staged messages durable. Failure injection via the public flags.
/// </summary>
public sealed class InMemoryArchiveStore : IArchiveStore, IConfirmsEvents
{
    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _blobs = new();
    private readonly HashSet<string> _durable = new();
    private readonly List<JournalEvent> _staged = new();
    private readonly List<JournalEvent> _journal = new();

    /// <summary>false simulates an unreachable share: FlushAsync throws, IsDurableAsync is false.</summary>
    public bool ShareAvailable { get; set; } = true;
    /// <summary>IsDurableAsync always false (flush "succeeded" but read-back verification did not).</summary>
    public bool NeverDurable { get; set; }
    public int FlushCount { get; private set; }
    public int BlobCount { get { lock (_gate) return _blobs.Count; } }
    public Action? BeforeFlush { get; set; }
    public Action? AfterFlush { get; set; }

    public IReadOnlyList<JournalEvent> Journal { get { lock (_gate) return _journal.ToList(); } }

    public void RemoveBlob(string sha256) { lock (_gate) _blobs.Remove(sha256); }

    // What really is on the "share" (the truth), as opposed to _durable (the local cache IsDurableAsync answers from).
    private readonly HashSet<string> _onShare = new();
    private int _verifyCalls;

    /// <summary>Archive id of the "share" (format.json).</summary>
    public string ArchiveId { get; private set; } = "memory-archive-1";
    /// <summary>Number of VerifyDurableOnShareAsync calls.</summary>
    public int VerifyCalls { get { lock (_gate) return _verifyCalls; } }
    /// <summary>Called at the start of every VerifyDurableOnShareAsync (argument: 1-based call number).</summary>
    public Action<int>? OnVerifyDurable { get; set; }
    /// <summary>true: the cache still says durable, but the share does not answer (VerifyDurableOnShareAsync confirms nothing, nothing dropped).</summary>
    public bool ShareUnreachableForVerify { get; set; }

    /// <summary>The share answers, but it does not confirm these messages and does not report them as lost either (their pack cannot be read just now).</summary>
    public HashSet<string> NeverConfirms { get; } = new(StringComparer.Ordinal);

    /// <summary>The pack of this message vanished from the share (rollback). The cache still believes in it until verified.</summary>
    public void LoseOnShare(string sha256) { lock (_gate) _onShare.Remove(sha256); }

    /// <summary>The share was replaced by an empty folder / a new archive: everything is gone, new archive id.</summary>
    public void ReplaceShare()
    {
        lock (_gate)
        {
            _onShare.Clear();
            _durable.Clear();   // a new process notices the other archive when it starts (cache reset)
            ArchiveId = "memory-archive-" + Guid.NewGuid().ToString("N")[..6];
        }
    }

    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct)
    {
        int call;
        lock (_gate) call = ++_verifyCalls;
        OnVerifyDurable?.Invoke(call);
        lock (_gate)
        {
            var confirmed = new HashSet<string>(StringComparer.Ordinal);
            if (!ShareAvailable || ShareUnreachableForVerify || NeverDurable) return Task.FromResult<IReadOnlySet<string>>(confirmed);
            foreach (var sha in sha256)
            {
                if (NeverConfirms.Contains(sha)) continue;
                if (_durable.Contains(sha) && _onShare.Contains(sha)) confirmed.Add(sha);
                else _durable.Remove(sha);   // gone on the share: forget it like the real store does
            }
            return Task.FromResult<IReadOnlySet<string>>(confirmed);
        }
    }

    public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>?>(!ShareAvailable ? null
                : sha256.Where(s => !_durable.Contains(s) && _staged.All(e => e.Sha256 != s)).ToHashSet(StringComparer.Ordinal));
    }

    public Task<string?> GetArchiveIdAsync(CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<string?>(ShareAvailable ? ArchiveId : null);
    }

    public async Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await rawContent.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        lock (_gate)
        {
            // Like the real store: a hash that is neither durable nor staged (dropped after a share reset) is stored again.
            var duplicate = _blobs.ContainsKey(sha) && (_durable.Contains(sha) || _staged.Any(s => s.Sha256 == sha));
            if (!duplicate) _blobs[sha] = bytes;
            _staged.Add(new JournalEvent
            {
                Type = duplicate ? JournalEventType.Located : JournalEventType.Added,
                Timestamp = DateTimeOffset.UtcNow,
                Sha256 = sha,
                Envelope = envelope,
                PackId = duplicate ? null : "memory-pack-0001",
            });
            return new StorePutResult(sha, bytes.Length, duplicate, duplicate && _durable.Contains(sha) ? "memory-pack-0001" : "");
        }
    }

    /// <summary>false: a required location never takes what is noted (it is away).</summary>
    public bool ConfirmsNotes { get; set; } = true;

    public Task LocateAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => LocateAsync(sha256, envelope, null, ct);

    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct)
    {
        lock (_gate) _staged.Add(new JournalEvent { Type = JournalEventType.Located, Timestamp = DateTimeOffset.UtcNow, Sha256 = sha256, Envelope = envelope, Marks = marks });
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadRequiredJournalsAsync(CancellationToken ct) =>
        ShareAvailable ? Task.FromResult<IReadOnlyList<IAsyncEnumerable<JournalEvent>>>([ReadJournalAsync(ct)]) : throw new IOException("Storage location not reachable (test store).");

    public Task<bool> AreEventsConfirmedAsync(CancellationToken ct) { lock (_gate) return Task.FromResult(ShareAvailable && ConfirmsNotes && _staged.Count == 0); }

    public Task FlushAsync(CancellationToken ct)
    {
        BeforeFlush?.Invoke();
        lock (_gate)
        {
            if (!ShareAvailable) throw new IOException("Storage location not reachable (test store).");
            foreach (var e in _staged.Where(e => e.Type == JournalEventType.Added || e.Marks is null)) { _durable.Add(e.Sha256); _onShare.Add(e.Sha256); }
            _journal.AddRange(_staged);
            _staged.Clear();
            FlushCount++;
        }
        AfterFlush?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(ShareAvailable && !NeverDurable && _durable.Contains(sha256));
    }

    public Task<Stream> OpenAsync(string sha256, CancellationToken ct)
    {
        lock (_gate)
        {
            // Like the real store: what vanished from the share cannot be opened, only what is there or still staged.
            if (!_blobs.TryGetValue(sha256, out var bytes) || !(_onShare.Contains(sha256) || _staged.Any(s => s.Sha256 == sha256))) throw new FileNotFoundException($"Not in the archive: {sha256}");
            return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }
    }

    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct)
    {
        lock (_gate)
            _journal.Add(new JournalEvent
            {
                Type = JournalEventType.Tombstoned,
                Timestamp = DateTimeOffset.UtcNow,
                Sha256 = sha256,
                Reason = reason,
            });
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var e in Journal) yield return e;
    }

    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(new VerifyReport(_journal.Count > 0 ? 1 : 0, _durable.Count, []));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
