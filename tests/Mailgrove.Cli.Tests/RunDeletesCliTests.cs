using System.Runtime.CompilerServices;
using System.Text;
using Mailgrove.Agent;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>"run" from the command to the deletion, for emails that must be read again before (Outlook). Everything is real except Outlook.</summary>
[Collection("cli")]
public sealed class RunDeletesCliTests : IDisposable
{
    private readonly CliHarness _h = new();
    public void Dispose() => _h.Dispose();

    /// <summary>An invented Outlook store: an item can be changed after it was archived.</summary>
    private sealed class OutlookLikeSource(string account, Dictionary<string, string> texts, List<string> deleted) : IMailSource, IDeletableSource, IChangingSource
    {
        public SourceKind Kind => SourceKind.OutlookStore;
        public SourceCursor CurrentCursor => new(account, "0");
        public IReadOnlySet<string> LeftAlone => new HashSet<string>();
        public Task EnsureDeletableAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool?> ExistsAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(texts.ContainsKey(id));
        public Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct) => Task.FromResult(texts.ContainsKey(item.SourceItemId) ? MessageOf(item.SourceItemId) : null);

        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var id in texts.Keys.Order(StringComparer.Ordinal).ToList()) yield return MessageOf(id);
        }

        private SourceMessage MessageOf(string id)
        {
            var date = new DateTimeOffset(2024, 3, 1, 9, 0, 0, TimeSpan.Zero);
            var envelope = new MessageEnvelope
            {
                AccountId = account, FolderPath = "Inbox", SourceFolderId = "Inbox", Source = SourceKind.OutlookStore, SourceItemId = id, Format = MessageFormat.Eml,
                Date = date, Subject = "Subject " + id, From = "anna@example.test", To = ["me@example.test"], MessageIdHeader = $"<{id}@example.test>",
            };
            var bytes = Encoding.UTF8.GetBytes($"Message-ID: <{id}@example.test>\r\nDate: {date:R}\r\nSubject: Subject {id}\r\nFrom: Anna <anna@example.test>\r\nTo: me@example.test\r\n\r\n{texts[id]}\r\n");
            return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
        }

        public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
        {
            foreach (var item in items) { deleted.Add(texts[item.SourceItemId]); texts.Remove(item.SourceItemId); }
            return Task.CompletedTask;
        }
    }

    /// <summary>The same email in two accounts, delivered to two addresses, from "run" to "search", also after "index rebuild".</summary>
    [Fact]
    public async Task Search_finds_the_address_of_a_copy_that_was_not_stored()
    {
        CompositionRoot.Current = CompositionRoot.Current with { CreateSources = _ => new DelegateMailSourceFactory(a => new DeliveredSource(a.Id)) };
        _h.Seed(_h.Settings with
        {
            LocalDataDir = _h.Dir, Accounts = [.. new[] { "info", "sales" }.Select(id => new AccountSettings { Id = id, DisplayName = id, Kind = SourceKind.Imap, ImapHost = "h", CredentialTarget = "t" })],
            Storages = [new StorageTarget { Id = "one", DisplayName = "one", Kind = StorageKind.LocalFolder, Path = _h.StorageDir }],
        });
        var run = await _h.RunAsync("run");
        Assert.True(run.Exit == 0, run.All);
        for (var i = 0; i < 2; i++)
        {
            foreach (var (text, count) in new[] { ("Order", 1), ("to:info@example.test", 1), ("to:sales@example.test", 1), ("to:other@example.test", 0) })
                Assert.Equal(count, (await _h.RunAsync("search", text, "--json")).Json().GetProperty("total").GetInt32());
            var again = await _h.RunAsync("index", "rebuild", "--yes");
            Assert.True(again.Exit == 0, again.All);
        }
    }

    private sealed class DeliveredSource(string account) : IMailSource
    {
        public SourceKind Kind => SourceKind.Imap;
        public SourceCursor CurrentCursor => new(account, "0");
        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var date = new DateTimeOffset(2024, 3, 1, 9, 0, 0, TimeSpan.Zero);
            var envelope = new MessageEnvelope
            {
                AccountId = account, FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = "7:1", Format = MessageFormat.Eml, Date = date, Subject = "Order", From = "anna@example.test",
                To = ["list@example.test"], MessageIdHeader = "<o1@example.test>",
            };
            var bytes = Encoding.ASCII.GetBytes($"Delivered-To: {account}@example.test\r\nReceived: from a by b\r\nMessage-ID: <o1@example.test>\r\nDate: {date:R}\r\nSubject: Order\r\nFrom: anna@example.test\r\nTo: list@example.test\r\n\r\nText\r\n");
            yield return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_deletes_archived_Outlook_emails_and_stores_a_changed_one_first(bool pstAccount)
    {
        var texts = Enumerable.Range(0, 30).ToDictionary(i => $"m{i:00}", i => "Text " + i);
        var deleted = new List<string>();
        CompositionRoot.Current = CompositionRoot.Current with
        {
            CreateSources = _ => new DelegateMailSourceFactory(a => pstAccount ? ModeTaggedSource.Create("outlook", new OutlookLikeSource(a.Id, texts, deleted)) : new OutlookLikeSource(a.Id, texts, deleted)),
        };
        var account = new AccountSettings { Id = "ol", DisplayName = "Outlook", Kind = pstAccount ? SourceKind.PstFile : SourceKind.OutlookStore, PstFilePath = @"C:\mail\x.pst", OutlookStoreFilePath = @"C:\mail\x.pst" };
        AppSettings With(bool delete) => _h.Settings with
        {
            LocalDataDir = _h.Dir, Accounts = [account with { Retention = new RetentionSettings { DeleteFromSourceAfterArchive = delete, DeleteOlderThanDays = 30 } }],
            Storages = [new StorageTarget { Id = "one", DisplayName = "one", Kind = StorageKind.LocalFolder, Path = _h.StorageDir }],
        };
        _h.Seed(With(delete: false));
        var first = await _h.RunAsync("run");
        Assert.True(first.Exit == 0, first.All);
        texts["m07"] = "Changed text";

        _h.Seed(With(delete: true));
        var second = await _h.RunAsync("run");

        Assert.True(second.Exit == 0, second.All);
        Assert.Empty(texts);
        Assert.Equal(30, deleted.Count);
        Assert.Contains("Changed text", deleted);
        await using var store = RealBackend.CreateReadOnlyStore(_h.Settings, _h.Credentials);
        var held = new List<string>();
        await foreach (var e in store.ReadJournalAsync(default))
            if (e.Type == JournalEventType.Added) { using var s = new StreamReader(await store.OpenAsync(e.Sha256, default)); held.Add((await s.ReadToEndAsync()).Split("\r\n\r\n")[1].Trim()); }
        Assert.Empty(deleted.Except(held));
    }
}
