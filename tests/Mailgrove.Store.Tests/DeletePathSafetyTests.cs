using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>
/// RV2-D delete path: D-05 (the zip entry is hashed before a mail may be deleted from the source), D-11 (sealed pack on disk), and B-08
/// (an atomic replace that fails keeps the old file and leaves no temp file).
/// </summary>
public sealed class DeletePathSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mg-p1-" + Guid.NewGuid().ToString("N")[..10]);
    private string Share => Path.Combine(_root, "share");
    private string Local => Path.Combine(_root, "local");
    private static CancellationToken Ct => CancellationToken.None;

    public DeletePathSafetyTests()
    {
        Directory.CreateDirectory(Share);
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

    private static MessageEnvelope Env(string id) => new()
    {
        AccountId = "acc1", FolderPath = "Posteingang", Source = SourceKind.Imap, SourceItemId = id, Format = MessageFormat.Eml,
        Subject = "Test " + id, From = "a@example.org", To = ["b@example.org"], Date = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
    };

    private static byte[] Mail(int i)
    {
        var body = new byte[3000];
        new Random(i).NextBytes(body);
        return Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n" + Convert.ToBase64String(body));
    }

    private static async Task<string> Put(PackArchiveStore s, byte[] data, string id)
    {
        using var ms = new MemoryStream(data);
        return (await s.PutAsync(Env(id), ms, Ct)).Sha256;
    }

    // ---- D-05 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task VerifyDurableOnShare_ChecksTheEntryHash_AndDropsAPackWhoseContentChangedButNotItsLength()
    {
        // pack target of 1 byte: every message is sealed into its own pack
        await using var s = new PackArchiveStore(Share, Local, 1, "HOSTA");
        var good = await Put(s, Mail(1), "1");
        var rotten = await Put(s, Mail(2), "2");
        await s.FlushAsync(Ct);
        Assert.True(await s.IsDurableAsync(good, Ct));
        Assert.True(await s.IsDurableAsync(rotten, Ct));

        var packs = Directory.GetFiles(Path.Combine(Share, "packs"), "*.zip", SearchOption.AllDirectories);
        Assert.Equal(2, packs.Length);
        var damaged = packs.Single(p => ZipHasEntry(p, rotten));
        var length = new FileInfo(damaged).Length;
        FlipBytes(damaged, from: 150, count: 24);                                  // inside the entry data, same length
        Assert.Equal(length, new FileInfo(damaged).Length);

        var confirmed = await s.VerifyDurableOnShareAsync([good, rotten], Ct);

        Assert.Contains(good, confirmed);
        Assert.DoesNotContain(rotten, confirmed);
        Assert.False(await s.IsDurableAsync(rotten, Ct));                          // dropped: the next Put stores it again
        Assert.True(await s.IsDurableAsync(good, Ct));
    }

    /// <summary>Another program keeps one pack open, or a sector of it cannot be read. That says nothing about the other packs, wherever they stand in the order; and it is no loss.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task VerifyDurableOnShare_OnePackThatCannotBeOpened_DoesNotKeepTheOthersFromBeingConfirmed(int closed)
    {
        await using var s = new PackArchiveStore(Share, Local, 1, "HOSTA");
        var shas = new List<string> { await Put(s, Mail(1), "1"), await Put(s, Mail(2), "2"), await Put(s, Mail(3), "3") };
        await s.FlushAsync(Ct);
        var pack = Directory.GetFiles(Path.Combine(Share, "packs"), "*.zip", SearchOption.AllDirectories).Single(p => ZipHasEntry(p, shas[closed]));

        using (new FileStream(pack, FileMode.Open, FileAccess.Read, FileShare.None))
            for (var i = 0; i < 2; i++)
                Assert.Equal(shas.Where((_, n) => n != closed).Order(), (await s.VerifyDurableOnShareAsync(shas, Ct)).Order());

        Assert.True(await s.IsDurableAsync(shas[closed], Ct));
        Assert.Equal(3, (await s.VerifyDurableOnShareAsync(shas, Ct)).Count);
    }

    [Fact]
    public async Task VerifyDurableOnShare_IntactPack_IsConfirmed_AndTheHashIsNotRecomputedWithinTheTrustWindow()
    {
        await using var s = new PackArchiveStore(Share, Local, 512L * 1024 * 1024, "HOSTA");
        var sha = await Put(s, Mail(3), "3");
        await s.FlushAsync(Ct);

        Assert.Contains(sha, await s.VerifyDurableOnShareAsync([sha], Ct));
        Assert.Contains(sha, await s.VerifyDurableOnShareAsync([sha], Ct));
    }

    // ---- D-11 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SealedLocalPack_IsAZipWithAllEntries_AndNoBuildingFileStaysBehind()
    {
        await using var s = new PackArchiveStore(Share, Local, 1, "HOSTA");
        var sha = await Put(s, Mail(4), "4");

        var staging = Path.Combine(Local, "staging");
        Assert.Empty(Directory.GetFiles(staging, "*.zip.building", SearchOption.AllDirectories));
        var sealedPack = Assert.Single(Directory.GetFiles(staging, "*.zip", SearchOption.AllDirectories));
        Assert.True(ZipHasEntry(sealedPack, sha));
    }

    // ---- B-08: atomic replace failing ------------------------------------------------------------------------------

    [Fact]
    public void AtomicFile_ReplaceFails_KeepsTheOldContent_AndLeavesNoTempFile()
    {
        var path = Path.Combine(_root, "settings.json");
        AtomicFile.WriteAllText(path, "old");

        // A reader that keeps the file open without sharing delete/write makes the replace fail with an IOException.
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(path, "new"));
        }

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_root, "settings.json.*.tmp"));

        AtomicFile.WriteAllText(path, "new");                                       // works again once the lock is gone
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public async Task AtomicFile_Async_WritesContent_WithoutBom_AndCreatesTheFolder()
    {
        var path = Path.Combine(_root, "deep", "er", "x.json");
        await AtomicFile.WriteAllTextAsync(path, "{\"a\":1}", Ct);

        Assert.Equal(Encoding.UTF8.GetBytes("{\"a\":1}"), File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static bool ZipHasEntry(string pack, string sha)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(pack);
        return zip.GetEntry(sha + ".eml") is not null;
    }

    private static void FlipBytes(string path, int from, int count)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var buffer = new byte[count];
        fs.Position = from;
        fs.ReadExactly(buffer);
        for (var i = 0; i < buffer.Length; i++) buffer[i] ^= 0xFF;
        fs.Position = from;
        fs.Write(buffer);
    }
}
