using System.IO.Compression;
using System.Runtime.CompilerServices;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// Invented mailboxes, and the data folder that version 1.3.0 (commit b9c4be6) made of them: TestData/legacy-1.3.0.zip. This file compiles with both versions. To make the
/// folder again: copy it and BenchMail.cs into the engine tests of b9c4be6 and run <see cref="LegacyData.Make"/> there with MAILGROVE_LEGACY_OUT set to the zip file.
/// </summary>
internal static class LegacyMails
{
    /// <param name="Fails">Reading the content fails.</param>
    public sealed record Item(string Id, string Folder, BenchMail Mail, int Export, bool Fails = false);

    /// <summary>Another email with the same Message-ID, second and about the same size: 1.3.0 took it for a duplicate.</summary>
    public static BenchMail Other(string key, string text) => new BenchMail(key) { Text = text };

    /// <summary>An IMAP mailbox: the bytes of an email never change, the id is "uidvalidity:uid".</summary>
    public static List<Item> Imap() =>
    [
        new("7:1", "INBOX", new("a"), 1),
        new("7:2", "INBOX", new("b"), 1),
        new("8:1", "Sent", Other("a", "Sent a"), 2),                     // skipped by 1.3.0
        new("9:1", "Lists", new BenchMail("a") { ListId = "<l.example.com>" }, 3),   // skipped by 1.3.0
        new("9:2", "Lists", new("b"), 1),                                // the same bytes in a second folder: in the journal
        new("9:3", "Lists", new("c"), 1),
        new("9:4", "Lists", new("a"), 5),                                // the same content with another route: a duplicate, but without a journal line
        new("6:1", "Trash", Other("c", "Trash c"), 4),                   // skipped by 1.3.0 without any trace on this PC
        new("6:2", "Trash", new("c"), 1),
    ];

    /// <summary>An Outlook store: every export has other bytes.</summary>
    public static List<Item> Outlook() =>
    [
        new("E1", "Inbox", new("x"), 1),
        new("E2", "Inbox", new("y"), 2),
        new("E3", "Old", Other("x", "Other x"), 3),                      // skipped by 1.3.0
        new("E4", "Old", new("y"), 4),                                   // the same content
        new("E5", "Old", Other("y", "Other y"), 5),                      // skipped by 1.3.0
    ];

    /// <summary>A PST file that was imported completely.</summary>
    public static List<Item> Pst() =>
    [
        new("P1", "Inbox", new("p"), 1),
        new("P2", "Inbox", new("q"), 2),
        new("P3", "Old", Other("p", "Other p"), 3),                      // skipped by 1.3.0
        new("P4", "Old", new("r") { MessageId = null }, 4),
    ];

    public const string PstKey = "pst-x.pst-0a1b2c3d-outlook";
}

/// <summary>A mailbox that hands out its items in order, like the real sources: the cursor is the number of items done.</summary>
internal sealed class LegacySource(string accountId, SourceKind kind, List<LegacyMails.Item> items) : IMailSource, IDeletableSource, IChangingSource, ISourceCoverage
{
    private int _position;
    public SourceKind Kind => kind;
    public SourceCursor CurrentCursor => new(accountId, _position.ToString());
    public List<string> Opened { get; } = [];
    /// <summary>How often the mailbox was listed.</summary>
    public int Listings { get; private set; }
    public List<MessageEnvelope> Deleted { get; } = [];
    /// <summary>Called with the id before the content is opened; may throw.</summary>
    public Action<string>? OnOpen { get; set; }
    /// <summary>Called with the id before an item is handed out; may throw.</summary>
    public Action<string>? OnNext { get; set; }
    /// <summary>This folder cannot be opened, and that ends the listing (like IMAP).</summary>
    public string? BrokenFolder { get; set; }
    /// <summary>This folder cannot be opened and is left out (like Outlook).</summary>
    public string? ClosedFolder { get; set; }
    public bool SawEverything => ClosedFolder is null;
    /// <summary>Raises the number of every export, like Outlook: never the same bytes twice.</summary>
    public int ExportStep { get; set; }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        Listings++;
        _position = cursor is null ? 0 : int.Parse(cursor.State);
        while (_position < items.Count)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[_position];
            OnNext?.Invoke(item.Id);
            var trash = item.Folder == "Trash";
            if (trash && !filter.IncludeTrash || filter.ExcludedFolders.Contains(item.Folder)) { _position++; continue; }
            if (item.Folder == BrokenFolder) throw new IOException("NO cannot open the folder");
            if (item.Folder == ClosedFolder) { _position++; continue; }
            yield return MessageOf(item);
            _position++;
        }
    }

    private SourceMessage MessageOf(LegacyMails.Item item)
    {
        var envelope = new MessageEnvelope
        {
            AccountId = accountId, FolderPath = item.Folder, SourceFolderId = item.Folder, Source = kind, SourceItemId = item.Id, Format = MessageFormat.Eml, Date = item.Mail.Date,
            Subject = item.Mail.Subject, From = item.Mail.From, To = [item.Mail.To], MessageIdHeader = item.Mail.MessageId is { } id ? "<" + id + ">" : null,
        };
        return new SourceMessage(envelope, _ =>
        {
            Opened.Add(item.Id);
            OnOpen?.Invoke(item.Id);
            return item.Fails ? throw new IOException("cannot be read") : Task.FromResult<Stream>(new MemoryStream(item.Mail.Bytes(item.Export + ExportStep)));
        }, FromTrash: item.Folder == "Trash");
    }

    public Task EnsureDeletableAsync(CancellationToken ct) => Task.CompletedTask;
    public IReadOnlySet<string> LeftAlone => new HashSet<string>();
    public Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct) =>
        Task.FromResult(items.FirstOrDefault(i => i.Id == item.SourceItemId && i.Folder == item.FolderPath) is { } found ? MessageOf(found) : null);
    public Task<bool?> ExistsAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(items.Any(i => i.Id == id));

    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> toDelete, bool permanent, CancellationToken ct)
    {
        Deleted.AddRange(toDelete);
        items.RemoveAll(i => toDelete.Any(d => d.SourceItemId == i.Id && d.FolderPath == i.Folder));
        return Task.CompletedTask;
    }
}

public sealed class LegacyData
{
    [Fact]
    public async Task Make()
    {
        if (Environment.GetEnvironmentVariable("MAILGROVE_LEGACY_OUT") is not { Length: > 0 } zip) return;
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Combine("one"));
        async Task RunAsync(AccountSettings account, List<LegacyMails.Item> items, AccountRunOptions options)
        {
            await using var store = new ReplicatedArchiveStore([new StoreTarget("one", "one", dir.Combine("one"), true)], dir.Combine("local"), 1 << 20, "PC");
            using var index = new SqliteSearchIndex(dir.Combine("local", "index.db"));
            var clock = new TestClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
            var runner = new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a => new LegacySource(a.Id, a.Kind, items)), dir.Combine("local"), null, clock);
            Assert.Empty((await runner.RunAccountAsync(account, options, null, default)).Errors);
        }
        await RunAsync(Fixture.Account("imap") with { Kind = SourceKind.Imap }, LegacyMails.Imap(), new AccountRunOptions { AllowDelete = false });
        await RunAsync(Fixture.Account("ol") with { Kind = SourceKind.OutlookStore }, LegacyMails.Outlook(), new AccountRunOptions { AllowDelete = false });
        await RunAsync(Fixture.Account("pst-x") with { Kind = SourceKind.OutlookStore }, LegacyMails.Pst(),
            new AccountRunOptions { CursorKey = LegacyMails.PstKey, IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(zip);
        ZipFile.CreateFromDirectory(dir.Path, zip);
    }
}
