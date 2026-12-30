using System.IO.Compression;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Store;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// Review of 1.3.0, M5: a storage location that disappears while a run uses it is an outage. Nobody may create its folder again: that would be a
/// second, almost empty archive under the old path, and the run would then delete from the mailbox what only the first one holds.
/// </summary>
public class Review130StorageGoneTests
{
    /// <summary>Called by the store right after a pack was renamed into place, before its journal is written.</summary>
    private sealed class AfterPack(Action hook) : IJournalChain
    {
        public string? NextPrev(string p) => null;
        public bool ProtectFinishedFiles { get { hook(); return false; } }
        public void BeforeTombstone(string p, string s) { }
    }

    private static HashSet<string> Held(string dir) => !Directory.Exists(dir) ? [] :
        Directory.GetFiles(dir, "*.zip", SearchOption.AllDirectories).SelectMany(z =>
        {
            using var a = ZipFile.OpenRead(z);
            return a.Entries.Where(e => e.Name.Length > 64).Select(e => e.Name[..64]).ToList();
        }).ToHashSet();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task R9_storage_renamed_between_pack_and_journal_is_an_outage(int atPack)
    {
        using var f = new Fixture();
        var share = f.Dir.Combine("share");
        var away = share + "-away";
        Directory.CreateDirectory(share);
        await using var store = new PackArchiveStore(share, f.Dir.Path, 1 << 30, "PC");
        ArchiveRunner R() => new(store, f.Index, f.Parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path,
            new RunnerOptions { FlushEveryBytes = 11 * 1000 }, f.Clock);
        var old = Enumerable.Range(0, 5).Select(i => Item("old" + i, date: f.Clock.GetUtcNow().AddDays(-1), body: "o" + i)).ToArray();
        f.AddDeletable("b", old);
        var account = Account("b", DeleteAfter(365));
        await R().RunAsync([account]);

        var bulk = Enumerable.Range(0, 100).Select(i => Item("n" + i, date: f.Clock.GetUtcNow().AddDays(-500), body: "b" + i + new string('x', 1000))).ToArray();
        var source = f.AddDeletable("b", [.. old, .. bulk]);
        var packs = 0;
        store.JournalChain = new AfterPack(() => { if (++packs == atPack) Directory.Move(share, away); });
        await R().RunAsync([account]);

        Assert.True(packs >= atPack, "the location was never renamed");
        Assert.False(Directory.Exists(share), "the old path was created again");
        Assert.Empty(source.Deleted);                                                  // it was gone before the delete pass

        // Back again: everything is caught up, and only then deleted.
        Directory.Move(away, share);
        store.JournalChain = null;
        await R().RunAsync([account]);
        await R().RunAsync([account]);
        Assert.Equal(105, Held(share).Count);
        Assert.Equal(100, source.Deleted.Distinct().Count());
        Assert.True((await store.VerifyAsync(true, default)).Ok);
    }

    [Fact]
    public void Audit_log_anchors_and_configuration_backup_do_not_create_a_location_that_is_gone()
    {
        using var dir = new TempDir();
        var gone = dir.Combine("gone");

        Assert.False(AuditLog.TryAppend(gone, AuditEvents.ArchiveRun));
        Assert.False(Directory.Exists(gone), "audit log");
        Assert.ThrowsAny<IOException>(() => ChainAnchors.Create(gone));
        Assert.False(Directory.Exists(gone), "chain anchor");
        Assert.ThrowsAny<IOException>(() => ConfigBackup.WriteSettings(gone, "{}", TimeProvider.System));
        Assert.False(Directory.Exists(gone), "settings backup");
        Assert.ThrowsAny<IOException>(() => ConfigBackup.WriteState(gone, new SourceStateHint("a", DateTimeOffset.UtcNow, null, null)));
        Assert.False(Directory.Exists(gone), "cursor hint");
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }

    /// <summary>"Test storage location" on a location that was renamed: it must not leave an empty folder in which the next run would start a new archive.</summary>
    [Fact]
    public async Task The_storage_test_leaves_no_folder_behind_that_was_not_there()
    {
        using var dir = new TempDir();
        var gone = dir.Combine("archive");
        var there = dir.Combine("there");
        Directory.CreateDirectory(there);
        var options = new StorageTestOptions { ThroughputMegabytes = 1, LatencyFiles = 2 };
        StorageTarget Target(string path) => new() { Id = "s", DisplayName = "s", Kind = StorageKind.LocalFolder, Path = path };

        Assert.True((await StorageTester.RunAsync(Target(gone), new NoCredentials(), options, null, default)).Ok);
        Assert.False(Directory.Exists(gone));
        Assert.True((await StorageTester.RunAsync(Target(there), new NoCredentials(), options, null, default)).Ok);
        Assert.True(Directory.Exists(there));
    }

    /// <summary>The next run after the rename: the folder of a known archive is not created again either. A new location still gets its folder.</summary>
    [Fact]
    public async Task The_next_run_does_not_create_the_folder_of_an_archive_that_was_there_before()
    {
        using var dir = new TempDir();
        var share = dir.Combine("archive");
        var settings = new AppSettings
        {
            LocalDataDir = dir.Combine("data"),
            Storages = [new StorageTarget { Id = "s", DisplayName = "s", Kind = StorageKind.LocalFolder, Path = share }],
        };
        var envelope = new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml };
        await using (var first = RealBackend.CreateReplicatedStore(settings, new NoCredentials(), _ => { }))
        {
            Assert.True(Directory.Exists(share));                                      // the first creation still works
            await first.PutAsync(envelope, new MemoryStream([1, 2, 3]), default);
            await first.FlushAsync(default);
        }
        Directory.Move(share, share + "-away");

        await using (RealBackend.CreateReplicatedStore(settings, new NoCredentials(), _ => { }))
            Assert.False(Directory.Exists(share), "the folder of a known archive was created again");

        Directory.CreateDirectory(share);                                              // emptied on purpose: a new archive may start here
        await using (var again = RealBackend.CreateReplicatedStore(settings, new NoCredentials(), _ => { }))
        {
            await again.PutAsync(envelope with { SourceItemId = "2" }, new MemoryStream([4, 5, 6]), default);
            await again.FlushAsync(default);
        }
        Assert.True(File.Exists(Path.Combine(share, "format.json")));
    }
}
