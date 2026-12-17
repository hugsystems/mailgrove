using System.Text;
using Mailgrove.Agent;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.Engine.Tests;

/// <summary>Package S1: SMB connection with stored credentials, error texts, storage test, multi-target runs.</summary>
public class SmbErrorTextTests
{
    [Theory]
    [InlineData(1326, "Sign-in failed")]
    [InlineData(1219, "other sign-in details")]
    [InlineData(53, "network path")]
    [InlineData(67, "share")]
    [InlineData(5, "denied")]
    [InlineData(86, "password")]
    public void KnownCodes_AreTranslated(int code, string expected)
    {
        var text = SmbErrors.Translate(code, @"\\nas\archiv");
        Assert.Contains(expected, text);
        Assert.DoesNotContain("Windows error", text);
    }

    [Fact]
    public void Code1219_ExplainsHowToResolveIt() =>
        Assert.Contains("net use", SmbErrors.Translate(1219, @"\\nas\archiv"));

    [Fact]
    public void PathNotFoundTexts_NameThePath()
    {
        Assert.Contains(@"\\nas\archiv", SmbErrors.Translate(53, @"\\nas\archiv"));
        Assert.Contains(@"\\nas\archiv", SmbErrors.Translate(67, @"\\nas\archiv"));
    }

    [Fact]
    public void UnknownCode_FallsBackToTheWindowsMessageWithTheCode()
    {
        var text = SmbErrors.Translate(31337, @"\\nas\archiv");
        Assert.Contains("31337", text);
    }
}

public class StorageConnectionsTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class FakeSmb : ISmbApi
    {
        public List<(string Root, string? User, string? Password)> Added { get; } = [];
        public List<string> Cancelled { get; } = [];
        public int ResultCode { get; set; }
        public Action<string>? OnConnected { get; set; }

        public int AddConnection(string shareRoot, string? user, string? password)
        {
            Added.Add((shareRoot, user, password));
            if (ResultCode == 0) OnConnected?.Invoke(shareRoot);
            return ResultCode;
        }

        public int CancelConnection(string shareRoot)
        {
            Cancelled.Add(shareRoot);
            return 0;
        }
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        public Dictionary<string, (string User, string Secret)> Items { get; } = new();
        public (string User, string Secret)? Read(string target) => Items.TryGetValue(target, out var v) ? v : null;
        public void Write(string target, string user, string secret) => Items[target] = (user, secret);
        public void Delete(string target) => Items.Remove(target);
    }

    private const string Root = @"\\nas\archiv";
    private const string Path = @"\\nas\archiv\mailgrove";

    private static StorageTarget Smb(string? credential = "Mailgrove/storage/nas", string path = Path) => new()
    {
        Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = path, CredentialTarget = credential,
    };

    [Fact]
    public void ShareRoot_IsServerAndShare()
    {
        Assert.Equal(@"\\nas\archiv", StorageConnections.ShareRoot(@"\\nas\archiv\a\b"));
        Assert.Equal(@"\\nas\archiv", StorageConnections.ShareRoot(@"\\nas\archiv"));
        Assert.Equal(@"\\nas\archiv", StorageConnections.ShareRoot(@"\\nas/archiv/a"));
        Assert.Null(StorageConnections.ShareRoot(@"\\nas"));
        Assert.Null(StorageConnections.ShareRoot(@"C:\x"));
    }

    [Fact]
    public void Connects_WithoutDriveLetter_UsingTheStoredCredentials_AndDropsOnlyWhatItConnected()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var smb = new FakeSmb { OnConnected = root => { existing.Add(root); existing.Add(Path); } };
        var creds = new MemoryCredentials();
        creds.Write("Mailgrove/storage/nas", @"DOM\carla", "geheim!");

        StoragePreparation prep;
        using (var c = new StorageConnections(creds, smb, existing.Contains))
        {
            prep = c.PrepareOne(Smb());
            Assert.True(prep.Ready, prep.Message);
            Assert.Equal([(Root, @"DOM\carla", "geheim!")], smb.Added);
            Assert.Equal([Root], c.Established);
            Assert.Empty(smb.Cancelled);                      // still in use
        }
        Assert.Equal([Root], smb.Cancelled);                   // dropped when the run ends
    }

    [Fact]
    public void AnExistingWindowsConnection_IsUsedAsItIs_NeverTouchedNorDropped()
    {
        var smb = new FakeSmb();
        var creds = new MemoryCredentials();
        creds.Write("Mailgrove/storage/nas", "u", "p");
        using (var c = new StorageConnections(creds, smb, p => true))   // the share already answers
        {
            Assert.True(c.PrepareOne(Smb()).Ready);
            Assert.Empty(smb.Added);
            Assert.Empty(c.Established);
        }
        Assert.Empty(smb.Cancelled);
    }

    [Fact]
    public void SmbWithoutCredentialTarget_UsesTheWindowsLogon_NoConnectionIsMade()
    {
        var smb = new FakeSmb();
        using var c = new StorageConnections(new MemoryCredentials(), smb, p => true);

        Assert.True(c.PrepareOne(Smb(credential: null)).Ready);
        Assert.Empty(smb.Added);
    }

    [Theory]
    [InlineData(1326, "Sign-in failed")]
    [InlineData(1219, "other sign-in details")]
    [InlineData(53, "was not found")]
    public void ConnectionErrors_BecomePlainMessages_WithoutThePassword(int code, string expected)
    {
        var smb = new FakeSmb { ResultCode = code };
        var creds = new MemoryCredentials();
        creds.Write("Mailgrove/storage/nas", "carla", "supergeheim");
        using var c = new StorageConnections(creds, smb, p => false);

        var prep = c.PrepareOne(Smb());

        Assert.False(prep.Ready);
        Assert.Contains(expected, prep.Message);
        Assert.DoesNotContain("supergeheim", prep.Message);
        Assert.Empty(c.Established);
    }

    [Fact]
    public void MissingCredentialEntry_IsReported()
    {
        using var c = new StorageConnections(new MemoryCredentials(), new FakeSmb(), p => false);

        var prep = c.PrepareOne(Smb());

        Assert.False(prep.Ready);
        Assert.Contains("Credential Manager", prep.Message);
    }

    [Fact]
    public void FailedTargets_AreNotRetriedImmediately()
    {
        var reachable = false;
        var smb = new FakeSmb();
        var creds = new MemoryCredentials();
        creds.Write("Mailgrove/storage/nas", "u", "p");
        using var c = new StorageConnections(creds, smb, p => reachable);
        Assert.False(c.PrepareOne(Smb()).Ready);

        reachable = true;
        c.RetryFailed();                                   // within 30 s: not yet
        Assert.Single(smb.Added);
    }

    [Fact]
    public void LocalFolder_IsCreated_ShareFolderOnlyIfItsParentExists()
    {
        using var c = new StorageConnections(new MemoryCredentials(), new FakeSmb());
        var local = _dir.Combine("a", "b", "archiv");
        Assert.True(c.PrepareOne(new StorageTarget { Id = "l", DisplayName = "L", Kind = StorageKind.LocalFolder, Path = local }).Ready);
        Assert.True(Directory.Exists(local));

        var parent = _dir.Combine("share-root");
        Directory.CreateDirectory(parent);
        var below = Path_(parent, "mailgrove");
        Assert.True(c.PrepareOne(new StorageTarget { Id = "s", DisplayName = "S", Kind = StorageKind.SmbShare, Path = below }).Ready);
        Assert.True(Directory.Exists(below));

        var gone = _dir.Combine("no-server", "share", "mailgrove");
        var prep = c.PrepareOne(new StorageTarget { Id = "g", DisplayName = "G", Kind = StorageKind.SmbShare, Path = gone });
        Assert.False(prep.Ready);
        Assert.False(Directory.Exists(_dir.Combine("no-server")));   // nothing created on the way
    }

    [Fact]
    public void CheckOnly_DoesNotCreateAFolder()
    {
        using var c = new StorageConnections(new MemoryCredentials(), new FakeSmb());
        var local = _dir.Combine("not-yet");

        var prep = c.PrepareOne(new StorageTarget { Id = "l", DisplayName = "L", Kind = StorageKind.LocalFolder, Path = local }, createFolder: false);

        Assert.False(prep.Ready);
        Assert.False(Directory.Exists(local));
    }

    private static string Path_(string a, string b) => System.IO.Path.Combine(a, b);
}

public class StorageTesterTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class NoCredentials : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }

    private static StorageTarget Local(string path) => new() { Id = "l", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = path };

    private static StorageTestOptions Small => new() { ThroughputMegabytes = 4, LatencyFiles = 5 };

    [Fact]
    public async Task LocalFolder_AllStepsPass_ValuesAreMeasured_AndNothingIsLeftBehind()
    {
        var path = _dir.Combine("target");
        Directory.CreateDirectory(path);
        var progress = new List<StorageTestProgress>();

        var r = await StorageTester.RunAsync(Local(path), new NoCredentials(), Small, new SyncProgress<StorageTestProgress>(progress.Add), default);

        Assert.True(r.Ok, string.Join("\n", r.Steps.Select(s => $"{s.Symbol} {s.Name}: {s.Detail}")));
        var names = r.Steps.Select(s => s.Name).ToList();
        Assert.Contains("Reachable", names);
        Assert.Contains("Create folder", names);
        Assert.Contains("Write file", names);
        Assert.Contains("Read back and checksum", names);
        Assert.Contains("Rename (atomic)", names);
        Assert.Contains("Delete", names);
        Assert.Contains("Free space", names);
        Assert.Contains(names, n => n.StartsWith("Latency (5 files", StringComparison.Ordinal));
        Assert.Contains(names, n => n.StartsWith("Throughput (4 MB)", StringComparison.Ordinal));
        Assert.All(r.Steps.Where(s => s.Name != "Free space"), s => Assert.Equal(StorageTestLevel.Ok, s.Level));
        Assert.True(r.WriteMegabytesPerSecond > 0);
        Assert.True(r.ReadMegabytesPerSecond > 0);
        Assert.Contains("first time takes about", r.Assessment);
        Assert.NotEmpty(progress);
        Assert.Equal(1.0, progress.Max(p => p.Fraction), 2);
        Assert.Empty(Directory.GetFileSystemEntries(path));          // the test folder is gone again
    }

    [Fact]
    public async Task Steps_HaveCheckMarks_AndMeasurementsInTheirDetails()
    {
        var path = _dir.Combine("target");
        var r = await StorageTester.RunAsync(Local(path), new NoCredentials(), Small, null, default);

        Assert.All(r.Steps, s => Assert.Contains(s.Symbol, new[] { "✓", "!", "✗" }));
        Assert.Contains("MB/s", r.Steps.Single(s => s.Name.StartsWith("Throughput", StringComparison.Ordinal)).Detail);
        Assert.Contains("ms", r.Steps.Single(s => s.Name.StartsWith("Latency", StringComparison.Ordinal)).Detail);
        Assert.Contains("GB", r.Steps.Single(s => s.Name == "Free space").Detail);
    }

    [Fact]
    public async Task FolderWithForeignFiles_WarnsAndSuggestsAnOwnSubfolder_ForeignFilesStayUntouched()
    {
        var path = _dir.Combine("target");
        Directory.CreateDirectory(path);
        var foreign = Path.Combine(path, "urlaub.jpg");
        File.WriteAllText(foreign, "bild");
        Directory.CreateDirectory(Path.Combine(path, "Fremder Ordner"));

        var r = await StorageTester.RunAsync(Local(path), new NoCredentials(), Small, null, default);

        var step = r.Steps.Single(s => s.Name == "Folder content");
        Assert.Equal(StorageTestLevel.Warning, step.Level);
        Assert.Contains("The folder contains other files. Use a subfolder of its own?", step.Detail);
        Assert.Equal(Path.Combine(path, "Mailgrove"), r.SuggestedPath);
        Assert.True(r.Ok);                                           // a warning does not fail the test
        Assert.Equal("bild", File.ReadAllText(foreign));
        Assert.True(Directory.Exists(Path.Combine(path, "Fremder Ordner")));
        Assert.Equal(2, Directory.GetFileSystemEntries(path).Length);
    }

    [Fact]
    public async Task FolderWithAnArchive_IsNotForeign()
    {
        var path = _dir.Combine("target");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "format.json"), "{}");
        File.WriteAllText(Path.Combine(path, "README.txt"), "x");

        var r = await StorageTester.RunAsync(Local(path), new NoCredentials(), Small, null, default);

        Assert.Equal(StorageTestLevel.Ok, r.Steps.Single(s => s.Name == "Folder content").Level);
        Assert.Null(r.SuggestedPath);
        Assert.Equal(2, Directory.GetFileSystemEntries(path).Length);
    }

    [Fact]
    public async Task Cancel_DuringThroughput_RemovesTheTestFolderCompletely()
    {
        var path = _dir.Combine("target");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "meins.txt"), "bleibt");
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<StorageTestProgress>(p => { if (p.Phase == "Schreiben" && p.Fraction > 0.1) cts.Cancel(); });

        var r = await StorageTester.RunAsync(Local(path), new NoCredentials(), new StorageTestOptions { ThroughputMegabytes = 64, LatencyFiles = 2 }, progress, cts.Token);

        Assert.True(r.Cancelled);
        Assert.False(r.Ok);
        Assert.Equal([Path.Combine(path, "meins.txt")], Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public async Task Unreachable_IsReportedAsFailed_WithoutCreatingAnything()
    {
        var path = _dir.Combine("no-server", "share", "x");
        var target = new StorageTarget { Id = "n", DisplayName = "N", Kind = StorageKind.SmbShare, Path = path };

        var r = await StorageTester.RunAsync(target, new NoCredentials(), Small, null, default);

        Assert.False(r.Ok);
        Assert.Equal("Reachable", r.Steps[0].Name);
        Assert.Equal(StorageTestLevel.Failed, r.Steps[0].Level);
        Assert.Single(r.Steps);
        Assert.False(Directory.Exists(_dir.Combine("no-server")));
    }

    [Fact]
    public async Task LogonFailure_ShowsTheTranslatedWindowsError()
    {
        var target = new StorageTarget { Id = "n", DisplayName = "N", Kind = StorageKind.SmbShare, Path = @"\\localhost-nonexistent-host\share\x", CredentialTarget = "t" };
        var creds = new MemoryCredentialsFor("t", "u", "pw");

        var r = await StorageTester.RunAsync(target, creds, Small, null, default, new FailingSmb(1326));

        Assert.False(r.Ok);
        Assert.Equal("Reachable and sign-in", r.Steps[0].Name);
        Assert.Contains("user name or password", r.Steps[0].Detail);
        Assert.DoesNotContain("pw", r.Steps[0].Detail);
    }

    private sealed class FailingSmb(int code) : ISmbApi
    {
        public int AddConnection(string shareRoot, string? user, string? password) => code;
        public int CancelConnection(string shareRoot) => 0;
    }

    private sealed class MemoryCredentialsFor(string target, string user, string secret) : ICredentialStore
    {
        public (string User, string Secret)? Read(string t) => t == target ? (user, secret) : null;
        public void Write(string t, string u, string s) { }
        public void Delete(string t) { }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}

public class StorageProbeTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void AnyPathReachable_IsTrueWhenOneEnabledTargetAnswers_FalseWhenNone()
    {
        Directory.CreateDirectory(_dir.Combine("b"));
        StorageTarget T(string id, string name, bool enabled = true) => new()
        {
            Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = _dir.Combine(name), Enabled = enabled,
        };

        Assert.True(StorageProbe.AnyPathReachable(new AppSettings { Storages = [T("a", "a"), T("b", "b")] }, TimeSpan.FromSeconds(5)));
        Assert.False(StorageProbe.AnyPathReachable(new AppSettings { Storages = [T("a", "a")] }, TimeSpan.FromSeconds(5)));
        Assert.False(StorageProbe.AnyPathReachable(new AppSettings { Storages = [T("b", "b", enabled: false)] }, TimeSpan.FromSeconds(5)));
        Assert.False(StorageProbe.AnyPathReachable(new AppSettings(), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Check_ReportsEachTarget_WithLastConfirmation()
    {
        var existing = _dir.Combine("x");
        Directory.CreateDirectory(existing);
        var settings = new AppSettings
        {
            LocalDataDir = _dir.Combine("local"),
            Storages =
            [
                new StorageTarget { Id = "x", DisplayName = "X", Kind = StorageKind.LocalFolder, Path = existing },
                new StorageTarget { Id = "y", DisplayName = "Y", Kind = StorageKind.LocalFolder, Path = _dir.Combine("missing") },
            ],
        };
        var confirmedAt = new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero);
        StorageStatusFile.Update(settings.LocalDataDir, [new Mailgrove.Store.TargetFlushInfo(new Mailgrove.Store.StoreTarget("x", "X", existing, true), true, null)],
            new TestClock(confirmedAt));

        using var connections = new StorageConnections(new NoCreds());
        var status = StorageProbe.Check(settings, connections);

        Assert.True(status[0].Reachable);
        Assert.Equal(confirmedAt, status[0].LastConfirmedAt);
        Assert.False(status[1].Reachable);
        Assert.False(Directory.Exists(_dir.Combine("missing")));      // checking does not create folders
    }

    private sealed class NoCreds : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }
}

public class StorageStatusAndMessagesTests
{
    [Fact]
    public void NoStorageReachableText_NamesThePaths_OrExplainsThereIsNone()
    {
        var s = new AppSettings
        {
            Storages =
            [
                new StorageTarget { Id = "a", DisplayName = "A", Kind = StorageKind.LocalFolder, Path = @"D:\Archiv" },
                new StorageTarget { Id = "b", DisplayName = "B", Kind = StorageKind.SmbShare, Path = @"\\nas\x" },
            ],
        };
        Assert.Equal(@"No storage location is reachable: D:\Archiv, \\nas\x", RunCoordinator.NoStorageReachableText(s));
        Assert.Contains("No storage location is active", RunCoordinator.NoStorageReachableText(new AppSettings()));
    }
}

public class TestStorageCommandTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void CommandLine_ParsesIdPathAndSize()
    {
        var cmd = CommandLine.Parse(["test-storage", "--id", "nas", "--size-mb", "64"]);
        Assert.Null(cmd.Error);
        Assert.Equal("nas", cmd.Option("id"));
        Assert.Equal("64", cmd.Option("size-mb"));
        Assert.Null(CommandLine.Parse(["test-storage"]).Error);
        Assert.Null(CommandLine.Parse(["test-storage", "--path", @"D:\x"]).Error);
        Assert.NotNull(CommandLine.Parse(["test-storage", "--bogus"]).Error);
        Assert.Contains("test-storage", CommandLine.Usage);
    }

    private AppSettings Settings(string path) => new()
    {
        LocalDataDir = _dir.Combine("local"),
        Storages = [new StorageTarget { Id = "lokal", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = path }],
    };

    [Fact]
    public async Task TestStorage_PrintsTheCheckList_AndReturnsZero()
    {
        var path = _dir.Combine("t");
        Directory.CreateDirectory(path);
        var output = new StringWriter();

        var code = await AgentProgram.TestStorage(CommandLine.Parse(["test-storage", "--size-mb", "4"]), Settings(path), default, output);

        var text = output.ToString();
        Assert.Equal(0, code);
        Assert.Contains("✓ Reachable", text);
        Assert.Contains("✓ Throughput (4 MB)", text);
        Assert.Contains("first time takes about", text);
        Assert.Contains("Result: OK", text);
        Assert.Empty(Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public async Task TestStorage_UnknownId_IsAnError()
    {
        var code = await AgentProgram.TestStorage(CommandLine.Parse(["test-storage", "--id", "gibts-nicht"]), Settings(_dir.Combine("t")), default, new StringWriter());
        Assert.Equal(1, code);
    }

    [Fact]
    public async Task TestStorage_AdHocPath_IsTestedWithoutBeingConfigured()
    {
        var path = _dir.Combine("adhoc");
        Directory.CreateDirectory(path);
        var output = new StringWriter();

        var code = await AgentProgram.TestStorage(CommandLine.Parse(["test-storage", "--path", path, "--size-mb", "4"]), new AppSettings(), default, output);

        Assert.Equal(0, code);
        Assert.Contains(path, output.ToString());
    }

    [Fact]
    public async Task TestStorage_FailingTarget_ReturnsOne()
    {
        var gone = _dir.Combine("no-server", "share", "x");
        var settings = new AppSettings
        {
            Storages = [new StorageTarget { Id = "n", DisplayName = "N", Kind = StorageKind.SmbShare, Path = gone }],
        };
        var output = new StringWriter();

        var code = await AgentProgram.TestStorage(CommandLine.Parse(["test-storage"]), settings, default, output);

        Assert.Equal(1, code);
        Assert.Contains("✗ Reachable", output.ToString());
    }

    [Fact]
    public async Task TestStorage_SizeOutOfRange_IsAUsageError()
    {
        var code = await AgentProgram.TestStorage(CommandLine.Parse(["test-storage", "--size-mb", "0"]), new AppSettings(), default, new StringWriter());
        Assert.Equal(2, code);
    }
}

/// <summary>The durable rule with real stores on two targets: one target gone -> nothing deleted, back -> caught up -> deleted.</summary>
public class MultiTargetDeleteTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemorySearchIndex _index = new();
    private readonly Dictionary<string, FakeMailSource> _sources = new();

    public void Dispose() => _dir.Dispose();

    private string A => _dir.Combine("a");
    // B is a network share: when its "server" (the nas folder) is renamed away, not even the parent exists and nothing gets re-created.
    private string B => _dir.Combine("nas", "share", "b");
    private string Local => _dir.Combine("local");

    public MultiTargetDeleteTests() => Directory.CreateDirectory(_dir.Combine("nas", "share"));

    private AppSettings Settings(bool bRequired = true, bool withB = true)
    {
        List<StorageTarget> t = [new() { Id = "a", DisplayName = "A", Kind = StorageKind.LocalFolder, Path = A }];
        if (withB) t.Add(new() { Id = "b", DisplayName = "B", Kind = StorageKind.SmbShare, Path = B, Required = bRequired });
        return new AppSettings { Storages = t, LocalDataDir = Local };
    }

    private async Task<RunReport> RunAsync(AccountSettings account, AppSettings settings, Func<IArchiveStore, Task>? beforeRun = null)
    {
        await using var store = RealBackend.CreateStore(settings);   // a new store per run, like a new agent process
        if (beforeRun is not null) await beforeRun(store);
        var runner = new ArchiveRunner(store, _index, new PlainTextMessageParser(),
            new DelegateMailSourceFactory(a => _sources[a.Id]), Local, null, _clock);
        return await runner.RunAsync([account]);
    }

    private static AccountSettings Account() => new()
    {
        Id = "a", DisplayName = "A", Kind = SourceKind.Imap,
        Retention = new RetentionSettings { DeleteFromSourceAfterArchive = true, DeleteOlderThanDays = 30 },
    };

    private FakeDeletableSource Source() => new("a",
    [
        new FakeItem("1", "Inbox", _clock.GetUtcNow().AddDays(-100), "eins", "Inhalt eins"),
        new FakeItem("2", "Inbox", _clock.GetUtcNow().AddDays(-100), "zwei", "Inhalt zwei"),
    ]);

    private void TakeAway(string unused) => Directory.Move(_dir.Combine("nas"), _dir.Combine("nas.away"));
    private void BringBack(string unused) => Directory.Move(_dir.Combine("nas.away"), _dir.Combine("nas"));

    [Fact]
    public async Task TwoRequiredTargets_OneGone_NothingIsDeleted_ThenCaughtUp_AndDeleted()
    {
        var src = Source();
        _sources["a"] = src;
        var account = Account();
        var settings = Settings();
        // Both targets exist on the first run; B disappears between archiving and the delete pass of the next run.
        var first = await RunAsync(account with { Retention = account.Retention with { DeleteFromSourceAfterArchive = false } }, settings);
        Assert.Equal(2, first.Summary.Added);
        Assert.Empty(src.Deleted);

        TakeAway(B);
        var second = await RunAsync(account, settings);
        Assert.Empty(src.Deleted);                                   // B (required) cannot confirm
        Assert.Equal(0, second.Summary.Deleted);

        BringBack(B);
        var third = await RunAsync(account, settings);
        Assert.Equal(2, third.Summary.Deleted);
        Assert.Equal(["1", "2"], src.Deleted.Order().ToArray());
    }

    [Fact]
    public async Task MailArchivedWhileATargetIsDown_IsPulledToItLater_BeforeAnythingIsDeleted()
    {
        var src = Source();
        _sources["a"] = src;
        var settings = Settings();
        TakeAway(B);                                                 // down from the start

        var first = await RunAsync(Account(), settings);
        Assert.Equal(2, first.Summary.Added);                        // archived to A, staged for B
        Assert.Empty(src.Deleted);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(Local, "staging", "sealed")));

        BringBack(B);
        var second = await RunAsync(Account(), settings);
        Assert.Equal(2, second.Summary.Deleted);
        Assert.True(File.Exists(Path.Combine(B, "format.json")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(B, "packs"), "*.zip", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.Combine(Local, "staging", "sealed")));
    }

    [Fact]
    public async Task OptionalTargetDown_DoesNotBlockDeleting()
    {
        var src = Source();
        _sources["a"] = src;
        var settings = Settings(bRequired: false);
        TakeAway(B);

        var report = await RunAsync(Account(), settings);

        Assert.Equal(2, report.Summary.Deleted);
    }

    [Fact]
    public async Task NoRequiredTarget_DeletingStaysBlocked_ButArchivingWorks()
    {
        var src = Source();
        _sources["a"] = src;
        var settings = Settings(bRequired: false) with
        {
            Storages = [new StorageTarget { Id = "a", DisplayName = "A", Kind = StorageKind.LocalFolder, Path = A, Required = false }],
        };
        Assert.False(settings.CanDeleteFromSources());

        var report = await RunAsync(Account(), settings);

        Assert.Equal(2, report.Summary.Added);
        Assert.Empty(src.Deleted);
        Assert.Equal(0, report.Summary.Deleted);
    }

    [Fact]
    public async Task NoStorageAtAll_StoreCreationFailsWithAClearMessage()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var s = RealBackend.CreateStore(new AppSettings { Storages = [], LocalDataDir = Local });
        });
        Assert.Contains("storage location", ex.Message);
    }

    [Fact]
    public async Task LocalTargetIsPreferredForReading_EvenWhenListedAfterTheShare()
    {
        var src = Source();
        _sources["a"] = src;
        var settings = new AppSettings
        {
            LocalDataDir = Local,
            Storages =
            [
                new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = B },
                new StorageTarget { Id = "lokal", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = A },
            ],
        };
        await RunAsync(Account() with { Retention = new RetentionSettings() }, settings);

        await using var store = RealBackend.CreateStore(settings);
        var sha = (await _index.SearchAsync(new SearchQuery { Text = "" }, default)).Hits[0].Message.Sha256;
        TakeAway(B);                                                 // the share is gone: reading still works from the local copy
        await using var stream = await store.OpenAsync(sha, default);
        Assert.True(stream.ReadByte() >= 0);
    }
}
