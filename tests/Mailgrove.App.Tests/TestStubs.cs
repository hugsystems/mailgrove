using System.Collections.ObjectModel;
using Mailgrove.Contracts;
using Microsoft.Win32;

// Stand-in for the WinUI collection of the app (ISupportIncrementalLoading is not available in a plain net8.0 test project).
namespace Mailgrove.App.Helpers
{
    public sealed class IncrementalCollection<T> : ObservableCollection<T>
    {
        private readonly Func<int, CancellationToken, Task<IReadOnlyList<T>>> _loadPage;
        private readonly CancellationToken _ct;

        public IncrementalCollection(long totalCount, Func<int, CancellationToken, Task<IReadOnlyList<T>>> loadPage, CancellationToken ct)
        {
            TotalCount = totalCount; _loadPage = loadPage; _ct = ct;
        }

        public long TotalCount { get; }
        public bool HasMoreItems => !_ct.IsCancellationRequested && Count < TotalCount;
        public void AddRange(IEnumerable<T> items) { foreach (var i in items) Add(i); }
    }
}

namespace Mailgrove.App.Tests
{
    /// <summary>A uniquely named key below HKCU\Software that is removed (and checked) on dispose.</summary>
    internal sealed class TestRegistryRoot : IDisposable
    {
        public string Path { get; } = @"Software\MailgroveTest_" + Guid.NewGuid().ToString("N");
        public RegistryKey Root { get; }

        public TestRegistryRoot() { Root = Registry.CurrentUser.CreateSubKey(Path)!; }

        public void Dispose()
        {
            Root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Path, false);
            using var k = Registry.CurrentUser.OpenSubKey(Path);
            if (k != null) throw new InvalidOperationException("Test key not removed: " + Path);
        }
    }

    /// <summary>Search index that returns a fixed list of messages for every query (the text is ignored), records the queries.</summary>
    internal sealed class StubIndex(IReadOnlyList<ArchivedMessage> messages, IReadOnlyList<FolderNode>? tree = null) : ISearchIndex
    {
        public List<SearchQuery> Queries { get; } = [];
        public Func<SearchQuery, Exception?>? Fail { get; set; }
        public TimeSpan Latency { get; set; } = TimeSpan.Zero;

        public async Task<SearchResult> SearchAsync(SearchQuery q, CancellationToken ct)
        {
            Queries.Add(q);
            if (Latency > TimeSpan.Zero) await Task.Delay(Latency, ct);
            if (Fail?.Invoke(q) is { } ex) throw ex;
            var page = messages.Where(m => q.AccountId is null || m.Envelope.AccountId == q.AccountId)
                .Skip(q.Skip).Take(q.Take).Select(m => new SearchHit(m, "…Treffer " + MailgroveSnippet.Mark("Rechnung") + "…", 0)).ToList();
            return new SearchResult(page, messages.Count(m => q.AccountId is null || m.Envelope.AccountId == q.AccountId), TimeSpan.FromMilliseconds(1));
        }

        public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct) => Task.CompletedTask;
        public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => Task.CompletedTask;
        public Task RemoveAsync(string sha256, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ContainsAsync(string sha256, CancellationToken ct) => Task.FromResult(true);
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct) => Task.FromResult(tree ?? []);
        public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct) => Task.FromResult(messages.FirstOrDefault(m => m.Sha256 == sha256));
        public void Dispose() { }
    }

    internal static class MailgroveSnippet
    {
        public static string Mark(string s) => SnippetMarkers.Start + s + SnippetMarkers.End;
    }

    internal sealed class RecordingLauncher : IOutlookLauncher
    {
        public List<string> Opened { get; } = [];
        public Exception? Fail { get; set; }
        public bool IsClassicOutlookAvailable => false;
        public Task OpenAsync(string sha256, CancellationToken ct)
        {
            if (Fail is not null) throw Fail;
            Opened.Add(sha256);
            return Task.CompletedTask;
        }
    }

    internal static class TestMessages
    {
        public static ArchivedMessage Make(string sha, string account = "lima-info", string subject = "Rechnung", string from = "Max <max@x.example>",
            string? messageId = null, DateTimeOffset? date = null) =>
            new(sha, 100, new MessageEnvelope
            {
                AccountId = account, FolderPath = "Posteingang", Source = SourceKind.Imap, SourceItemId = sha, Format = MessageFormat.Eml,
                Date = date ?? new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero), Subject = subject, From = from, To = ["ich@x.example"],
                MessageIdHeader = messageId, Size = 100,
            }, "pack-1");
    }
}
