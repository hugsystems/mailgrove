using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Store.Tests;

public sealed class PackArchiveStoreTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mtstore-" + Guid.NewGuid().ToString("N")[..10]);
    private string Share => Path.Combine(_root, "share");
    private string Local => Path.Combine(_root, "local");
    private static CancellationToken Ct => CancellationToken.None;

    public PackArchiveStoreTests(ITestOutputHelper output)
    {
        _out = output;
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

    // ---------------------------------------------------------------- helpers

    private PackArchiveStore NewStore(long target = 512L * 1024 * 1024, string machine = "HOSTA", string? local = null, string? share = null)
        => new(share ?? Share, local ?? Local, target, machine);

    private static MessageEnvelope Env(string folder = "Posteingang", MessageFormat fmt = MessageFormat.Eml, string account = "acc1", string subject = "Test", string itemId = "1")
        => new()
        {
            AccountId = account,
            FolderPath = folder,
            Source = SourceKind.Imap,
            SourceItemId = itemId,
            Format = fmt,
            Subject = subject,
            From = "a@example.org",
            To = ["b@example.org"],
            Date = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
        };

    private static byte[] Mail(int i, int size = 2000)
    {
        var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
        var body = new byte[Math.Max(0, size - head.Length)];
        new Random(i).NextBytes(body);
        // base64-like text compresses a bit, like real mail
        var text = Encoding.ASCII.GetBytes(Convert.ToBase64String(body));
        return head.Concat(text).ToArray();
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static async Task<StorePutResult> Put(PackArchiveStore s, byte[] data, MessageEnvelope? env = null)
    {
        using var ms = new MemoryStream(data);
        return await s.PutAsync(env ?? Env(), ms, Ct);
    }

    private static async Task<byte[]> ReadAll(PackArchiveStore s, string sha)
    {
        await using var st = await s.OpenAsync(sha, Ct);
        using var ms = new MemoryStream();
        await st.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task<List<JournalEvent>> Journal(PackArchiveStore s)
    {
        var l = new List<JournalEvent>();
        await foreach (var e in s.ReadJournalAsync(Ct)) l.Add(e);
        return l;
    }

    private string[] Packs() => Directory.Exists(Path.Combine(Share, "packs"))
        ? Directory.GetFiles(Path.Combine(Share, "packs"), "*.zip", SearchOption.AllDirectories).OrderBy(x => x).ToArray()
        : [];

    private string[] JournalFiles() => Directory.Exists(Path.Combine(Share, "journal"))
        ? Directory.GetFiles(Path.Combine(Share, "journal"), "*.jsonl", SearchOption.AllDirectories)
        : [];

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task PutResult_PackId_IsEmptyWhileStaged_AndKnownForDurableDuplicates()
    {
        await using var s = NewStore();
        var data = Mail(42);
        var first = await Put(s, data);
        Assert.Equal("", first.PackId);                                   // still in staging

        var stagedDuplicate = await Put(s, data, Env(folder: "Archiv"));
        Assert.True(stagedDuplicate.WasDuplicate);
        Assert.Equal("", stagedDuplicate.PackId);

        await s.FlushAsync(Ct);
        var durableDuplicate = await Put(s, data, Env(folder: "Noch ein Ordner"));
        Assert.True(durableDuplicate.WasDuplicate);
        Assert.Matches(@"^pack-\d{8}-HOSTA-0001$", durableDuplicate.PackId);
    }

    [Fact]
    public async Task OpenAsync_ReusesCachedPacks_AndSurvivesPackFileReplacement()
    {
        await using (var w = NewStore())
        {
            for (var i = 0; i < 20; i++) await Put(w, Mail(i), Env(itemId: i.ToString()));
            await w.FlushAsync(Ct);
        }
        await using var s = new PackArchiveStore(Share, Local, 512L * 1024 * 1024, "HOSTA", packCacheSize: 2);
        var sha = Sha(Mail(3));
        Assert.Equal(Mail(3), await ReadAll(s, sha));
        Assert.Equal(Mail(3), await ReadAll(s, sha));                     // second open served from the cached handle
        Assert.Equal(Mail(7), await ReadAll(s, Sha(Mail(7))));

        // Replace the pack by a byte-identical copy (new file, new inode): the cached handle may go stale, reads must still work.
        var pack = Assert.Single(Packs());
        var copy = pack + ".copy";
        File.Copy(pack, copy);
        File.Delete(pack);
        File.Move(copy, pack);
        Assert.Equal(Mail(3), await ReadAll(s, sha));
    }

    [Fact]
    public async Task OpenAsync_MissingPackFile_ThrowsFileNotFound_NotACachedHandle()
    {
        await using (var w = NewStore())
        {
            await Put(w, Mail(1));
            await w.FlushAsync(Ct);
        }
        await using var s = NewStore();
        File.Delete(Assert.Single(Packs()));
        await Assert.ThrowsAsync<FileNotFoundException>(() => s.OpenAsync(Sha(Mail(1)), Ct));
    }

    [Fact]
    public async Task OpenAsync_1000RandomOpens_AreFasterWithPackCache()
    {
        // 6 packs x 400 mails on a "share" (local disk here: SMB would show a much larger difference).
        const int perPack = 400, packs = 6;
        var shas = new List<string>();
        await using (var w = new PackArchiveStore(Share, Local, perPack * 2100L, "HOSTA", packCacheSize: 0))
        {
            for (var i = 0; i < perPack * packs; i++)
            {
                var data = Mail(i);
                shas.Add((await Put(w, data, Env(itemId: i.ToString()))).Sha256);
            }
            await w.FlushAsync(Ct);
        }
        Assert.True(Packs().Length >= packs - 1, $"expected several packs, got {Packs().Length}");

        async Task<double> TimeOpens(int cacheSize)
        {
            await using var s = new PackArchiveStore(Share, Local, 512L * 1024 * 1024, "HOSTA", packCacheSize: cacheSize);
            var rnd = new Random(1234);
            for (var i = 0; i < 100; i++) await ReadAll(s, shas[rnd.Next(shas.Count)]);   // warm-up (JIT, OS file cache)
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 1000; i++) await ReadAll(s, shas[rnd.Next(shas.Count)]);
            return sw.Elapsed.TotalMilliseconds;
        }

        var before = Math.Min(await TimeOpens(0), await TimeOpens(0));
        var after = Math.Min(await TimeOpens(8), await TimeOpens(8));
        _out.WriteLine($"1000 random OpenAsync: ohne Cache {before:F0} ms, mit Cache (8 Packs) {after:F0} ms, Faktor {before / after:F1}");
        Assert.True(after < before * 0.7, $"cache not clearly faster: {before:F0} ms -> {after:F0} ms");
    }

    [Fact]
    public async Task PackReaderCache_EvictsLeastRecentlyUsed_AndNeverMoreThanCapacity()
    {
        var paths = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var path = Path.Combine(_root, $"p{i}.zip");
            using (var z = ZipFile.Open(path, ZipArchiveMode.Create)) z.CreateEntry("x" + i + ".txt");
            paths.Add(path);
        }
        using var cache = new PackReaderCache(3, 4096);
        foreach (var p in paths) await cache.UseAsync(p, z => Task.FromResult(z.Entries.Count));
        Assert.Equal(3, cache.Count);

        // evicted packs can be deleted (handle closed), cached ones are held open without blocking rename/delete (FileShare.Delete)
        File.Delete(paths[0]);
        File.Delete(paths[1]);
        Assert.Equal(1, await cache.UseAsync(paths[4], z => Task.FromResult(z.Entries.Count)));
        Assert.Equal(3, cache.Count);
    }

    [Fact]
    public async Task PackReaderCache_ConcurrentUseOfSamePack_IsSerialisedAndCorrect()
    {
        var path = Path.Combine(_root, "c.zip");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create))
            for (var i = 0; i < 50; i++)
                using (var w = new StreamWriter(z.CreateEntry($"e{i}.txt").Open())) w.Write("inhalt " + i);
        using var cache = new PackReaderCache(1, 4096);

        var tasks = Enumerable.Range(0, 200).Select(n => Task.Run(() => cache.UseAsync(path, async zip =>
        {
            using var r = new StreamReader(zip.GetEntry($"e{n % 50}.txt")!.Open());
            return await r.ReadToEndAsync();
        }))).ToArray();
        var results = await Task.WhenAll(tasks);

        for (var n = 0; n < 200; n++) Assert.Equal("inhalt " + n % 50, results[n]);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public async Task PackReaderCache_CapacityZero_OpensFreshAndKeepsNothing()
    {
        var path = Path.Combine(_root, "z.zip");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create)) z.CreateEntry("a.txt");
        using var cache = new PackReaderCache(0, 4096);
        await cache.UseAsync(path, z => Task.FromResult(1));
        Assert.Equal(0, cache.Count);
        File.Delete(path);                                               // handle must be closed again
    }

    [Fact]
    public async Task Roundtrip_PutFlushOpen_ReturnsIdenticalBytes_AndWritesReadmeAndFormat()
    {
        await using var s = NewStore();
        var eml = Mail(1);
        var msg = Mail(2, 5000);
        var r1 = await Put(s, eml, Env(subject: "Rechnung Ä"));
        var r2 = await Put(s, msg, Env(fmt: MessageFormat.Msg));

        Assert.Equal(Sha(eml), r1.Sha256);
        Assert.Equal(eml.Length, r1.Size);
        Assert.False(r1.WasDuplicate);
        Assert.False(await s.IsDurableAsync(r1.Sha256, Ct));
        Assert.Equal(eml, await ReadAll(s, r1.Sha256)); // readable from staging

        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.True(await s.IsDurableAsync(r1.Sha256, Ct));
        Assert.True(await s.IsDurableAsync(r2.Sha256, Ct));
        Assert.Equal(eml, await ReadAll(s, r1.Sha256));
        Assert.Equal(msg, await ReadAll(s, r2.Sha256));

        Assert.True(File.Exists(Path.Combine(Share, "README.txt")));
        var fmt = JsonDocument.Parse(File.ReadAllText(Path.Combine(Share, "format.json"))).RootElement;
        Assert.Equal("mailtresor", fmt.GetProperty("format").GetString());   // format identifier is unchanged by the rename
        Assert.Equal(1, fmt.GetProperty("version").GetInt32());

        // pack is a plain ZIP readable without the store
        var pack = Assert.Single(Packs());
        Assert.Matches(@"pack-\d{8}-HOSTA-0001\.zip$", pack);
        using var zip = ZipFile.OpenRead(pack);
        Assert.NotNull(zip.GetEntry(r1.Sha256 + ".eml"));
        Assert.NotNull(zip.GetEntry(r2.Sha256 + ".msg"));
        var manifest = zip.GetEntry("manifest.jsonl")!;
        using var rd = new StreamReader(manifest.Open());
        var lines = (await rd.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("Rechnung Ä", lines[0]);
        Assert.Empty(Directory.GetFiles(Share, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LargeMail_AboveInMemoryLimit_SpillsToDisk_AndRoundtrips()
    {
        await using var s = NewStore();
        var big = Mail(50, 6 * 1024 * 1024);
        var r = await Put(s, big);
        Assert.Equal(Sha(big), r.Sha256);
        Assert.True((await Put(s, big, Env("Andere"))).WasDuplicate);
        Assert.Empty(Directory.GetFiles(Path.Combine(Local, "staging", "tmp")));
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.Equal(big, await ReadAll(s, r.Sha256));
    }

    [Fact]
    public async Task Flush_WithNothingStaged_WritesNothing()
    {
        await using var s = NewStore();
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.Empty(Packs());
        Assert.Empty(JournalFiles());
    }

    [Fact]
    public async Task Dedup_SameBytes_ProducesLocatedEvent_AndStoresOnce()
    {
        await using var s = NewStore();
        var data = Mail(7);
        var a = await Put(s, data, Env("Posteingang"));
        var b = await Put(s, data, Env("Archiv/Alt"));
        Assert.False(a.WasDuplicate);
        Assert.True(b.WasDuplicate);
        Assert.Equal(a.Sha256, b.Sha256);
        await s.FlushAsync(Ct);

        var events = await Journal(s);
        Assert.Equal([JournalEventType.Added, JournalEventType.Located], events.Select(e => e.Type).ToArray());
        Assert.Equal("Archiv/Alt", events[1].Envelope!.FolderPath);
        using var zip = ZipFile.OpenRead(Assert.Single(Packs()));
        Assert.Single(zip.Entries, e => e.FullName.EndsWith(".eml"));
    }

    [Fact]
    public async Task Dedup_AgainstDurableMail_OnShare_FromOtherMachine()
    {
        var data = Mail(8);
        await using (var a = NewStore(machine: "HOSTA"))
        {
            await Put(a, data);
            await a.FlushAsync(Ct);
        }
        await using var b = NewStore(machine: "PC2", local: Path.Combine(_root, "local2"));
        var r = await Put(b, data, Env("Gesendet"));
        Assert.True(r.WasDuplicate);
        Assert.True(await b.IsDurableAsync(r.Sha256, Ct));
        await b.FlushAsync(Ct);
        Assert.Single(Packs());
        var events = await Journal(b);
        Assert.Equal([JournalEventType.Added, JournalEventType.Located], events.Select(e => e.Type).ToArray());
    }

    [Fact]
    public async Task PackRollover_CreatesSeveralPacks_AllReadable()
    {
        await using var s = NewStore(target: 100_000);
        var shas = new List<(string Sha, byte[] Data)>();
        for (var i = 0; i < 20; i++)
        {
            var d = Mail(100 + i, 20_000);
            var r = await Put(s, d);
            shas.Add((r.Sha256, d));
        }
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.True(Packs().Length >= 4, $"packs: {Packs().Length}");
        Assert.Equal(Packs().Length, Packs().Select(Path.GetFileName).Distinct().Count());
        foreach (var (sha, d) in shas) Assert.Equal(d, await ReadAll(s, sha));
        Assert.Equal(20, (await Journal(s)).Count(e => e.Type == JournalEventType.Added));
        Assert.True((await s.VerifyAsync(true, Ct)).Ok);
    }

    [Fact]
    public async Task AbortedCopy_LeavesOnlyTmp_NoJournal_NotDurable_AndRecoversOnNextFlush()
    {
        await using var s = NewStore();
        var r = await Put(s, Mail(3, 3_000_000)); // > 1 chunk of copy buffer
        s.FaultHook = (stage, _) =>
        {
            if (stage == StoreStage.CopyingPack) throw new IOException("simulated connection loss");
        };
        await s.FlushAsync(Ct); // must not throw

        Assert.NotNull(s.LastFlushError);
        Assert.Empty(Packs());
        Assert.Single(Directory.GetFiles(Share, "*.zip.tmp", SearchOption.AllDirectories));
        Assert.Empty(JournalFiles());
        Assert.False(await s.IsDurableAsync(r.Sha256, Ct));

        s.FaultHook = null;
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.Single(Packs());
        Assert.Empty(Directory.GetFiles(Share, "*.tmp", SearchOption.AllDirectories));
        Assert.Single(JournalFiles());
        Assert.True(await s.IsDurableAsync(r.Sha256, Ct));
    }

    [Fact]
    public async Task CrashBetweenPackRenameAndJournal_DoesNotUploadPackTwice()
    {
        await using var s = NewStore();
        var r = await Put(s, Mail(4));
        s.FaultHook = (stage, _) =>
        {
            if (stage == StoreStage.BeforeJournalRename) throw new IOException("simulated crash");
        };
        await s.FlushAsync(Ct);
        Assert.NotNull(s.LastFlushError);
        Assert.Single(Packs());
        Assert.Empty(JournalFiles());
        Assert.False(await s.IsDurableAsync(r.Sha256, Ct));

        s.FaultHook = null;
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.Single(Packs());          // still one pack
        Assert.Single(JournalFiles());
        Assert.True(await s.IsDurableAsync(r.Sha256, Ct));
    }

    [Fact]
    public async Task ShareUnreachable_KeepsStaging_NoException_ThenRecovers()
    {
        await using var s = NewStore();
        var off = Share + "_off";
        Directory.Move(Share, off);
        try
        {
            var data = Mail(5);
            var r = await Put(s, data);
            await s.FlushAsync(Ct); // must not throw
            Assert.NotNull(s.LastFlushError);
            Assert.False(await s.IsDurableAsync(r.Sha256, Ct));
            Assert.Equal(data, await ReadAll(s, r.Sha256)); // still readable from staging

            Directory.Move(off, Share);
            await s.FlushAsync(Ct);
            Assert.Null(s.LastFlushError);
            Assert.True(await s.IsDurableAsync(r.Sha256, Ct));
            Assert.Equal(data, await ReadAll(s, r.Sha256));
        }
        finally
        {
            if (Directory.Exists(off) && !Directory.Exists(Share)) Directory.Move(off, Share);
        }
    }

    [Fact]
    public async Task Tombstone_WritesJournalEvent_AndKeepsPackUnchanged()
    {
        await using var s = NewStore();
        var data = Mail(6);
        var r = await Put(s, data);
        await s.FlushAsync(Ct);
        var pack = Assert.Single(Packs());
        var before = Sha(await File.ReadAllBytesAsync(pack));

        await s.TombstoneAsync(r.Sha256, "Aufbewahrung", Ct);
        await s.FlushAsync(Ct);

        Assert.Equal(before, Sha(await File.ReadAllBytesAsync(pack)));
        Assert.Single(Packs());
        Assert.Equal(2, JournalFiles().Length);
        var events = await Journal(s);
        Assert.Equal([JournalEventType.Added, JournalEventType.Tombstoned], events.Select(e => e.Type).ToArray());
        Assert.Equal("Aufbewahrung", events[1].Reason);
        Assert.Equal(data, await ReadAll(s, r.Sha256)); // bytes stay in the pack
    }

    [Fact]
    public async Task Verify_Ok_ForIntactArchive_FlatAndDeep_AndWritesStatusFile()
    {
        await using var s = NewStore(target: 60_000);
        for (var i = 0; i < 10; i++) await Put(s, Mail(200 + i, 20_000));
        await s.FlushAsync(Ct);
        var flat = await s.VerifyAsync(false, Ct);
        var deep = await s.VerifyAsync(true, Ct);
        Assert.True(flat.Ok, string.Join("; ", flat.Problems));
        Assert.True(deep.Ok, string.Join("; ", deep.Problems));
        Assert.Equal(10, deep.MessagesChecked);
        Assert.True(deep.PacksChecked >= 2);
        Assert.True(File.Exists(Path.Combine(Share, "verify", "last-verify.json")));
    }

    [Fact]
    public async Task Verify_DetectsTruncatedPack_Flat()
    {
        await using var s = NewStore();
        await Put(s, Mail(9, 50_000));
        await s.FlushAsync(Ct);
        var pack = Assert.Single(Packs());
        await using (var fs = new FileStream(pack, FileMode.Open, FileAccess.Write))
            fs.SetLength(fs.Length / 2);
        var report = await s.VerifyAsync(false, Ct);
        Assert.False(report.Ok);
        Assert.Contains(report.Problems, p => p.Contains("not readable"));
    }

    [Fact]
    public async Task Verify_DetectsTamperedEntry_OnlyInDeepMode()
    {
        await using var s = NewStore();
        var r = await Put(s, Mail(10, 30_000));
        await Put(s, Mail(11, 30_000));
        await s.FlushAsync(Ct);
        var pack = Assert.Single(Packs());
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
        {
            var name = r.Sha256 + ".eml";
            zip.GetEntry(name)!.Delete();
            var ne = zip.CreateEntry(name);
            await using var w = ne.Open();
            await w.WriteAsync(Encoding.ASCII.GetBytes("manipulated"));
        }
        Assert.True((await s.VerifyAsync(false, Ct)).Ok); // flat cannot see content changes
        var deep = await s.VerifyAsync(true, Ct);
        Assert.False(deep.Ok);
        Assert.Contains(deep.Problems, p => p.Contains(r.Sha256) || p.Contains("Hash stimmt nicht"));
    }

    [Fact]
    public async Task Verify_ReportsMissingPack()
    {
        await using var s = NewStore();
        await Put(s, Mail(12));
        await s.FlushAsync(Ct);
        File.Delete(Assert.Single(Packs()));
        var report = await s.VerifyAsync(false, Ct);
        Assert.False(report.Ok);
        Assert.Contains(report.Problems, p => p.Contains("fehlt auf dem Share"));
    }

    [Fact]
    public async Task Restart_FindsOldData_WithCache_AndWithoutCache()
    {
        var d1 = Mail(20);
        var d2 = Mail(21);
        string sha1;
        await using (var s = NewStore())
        {
            sha1 = (await Put(s, d1)).Sha256;
            await s.FlushAsync(Ct);
        }

        await using (var s2 = NewStore())
        {
            Assert.True(await s2.IsDurableAsync(sha1, Ct));
            Assert.Equal(d1, await ReadAll(s2, sha1));
            Assert.True((await Put(s2, d1)).WasDuplicate);
            Assert.False((await Put(s2, d2)).WasDuplicate);
            await s2.FlushAsync(Ct);
        }

        // local cache lost: lookup is rebuilt from the journal on the share
        Directory.Delete(Local, true);
        await using var s3 = NewStore();
        Assert.True(await s3.IsDurableAsync(sha1, Ct));
        Assert.True(await s3.IsDurableAsync(Sha(d2), Ct));
        Assert.Equal(d2, await ReadAll(s3, Sha(d2)));
        Assert.Equal(3, (await Journal(s3)).Count); // Added, Located, Added
    }

    [Fact]
    public async Task Restart_KeepsUnflushedStagingData_AndFlushesIt()
    {
        var d1 = Mail(30);
        var d2 = Mail(31);
        string sha1, sha2;
        await using (var s = NewStore(target: 1)) // d1 gets sealed immediately
        {
            sha1 = (await Put(s, d1)).Sha256;
        }
        await using (var s = NewStore())
        {
            sha2 = (await Put(s, d2)).Sha256; // stays in the open pack
        }

        await using var s3 = NewStore();
        Assert.False(await s3.IsDurableAsync(sha1, Ct));
        Assert.Equal(d1, await ReadAll(s3, sha1));
        Assert.Equal(d2, await ReadAll(s3, sha2));
        Assert.True((await Put(s3, d2)).WasDuplicate);
        await s3.FlushAsync(Ct);
        Assert.Null(s3.LastFlushError);
        Assert.True(await s3.IsDurableAsync(sha1, Ct));
        Assert.True(await s3.IsDurableAsync(sha2, Ct));
        Assert.Equal(d1, await ReadAll(s3, sha1));
        Assert.Equal(2, Packs().Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(Local, "staging", "sealed")));
    }

    [Fact]
    public async Task UnknownSha_Throws_AndInvalidShaIsNotDurable()
    {
        await using var s = NewStore();
        await Assert.ThrowsAsync<FileNotFoundException>(() => s.OpenAsync(new string('a', 64), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => s.OpenAsync("xyz", Ct));
        Assert.False(await s.IsDurableAsync("xyz", Ct));
    }

    [Fact]
    public async Task ReplacedShare_DoesNotTrustOldCache()
    {
        var d = Mail(40);
        string sha;
        await using (var s = NewStore())
        {
            sha = (await Put(s, d)).Sha256;
            await s.FlushAsync(Ct);
        }
        // the archive on the share disappears (new empty share at the same path)
        Directory.Delete(Share, true);
        Directory.CreateDirectory(Share);
        await using var s2 = NewStore();
        Assert.False(await s2.IsDurableAsync(sha, Ct));
    }

    // ------------------------------------------------------------ FX1 / H1: durability is checked against the share

    private async Task<(PackArchiveStore Store, string Sha)> ArchivedOne(int i = 50)
    {
        var s = NewStore();
        var sha = (await Put(s, Mail(i))).Sha256;
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        return (s, sha);
    }

    private static async Task<HashSet<string>> Confirmed(PackArchiveStore s, params string[] shas) =>
        [.. await s.VerifyDurableOnShareAsync(shas, Ct)];

    [Fact]
    public async Task H1_Flush_WithEmptyStaging_StillReportsUnreachableShare()
    {
        await using var s = NewStore();
        var off = Share + "_off";
        Directory.Move(Share, off);
        try
        {
            await s.FlushAsync(Ct);
            Assert.NotNull(s.LastFlushError);
        }
        finally { Directory.Move(off, Share); }
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
    }

    [Fact]
    public async Task H1_VerifyDurable_IntactArchive_ConfirmsHash_AndUnknownHashIsNotConfirmed()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        Assert.Equal([sha], await Confirmed(s, sha, new string('a', 64), "xyz"));
        Assert.Equal((await s.GetArchiveIdAsync(Ct)), JsonDocument.Parse(File.ReadAllText(Path.Combine(Share, "format.json"))).RootElement.GetProperty("archiveId").GetString());
    }

    [Fact]
    public async Task H1_VerifyDurable_ShareGoneMidway_ConfirmsNothing_ThenRecovers()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        Assert.Single(await Confirmed(s, sha));

        var off = Share + "_off";
        Directory.Move(Share, off);
        try
        {
            Assert.Empty(await Confirmed(s, sha));
            Assert.Null(await s.GetArchiveIdAsync(Ct));
            Assert.True(await s.IsDurableAsync(sha, Ct));      // an outage alone does not make the cache forget
        }
        finally { Directory.Move(off, Share); }
        Assert.Single(await Confirmed(s, sha));
    }

    [Fact]
    public async Task H1_VerifyDurable_PackDeletedOnShare_NotConfirmed_AndStoredAgainOnNextPut()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        File.Delete(Assert.Single(Packs()));

        Assert.Empty(await Confirmed(s, sha));
        Assert.False(await s.IsDurableAsync(sha, Ct));         // the cache dropped it

        var again = await Put(s, Mail(50));
        Assert.False(again.WasDuplicate);                       // must be uploaded again
        await s.FlushAsync(Ct);
        Assert.Null(s.LastFlushError);
        Assert.Equal([sha], await Confirmed(s, sha));
        Assert.Equal(Mail(50), await ReadAll(s, sha));
        Assert.Single(Packs());
    }

    [Fact]
    public async Task H1_VerifyDurable_PackTruncatedOnShare_NotConfirmed()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        var pack = Assert.Single(Packs());
        using (var fs = new FileStream(pack, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length - 10);

        Assert.Empty(await Confirmed(s, sha));
        Assert.False(await s.IsDurableAsync(sha, Ct));
    }

    [Fact]
    public async Task H1_VerifyDurable_PackLength_IsRememberedAcrossRestart()
    {
        var (s, sha) = await ArchivedOne();
        await s.DisposeAsync();
        var pack = Assert.Single(Packs());
        using (var fs = new FileStream(pack, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length - 10);

        await using var s2 = NewStore();                         // new process: only the local cache is known
        Assert.True(await s2.IsDurableAsync(sha, Ct));
        Assert.Empty(await Confirmed(s2, sha));
    }

    [Fact]
    public async Task H1_VerifyDurable_JournalMissing_NotConfirmed()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        File.Delete(Assert.Single(JournalFiles()));

        Assert.Empty(await Confirmed(s, sha));
        Assert.False(await s.IsDurableAsync(sha, Ct));
    }

    [Fact]
    public async Task H1_VerifyDurable_ShareReplacedByEmptyFolder_SameStoreInstance_NothingConfirmed()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        Directory.Delete(Share, true);
        Directory.CreateDirectory(Share);                        // same path, empty

        Assert.Empty(await Confirmed(s, sha));
        Assert.False(await s.IsDurableAsync(sha, Ct));
        Assert.Null(await s.GetArchiveIdAsync(Ct));
    }

    // Product rename Mailtresor -> Mailgrove: the format identifier stays "mailtresor" (no format change); "mailgrove" is also accepted.
    [Theory]
    [InlineData("mailtresor")]
    [InlineData("mailgrove")]
    public async Task Rename_FormatIdentifier_OldAndNewAreAccepted(string identifier)
    {
        var (s, _) = await ArchivedOne();
        string archiveId;
        await using (s) archiveId = (await s.GetArchiveIdAsync(Ct))!;
        var formatPath = Path.Combine(Share, "format.json");
        File.WriteAllText(formatPath, File.ReadAllText(formatPath).Replace("\"format\": \"mailtresor\"", "\"format\": \"" + identifier + "\""));
        Assert.Contains("\"format\": \"" + identifier + "\"", File.ReadAllText(formatPath));

        await using var reopened = NewStore();
        Assert.Equal(archiveId, await reopened.GetArchiveIdAsync(Ct));
    }

    [Fact]
    public async Task Rename_FormatIdentifier_WrittenAsBeforeAndUnknownIsRejected()
    {
        var (s, _) = await ArchivedOne();
        await using (s) { }
        var formatPath = Path.Combine(Share, "format.json");
        Assert.Contains("\"format\": \"mailtresor\"", File.ReadAllText(formatPath));   // a new archive is written exactly like before the rename

        File.WriteAllText(formatPath, File.ReadAllText(formatPath).Replace("\"format\": \"mailtresor\"", "\"format\": \"fremd\""));
        await using var reopened = NewStore();
        Assert.Null(await reopened.GetArchiveIdAsync(Ct));   // unknown format: the archive is not recognised
    }

    [Fact]
    public async Task H1_VerifyDurable_ShareReplacedByOtherArchive_NothingConfirmed()
    {
        var (s, sha) = await ArchivedOne();
        await using var _ = s;
        var formatPath = Path.Combine(Share, "format.json");
        var text = File.ReadAllText(formatPath);
        var oldId = JsonDocument.Parse(text).RootElement.GetProperty("archiveId").GetString()!;
        File.WriteAllText(formatPath, text.Replace(oldId, Guid.NewGuid().ToString("D")));

        Assert.Empty(await Confirmed(s, sha));                   // conservative: the cache is rebuilt, confirmed on the next call
        Assert.Equal([sha], await Confirmed(s, sha));
    }

    [Fact]
    public async Task H1_RolledBackShare_MailIsArchivedAgain_AndOldPackNameIsNotReused()
    {
        var (s, shaA) = await ArchivedOne(60);
        await using var _ = s;
        var shaB = (await Put(s, Mail(61))).Sha256;
        await s.FlushAsync(Ct);
        Assert.Equal(2, Packs().Length);

        // rollback to the state after the first flush: second pack and its journal are gone, format.json stays
        var deletedPack = Packs()[1];
        File.Delete(deletedPack);
        File.Delete(JournalFiles().OrderBy(f => f, StringComparer.Ordinal).Last());

        Assert.Equal([shaA], await Confirmed(s, shaA, shaB));
        Assert.False(await s.IsDurableAsync(shaB, Ct));
        Assert.True(await s.IsDurableAsync(shaA, Ct));

        Assert.False((await Put(s, Mail(61))).WasDuplicate);
        await s.FlushAsync(Ct);
        Assert.Equal(2, Packs().Length);
        Assert.DoesNotContain(deletedPack, Packs());            // a dropped pack name is never reused
        Assert.Equal(new[] { shaA, shaB }.Order(StringComparer.Ordinal), (await Confirmed(s, shaA, shaB)).Order(StringComparer.Ordinal));
        Assert.Equal(Mail(61), await ReadAll(s, shaB));
    }

    // ------------------------------------------------------------ FX1 / M4: Verify does not hold the store gate

    [Fact]
    public async Task M4_Verify_RunningDeepCheck_DoesNotBlockOpenPutAndFlush()
    {
        var (s, sha) = await ArchivedOne(70);
        await using var _ = s;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        s.FaultHook = (stage, _) =>
        {
            if (stage != StoreStage.VerifyingPack) return;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        var verify = Task.Run(() => s.VerifyAsync(deep: true, Ct));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Verify did not reach the pack check");

            var open = ReadAll(s, sha);
            Assert.Same(open, await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(5))));
            Assert.Equal(Mail(70), await open);

            var put = Put(s, Mail(71));
            Assert.Same(put, await Task.WhenAny(put, Task.Delay(TimeSpan.FromSeconds(5))));
            Assert.True(await s.IsDurableAsync(sha, Ct));
        }
        finally
        {
            release.Set();
        }
        var report = await verify;
        Assert.True(report.Ok, string.Join("; ", report.Problems));
        Assert.Equal(1, report.PacksChecked);
    }

    [Fact]
    public async Task LoadTest_10000Mails_Of20KB()
    {
        const int count = 10_000;
        const int size = 20 * 1024;
        await using var s = NewStore(target: 64L * 1024 * 1024);
        var sw = Stopwatch.StartNew();
        var shas = new string[count];
        for (var i = 0; i < count; i++)
        {
            var r = await Put(s, Mail(1000 + i, size), Env(folder: "F" + i % 20, itemId: i.ToString()));
            shas[i] = r.Sha256;
        }
        var put = sw.Elapsed;

        sw.Restart();
        await s.FlushAsync(Ct);
        var flush = sw.Elapsed;
        Assert.Null(s.LastFlushError);

        var packFiles = Packs();
        var packBytes = packFiles.Sum(p => new FileInfo(p).Length);

        sw.Restart();
        var rnd = new Random(1);
        for (var i = 0; i < 1000; i++)
        {
            var idx = rnd.Next(count);
            Assert.Equal(Sha(Mail(1000 + idx, size)), Sha(await ReadAll(s, shas[idx])));
        }
        var open1000 = sw.Elapsed;

        sw.Restart();
        var deep = await s.VerifyAsync(true, Ct);
        var verify = sw.Elapsed;
        Assert.True(deep.Ok, string.Join("; ", deep.Problems.Take(3)));
        Assert.Equal(count, deep.MessagesChecked);

        sw.Restart();
        var n = 0;
        await foreach (var _ in s.ReadJournalAsync(Ct)) n++;
        var journal = sw.Elapsed;
        Assert.Equal(count, n);

        // cold start without local cache: rebuild lookup from journal
        await s.DisposeAsync();
        sw.Restart();
        await using var cold = NewStore(local: Path.Combine(_root, "local-cold"));
        Assert.True(await cold.IsDurableAsync(shas[0], Ct));
        var coldStart = sw.Elapsed;

        _out.WriteLine($"LOAD {count} mails x {size / 1024} KB ({(long)count * size / 1024 / 1024} MB raw), pack target 64 MB");
        _out.WriteLine($"  Put (hash+stage+seal): {put.TotalSeconds:F1} s  ({count / put.TotalSeconds:F0} mails/s)");
        _out.WriteLine($"  Flush (copy+readback+journal): {flush.TotalSeconds:F1} s");
        _out.WriteLine($"  Packs: {packFiles.Length}, {packBytes / 1024 / 1024} MB on share");
        _out.WriteLine($"  Open 1000 random mails: {open1000.TotalSeconds:F1} s");
        _out.WriteLine($"  Verify deep: {verify.TotalSeconds:F1} s");
        _out.WriteLine($"  ReadJournal ({n} events): {journal.TotalSeconds:F1} s");
        _out.WriteLine($"  Cold start (lookup from journal): {coldStart.TotalSeconds:F1} s");
    }
}
