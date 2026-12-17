using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>Package S1: one archive on several storage targets (replication, catch-up, durable rule).</summary>
public sealed class ReplicatedArchiveStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mtrepl-" + Guid.NewGuid().ToString("N")[..10]);
    private string A => Path.Combine(_root, "a");
    private string B => Path.Combine(_root, "b");
    private string Local => Path.Combine(_root, "local");
    private static CancellationToken Ct => CancellationToken.None;

    public ReplicatedArchiveStoreTests()
    {
        Directory.CreateDirectory(A);
        Directory.CreateDirectory(B);
        Directory.CreateDirectory(Local);
    }

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); return; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    private ReplicatedArchiveStore NewStore(bool bRequired = true, bool aRequired = true, long target = 512L * 1024 * 1024, bool withB = true)
    {
        var targets = new List<StoreTarget> { new("a", "Lokal", A, aRequired) };
        if (withB) targets.Add(new("b", "Zweit", B, bRequired));
        return new ReplicatedArchiveStore(targets, Local, target, "HOSTA");
    }

    private static MessageEnvelope Env(string folder = "Posteingang", string itemId = "1") => new()
    {
        AccountId = "acc1", FolderPath = folder, Source = SourceKind.Imap, SourceItemId = itemId, Format = MessageFormat.Eml,
        Subject = "Test", From = "a@example.org", To = ["b@example.org"], Date = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
    };

    private static byte[] Mail(int i, int size = 3000)
    {
        var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
        var body = new byte[Math.Max(0, size - head.Length)];
        new Random(i).NextBytes(body);
        return head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray();
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static async Task<string> Put(IArchiveStore s, byte[] data, MessageEnvelope? env = null)
    {
        using var ms = new MemoryStream(data);
        return (await s.PutAsync(env ?? Env(itemId: Sha(data)[..8]), ms, Ct)).Sha256;
    }

    private static async Task<byte[]> ReadAll(IArchiveStore s, string sha)
    {
        await using var st = await s.OpenAsync(sha, Ct);
        using var ms = new MemoryStream();
        await st.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task<List<JournalEvent>> Journal(IArchiveStore s)
    {
        var l = new List<JournalEvent>();
        await foreach (var e in s.ReadJournalAsync(Ct)) l.Add(e);
        return l;
    }

    private static JsonElement Format(string share) => JsonDocument.Parse(File.ReadAllText(Path.Combine(share, "format.json"))).RootElement;

    private string[] SealedFiles() => Directory.GetFiles(Path.Combine(Local, "staging", "sealed"));
    private string[] Batches() => Directory.Exists(Path.Combine(Local, "staging", "pending-batches"))
        ? Directory.GetFiles(Path.Combine(Local, "staging", "pending-batches")) : [];

    private void TakeAway(string dir) => Directory.Move(dir, dir + ".away");
    private void BringBack(string dir) => Directory.Move(dir + ".away", dir);

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task TwoTargets_BothHoldACompleteCopy_ReadableWithoutTheReplicatedStore()
    {
        var mails = Enumerable.Range(1, 6).Select(i => Mail(i)).ToList();
        await using (var s = NewStore())
        {
            foreach (var m in mails) await Put(s, m);
            await s.FlushAsync(Ct);
            Assert.Null(s.LastFlushError);
            Assert.Empty(s.LastFlushWarnings);
            foreach (var m in mails) Assert.True(await s.IsDurableAsync(Sha(m), Ct));
        }

        foreach (var share in new[] { A, B })
        {
            await using var single = new PackArchiveStore(share, Path.Combine(_root, "reader-" + Path.GetFileName(share)), 1 << 20, "PC9");
            foreach (var m in mails) Assert.Equal(m, await ReadAll(single, Sha(m)));
            var report = await single.VerifyAsync(deep: true, Ct);
            Assert.True(report.Ok, string.Join("; ", report.Problems));
            Assert.Equal(6, (await Journal(single)).Count(e => e.Type == JournalEventType.Added));
        }
        Assert.Empty(SealedFiles());   // staging cleaned after all required targets confirmed
    }

    [Fact]
    public async Task EachTargetHasItsOwnArchiveId_ButTheSameArchiveSetId()
    {
        await using (var s = NewStore())
        {
            await Put(s, Mail(1));
            await s.FlushAsync(Ct);
            var setId = await s.GetArchiveIdAsync(Ct);
            Assert.NotNull(setId);
            Assert.Equal(setId, Format(A).GetProperty("archiveSetId").GetString());
            Assert.Equal(setId, Format(B).GetProperty("archiveSetId").GetString());
        }
        Assert.NotEqual(Format(A).GetProperty("archiveId").GetString(), Format(B).GetProperty("archiveId").GetString());
    }

    [Fact]
    public async Task RequiredTargetDown_NothingDurable_PackWaits_AndIsCaughtUpNextTime()
    {
        var data = Mail(1);
        await using var s = NewStore();
        TakeAway(B);

        var sha = await Put(s, data);
        await s.FlushAsync(Ct);

        Assert.Null(s.LastFlushError);                          // A has it: the flush as a whole worked
        Assert.Single(s.LastFlushWarnings);
        Assert.Contains(B, s.LastFlushWarnings[0]);
        Assert.False(await s.IsDurableAsync(sha, Ct));          // B (required) does not have it
        Assert.Empty(await s.VerifyDurableOnShareAsync([sha], Ct));
        Assert.NotEmpty(SealedFiles());                         // staging keeps the pack for B
        Assert.Equal(data, await ReadAll(s, sha));

        BringBack(B);
        await s.FlushAsync(Ct);

        Assert.Empty(s.LastFlushWarnings);
        Assert.True(await s.IsDurableAsync(sha, Ct));
        Assert.Contains(sha, await s.VerifyDurableOnShareAsync([sha], Ct));
        Assert.Empty(SealedFiles());
        await using var onlyB = new PackArchiveStore(B, Path.Combine(_root, "reader-b"), 1 << 20, "PC9");
        Assert.Equal(data, await ReadAll(onlyB, sha));
    }

    [Fact]
    public async Task RequiredTargetDownAcrossRestart_IsCaughtUpByANewStoreInstance()
    {
        var data = Mail(2);
        string sha;
        TakeAway(B);
        await using (var s = NewStore())
        {
            sha = await Put(s, data);
            await s.FlushAsync(Ct);
            Assert.False(await s.IsDurableAsync(sha, Ct));
        }
        BringBack(B);
        await using (var s2 = NewStore())
        {
            await s2.FlushAsync(Ct);
            Assert.True(await s2.IsDurableAsync(sha, Ct));
            Assert.Empty(SealedFiles());
        }
    }

    [Fact]
    public async Task OptionalTargetDown_DoesNotBlockDurability_ButItIsFilledWhenBack()
    {
        var data = Mail(3);
        await using var s = NewStore(bRequired: false);
        TakeAway(B);

        var sha = await Put(s, data);
        await s.FlushAsync(Ct);

        Assert.True(await s.IsDurableAsync(sha, Ct));           // only the required target counts
        Assert.Empty(SealedFiles());                            // optional targets do not hold the staging

        BringBack(B);
        await s.FlushAsync(Ct);                                 // nothing new: B is filled from A (catch-up copy)

        await using var onlyB = new PackArchiveStore(B, Path.Combine(_root, "reader-b"), 1 << 20, "PC9");
        Assert.Equal(data, await ReadAll(onlyB, sha));
        Assert.True((await onlyB.VerifyAsync(true, Ct)).Ok);
    }

    [Fact]
    public async Task WithoutARequiredTarget_NothingIsDurable()
    {
        await using var s = NewStore(aRequired: false, bRequired: false);
        var sha = await Put(s, Mail(4));
        await s.FlushAsync(Ct);

        Assert.False(s.HasRequiredTarget);
        Assert.False(await s.IsDurableAsync(sha, Ct));
        Assert.Empty(await s.VerifyDurableOnShareAsync([sha], Ct));
    }

    [Fact]
    public async Task TargetAddedLater_ReceivesTheExistingArchive()
    {
        var mails = Enumerable.Range(10, 4).Select(i => Mail(i)).ToList();
        await using (var single = NewStore(withB: false))
        {
            foreach (var m in mails) await Put(single, m);
            await single.FlushAsync(Ct);
        }
        Assert.False(File.Exists(Path.Combine(B, "format.json")));

        await using var both = NewStore();
        await both.FlushAsync(Ct);                              // no new mail at all

        Assert.Equal(Format(A).GetProperty("archiveId").GetString() , Format(A).GetProperty("archiveSetId").GetString()); // single archive: set id = archive id
        Assert.Equal(Format(A).GetProperty("archiveSetId").GetString(), Format(B).GetProperty("archiveSetId").GetString());
        foreach (var m in mails) Assert.True(await both.IsDurableAsync(Sha(m), Ct));
        await using var onlyB = new PackArchiveStore(B, Path.Combine(_root, "reader-b"), 1 << 20, "PC9");
        foreach (var m in mails) Assert.Equal(m, await ReadAll(onlyB, Sha(m)));
        Assert.True((await onlyB.VerifyAsync(true, Ct)).Ok);
    }

    [Fact]
    public async Task TargetHoldingAnotherArchive_IsNeverMixedIn()
    {
        // A and B each already hold a different archive (different set ids); the first target decides which one is "ours".
        await using (var mine = new PackArchiveStore(A, Path.Combine(_root, "mine-local"), 1 << 20, "HOSTA"))
        {
            await Put(mine, Mail(98));
            await mine.FlushAsync(Ct);
        }
        await using (var other = new PackArchiveStore(B, Path.Combine(_root, "other-local"), 1 << 20, "PC7"))
        {
            await Put(other, Mail(99));
            await other.FlushAsync(Ct);
        }
        var foreignJournals = Directory.GetFiles(Path.Combine(B, "journal"), "*.jsonl", SearchOption.AllDirectories).Length;
        var foreignPacks = Directory.GetFiles(Path.Combine(B, "packs"), "*.zip", SearchOption.AllDirectories).Length;

        await using var s = NewStore();
        var sha = await Put(s, Mail(1));
        await s.FlushAsync(Ct);

        Assert.Null(s.LastFlushError);
        Assert.Single(s.LastFlushWarnings);
        Assert.Contains("different archive", s.LastFlushWarnings[0]);
        Assert.False(await s.IsDurableAsync(sha, Ct));          // B is required but refuses
        Assert.Equal(foreignJournals, Directory.GetFiles(Path.Combine(B, "journal"), "*.jsonl", SearchOption.AllDirectories).Length);
        Assert.Equal(foreignPacks, Directory.GetFiles(Path.Combine(B, "packs"), "*.zip", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AllTargetsDown_FlushReportsAnError_AndStagingIsKept()
    {
        await using var s = NewStore();
        var sha = await Put(s, Mail(5));
        TakeAway(A);
        TakeAway(B);

        await s.FlushAsync(Ct);

        Assert.NotNull(s.LastFlushError);
        Assert.False(await s.IsDurableAsync(sha, Ct));
        Assert.NotEmpty(SealedFiles());
        Assert.Equal(Mail(5), await ReadAll(s, sha));           // still readable from staging

        BringBack(A);
        BringBack(B);
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.True(await s.IsDurableAsync(sha, Ct));
    }

    [Fact]
    public async Task TombstonesAndDuplicateLocations_ReachEveryJournal_EvenWhenATargetWasDown()
    {
        var data = Mail(6);
        await using var s = NewStore();
        var sha = await Put(s, data, Env("Posteingang", "a"));
        await s.FlushAsync(Ct);

        TakeAway(B);
        await Put(s, data, Env("Archiv", "b"));                 // duplicate in another folder -> Located
        await s.TombstoneAsync(sha, "test", Ct);
        await s.FlushAsync(Ct);
        Assert.NotEmpty(Batches());                              // the batch waits for B

        BringBack(B);
        await s.FlushAsync(Ct);
        Assert.Empty(Batches());

        foreach (var share in new[] { A, B })
        {
            await using var single = new PackArchiveStore(share, Path.Combine(_root, "reader-" + Path.GetFileName(share)), 1 << 20, "PC9");
            var events = await Journal(single);
            Assert.Equal(1, events.Count(e => e.Type == JournalEventType.Added));
            Assert.Equal(1, events.Count(e => e.Type == JournalEventType.Located));
            Assert.Equal(1, events.Count(e => e.Type == JournalEventType.Tombstoned));
        }
    }

    [Fact]
    public async Task Reading_PrefersTheFirstTarget_AndFallsBackWhenItIsGone()
    {
        var data = Mail(7);
        await using var s = NewStore();
        var sha = await Put(s, data);
        await s.FlushAsync(Ct);
        // staging is released: the data now only comes from the targets
        Assert.Empty(SealedFiles());

        TakeAway(A);
        Assert.Equal(data, await ReadAll(s, sha));              // from B
        Assert.Contains(await Journal(s), e => e.Sha256 == sha);
        Assert.NotNull(await s.GetArchiveIdAsync(Ct));
    }

    [Fact]
    public async Task VerifyAsync_ChecksEveryCopy_AndNamesTheBadOne()
    {
        await using var s = NewStore();
        await Put(s, Mail(8));
        await s.FlushAsync(Ct);
        Assert.True((await s.VerifyAsync(true, Ct)).Ok);

        var pack = Directory.GetFiles(Path.Combine(B, "packs"), "*.zip", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(pack, [1, 2, 3]);
        var report = await s.VerifyAsync(false, Ct);
        Assert.False(report.Ok);
        Assert.All(report.Problems, p => Assert.StartsWith("[Zweit]", p));
    }

    [Fact]
    public void TwoTargetsWithTheSamePath_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => new ReplicatedArchiveStore(
            [new StoreTarget("a", "A", A, true), new StoreTarget("b", "B", A + Path.DirectorySeparatorChar, true)], Local, 1 << 20, "HOSTA"));
    }

    [Fact]
    public async Task ManyPacks_AreReplicatedAndReleasedOneByOne()
    {
        await using var s = NewStore(target: 20_000);           // ~ a pack every few mails
        var mails = Enumerable.Range(100, 30).Select(i => Mail(i, 6000)).ToList();
        foreach (var m in mails) await Put(s, m);
        await s.FlushAsync(Ct);

        foreach (var share in new[] { A, B })
            Assert.True(Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories).Length > 3);
        foreach (var m in mails) Assert.True(await s.IsDurableAsync(Sha(m), Ct));
        Assert.Empty(SealedFiles());
        Assert.True((await s.VerifyAsync(true, Ct)).Ok);
    }
}
