using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Store;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <param name="Number">Order of arrival; the cursor is the number of the last item read.</param>
internal sealed record BenchItem(string ItemId, string Folder, BenchMail Mail, int Export, int Number = 0);

/// <summary>A mailbox or PST file with a cursor (number of the last item read) that can delete.</summary>
internal sealed class BenchSource(string accountId, List<BenchItem> items) : IMailSource, IDeletableSource
{
    private int _position;
    public SourceKind Kind => SourceKind.PstFile;
    public List<MessageEnvelope> Deleted { get; } = [];
    public Action<List<BenchItem>>? OnDelete { get; init; }
    /// <summary>The time of receipt that the mailbox reports, after the date in the email.</summary>
    public TimeSpan ReceivedLater { get; init; }
    public SourceCursor CurrentCursor => new(accountId, _position.ToString());

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        _position = cursor is null ? 0 : int.Parse(cursor.State);
        foreach (var item in items.Where(i => i.Number > _position).ToList())
        {
            if (item.Folder == "Trash" && !filter.IncludeTrash) { _position = item.Number; continue; }
            var envelope = new MessageEnvelope
            {
                AccountId = accountId, FolderPath = item.Folder, Source = SourceKind.PstFile, SourceItemId = item.ItemId, Format = MessageFormat.Eml,
                Date = item.Mail.Date + ReceivedLater, Subject = item.Mail.Subject, From = item.Mail.From, To = [item.Mail.To],
                MessageIdHeader = item.Mail.MessageId is { } id ? "<" + id + ">" : null, HasAttachments = item.Mail.Attachments.Length > 0,
            };
            yield return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(item.Mail.Bytes(item.Export))), FromTrash: item.Folder == "Trash");
            _position = item.Number;
        }
    }

    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> toDelete, bool permanent, CancellationToken ct)
    {
        Deleted.AddRange(toDelete);
        OnDelete?.Invoke(items.Where(i => toDelete.Any(d => d.SourceItemId == i.ItemId && d.FolderPath == i.Folder)).ToList());
        items.RemoveAll(i => toDelete.Any(d => d.SourceItemId == i.ItemId && d.FolderPath == i.Folder));
        return Task.CompletedTask;
    }
}

/// <summary>Real pack store, search index and parser on temporary folders; only the sources are invented. Every run opens everything anew, like the agent does.</summary>
internal sealed class DedupBench : IDisposable
{
    public TempDir Dir { get; } = new();
    public string Local => Dir.Combine("local");
    public Dictionary<string, List<BenchItem>> Mailboxes { get; } = new(StringComparer.Ordinal);
    public List<(string Name, bool Required)> Locations { get; } = [("one", true)];
    public Dictionary<string, TimeSpan> ReceivedLater { get; } = [];
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    public BenchSource? LastSource { get; private set; }

    public DedupBench(params (string Name, bool Required)[] locations)
    {
        if (locations.Length > 0) { Locations.Clear(); Locations.AddRange(locations); }
        foreach (var (name, _) in Locations) Directory.CreateDirectory(PathOf(name));
        Directory.CreateDirectory(Local);
    }

    public string PathOf(string location) => Dir.Combine(location);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Dir.Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);   // GoBD mode protects files
        Dir.Dispose();
    }

    public void Put(string account, string itemId, BenchMail mail, int export, string folder = "Inbox")
    {
        if (!Mailboxes.TryGetValue(account, out var box)) Mailboxes[account] = box = [];
        box.Add(new BenchItem(itemId, folder, mail, export, ++_lastNumber));
        _contents[ShaOf(mail, export)] = ContentOf(mail, export);
    }

    private int _lastNumber;
    private readonly Dictionary<string, string> _contents = new(StringComparer.Ordinal);   // hash -> what the email says

    /// <summary>From now on the source hands out other bytes for every item.</summary>
    public void Reexport(string account, int step = 10)
    {
        Mailboxes[account] = Mailboxes[account].Select(i => i with { Export = i.Export + step }).ToList();
        foreach (var i in Mailboxes[account]) _contents[ShaOf(i.Mail, i.Export)] = ContentOf(i.Mail, i.Export);
    }

    public ReplicatedArchiveStore OpenStore()
    {
        var store = new ReplicatedArchiveStore(Locations.Select(l => new StoreTarget(l.Name, l.Name, PathOf(l.Name), l.Required)).ToList(), Local, 1 << 20, "PC");
        for (var i = 0; i < Locations.Count; i++) store.StoreAt(i).LossRecheckDelay = TimeSpan.FromMilliseconds(20);
        return store;
    }

    /// <summary>The same as the agent opens it (<see cref="RealBackend"/>), with the wrapper around it. Every run uses this one.</summary>
    public FlushReportingArchiveStore OpenAgentStore()
    {
        var store = RealBackend.CreateReplicatedStore(EffectiveSettings() with { PackTargetBytes = 1 << 20 }, new Dictionary<string, (string, string)>().AsCredentialStore(), _ => { });
        for (var i = 0; i < Locations.Count; i++) store.Inner.StoreAt(i).LossRecheckDelay = TimeSpan.FromMilliseconds(20);
        return store;
    }

    public async Task FlushAsync() { await using var store = OpenStore(); await store.FlushAsync(CancellationToken.None); }

    public SqliteSearchIndex OpenIndex(string name = "index.db") => new(Path.Combine(Local, name));

    /// <summary>One start of the agent for one mailbox or PST file.</summary>
    public async Task<AccountRunResult> RunAsync(string account, int? deleteAfterDays = null, bool import = false)
    {
        await using var store = OpenAgentStore();
        using var index = OpenIndex();
        LastSource = new BenchSource(account, Mailboxes[account]) { ReceivedLater = ReceivedLater.GetValueOrDefault(account), OnDelete = gone => { if (!_removed.TryGetValue(account, out var l)) _removed[account] = l = []; l.AddRange(gone); } };
        var runner = new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(_ => LastSource), Local, null, Clock);
        var settings = Fixture.Account(account, deleteAfterDays is { } d ? Fixture.DeleteAfter(d) : null);
        var options = import
            ? new AccountRunOptions { CursorKey = account + ".pst-1", IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true }
            : new AccountRunOptions { AllowDelete = deleteAfterDays is not null, RequiredLocations = 1 };
        return await runner.RunAccountAsync(settings, options, null, CancellationToken.None);
    }

    /// <summary>One start of the agent for all accounts (here: one), with what it does before the first account.</summary>
    public async Task<RunReport> RunAllAsync(string account)
    {
        await using var store = OpenAgentStore();
        using var index = OpenIndex();
        return await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(_ => new BenchSource(account, Mailboxes[account])), Local, null, Clock).RunAsync([Fixture.Account(account)]);
    }

    public AppSettings Settings { get; set; } = new();

    private AppSettings EffectiveSettings() => Settings with
    {
        LocalDataDir = Local,
        Storages = Locations.Select(l => new StorageTarget { Id = l.Name, DisplayName = l.Name, Kind = StorageKind.LocalFolder, Path = PathOf(l.Name), Required = l.Required }).ToList(),
    };

    /// <summary>One start of "dedup" or "dedup undo". <paramref name="crashAt"/>: the process ends right after this step.</summary>
    public async Task<DedupResult> DedupAsync(bool apply = true, string? crashAt = null, string? undo = null, string[]? sources = null, string? report = null, int batch = 500,
        IProgress<DedupProgress>? progress = null, CancellationToken ct = default, Action<ReplicatedArchiveStore>? prepare = null)
    {
        await using var store = OpenAgentStore();
        store.Inner.JournalChain = LastChain = new Mailgrove.Engine.Gobd.GobdJournalChain(() => Settings.GobdMode);
        prepare?.Invoke(store.Inner);
        using var index = OpenIndex();
        var d = LastDeduplicator = new ArchiveDeduplicator(EffectiveSettings(), store, index, new MessageParser(), () => new Gate(), Clock)
        {
            Step = name => { if (name == crashAt) throw new Crash(); },
        };
        return undo is not null ? await d.UndoAsync(undo, progress, ct)
            : await d.RunAsync(new DedupRequest { Apply = apply, Sources = sources ?? [], ReportPath = report, BatchSize = batch }, progress, ct);
    }

    public Mailgrove.Engine.Gobd.GobdJournalChain? LastChain { get; private set; }
    public ArchiveDeduplicator? LastDeduplicator { get; private set; }
    public sealed class Crash : Exception;
    private sealed class Gate : IDisposable { public void Dispose() { } }

    /// <summary>What the source maps say: "file folder item hash".</summary>
    public List<string> Maps()
    {
        var list = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(Local, "sourcemap"), "*.db"))
        {
            using var c = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT folder || ' ' || item_id || ' ' || sha FROM map ORDER BY 1";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(Path.GetFileNameWithoutExtension(file) + " " + r.GetString(0));
        }
        return list;
    }

    /// <summary>Path and hash of every file below a folder.</summary>
    public static Dictionary<string, string> Files(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(folder, f), f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Convert.ToHexString(SHA256.HashData(s)); });

    /// <summary>
    /// Nothing is lost: every email that was archived is still shown under its source and folder, with its own content (not only with its Message-ID),
    /// and the copy that is shown can be read from the archive.
    /// </summary>
    public async Task AssertNothingLostAsync(IEnumerable<string> visible, params string[] accounts)
    {
        var shown = visible.Select(v => (Sha: v[..64], Place: v[65..])).ToList();
        await using var store = OpenStore();
        foreach (var sha in shown.Select(s => s.Sha).Distinct())
        {
            await using var s = await store.OpenAsync(sha, CancellationToken.None);
            Assert.Equal(sha, Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant());
        }
        var have = shown.Select(s => _contents[s.Sha] + "@" + s.Place).ToHashSet();
        foreach (var account in accounts.Length > 0 ? accounts : Mailboxes.Keys.ToArray())
            foreach (var item in Mailboxes[account].Concat(_removed.GetValueOrDefault(account, [])))
                Assert.True(have.Contains(ContentOf(item.Mail, item.Export) + "@" + account + "/" + item.Folder), $"lost: {item} of {account}");
    }

    private readonly Dictionary<string, List<BenchItem>> _removed = new(StringComparer.Ordinal);

    /// <summary>Garbage says nothing but its bytes.</summary>
    private static string ContentOf(BenchMail m, int export) => m.Garbage ? ShaOf(m, export) : $"{m with { Attachments = [] }}|{string.Join('|', m.Attachments)}";

    /// <summary>What the account has deleted in the mailbox since the last call.</summary>
    public IReadOnlyList<BenchItem> TakeRemoved(string account)
    {
        var all = _removed.GetValueOrDefault(account, []);
        var from = _taken.GetValueOrDefault(account);
        _taken[account] = all.Count;
        return all.Skip(from).ToList();
    }

    private readonly Dictionary<string, int> _taken = [];

    /// <summary>Places ("account/folder") that version 1.3.0 did not write into the journal.</summary>
    public HashSet<string> PlacesOnlyInTheIndex { get; } = [];

    /// <summary>The archive holds an email with this content.</summary>
    public async Task<bool> HoldsContentAsync(BenchItem item) => (await JournalAsync(Locations[0].Name)).Any(e => e.Type == JournalEventType.Added && _contents[e.Sha256] == ContentOf(item.Mail, item.Export));

    private void CopyState(string from, string to)
    {
        SqliteConnection.ClearAllPools();
        foreach (var (folder, ending) in new[] { ("sourcemap", ".db"), ("cursors", ".json") })
            if (File.Exists(Path.Combine(Local, folder, from + ending))) File.Copy(Path.Combine(Local, folder, from + ending), Path.Combine(Local, folder, to + ending), overwrite: true);
    }

    public void UseImportStateFor(string account) => CopyState(account + ".pst-1", account);
    public void UseAccountStateForImport(string account) => CopyState(account, account + ".pst-1");

    public void ForgetCursor(string key) => File.Delete(Path.Combine(Local, "cursors", key + ".json"));

    public static string ShaOf(BenchMail mail, int export) => Convert.ToHexString(SHA256.HashData(mail.Bytes(export))).ToLowerInvariant();

    /// <summary>"hash account/folder" for everything the search shows, sorted.</summary>
    public List<string> Visible(string indexName = "index.db")
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(Local, indexName)};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT m.sha256 || ' ' || l.account_id || '/' || l.folder_path FROM messages m JOIN locations l ON l.msg_id = m.id ORDER BY 1";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public int VisibleMails() => Visible().Select(v => v[..64]).Distinct().Count();

    /// <summary>What an index says that is rebuilt from the journal of one location (all locations when null).</summary>
    public async Task<List<string>> RebuiltAsync(string? location = null)
    {
        var name = "rebuilt-" + Guid.NewGuid().ToString("N") + ".db";
        await using IArchiveStore store = location is null ? OpenStore() : new PackArchiveStore(PathOf(location), Dir.Combine("look-" + Guid.NewGuid().ToString("N")), 1 << 20, "PC");
        using (var index = OpenIndex(name))
        {
            var result = await new IndexRebuilder(store, index, new MessageParser()).RebuildAsync(null, CancellationToken.None);
            Assert.Empty(result.Errors);
        }
        return Visible(name);
    }

    public async Task<List<JournalEvent>> JournalAsync(string location = "one")
    {
        await using var store = new PackArchiveStore(PathOf(location), Dir.Combine("look-" + Guid.NewGuid().ToString("N")), 1 << 20, "PC");
        var list = new List<JournalEvent>();
        await foreach (var e in store.ReadJournalAsync(CancellationToken.None)) list.Add(e);
        return list;
    }
}
