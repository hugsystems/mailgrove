using System.Net;
using System.Net.Sockets;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>Package A3, the wiring around an IMAP storage target that needs no server: ordering, preparation, status, "add target" analysis, store creation.</summary>
public sealed class ImapStorageWiringTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-a3-wire-" + Guid.NewGuid().ToString("N")[..8]);

    public ImapStorageWiringTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Creds(Dictionary<string, (string, string)>? items = null) : ICredentialStore
    {
        private readonly Dictionary<string, (string User, string Secret)> _items = items?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new();
        public (string User, string Secret)? Read(string target) => _items.TryGetValue(target, out var v) ? v : null;
        public void Write(string target, string user, string secret) => _items[target] = (user, secret);
        public void Delete(string target) => _items.Remove(target);
    }

    private static int ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private StorageTarget Local(string id = "lokal", bool required = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = Path.Combine(_dir, id), Required = required };

    private static StorageTarget Imap(int port, string id = "nas", bool required = false, string credential = "Mailgrove/nas") =>
        StorageTarget.CreateImap(id, "NAS", "127.0.0.1", credential, "ich", port, ssl: false, required: required);

    [Fact]
    public void Order_PackTargetsFirst_LocalBeforeShare_ImapLast()
    {
        var share = new StorageTarget { Id = "share", DisplayName = "share", Kind = StorageKind.SmbShare, Path = @"\\nas\a" };
        var ordered = StoreTargets.Order([Imap(993), share, Local()]);
        Assert.Equal(["lokal", "share", "nas"], ordered.Select(t => t.Id).ToArray());
    }

    [Fact]
    public void ToStoreTarget_ImapCarriesConnectionData_PasswordOnlyThroughTheCredentialStore()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "geheim") });
        var t = StoreTargets.ToStoreTarget(Imap(1143) with { ImapBaseFolder = "Archiv/Mailgrove" }, creds);
        Assert.True(t.IsImap);
        Assert.Equal("127.0.0.1", t.Imap!.Host);
        Assert.Equal(1143, t.Imap.Port);
        Assert.Equal("Archiv/Mailgrove", t.Imap.BaseFolder);
        Assert.Equal(("ich", "geheim"), t.Imap.Credentials());
        Assert.DoesNotContain("geheim", t.Path);
        Assert.DoesNotContain("geheim", t.ToString());
        Assert.False(StoreTargets.ToStoreTarget(Local(), creds).IsImap);
    }

    [Fact]
    public void AccountNames_UseTheDisplayName_FallBackToTheId()
    {
        var names = StoreTargets.AccountNames(new AppSettings
        {
            Accounts = [new AccountSettings { Id = "buero", DisplayName = "Büro Müller", Kind = SourceKind.Imap }],
        });
        Assert.Equal("Büro Müller", names("buero"));
        Assert.Equal("unbekannt", names("unbekannt"));
    }

    [Fact]
    public void Prepare_Imap_ChecksSettingsAndStoredLogin_NoFolderIsCreated()
    {
        var withLogin = new StorageConnections(new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") }), exists: _ => throw new InvalidOperationException("no folder check for IMAP"));
        Assert.True(withLogin.PrepareOne(Imap(993), createFolder: true).Ready);

        var noLogin = new StorageConnections(new Creds(), exists: _ => false).PrepareOne(Imap(993));
        Assert.False(noLogin.Ready);
        Assert.Contains("sign-in details", noLogin.Message);

        var badHost = new StorageConnections(new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") }), exists: _ => false).PrepareOne(Imap(993) with { ImapHost = "imap://nas" });
        Assert.False(badHost.Ready);
        Assert.Contains("server name", badHost.Message);
    }

    [Fact]
    public void CheckReachable_Imap_ReportsAnUnreachableServerInPlainLanguage()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "pw-geheim-4711") });
        using var connections = new StorageConnections(creds, exists: _ => true);
        var r = connections.CheckReachable(Imap(ClosedPort()), TimeSpan.FromSeconds(10));
        Assert.False(r.Ready);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
        Assert.DoesNotContain("pw-geheim-4711", r.Message);
    }

    [Fact]
    public void StorageProbe_ImapAloneIsNeverEnoughToStartARun()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") });
        using var connections = new StorageConnections(creds, exists: _ => true);
        var onlyImap = new AppSettings { LocalDataDir = _dir, Storages = [Imap(ClosedPort())] };
        Assert.False(StorageProbe.AnyReachable(onlyImap, connections, TimeSpan.FromSeconds(10)));
        Assert.False(StorageProbe.AnyPathReachable(onlyImap, TimeSpan.FromSeconds(2)));
        Assert.Contains("No storage location is active", RunCoordinator.NoStorageReachableText(onlyImap));

        Directory.CreateDirectory(Path.Combine(_dir, "lokal"));
        var both = new AppSettings { LocalDataDir = _dir, Storages = [Local(), Imap(ClosedPort())] };
        Assert.True(StorageProbe.AnyPathReachable(both, TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("imap://", RunCoordinator.NoStorageReachableText(both));
    }

    [Fact]
    public async Task CreateStore_WithOnlyAnImapTarget_FailsWithAClearMessage_ViewIsNull()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") });
        var settings = new AppSettings { LocalDataDir = _dir, Storages = [Imap(ClosedPort(), required: true)] };
        var ex = Assert.Throws<InvalidOperationException>(() => RealBackend.CreateStore(settings, creds));
        Assert.Contains("IMAP-only archive", ex.Message);
        Assert.Null(RealBackend.CreateView(settings, credentials: creds));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task CreateStore_LocalPlusUnreachableImap_FlushSucceedsWithAWarning_RequiredImapBlocksDurability()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") });
        var warnings = new List<string>();
        var settings = new AppSettings { LocalDataDir = Path.Combine(_dir, "data"), Storages = [Local(), Imap(ClosedPort(), required: true)] };
        await using var store = RealBackend.CreateReplicatedStore(settings, creds, warnings.Add);

        var raw = System.Text.Encoding.ASCII.GetBytes("Message-ID: <1@t>\r\nSubject: s\r\n\r\nkörper");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raw)).ToLowerInvariant();
        await store.PutAsync(new MessageEnvelope
        {
            AccountId = "konto", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = "1:1", Format = MessageFormat.Eml,
            Date = DateTimeOffset.UtcNow, Size = raw.Length,
        }, new MemoryStream(raw), default);
        await store.FlushAsync(default);                                   // does not throw: the local target holds the mail

        Assert.Single(warnings);
        Assert.Contains("IMAP", warnings[0]);
        Assert.False(await store.IsDurableAsync(sha, default));            // required IMAP target did not confirm: no deleting in the source
        Assert.Empty(await store.VerifyDurableOnShareAsync([sha], default));
    }

    [Fact]
    public async Task Analyze_ImapCandidate_NeedsAPackTarget_UnreachableServerIsReportedNotAdded()
    {
        var creds = new Creds(new() { ["Mailgrove/nas"] = ("ich", "x") });
        var candidate = Imap(ClosedPort());

        var none = await StorageAnalyzer.AnalyzeAsync(candidate, new AppSettings { LocalDataDir = _dir }, creds, null, null, _ => null, default);
        Assert.False(none.CanAdd);
        Assert.Contains("local folder", none.Message);

        Directory.CreateDirectory(Path.Combine(_dir, "lokal"));
        var down = await StorageAnalyzer.AnalyzeAsync(candidate, new AppSettings { LocalDataDir = _dir, Storages = [Local()] }, creds, null, null, _ => null, default);
        Assert.Equal(NewTargetState.Unreachable, down.State);
        Assert.False(down.CanAdd);
        Assert.False(string.IsNullOrWhiteSpace(down.Message));

        var invalid = await StorageAnalyzer.AnalyzeAsync(candidate with { ImapHost = "" }, new AppSettings { LocalDataDir = _dir, Storages = [Local()] }, creds, null, null, _ => null, default);
        Assert.False(invalid.CanAdd);
        Assert.Contains("host", invalid.Message);
    }
}
