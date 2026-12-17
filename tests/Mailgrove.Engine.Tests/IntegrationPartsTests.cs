using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Imap;
using Mailgrove.Sources.Pst;

namespace Mailgrove.Engine.Tests;

/// <summary>Package H: pieces that wire Agent and App to the real backend.</summary>
public class FolderTreeNamesTests
{
    [Fact]
    public void AccountNames_ComeFromSettings_UnknownAccountsKeepTheirId()
    {
        FolderNode Node(string acc, params FolderNode[] kids) => new(acc, acc, "", 1, kids);
        var tree = new[]
        {
            new FolderNode("lima", "lima", "", 3, [new FolderNode("lima", "lima", "Posteingang", 3, [])]),
            Node("alt"),
        };
        var settings = new AppSettings
        {
            Accounts = [new AccountSettings { Id = "lima", DisplayName = "Example Mail", Kind = SourceKind.Imap }],
        };

        var named = FolderTreeNames.Apply(tree, settings);

        Assert.Equal("Example Mail", named[0].AccountName);
        Assert.Equal("Example Mail", named[0].Children[0].AccountName);
        Assert.Equal("alt", named[1].AccountName);
        Assert.Equal("lima", tree[0].AccountName);   // input untouched
    }
}

public class CancelRequestTests
{
    [Fact]
    public async Task Watcher_CancelsTarget_AndRemovesRequestFile()
    {
        using var dir = new TempDir();
        using var target = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var watcher = CancelRequest.WatchAsync(dir.Path, target, TimeSpan.FromMilliseconds(20), stop.Token);

        Assert.False(target.IsCancellationRequested);
        CancelRequest.Request(dir.Path);
        await watcher.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(target.IsCancellationRequested);
        Assert.False(File.Exists(CancelRequest.PathFor(dir.Path)));
    }

    /// <summary>
    /// Cause of the former flakiness: the request was written with File.WriteAllText while the watcher (polling every 20 ms) saw the
    /// file, failed to delete it (still open for writing, sharing violation, silently swallowed) and cancelled anyway: the test then
    /// found the request file still there. The watcher now cancels only after the file is really gone.
    /// </summary>
    [Fact]
    public async Task Watcher_DoesNotCancel_WhileTheRequestFileCannotBeDeleted_ThenCancelsAndRemovesIt()
    {
        using var dir = new TempDir();
        using var target = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var path = CancelRequest.PathFor(dir.Path);
        var watcher = CancelRequest.WatchAsync(dir.Path, target, TimeSpan.FromMilliseconds(10), stop.Token);

        var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);   // open without delete sharing
        await Task.Delay(200);                                                                   // many polls see a file that cannot be deleted
        Assert.False(target.IsCancellationRequested);
        Assert.True(File.Exists(path));

        await writer.DisposeAsync();
        await watcher.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(target.IsCancellationRequested);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Watcher_CancelsTarget_AndRemovesRequestFile_Repeatedly(int run)
    {
        _ = run;
        await Watcher_CancelsTarget_AndRemovesRequestFile();
    }

    public static IEnumerable<object[]> Repeats() => Enumerable.Range(0, 60).Select(i => new object[] { i });

    [Fact]
    public async Task Watcher_StopsQuietlyWithoutRequest_AndStaleRequestCanBeCleared()
    {
        using var dir = new TempDir();
        CancelRequest.Request(dir.Path);
        CancelRequest.Clear(dir.Path);
        using var target = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var watcher = CancelRequest.WatchAsync(dir.Path, target, TimeSpan.FromMilliseconds(20), stop.Token);
        await Task.Delay(100);
        stop.Cancel();
        await watcher.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(target.IsCancellationRequested);
    }
}

public class RealBackendWiringTests
{
    [Theory]
    [InlineData(PstImportMode.Auto, true, true)]
    [InlineData(PstImportMode.Auto, false, false)]
    [InlineData(PstImportMode.OutlookCom, false, true)]
    [InlineData(PstImportMode.Reconstruct, true, false)]
    public void PstSource_FollowsModeAndOutlookAvailability(PstImportMode mode, bool outlook, bool viaOutlook) =>
        Assert.Equal(viaOutlook, RealBackend.PlanPstSource(mode, outlook));

    [Fact]
    public void ImportPlan_ThroughOutlook_MountsThePstTemporarily_WithOwnCursorSuffix()
    {
        var account = new AccountSettings { Id = "alt", DisplayName = "Alt", Kind = SourceKind.PstFile };
        var (viaOutlook, suffixA) = RealBackend.PlanImportAccount(account, @"D:\alt.pst", PstImportMode.Auto, true);
        Assert.Equal(SourceKind.OutlookStore, viaOutlook.Kind);
        Assert.Equal(@"D:\alt.pst", viaOutlook.OutlookStoreFilePath);
        Assert.True(viaOutlook.OutlookMountTemporarily);

        var (direct, suffixB) = RealBackend.PlanImportAccount(account, @"D:\alt.pst", PstImportMode.Auto, false);
        Assert.Equal(SourceKind.PstFile, direct.Kind);
        Assert.Equal(@"D:\alt.pst", direct.PstFilePath);
        Assert.False(direct.OutlookMountTemporarily);
        Assert.NotEqual(suffixA, suffixB);          // a cursor of one mode is never reused by the other
    }

    [Fact]
    public void Factory_CreatesTheSourcePerAccountKind()
    {
        var settings = new AppSettings();
        var factory = RealBackend.CreateSources(settings, new Dictionary<string, (string, string)>().AsCredentialStore(), () => false);

        var imap = factory.Create(new AccountSettings { Id = "i", DisplayName = "i", Kind = SourceKind.Imap, ImapHost = "h", CredentialTarget = "t" });
        var pst = factory.Create(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst" });

        Assert.IsType<ImapMailSource>(imap);
        var tagged = Assert.IsType<ModeTaggedSource>(pst);
        Assert.Equal(SourceKind.PstFile, tagged.Kind);
    }

    [Fact]
    public void Factory_PstThroughOutlook_ReportsOutlookKind_WithoutStartingOutlook()
    {
        var factory = RealBackend.CreateSources(new AppSettings { PstImport = PstImportMode.OutlookCom },
            new Dictionary<string, (string, string)>().AsCredentialStore(), () => true);
        var source = factory.Create(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst" });
        Assert.Equal(SourceKind.OutlookStore, source.Kind);   // constructing must not start Outlook (lazy session)
        Assert.IsAssignableFrom<ModeTaggedSource>(source);
    }

    [Fact]
    public async Task ModeTaggedSource_PrefixesCursor_AndIgnoresForeignCursors()
    {
        var inner = new FakeMailSource("a", [Fixture.Item("1"), Fixture.Item("2"), Fixture.Item("3")]);
        var tagged = new ModeTaggedSource("pst", inner);

        // own cursor: tag stripped for the inner source
        await foreach (var _ in tagged.EnumerateAsync(new SourceCursor("a", "pst:2"), new SourceFilter(), default)) { }
        Assert.Equal("2", inner.ReceivedCursor!.State);
        Assert.Equal("pst:3", tagged.CurrentCursor.State);

        // cursor written by the other mode: start from the beginning instead of failing
        var inner2 = new FakeMailSource("a", [Fixture.Item("1")]);
        await foreach (var _ in new ModeTaggedSource("pst", inner2).EnumerateAsync(new SourceCursor("a", "outlook:{\"x\":1}"), new SourceFilter(), default)) { }
        Assert.Null(inner2.ReceivedCursor);

        // legacy/unprefixed cursor is also "foreign"
        var inner3 = new FakeMailSource("a", [Fixture.Item("1")]);
        await foreach (var _ in new ModeTaggedSource("pst", inner3).EnumerateAsync(new SourceCursor("a", "5"), new SourceFilter(), default)) { }
        Assert.Null(inner3.ReceivedCursor);
    }

    [Fact]
    public async Task ModeTaggedSource_DeleteForwards_AndDisposeReachesInnerSource()
    {
        var inner = new DisposableDeletableSource("a", [Fixture.Item("1")]);
        await using (var tagged = (IAsyncDisposable)ModeTaggedSource.Create("outlook", inner))
        {
            var env = new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Msg };
            await ((IDeletableSource)tagged).DeleteAsync([env], false, default);
        }
        Assert.Equal(["1"], inner.Deleted);
        Assert.Equal(1, inner.DisposeCalls);
    }

    [Fact]
    public void ModeTaggedSource_IsOnlyDeletable_WhenTheInnerSourceIs()
    {
        // FX1/N3: a source that cannot delete must not announce IDeletableSource (the engine would log an error per batch).
        Assert.IsNotAssignableFrom<IDeletableSource>(ModeTaggedSource.Create("pst", new FakeMailSource("a", [])));
        Assert.IsNotAssignableFrom<IDeletableSource>(new ModeTaggedSource("pst", new FakeMailSource("a", [])));
        Assert.IsAssignableFrom<IDeletableSource>(ModeTaggedSource.Create("outlook", new FakeDeletableSource("a", [])));
    }

    [Fact]
    public void Factory_PstAuto_WithClassicOutlook_AlwaysGoesThroughOutlook_WithoutAskingAnything()
    {
        // PstImportMode.Auto + classic Outlook installed: PST accounts (running source and import) read through Outlook, no question.
        var factory = RealBackend.CreateSources(new AppSettings { PstImport = PstImportMode.Auto },
            new Dictionary<string, (string, string)>().AsCredentialStore(), () => true);
        var source = factory.Create(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst" });
        Assert.Equal(SourceKind.OutlookStore, source.Kind);

        // without Outlook the rebuild takes over
        var without = RealBackend.CreateSources(new AppSettings { PstImport = PstImportMode.Auto },
            new Dictionary<string, (string, string)>().AsCredentialStore(), () => false);
        Assert.Equal(SourceKind.PstFile, without.Create(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst" }).Kind);
    }

    [Fact]
    public void Factory_PstFileSource_IsNotDeletable()
    {
        var factory = RealBackend.CreateSources(new AppSettings { PstImport = PstImportMode.Reconstruct },
            new Dictionary<string, (string, string)>().AsCredentialStore(), () => false);
        var pst = factory.Create(new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst" });
        Assert.IsNotAssignableFrom<IDeletableSource>(pst);
    }
}

internal static class CredentialStoreExtensions
{
    public static ICredentialStore AsCredentialStore(this Dictionary<string, (string, string)> items) => new DictionaryCredentialStore(items);

    private sealed class DictionaryCredentialStore(Dictionary<string, (string User, string Secret)> items) : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => items.TryGetValue(target, out var v) ? v : null;
        public void Write(string target, string user, string secret) => items[target] = (user, secret);
        public void Delete(string target) => items.Remove(target);
    }
}

public class AgentProcessTests
{
    [Fact]
    public void Locate_FindsExeNextToApp_AndHonoursOverride()
    {
        using var dir = new TempDir();
        Assert.Null(AgentProcess.Locate(dir.Path));
        File.WriteAllText(dir.Combine("Mailgrove.Agent.exe"), "");
        Assert.Equal(dir.Combine("Mailgrove.Agent.exe"), AgentProcess.Locate(dir.Path));
    }

    [Fact]
    public void StartInfo_UsesArgumentList_NoShell_NoWindow()
    {
        var psi = AgentProcess.CreateStartInfo(@"C:\app\Mailgrove.Agent.exe", ["import-pst", @"C:\a b\x.pst", "--account", "lima"], redirectOutput: true);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.True(psi.RedirectStandardOutput);
        Assert.Equal(["import-pst", @"C:\a b\x.pst", "--account", "lima"], psi.ArgumentList.ToArray());   // no quoting games
        Assert.Equal(@"C:\app", psi.WorkingDirectory);
    }
}

public class SettingsBoundArchiveStoreTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static MessageEnvelope Env() => new()
    {
        AccountId = "a", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml,
    };

    [Fact]
    public async Task WithoutSharePath_FailsWithAClearMessage_NotAtStartup()
    {
        var settings = new AppSettings { LocalDataDir = _dir.Combine("local") };
        await using var store = new SettingsBoundArchiveStore(() => settings);   // creating it is fine
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.OpenAsync(new string('a', 64), default));
        Assert.Contains("storage location", ex.Message);
    }

    private static AppSettings Single(string path, string local) => new()
    {
        Storages = [new StorageTarget { Id = "t", DisplayName = "T", Kind = StorageKind.LocalFolder, Path = path }],
        LocalDataDir = local,
    };

    [Fact]
    public async Task FollowsAChangedStorageTarget()
    {
        var shareA = _dir.Combine("A");
        var shareB = _dir.Combine("B");
        Directory.CreateDirectory(shareA);
        Directory.CreateDirectory(shareB);
        var settings = Single(shareA, _dir.Combine("local"));
        await using var store = new SettingsBoundArchiveStore(() => settings);

        var put = await store.PutAsync(Env(), new MemoryStream("Subject: x\r\n\r\nhallo"u8.ToArray()), default);
        await store.FlushAsync(default);
        Assert.True(await store.IsDurableAsync(put.Sha256, default));
        Assert.True(File.Exists(Path.Combine(shareA, "format.json")));

        settings = Single(shareB, _dir.Combine("local"));   // user pointed the app to another (empty) archive
        Assert.False(await store.IsDurableAsync(put.Sha256, default));
    }

    [Fact]
    public async Task FollowsAnAddedStorageTarget_AndStillNeedsAllRequiredOnesForDurable()
    {
        var shareA = _dir.Combine("A");
        var shareB = _dir.Combine("B");
        var settings = Single(shareA, _dir.Combine("local"));
        await using var store = new SettingsBoundArchiveStore(() => settings);
        var put = await store.PutAsync(Env(), new MemoryStream("Subject: x\r\n\r\nhallo"u8.ToArray()), default);
        await store.FlushAsync(default);
        Assert.True(await store.IsDurableAsync(put.Sha256, default));

        // A second required target is added: the mail is only durable once the new copy has it too (caught up by the next flush).
        settings = settings with { Storages = [.. settings.Storages, new StorageTarget { Id = "u", DisplayName = "U", Kind = StorageKind.LocalFolder, Path = shareB }] };
        Assert.False(await store.IsDurableAsync(put.Sha256, default));
        await store.FlushAsync(default);
        Assert.True(await store.IsDurableAsync(put.Sha256, default));
        Assert.True(File.Exists(Path.Combine(shareB, "format.json")));
    }
}

public class FlushReportingArchiveStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static MessageEnvelope Env() => new()
    {
        AccountId = "a", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml,
    };

    [Fact]
    public async Task UnreachableShare_MakesFlushThrow_StagingKept_NotDurable_AndRecoversLater()
    {
        // A network share whose server is gone: not even the parent exists, so nothing is created on the way.
        var share = _dir.Combine("gone", "share");
        var settings = new AppSettings
        {
            Storages = [new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = share }],
            LocalDataDir = _dir.Combine("local"),
        };
        await using var store = RealBackend.CreateStore(settings);
        var put = await store.PutAsync(Env(), new MemoryStream("Subject: x\r\n\r\nhallo"u8.ToArray()), default);

        var ex = await Assert.ThrowsAsync<IOException>(() => store.FlushAsync(default));
        Assert.Contains("kept on this PC", ex.Message);
        Assert.False(await store.IsDurableAsync(put.Sha256, default));      // so the engine would never delete it at the source

        Directory.CreateDirectory(share);                                   // share is back
        await store.FlushAsync(default);
        Assert.Contains("nas", StorageStatusFile.Read(settings.LocalDataDir).Keys);   // the run recorded when the target last confirmed
        Assert.True(await store.IsDurableAsync(put.Sha256, default));
    }

    [Fact]
    public async Task ReachableShare_FlushDoesNotThrow()
    {
        var share = _dir.Combine("share");
        Directory.CreateDirectory(share);
        await using var store = RealBackend.CreateStore(new AppSettings { SharePath = share, LocalDataDir = _dir.Combine("local") });
        await store.PutAsync(Env(), new MemoryStream("Subject: y\r\n\r\nhallo"u8.ToArray()), default);
        await store.FlushAsync(default);
    }
}

[Collection("process-environment")]
public class DataDirEnvironmentTests
{
    [Fact]
    public void MailgroveDataDir_MovesTheDefaultLocalDataDir_AndSettingsPath()
    {
        var old = Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable);
        try
        {
            using var dir = new TempDir();
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, dir.Path);
            Assert.Equal(dir.Path, AppSettings.DefaultLocalDataDir);
            Assert.Equal(dir.Path, new AppSettings().LocalDataDir);
            Assert.Equal(Path.Combine(dir.Path, "settings.json"), SettingsService.DefaultPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, old);
        }
        Assert.EndsWith("Mailgrove", AppSettings.DefaultLocalDataDir.TrimEnd('\\'));
    }

    [Fact]
    public void PstImportMode_IsSavedAsReadableString()
    {
        using var dir = new TempDir();
        var svc = new SettingsService(dir.Combine("s.json"));
        svc.Save(new AppSettings { PstImport = PstImportMode.Reconstruct });
        Assert.Contains("\"pstImport\": \"Reconstruct\"", File.ReadAllText(dir.Combine("s.json")));
        Assert.Equal(PstImportMode.Reconstruct, svc.Load().PstImport);
        Assert.Equal(PstImportMode.Auto, new SettingsService(dir.Combine("none.json")).Load().PstImport);
    }
}
