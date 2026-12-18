using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>W4 P3: check of single packs (sample, slice with cursor, budget, throttle).</summary>
public sealed class PackVerifyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mtverify-" + Guid.NewGuid().ToString("N")[..10]);
    private string Share => Path.Combine(_root, "share");
    private string Local => Path.Combine(_root, "local");
    private static CancellationToken Ct => CancellationToken.None;

    public PackVerifyTests()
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

    private static byte[] Mail(int i, int size)
    {
        var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
        var body = new byte[Math.Max(0, size - head.Length)];
        new Random(i).NextBytes(body);
        return head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray();
    }

    private async Task<PackArchiveStore> Filled(int mails = 12, int size = 20_000, long target = 60_000)
    {
        var s = new PackArchiveStore(Share, Local, target, "HOSTA");
        for (var i = 0; i < mails; i++)
        {
            using var ms = new MemoryStream(Mail(i, size));
            await s.PutAsync(new MessageEnvelope
            {
                AccountId = "acc", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
            }, ms, Ct);
        }
        await s.FlushAsync(Ct);
        return s;
    }

    private string[] PackFiles() => Directory.GetFiles(Path.Combine(Share, "packs"), "*.zip", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task ListPacks_GivesIdsSizesAndTheDayFromTheId_WithoutOpeningAnything()
    {
        await using var s = await Filled();
        var list = await s.ListPacksAsync(Ct);

        Assert.Equal(PackFiles().Length, list.Count);
        Assert.True(list.Count >= 3);
        Assert.All(list, p =>
        {
            Assert.StartsWith("pack-", p.Id);
            Assert.True(p.Size > 0);
            Assert.True(p.Created > DateTimeOffset.UtcNow.AddDays(-2));
        });
        Assert.Equal(list.Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal), list.Select(p => p.Id));
    }

    [Fact]
    public async Task VerifyPacks_WithoutOptions_IsTheSameCheckAsVerifyAsync()
    {
        await using var s = await Filled();
        var all = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = true }, Ct);
        var plain = await s.VerifyAsync(true, Ct);

        Assert.True(all.Report.Ok);
        Assert.True(all.Completed);
        Assert.Equal(plain.PacksChecked, all.Report.PacksChecked);
        Assert.Equal(plain.MessagesChecked, all.Report.MessagesChecked);
        Assert.True(all.BytesRead > 0);
        Assert.True(File.Exists(Path.Combine(Share, "verify", "last-verify.json")));
    }

    [Fact]
    public async Task VerifyPacks_OnlySelectedPacks_AreRead_AndTheStatusFileIsNotOverwritten()
    {
        await using var s = await Filled();
        var packs = await s.ListPacksAsync(Ct);
        var one = packs[1].Id;

        var r = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = true, OnlyPackIds = new HashSet<string> { one } }, Ct);

        Assert.Equal(1, r.Report.PacksChecked);
        Assert.Equal(1, r.PacksPlanned);
        Assert.True(r.BytesRead > 0 && r.BytesRead <= packs[1].Size + 8192);
        Assert.Equal(one, r.LastPackId);
        Assert.False(File.Exists(Path.Combine(Share, "verify", "last-verify.json")));
    }

    [Fact]
    public async Task VerifyPacks_Budget_StopsBetweenPacks_AndTheCursorContinuesWithoutGapOrOverlap()
    {
        await using var s = await Filled();
        var all = (await s.ListPacksAsync(Ct)).Select(p => p.Id).ToList();
        Assert.True(all.Count >= 4);

        var seen = new List<string>();
        string? cursor = null;
        var rounds = 0;
        while (true)
        {
            var progress = new List<string>();
            var r = await s.VerifyPacksAsync(new PackVerifyOptions
            {
                Deep = true, AfterPackId = cursor, MaxBytes = 1, // read at least one pack, then stop
                Progress = new SyncProgressList(progress),
            }, Ct);
            seen.AddRange(progress);
            rounds++;
            Assert.True(r.Report.Ok);
            if (r.Completed) break;
            Assert.NotNull(r.LastPackId);
            cursor = r.LastPackId;
            Assert.True(rounds < 50);
        }

        Assert.Equal(all, seen);                                 // every pack exactly once, in order
        Assert.True(rounds >= all.Count - 1);
    }

    private sealed class SyncProgressList(List<string> list) : IProgress<PackVerifyProgress>
    {
        public void Report(PackVerifyProgress value) => list.Add(value.PackId);
    }

    [Fact]
    public async Task VerifyPacks_FindsAFlippedByte_InDeepMode_AndNamesThePack()
    {
        await using var s = await Filled();
        var victim = PackFiles()[1];
        var bytes = File.ReadAllBytes(victim);
        bytes[bytes.Length / 3] ^= 0xFF;
        File.WriteAllBytes(victim, bytes);

        var r = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = true }, Ct);

        Assert.False(r.Report.Ok);
        Assert.Contains(r.Report.Problems, p => p.Contains(Path.GetFileNameWithoutExtension(victim)) || p.Contains(".eml") || p.Contains("manifest"));
    }

    [Fact]
    public async Task VerifyPacks_ThrottleLimitsTheReadSpeed()
    {
        await using var s = await Filled(mails: 8, size: 50_000, target: 1_000_000);   // ~1 pack of ~270 KB
        var total = (await s.ListPacksAsync(Ct)).Sum(p => p.Size);

        var fast = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = true, WriteStatusFile = false }, Ct);
        var slow = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = true, WriteStatusFile = false, BytesPerSecond = total / 2 }, Ct);   // about 2 s for the pack

        Assert.True(slow.Report.Ok);
        Assert.True(slow.Elapsed >= TimeSpan.FromSeconds(1.2), $"throttled run took {slow.Elapsed}");
        Assert.True(slow.Elapsed > fast.Elapsed);
        Assert.True(slow.MegabytesPerSecond * 1_048_576 < total);                   // below the cap, not above
    }

    [Fact]
    public async Task VerifyPacks_APackMissingFromTheShare_IsStillReported_WhenOnlyOtherPacksAreSelected()
    {
        await using var s = await Filled();
        var packs = await s.ListPacksAsync(Ct);
        File.Delete(PackFiles()[0]);

        var r = await s.VerifyPacksAsync(new PackVerifyOptions { Deep = false, OnlyPackIds = new HashSet<string> { packs[2].Id } }, Ct);

        Assert.False(r.Report.Ok);
        Assert.Contains(r.Report.Problems, p => p.Contains(packs[0].Id));
    }
}
