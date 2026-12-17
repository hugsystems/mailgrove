using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Package S2: analysis of a new storage target before it is added (archive size, free space, time, existing archive).</summary>
public sealed class StorageAnalysisTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string A => _dir.Combine("a");
    private string B => _dir.Combine("b");
    private string C => _dir.Combine("c");
    private string Local => _dir.Combine("local");

    public StorageAnalysisTests()
    {
        foreach (var d in new[] { A, B, C, Local }) Directory.CreateDirectory(d);
    }

    public void Dispose() => _dir.Dispose();

    private static StoreTarget T(string id, string path) => new(id, id, path, true);

    private static StorageTarget S(string id, string path, bool required = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = path, Required = required };

    private AppSettings Settings() => new() { LocalDataDir = Local, Storages = [S("lokal", A), S("zweit", B)] };

    private async Task Archive(int from, int count, params StoreTarget[] targets)
    {
        await using var s = new ReplicatedArchiveStore(targets, Local, 20_000, "HOSTA");
        for (var i = from; i < from + count; i++)
        {
            var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Test {i}\r\n\r\n");
            var body = new byte[6000 - head.Length];
            new Random(i).NextBytes(body);
            using var ms = new MemoryStream(head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray());
            await s.PutAsync(new MessageEnvelope
            {
                AccountId = "acc", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
            }, ms, default);
        }
        await s.FlushAsync(default);
    }

    private static StorageTestReport Test(StorageTarget t, double? write = 100, double? read = 100) =>
        new(t, [new StorageTestStep("Reachable", StorageTestLevel.Ok, t.Path)], write, read, null, null, false);

    private static Func<string, DiskSpaceInfo?> Space(long free, long total = 1L << 40) => _ => new DiskSpaceInfo(free, total);

    private Task<StorageAnalysis> Analyze(StorageTarget candidate, StorageTestReport? test = null, Func<string, DiskSpaceInfo?>? space = null,
        AppSettings? settings = null) =>
        StorageAnalyzer.AnalyzeAsync(candidate, settings ?? Settings(), new NoCredentials(), test ?? Test(candidate), null, space ?? Space(1L << 40), default);

    private static string Snapshot(string dir) =>
        !Directory.Exists(dir) ? "" : string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => f[dir.Length..] + "|" + new FileInfo(f).Length));

    private sealed class NoCredentials : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }

    [Fact]
    public async Task EmptyTarget_IsNew_WithTheSizeOfTheArchive_AndTheEstimatedTime()
    {
        await Archive(1, 24, T("lokal", A), T("zweit", B));
        var candidate = S("neu", C);

        var a = await Analyze(candidate, Test(candidate, write: 50, read: 100));

        Assert.Equal(NewTargetState.New, a.State);
        Assert.True(a.CanAdd);
        Assert.True(a.CanCopy);
        Assert.Equal(24, a.ArchiveMessages);
        Assert.True(a.ArchivePacks > 1);
        Assert.True(a.ArchiveBytes > 0);
        Assert.Equal(a.ArchivePacks, a.MissingPacks);
        Assert.Equal(24, a.MissingMessages);
        Assert.Equal(a.ArchiveBytes, a.MissingBytes);
        // time = write + read back at the measured rates
        var mb = a.MissingBytes / (1024.0 * 1024.0);
        Assert.Equal(mb / 50 + mb / 100, a.EstimatedDuration!.Value.TotalSeconds, 3);
        Assert.Equal(50, a.WriteMegabytesPerSecond);
        Assert.True(a.EnoughSpace);
        Assert.Null(a.SpaceWarning);
    }

    [Fact]
    public async Task TargetWithTheSameArchive_IsCompleted_AndSaysHowManyPacksAreMissing()
    {
        await Archive(1, 24, T("lokal", A), T("zweit", B), T("neu", C));          // C has everything so far
        await Archive(100, 12, T("lokal", A), T("zweit", B));                    // newer packs: C was away
        var candidate = S("neu", C);

        var a = await Analyze(candidate);

        Assert.Equal(NewTargetState.ExistingArchive, a.State);
        Assert.True(a.CanAdd);
        Assert.True(a.CanCopy);
        Assert.Equal(36, a.ArchiveMessages);
        Assert.Equal(12, a.MissingMessages);
        Assert.InRange(a.MissingPacks, 1, a.ArchivePacks - 1);
        Assert.Contains("completed", a.Message);
        Assert.Contains($"{a.MissingPacks} archive files are missing", a.Message);
    }

    [Fact]
    public async Task TargetWithAForeignArchive_IsRefused_AndNothingIsWritten()
    {
        await Archive(1, 12, T("lokal", A), T("zweit", B));
        await using (var other = new PackArchiveStore(C, _dir.Combine("other-local"), 1 << 20, "PC7"))
        {
            using var ms = new MemoryStream(Encoding.ASCII.GetBytes("Message-ID: <fremd@x>\r\nSubject: fremd\r\n\r\nhallo"));
            await other.PutAsync(new MessageEnvelope
            {
                AccountId = "x", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml,
                Subject = "t", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
            }, ms, default);
            await other.FlushAsync(default);
        }
        var before = Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C);
        var candidate = S("neu", C);

        var a = await Analyze(candidate);

        Assert.Equal(NewTargetState.ForeignArchive, a.State);
        Assert.False(a.CanAdd);
        Assert.False(a.CanCopy);
        Assert.Contains("different", a.Message);
        Assert.Contains("Nothing is overwritten", a.Message);
        Assert.Equal(before, Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C));
    }

    [Fact]
    public async Task NotEnoughSpace_WarnsWithTenPercentReserve_AddingNeedsConfirmation_CopyingIsBlocked()
    {
        await Archive(1, 24, T("lokal", A), T("zweit", B));
        var candidate = S("neu", C);
        var probe = await Analyze(candidate);
        var needed = probe.MissingBytes;

        var tight = await Analyze(candidate, space: Space(free: (long)(needed * 1.05)));
        Assert.False(tight.EnoughSpace);
        Assert.True(tight.CanAdd);                              // only with explicit confirmation
        Assert.True(tight.RequiresConfirmationToAdd);
        Assert.False(tight.CanCopy);
        Assert.Contains("10%", tight.SpaceWarning);
        Assert.Equal((long)Math.Ceiling(needed * 1.10), tight.RequiredFreeBytes);

        var enough = await Analyze(candidate, space: Space(free: tight.RequiredFreeBytes));
        Assert.True(enough.EnoughSpace);                        // exactly the reserve is enough
        Assert.False(enough.RequiresConfirmationToAdd);
        Assert.True(enough.CanCopy);

        var justBelow = await Analyze(candidate, space: Space(free: tight.RequiredFreeBytes - 1));
        Assert.False(justBelow.EnoughSpace);
    }

    [Fact]
    public async Task UnknownFreeSpace_IsReported_AndDoesNotBlock()
    {
        await Archive(1, 12, T("lokal", A), T("zweit", B));

        var a = await Analyze(S("neu", C), space: _ => null);

        Assert.Null(a.FreeBytes);
        Assert.True(a.EnoughSpace);
        Assert.True(a.CanCopy);
        Assert.Contains("could not be read", a.SpaceWarning);
    }

    [Fact]
    public async Task UnreachableTarget_CannotBeAdded()
    {
        await Archive(1, 12, T("lokal", A), T("zweit", B));

        var a = await Analyze(S("neu", _dir.Combine("gibt-es-nicht")));

        Assert.Equal(NewTargetState.Unreachable, a.State);
        Assert.False(a.CanAdd);
        Assert.False(a.CanCopy);
        Assert.False(Directory.Exists(_dir.Combine("gibt-es-nicht")));          // the analysis creates nothing
    }

    [Fact]
    public async Task FolderWithForeignFiles_WarnsAndSuggestsASubfolder_ButMayBeAdded()
    {
        await Archive(1, 12, T("lokal", A), T("zweit", B));
        File.WriteAllText(Path.Combine(C, "urlaub.docx"), "x");

        var a = await Analyze(S("neu", C));

        Assert.Equal(NewTargetState.ForeignFiles, a.State);
        Assert.True(a.CanAdd);
        Assert.Equal(Path.Combine(C, "Mailgrove"), a.SuggestedPath);
        Assert.Contains("other files", a.Message);
        Assert.Equal(Path.Combine(C, "urlaub.docx"), Assert.Single(Directory.GetFileSystemEntries(C)));
    }

    [Fact]
    public async Task NoArchiveYet_NothingToCopy()
    {
        var a = await Analyze(S("neu", C));

        Assert.Equal(NewTargetState.New, a.State);
        Assert.True(a.CanAdd);
        Assert.False(a.CanCopy);
        Assert.Equal(0, a.MissingPacks);
        Assert.Contains("nothing to copy yet", a.Message);
    }

    [Fact]
    public async Task WithoutMeasuredRates_NoTimeIsGuessed_AndTheMeasurementIsRequestedWhenGiven()
    {
        await Archive(1, 12, T("lokal", A), T("zweit", B));
        var candidate = S("neu", C);

        var none = await StorageAnalyzer.AnalyzeAsync(candidate, Settings(), new NoCredentials(), null, null, Space(1L << 40), default);
        Assert.Null(none.EstimatedDuration);
        Assert.Null(none.WriteMegabytesPerSecond);

        var measured = await StorageAnalyzer.AnalyzeAsync(candidate, Settings(), new NoCredentials(), null,
            (t, _) => Task.FromResult<StorageTestReport?>(Test(t, 20, 40)), Space(1L << 40), default);
        Assert.Equal(20, measured.WriteMegabytesPerSecond);
        Assert.NotNull(measured.EstimatedDuration);
    }

    [Fact]
    public async Task Analysis_NeverWritesToAnyTarget()
    {
        await Archive(1, 24, T("lokal", A), T("zweit", B));
        var before = Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C);

        await Analyze(S("neu", C));

        Assert.Equal(before, Snapshot(A) + "#" + Snapshot(B) + "#" + Snapshot(C));
    }

    [Fact]
    public void DiskSpace_OfAnExistingAndAMissingSubfolder_ComesFromTheNearestExistingParent()
    {
        var real = DiskSpace.TryGet(Path.GetTempPath());
        Assert.NotNull(real);
        Assert.True(real!.FreeBytes > 0);
        Assert.True(real.TotalBytes >= real.FreeBytes);

        var below = DiskSpace.TryGet(Path.Combine(Path.GetTempPath(), "gibt-es-nicht-" + Guid.NewGuid().ToString("N"), "und", "tiefer"));
        Assert.NotNull(below);
    }
}
