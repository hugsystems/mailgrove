using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>Package S2: copy status per target for the settings page (quick: journal and pack list, free space).</summary>
public sealed class StorageCopyStatusTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string A => _dir.Combine("a");
    private string B => _dir.Combine("b");
    private string Local => _dir.Combine("local");

    public StorageCopyStatusTests()
    {
        foreach (var d in new[] { A, B, Local }) Directory.CreateDirectory(d);
    }

    public void Dispose() => _dir.Dispose();

    private static StorageTarget S(string id, string path, bool enabled = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = path, Enabled = enabled };

    private async Task Archive(params StoreTarget[] targets)
    {
        await using var s = new ReplicatedArchiveStore(targets, Local, 20_000, "HOSTA");
        for (var i = 1; i <= 12; i++)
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

    private sealed class NoCredentials : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }

    [Fact]
    public async Task ReportsEveryEnabledTarget_WithItsContentAndTheFreeSpace()
    {
        await Archive(new StoreTarget("a", "a", A, true));        // B is new
        var settings = new AppSettings { LocalDataDir = Local, Storages = [S("a", A), S("b", B), S("usb", _dir.Combine("usb"), enabled: false)] };
        Directory.CreateDirectory(B);
        using var connections = new StorageConnections(new NoCredentials());

        var infos = await StorageCopyStatus.GetAsync(settings, connections, _ => new DiskSpaceInfo(5_000_000, 10_000_000), default);

        Assert.Equal(["a", "b"], infos.Select(i => i.State.Target.Id).ToArray());       // the disabled one has no copy state
        var a = infos[0];
        Assert.True(a.State.Complete);
        Assert.Equal(12, a.State.Messages);
        Assert.True(a.State.Bytes > 0);
        Assert.Equal(5_000_000, a.Space!.FreeBytes);
        var b = infos[1];
        Assert.False(b.State.Complete);
        Assert.Equal(0, b.State.Messages);
        Assert.Equal(12, b.State.TotalMessages);
        Assert.Equal(a.State.Packs, b.State.MissingPacks);
    }

    [Fact]
    public async Task UnreachableTarget_IsMarked_AndDoesNotHideTheOthers()
    {
        await Archive(new StoreTarget("a", "a", A, true));
        var settings = new AppSettings { LocalDataDir = Local, Storages = [S("a", A), S("weg", _dir.Combine("weg"))] };
        using var connections = new StorageConnections(new NoCredentials());

        var infos = await StorageCopyStatus.GetAsync(settings, connections, null, default);

        Assert.True(infos.Single(i => i.State.Target.Id == "a").State.Complete);
        var weg = infos.Single(i => i.State.Target.Id == "weg");
        Assert.False(weg.State.Reachable);
        Assert.Null(weg.Space);
    }

    [Fact]
    public async Task ReadingTheStatus_WritesNothingToTheTargets()
    {
        await Archive(new StoreTarget("a", "a", A, true));
        Directory.CreateDirectory(B);
        string Snap(string d) => string.Join("|", Directory.GetFiles(d, "*", SearchOption.AllDirectories).Select(f => f + new FileInfo(f).Length).Order());
        var before = Snap(A) + "#" + Snap(B);
        var settings = new AppSettings { LocalDataDir = Local, Storages = [S("a", A), S("b", B)] };
        using var connections = new StorageConnections(new NoCredentials());

        await StorageCopyStatus.GetAsync(settings, connections, null, default);
        await StorageCopyStatus.GetAsync(settings, connections, null, default);

        Assert.Equal(before, Snap(A) + "#" + Snap(B));
    }

    [Fact]
    public async Task NoActiveTarget_IsAnEmptyList()
    {
        using var connections = new StorageConnections(new NoCredentials());
        var infos = await StorageCopyStatus.GetAsync(new AppSettings { LocalDataDir = Local, Storages = [S("x", A, enabled: false)] }, connections, null, default);
        Assert.Empty(infos);
    }
}
