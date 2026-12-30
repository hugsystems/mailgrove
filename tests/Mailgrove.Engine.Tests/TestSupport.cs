using System.Runtime.CompilerServices;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.Engine.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mtresor-test-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now;
    public TestClock(DateTimeOffset now) => _now = now;
    public void Advance(TimeSpan span) => _now += span;
    public override DateTimeOffset GetUtcNow() => _now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

public sealed record FakeItem(string ItemId, string Folder, DateTimeOffset? Date, string Subject, string Body, bool FailOpen = false);

public class FakeMailSource : IMailSource
{
    private int _position;
    private int _yielded;
    private string? _lastYieldedId;
    private bool _lastOpened;
    private bool _handedOut;

    /// <summary>Items the consumer did not open before asking for the next one.</summary>
    public List<string> UnopenedBeforeNext { get; } = [];

    public FakeMailSource(string accountId, IEnumerable<FakeItem> items)
    {
        AccountId = accountId;
        Items = items.ToList();
    }

    public string AccountId { get; }
    public List<FakeItem> Items { get; }
    public SourceKind Kind => SourceKind.Imap;
    public SourceCursor? ReceivedCursor { get; private set; }
    public SourceFilter? ReceivedFilter { get; private set; }
    /// <summary>Throw an IOException when the (n+1)-th item is requested.</summary>
    public int? ThrowAfterYield { get; set; }
    /// <summary>The exception <see cref="ThrowAfterYield"/> throws (default: IOException "connection lost").</summary>
    public Func<Exception>? ThrowWith { get; set; }
    /// <summary>What opening the content of a <see cref="FakeItem.FailOpen"/> item throws (default: IOException "cannot open item").</summary>
    public Func<Exception>? OpenFailsWith { get; set; }
    public Action<int>? OnYield { get; set; }
    /// <summary>Item ids whose content was opened (in call order).</summary>
    public List<string> OpenedIds { get; } = [];
    public int EnumerateCalls { get; private set; }
    /// <summary>Like the real sources: an item counts in the cursor only when the next one is asked for (default: as soon as it is handed out).</summary>
    public bool CountsWhenNextIsAsked { get; set; }
    public SourceCursor CurrentCursor => new(AccountId, (CountsWhenNextIsAsked && _handedOut ? _position - 1 : _position).ToString());

    public virtual async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ReceivedCursor = cursor;
        ReceivedFilter = filter;
        EnumerateCalls++;
        _position = cursor is null ? 0 : int.Parse(cursor.State);
        _handedOut = false;
        await Task.CompletedTask;
        while (_position < Items.Count)
        {
            if (ThrowAfterYield is { } n && _yielded >= n)
                throw ThrowWith?.Invoke() ?? new IOException("connection lost");
            // IMAP cursor semantics: content must be opened before the next MoveNextAsync.
            if (_lastYieldedId is not null && !_lastOpened) UnopenedBeforeNext.Add(_lastYieldedId);
            var item = Items[_position];
            if (filter.OlderThan is { } limit && (item.Date is null || item.Date >= limit))
            {
                _position++;
                continue;
            }
            _position++;
            _handedOut = true;
            _yielded++;
            _lastYieldedId = item.ItemId;
            _lastOpened = false;
            OnYield?.Invoke(_yielded);
            var envelope = new MessageEnvelope
            {
                AccountId = AccountId,
                FolderPath = item.Folder,
                Source = SourceKind.Imap,
                SourceItemId = item.ItemId,
                Format = MessageFormat.Eml,
                Date = item.Date,
                Subject = item.Subject,
                From = "sender@example.test",
            };
            var bytes = Encoding.UTF8.GetBytes($"Subject: {item.Subject}\r\nFrom: sender@example.test\r\n\r\n{item.Body}");
            yield return new SourceMessage(envelope, _ =>
            {
                OpenedIds.Add(item.ItemId);
                if (_lastYieldedId == item.ItemId) _lastOpened = true;
                return item.FailOpen
                    ? throw (OpenFailsWith?.Invoke() ?? new IOException("cannot open item"))
                    : Task.FromResult<Stream>(new MemoryStream(bytes));
            });
            _handedOut = false;
        }
    }
}

/// <summary>Deletable source that is also IDisposable (like OutlookComMailSource).</summary>
public sealed class DisposableDeletableSource : FakeDeletableSource, IDisposable
{
    public DisposableDeletableSource(string accountId, IEnumerable<FakeItem> items) : base(accountId, items) { }
    public int DisposeCalls { get; private set; }
    public void Dispose() => DisposeCalls++;
}

public sealed class AsyncDisposableSource : FakeMailSource, IAsyncDisposable
{
    public AsyncDisposableSource(string accountId, IEnumerable<FakeItem> items) : base(accountId, items) { }
    public int DisposeCalls { get; private set; }
    public ValueTask DisposeAsync() { DisposeCalls++; return ValueTask.CompletedTask; }
}

/// <summary>
/// Like ImapMailSource: remembers which ids it enumerated and refuses to delete anything else, so the engine
/// must use the same instance for enumerating and deleting.
/// </summary>
public sealed class ImapLikeSource : FakeMailSource, IDeletableSource
{
    private readonly HashSet<(string Folder, string Id)> _known = [];
    public ImapLikeSource(string accountId, IEnumerable<FakeItem> items) : base(accountId, items) { }
    public List<string> Deleted { get; } = [];

    public override async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var m in base.EnumerateAsync(cursor, filter, ct).WithCancellation(ct))
        {
            _known.Add((m.Envelope.FolderPath, m.Envelope.SourceItemId));
            yield return m;
        }
    }

    public List<(string Folder, string Id)> DeletedWithFolder { get; } = [];

    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        // Like IMAP: folder + id identify a message; a wrong folder must not delete anything.
        var unknown = items.FirstOrDefault(i => !_known.Contains((i.FolderPath, i.SourceItemId)));
        if (unknown is not null) throw new InvalidOperationException($"Unbekannte Id {unknown.SourceItemId} in {unknown.FolderPath}");
        Deleted.AddRange(items.Select(i => i.SourceItemId));
        DeletedWithFolder.AddRange(items.Select(i => (i.FolderPath, i.SourceItemId)));
        return Task.CompletedTask;
    }
}

public class FakeDeletableSource : FakeMailSource, IDeletableSource
{
    public FakeDeletableSource(string accountId, IEnumerable<FakeItem> items) : base(accountId, items) { }

    public List<string> Deleted { get; } = [];
    public int DeleteCalls { get; private set; }
    public bool? LastPermanent { get; private set; }
    public bool FailDelete { get; set; }

    public List<MessageEnvelope> DeletedEnvelopes { get; } = [];

    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        DeleteCalls++;
        LastPermanent = permanent;
        if (FailDelete) throw new IOException("delete failed");
        Deleted.AddRange(items.Select(i => i.SourceItemId));
        DeletedEnvelopes.AddRange(items);
        return Task.CompletedTask;
    }
}

public sealed class Fixture : IDisposable
{
    public TempDir Dir { get; } = new();
    public InMemoryArchiveStore Store { get; } = new();
    public InMemorySearchIndex Index { get; } = new();
    public PlainTextMessageParser Parser { get; } = new();
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    public Dictionary<string, FakeMailSource> Sources { get; } = new();

    public ArchiveRunner Runner(RunnerOptions? options = null) =>
        new(Store, Index, Parser, new DelegateMailSourceFactory(a => Sources[a.Id]), Dir.Path, options, Clock);

    public ArchiveRunner RunnerFor(IMailSourceFactory factory, RunnerOptions? options = null) =>
        new(Store, Index, Parser, factory, Dir.Path, options, Clock);

    public FakeMailSource Add(string accountId, params FakeItem[] items)
    {
        var s = new FakeMailSource(accountId, items);
        Sources[accountId] = s;
        return s;
    }

    public FakeDeletableSource AddDeletable(string accountId, params FakeItem[] items)
    {
        var s = new FakeDeletableSource(accountId, items);
        Sources[accountId] = s;
        return s;
    }

    public string CursorFile(string key) => Dir.Combine("cursors", key + ".json");

    public static FakeItem Item(string id, string folder = "Inbox", DateTimeOffset? date = null, string? subject = null, string? body = null) =>
        new(id, folder, date, subject ?? "Subject " + id, body ?? "Body " + id);

    public static AccountSettings Account(string id, RetentionSettings? retention = null, bool enabled = true) => new()
    {
        Id = id,
        DisplayName = id,
        Kind = SourceKind.Imap,
        Enabled = enabled,
        Retention = retention ?? new RetentionSettings(),
    };

    public static RetentionSettings DeleteAfter(int days, bool permanent = false) => new()
    {
        DeleteFromSourceAfterArchive = true,
        DeleteOlderThanDays = days,
        PermanentDelete = permanent,
    };

    public void Dispose() => Dir.Dispose();
}
