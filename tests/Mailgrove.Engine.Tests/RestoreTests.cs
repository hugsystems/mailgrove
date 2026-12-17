using System.Text;
using System.Text.Json;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>RC1 (restore after losing the PC) and D-03 (broken settings.json): engine level, with a real archive on disk.</summary>
public class RestoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));

    public RestoreTests()
    {
        TestLanguage.Init();
        Directory.CreateDirectory(_dir.Combine("nas"));   // the "server" of the share exists; the archive folder below it is created by the first flush
    }

    public void Dispose() => _dir.Dispose();

    private string Share => _dir.Combine("nas", "archive");
    private string PcA => _dir.Combine("pc-a");
    private string PcB => _dir.Combine("pc-b");

    private sealed class MemoryCredentials : ICredentialStore
    {
        public Dictionary<string, (string User, string Secret)> Items { get; } = new();
        public (string User, string Secret)? Read(string target) => Items.TryGetValue(target, out var v) ? v : null;
        public void Write(string target, string user, string secret) => Items[target] = (user, secret);
        public void Delete(string target) => Items.Remove(target);
    }

    private static AccountSettings ImapAccount(string id, RetentionSettings? retention = null) => new()
    {
        Id = id, DisplayName = "Konto " + id, Kind = SourceKind.Imap, ImapHost = "imap.test", CredentialTarget = "Mailgrove/" + id,
        Retention = retention ?? new RetentionSettings { DeleteFromSourceAfterArchive = true, DeleteOlderThanDays = 365 },
    };

    private AppSettings SettingsOf(string localDir, params AccountSettings[] accounts) => new()
    {
        LocalDataDir = localDir,
        Storages = [new StorageTarget { Id = "share", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = Share, Required = true }],
        Accounts = accounts,
    };

    /// <summary>25 mails per account in two folders; 13 of them older than 365 days, 12 recent.</summary>
    private List<FakeItem> Items(string account) => Enumerable.Range(0, 25).Select(i => new FakeItem(
        $"{i}", i % 2 == 0 ? "Inbox" : "Projekte",
        _clock.GetUtcNow().AddDays(i < 13 ? -400 - i : -10 - i), $"{account} Betreff {i}", $"{account} Inhalt {i} mit Anhangtext")).ToList();

    private async Task<(InMemorySearchIndex Index, RunReport Report)> ArchiveOnPcAAsync()
    {
        Directory.CreateDirectory(PcA);
        var settings = SettingsOf(PcA, ImapAccount("a1"), ImapAccount("a2"));
        new SettingsService(Path.Combine(PcA, "settings.json"), backupToStorages: false).Save(settings);
        var index = new InMemorySearchIndex();
        var sources = new Dictionary<string, FakeMailSource>
        {
            ["a1"] = new FakeDeletableSource("a1", Items("a1")),
            ["a2"] = new FakeDeletableSource("a2", Items("a2")),
        };
        await using var store = RealBackend.CreateStore(settings, new MemoryCredentials());
        var runner = new ArchiveRunner(store, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(a => sources[a.Id]), PcA, null, _clock);
        return (index, await runner.RunAsync(settings.Accounts.ToList()));
    }

    private sealed class TestEnvironment(string localDir, AppSettings current, TimeProvider clock, MemoryCredentials credentials, InMemorySearchIndex index) : IRestoreEnvironment
    {
        public int Saves { get; private set; }
        public AppSettings? Saved { get; private set; }
        public string LocalDataDir => localDir;
        public AppSettings CurrentSettings => current;
        public TimeProvider Clock => clock;
        public ILog Log => NullLog.Instance;
        public IArchiveStore CreateStore(AppSettings settings) => RealBackend.CreateStore(settings, credentials);
        public ISearchIndex CreateIndex(AppSettings settings) => index;
        public IMessageParser CreateParser() => new PlainTextMessageParser();
        public bool HasCredential(string target) => credentials.Read(target) is not null;
        public void WriteCredential(string target, string user, string password) => credentials.Write(target, user, password);
        public Task SaveSettingsAsync(AppSettings settings, CancellationToken ct)
        {
            Saves++;
            Saved = settings;
            Directory.CreateDirectory(localDir);
            new SettingsService(Path.Combine(localDir, "settings.json"), backupToStorages: false).Save(settings);
            return Task.CompletedTask;
        }

        public StorageCheck Probe(StorageTarget target, ArchiveInspection source) => new(target, StorageCheckState.Ok, null);
    }

    private TestEnvironment NewPc(InMemorySearchIndex? index = null, MemoryCredentials? credentials = null, AppSettings? current = null) =>
        new(PcB, current ?? new AppSettings { LocalDataDir = PcB }, _clock, credentials ?? new MemoryCredentials(), index ?? new InMemorySearchIndex());

    private static async Task<List<(string Account, string Folder, long Count)>> FlatTreeAsync(ISearchIndex index)
    {
        var list = new List<(string, string, long)>();
        void Walk(IEnumerable<FolderNode> nodes)
        {
            foreach (var n in nodes) { list.Add((n.AccountId, n.FolderPath, n.MessageCount)); Walk(n.Children); }
        }
        Walk(await index.GetFolderTreeAsync(default));
        return list.OrderBy(x => x.Item1, StringComparer.Ordinal).ThenBy(x => x.Item2, StringComparer.Ordinal).ToList();
    }

    private int PackCount() => Directory.Exists(Share) ? Directory.GetFiles(Share, "*.zip", SearchOption.AllDirectories).Length : 0;

    // ------------------------------------------------------------------ configuration backup

    [Fact]
    public async Task ArchiveRun_WritesConfigBackup_WithoutSecrets_AndCursorHints()
    {
        var (_, report) = await ArchiveOnPcAAsync();
        Assert.Equal(50, report.Summary.Added);

        var settingsFile = Path.Combine(Share, "config", "settings.json");
        Assert.True(File.Exists(settingsFile));
        var text = File.ReadAllText(settingsFile);
        Assert.Contains("Mailgrove/a1", text);                               // the credential target is a name
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        var backup = SettingsService.Parse(text, settingsFile);
        Assert.Equal(["a1", "a2"], backup.Accounts.Select(a => a.Id));
        Assert.True(File.Exists(Path.Combine(Share, "config", "state", "a1.json")));
        var hint = JsonSerializer.Deserialize<SourceStateHint>(File.ReadAllText(Path.Combine(Share, "config", "state", "a1.json")), SettingsService.JsonOptions);
        Assert.NotNull(hint?.Cursor);
    }

    [Fact]
    public void SaveSettings_BacksUpToArchiveTargets_KeepsTenVersions_AndSkipsUnchanged()
    {
        Directory.CreateDirectory(Share);
        File.WriteAllText(Path.Combine(Share, "format.json"), """{"format":"mailtresor","version":1,"archiveId":"x","archiveSetId":"x"}""");
        var empty = _dir.Combine("empty-target");
        Directory.CreateDirectory(empty);
        var service = new SettingsService(_dir.Combine("local", "settings.json"), backupToStorages: true);
        var settings = SettingsOf(_dir.Combine("local")) with
        {
            Storages = [.. SettingsOf("").Storages, new StorageTarget { Id = "leer", DisplayName = "Leer", Kind = StorageKind.LocalFolder, Path = empty }],
        };

        for (var i = 0; i < 13; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            ConfigBackup.TryWriteSettings(settings with { PackTargetBytes = 1000 + i }, _clock);
        }
        ConfigBackup.TryWriteSettings(settings with { PackTargetBytes = 1012 }, _clock);   // unchanged: no new version
        service.Save(settings);

        var versions = Directory.GetFiles(Path.Combine(Share, "config"), "settings-*.json");
        Assert.True(versions.Length <= ConfigBackup.KeepVersions + 1, $"{versions.Length} versions");
        Assert.True(versions.Length >= ConfigBackup.KeepVersions);
        Assert.False(Directory.Exists(Path.Combine(empty, "config")));   // a folder without an archive is never written to
    }

    // ------------------------------------------------------------------ D-03

    [Fact]
    public void Save_KeepsLastValidFileAsBak_AndNeverReplacesItWithADamagedOne()
    {
        var path = _dir.Combine("settings.json");
        var service = new SettingsService(path, backupToStorages: false);
        service.Save(new AppSettings { PackTargetBytes = 111 });
        service.Save(new AppSettings { PackTargetBytes = 222 });
        Assert.Equal(111, SettingsService.Parse(File.ReadAllText(service.BackupPath), "bak").PackTargetBytes);

        File.WriteAllText(path, "{ this is not json");
        service.Save(new AppSettings { PackTargetBytes = 333 });   // the damaged file is overwritten by the save, but must not become the .bak
        Assert.Equal(111, SettingsService.Parse(File.ReadAllText(service.BackupPath), "bak").PackTargetBytes);
    }

    [Fact]
    public void DamagedSettings_AreReported_AndRestoreLastWorkingBringsThemBack()
    {
        var path = _dir.Combine("settings.json");
        var service = new SettingsService(path, backupToStorages: false);
        service.Save(new AppSettings { PackTargetBytes = 111 });
        service.Save(new AppSettings { PackTargetBytes = 222 });
        File.WriteAllText(path, "");

        var health = service.Inspect();
        Assert.Equal(SettingsHealthState.Damaged, health.State);
        Assert.True(health.CanRestoreLastWorking);

        var restored = service.RestoreLastWorking();
        Assert.Equal(111, restored.PackTargetBytes);
        Assert.Equal(111, service.Load().PackTargetBytes);
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.json.defekt-*"));
        Assert.Equal(SettingsHealthState.Ok, service.Inspect().State);
    }

    [Fact]
    public void RestoreLastWorking_WithoutBackup_ThrowsAndChangesNothing()
    {
        var path = _dir.Combine("settings.json");
        File.WriteAllText(path, "{ broken");
        var service = new SettingsService(path, backupToStorages: false);
        Assert.False(service.Inspect().CanRestoreLastWorking);
        Assert.Throws<InvalidDataException>(() => service.RestoreLastWorking());
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    [Fact]
    public void FailureReport_WritesStatusHistoryAndLog_AndKeepsTheLastSuccess()
    {
        var success = new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);
        new RunStatusStore(_dir.Path).Write(new RunStatus { State = RunState.Succeeded, LastSuccessAt = success, Added = 5 });

        var message = SettingsFailureReport.Write(_dir.Combine("settings.json"), "unexpected end of JSON", _clock);

        Assert.Equal("settings.json is damaged. Open Mailgrove to fix it, or restore settings.json.bak.", message);
        var status = new RunStatusStore(_dir.Path).Read()!;
        Assert.Equal(RunState.Failed, status.State);
        Assert.Equal([message], status.Errors);
        Assert.Equal(success, status.LastSuccessAt);
        Assert.Equal(0, status.Added);
        var history = new RunHistory(_dir.Path).ReadLast(5);
        Assert.Equal(RunState.Failed, Assert.Single(history).State);
        Assert.Contains(Directory.GetFiles(_dir.Combine("logs"), "agent-*.log"), f => File.ReadAllText(f).Contains("settings.json is damaged"));
    }

    // ------------------------------------------------------------------ inspect and refuse

    [Fact]
    public async Task Inspect_ShowsArchiveIdMessagesRangeAccountsAndBackupTime()
    {
        await ArchiveOnPcAAsync();
        var inspection = await new RestoreService(NewPc()).InspectAsync(Share);

        Assert.Equal(ArchiveInspectionState.Ok, inspection.State);
        Assert.False(string.IsNullOrEmpty(inspection.ArchiveId));
        Assert.Equal(50, inspection.MessageCount);
        Assert.Equal(_clock.GetUtcNow().AddDays(-412), inspection.OldestMessage);
        Assert.Equal(_clock.GetUtcNow().AddDays(-23), inspection.NewestMessage);
        Assert.Equal(["a1", "a2"], inspection.Accounts.Select(a => a.Id));
        Assert.All(inspection.Accounts, a => Assert.True(a.FromBackup));
        Assert.Equal(["Inbox", "Projekte"], inspection.Accounts[0].Folders);
        Assert.True(inspection.HasConfigBackup);
        Assert.NotNull(inspection.LastBackupAt);
    }

    [Fact]
    public async Task Restore_OfForeignOrBrokenFolders_IsRefused_AndWritesNothing()
    {
        var empty = _dir.Combine("empty"); Directory.CreateDirectory(empty);
        var files = _dir.Combine("files"); Directory.CreateDirectory(files); File.WriteAllText(Path.Combine(files, "holiday.jpg"), "x");
        var foreign = _dir.Combine("foreign"); Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "format.json"), """{"format":"something-else","version":1}""");
        var garbledFormat = _dir.Combine("garbled-format"); Directory.CreateDirectory(garbledFormat);
        File.WriteAllText(Path.Combine(garbledFormat, "format.json"), "{{{");
        var newer = _dir.Combine("newer"); Directory.CreateDirectory(newer);
        File.WriteAllText(Path.Combine(newer, "format.json"), """{"format":"mailtresor","version":9,"archiveId":"a"}""");
        var brokenJournal = _dir.Combine("broken-journal"); Directory.CreateDirectory(Path.Combine(brokenJournal, "journal", "2026-12"));
        File.WriteAllText(Path.Combine(brokenJournal, "format.json"), """{"format":"mailtresor","version":1,"archiveId":"a"}""");
        File.WriteAllText(Path.Combine(brokenJournal, "journal", "2026-12", "x.jsonl"), "garbage\nmore garbage\n{\"type\":\n");
        var noArchive = _dir.Combine("does-not-exist");
        var emptyArchive = _dir.Combine("empty-archive"); Directory.CreateDirectory(emptyArchive);
        File.WriteAllText(Path.Combine(emptyArchive, "format.json"), """{"format":"mailtresor","version":1,"archiveId":"a"}""");

        foreach (var (path, state) in new[]
        {
            (empty, ArchiveInspectionState.NotAnArchive), (files, ArchiveInspectionState.NotAnArchive), (foreign, ArchiveInspectionState.NotAnArchive),
            (garbledFormat, ArchiveInspectionState.NotAnArchive), (newer, ArchiveInspectionState.Broken), (brokenJournal, ArchiveInspectionState.Broken),
            (noArchive, ArchiveInspectionState.Unreachable), (emptyArchive, ArchiveInspectionState.Empty),
        })
        {
            var env = NewPc();
            var result = await new RestoreService(env).RestoreAsync(path);
            Assert.Equal(RestoreOutcome.Refused, result.Outcome);
            Assert.Equal(state, result.Inspection!.State);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
            Assert.Equal(0, env.Saves);
        }
        Assert.False(Directory.Exists(PcB));                                  // nothing written to the new PC
        Assert.Empty(Directory.GetFileSystemEntries(empty));                  // and nothing to the folders
        Assert.Single(Directory.GetFileSystemEntries(files));
    }

    [Fact]
    public async Task Restore_OnAPcThatIsAlreadySetUp_NeedsConsent()
    {
        await ArchiveOnPcAAsync();
        var env = NewPc(current: new AppSettings { LocalDataDir = PcB, Accounts = [ImapAccount("x")] });
        var refused = await new RestoreService(env).RestoreAsync(Share);
        Assert.Equal(RestoreOutcome.Refused, refused.Outcome);
        Assert.Equal(0, env.Saves);

        var ok = await new RestoreService(env).RestoreAsync(Share, new RestoreOptions { ReplaceExisting = true });
        Assert.Equal(RestoreOutcome.Restored, ok.Outcome);
        Assert.Equal(["a1", "a2"], env.Saved!.Accounts.Select(a => a.Id));
    }

    // ------------------------------------------------------------------ dry run

    [Fact]
    public async Task DryRun_DescribesTheRestore_AndWritesNothing()
    {
        await ArchiveOnPcAAsync();
        var index = new InMemorySearchIndex();
        var env = NewPc(index);
        var result = await new RestoreService(env).RestoreAsync(Share, new RestoreOptions { DryRun = true });

        Assert.Equal(RestoreOutcome.DryRun, result.Outcome);
        Assert.Equal(50, result.IndexedMessages);
        Assert.Equal(["Konto a1", "Konto a2"], result.Plan!.Accounts.Select(a => a.Account.DisplayName));
        Assert.Equal(["Konto a1", "Konto a2"], result.Plan.PasswordsNeeded);
        var text = RestoreText.Describe(result);
        Assert.Contains("Konto a1", text);
        Assert.Contains("password missing", text);
        Assert.Contains("deleting from your mail accounts stays off", text, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, env.Saves);
        Assert.False(Directory.Exists(PcB));
        Assert.Empty(await FlatTreeAsync(index));
    }

    // ------------------------------------------------------------------ the whole scenario

    [Fact]
    public async Task LostPc_RestoreFromShare_ThenFirstRunStoresNothingNew_AndDeletingIsPausedUntilConfirmed()
    {
        var (indexA, firstRun) = await ArchiveOnPcAAsync();
        Assert.Equal(50, firstRun.Summary.Added);
        Assert.Equal(26, firstRun.Summary.Deleted);   // deleting was on at the old PC
        var treeA = await FlatTreeAsync(indexA);
        var searchA = await indexA.SearchAsync(new SearchQuery { Text = "Betreff" }, default);
        var packsBefore = PackCount();
        Directory.Delete(PcA, recursive: true);       // the PC is gone

        // ---- restore on the new PC
        var indexB = new InMemorySearchIndex();
        var credentials = new MemoryCredentials();
        var env = NewPc(indexB, credentials);
        var progress = new List<RestoreProgress>();
        var result = await new RestoreService(env).RestoreAsync(Share, new RestoreOptions(), new SyncProgress<RestoreProgress>(progress.Add));
        await Task.Delay(50);

        Assert.Equal(RestoreOutcome.Restored, result.Outcome);
        Assert.Equal(50, result.IndexedMessages);
        Assert.True(result.DeletePaused);
        Assert.Equal(treeA, await FlatTreeAsync(indexB));
        Assert.Equal(searchA.TotalCount, (await indexB.SearchAsync(new SearchQuery { Text = "Betreff" }, default)).TotalCount);
        Assert.Contains(progress, p => p.Phase == "RebuildIndex" && p.Total == 50 + 0);
        Assert.True(DeletePause.IsActive(PcB));

        var restored = env.Saved!;
        Assert.Equal(PcB, restored.LocalDataDir);
        Assert.Equal(["a1", "a2"], restored.Accounts.Select(a => a.Id));
        Assert.True(restored.Accounts[0].Retention.DeleteFromSourceAfterArchive);   // the retention comes back unchanged ...
        Assert.Equal(365, restored.Accounts[0].Retention.DeleteOlderThanDays);
        Assert.Equal(Share, Assert.Single(restored.Storages).Path);
        Assert.True(restored.OnboardingSkipped);
        Assert.Equal(["Konto a1", "Konto a2"], result.Plan!.PasswordsNeeded);       // ... and the passwords are asked for again
        Assert.Empty(credentials.Items);

        // ---- first run: the cursors are lost, the sources are read completely
        var sources = new Dictionary<string, FakeDeletableSource>
        {
            ["a1"] = new("a1", Items("a1")), ["a2"] = new("a2", Items("a2")),
        };
        var runSettings = restored;
        await using (var store = RealBackend.CreateStore(runSettings, credentials))
        {
            var runner = new ArchiveRunner(store, indexB, new PlainTextMessageParser(), new DelegateMailSourceFactory(a => sources[a.Id]), PcB, null, _clock);
            var report = await runner.RunAsync(runSettings.Accounts.ToList());
            Assert.Equal(0, report.Summary.Added);                 // nothing new ...
            Assert.Equal(50, report.Summary.Duplicates);           // ... everything recognised
            Assert.Equal(0, report.Summary.Deleted);               // ... and nothing deleted although the retention says so
            Assert.Empty(sources["a1"].Deleted);
            Assert.Empty(sources["a2"].Deleted);
        }
        Assert.Equal(packsBefore, PackCount());                    // no second copy stored
        Assert.Equal(50, (await indexB.SearchAsync(new SearchQuery { Text = "Betreff" }, default)).TotalCount);

        // ---- the user turns deleting back on: only mails older than the retention go, and only after verification
        Assert.True(DeletePause.CanBeLifted(PcB, new DateTimeOffset(2026, 12, 16, 12, 0, 1, TimeSpan.Zero)));
        DeletePause.Clear(PcB);
        await using (var store = RealBackend.CreateStore(runSettings, credentials))
        {
            var runner = new ArchiveRunner(store, indexB, new PlainTextMessageParser(), new DelegateMailSourceFactory(a => sources[a.Id]), PcB, null, _clock);
            var report = await runner.RunAsync(runSettings.Accounts.ToList());
            Assert.Equal(26, report.Summary.Deleted);
        }
        Assert.Equal(Enumerable.Range(0, 13).Select(i => i.ToString()).Order(), sources["a1"].Deleted.Order());
        Assert.Equal(Enumerable.Range(0, 13).Select(i => i.ToString()).Order(), sources["a2"].Deleted.Order());
    }

    [Fact]
    public async Task Restore_TakesOverPasswordsTypedIn_AndStopsAskingForThem()
    {
        await ArchiveOnPcAAsync();
        var credentials = new MemoryCredentials();
        var env = NewPc(credentials: credentials);
        var result = await new RestoreService(env).RestoreAsync(Share, new RestoreOptions
        {
            Credentials = [new RestoreCredential("Mailgrove/a1", "anna@example.test", "geheim")],
        });
        Assert.Equal(("anna@example.test", "geheim"), credentials.Read("Mailgrove/a1"));
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(PcB, "settings.json")), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("geheim", File.ReadAllText(Path.Combine(PcB, "settings.json")));

        var plan = new RestoreService(env).Plan((await new RestoreService(env).InspectAsync(Share)));
        Assert.Equal(["Konto a2"], plan.PasswordsNeeded);
        Assert.Equal(RestoreOutcome.Restored, result.Outcome);
    }

    [Fact]
    public async Task Restore_WithoutConfigBackup_CreatesTheAccountsFromTheArchive()
    {
        await ArchiveOnPcAAsync();
        Directory.Delete(Path.Combine(Share, "config"), recursive: true);        // an archive from before the backup existed
        var restoredIndex = new InMemorySearchIndex();
        var env = NewPc(restoredIndex);
        var result = await new RestoreService(env).RestoreAsync(Share);

        Assert.Equal(RestoreOutcome.Restored, result.Outcome);
        Assert.False(result.Inspection!.HasConfigBackup);
        var accounts = env.Saved!.Accounts;
        Assert.Equal(["a1", "a2"], accounts.Select(a => a.Id));
        Assert.All(accounts, a =>
        {
            Assert.Equal(SourceKind.Imap, a.Kind);
            Assert.Equal(a.Id, a.DisplayName);
            Assert.False(a.Enabled);                                              // server details are missing: off until completed
            Assert.False(a.Retention.DeleteFromSourceAfterArchive);
        });
        Assert.All(result.Plan!.Accounts, a => Assert.True(a.NeedsServerData && !a.FromBackup));
        Assert.Equal(50, (await restoredIndex.SearchAsync(new SearchQuery(), default)).TotalCount);   // the archive is searchable regardless
        Assert.True(DeletePause.IsActive(PcB));
    }

    // ------------------------------------------------------------------ secondary dedup

    /// <summary>A source whose export is not byte-stable (like Outlook .msg): same items, different bytes on every enumeration.</summary>
    private sealed class UnstableSource(string account, IReadOnlyList<(string Id, string Subject, string? MessageId, DateTimeOffset Date)> items, int exportBase = 0) : IMailSource
    {
        private int _export = exportBase;
        public SourceKind Kind => SourceKind.Imap;
        public SourceCursor CurrentCursor => new(account, "0");

        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            _export++;
            foreach (var (id, subject, mid, date) in items)
            {
                var envelope = new MessageEnvelope
                {
                    AccountId = account, FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = id, Format = MessageFormat.Eml,
                    Date = date, Subject = subject, From = "sender@example.test", To = ["me@example.test"], MessageIdHeader = mid,
                };
                var bytes = Encoding.UTF8.GetBytes($"Subject: {subject}\r\nFrom: sender@example.test\r\nX-Export-Run: {_export}\r\n\r\nBody of {subject}\r\n");
                yield return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
            }
        }
    }

    private static IReadOnlyList<(string, string, string?, DateTimeOffset)> UnstableItems(bool withMessageId) =>
        Enumerable.Range(0, 6).Select(i => ($"{i}", $"Rechnung {i}", withMessageId ? $"<id-{i}@example.test>" : null,
            new DateTimeOffset(2025, 1, 10 + i, 8, 0, 0, TimeSpan.Zero))).ToList();

    [Fact]
    public async Task SecondaryDedup_WithoutMessageId_KeepsBothCopies_AndListsThemAsUncertain()
    {
        var local = _dir.Combine("local"); Directory.CreateDirectory(local);
        var settings = SettingsOf(local, ImapAccount("o1", new RetentionSettings()));
        var index = new InMemorySearchIndex();
        var source = new UnstableSource("o1", UnstableItems(withMessageId: false));

        async Task<RunReport> RunOnce()
        {
            await using var store = RealBackend.CreateStore(settings, new MemoryCredentials());
            var runner = new ArchiveRunner(store, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(_ => source), local, null, _clock);
            return await runner.RunAsync(settings.Accounts.ToList());
        }

        Assert.Equal(6, (await RunOnce()).Summary.Added);
        Assert.Empty(UncertainDuplicates.Read(local));                    // nothing to compare against yet

        var second = await RunOnce();                                     // same headers, other bytes, no Message-ID: identity is uncertain
        Assert.Equal(6, second.Summary.Added);                            // so the second copies are stored, never merged
        Assert.Equal(0, second.Summary.Duplicates);
        Assert.Equal(12, (await index.SearchAsync(new SearchQuery(), default)).TotalCount);

        var pairs = UncertainDuplicates.Read(local);
        Assert.Equal(6, pairs.Count);
        Assert.All(pairs, p =>
        {
            Assert.Equal("o1", p.AccountId);
            Assert.NotEqual(p.ExistingSha, p.NewSha);
            Assert.StartsWith("Rechnung", p.Subject);
        });
        Assert.Equal(6, pairs.Select(p => p.ExistingSha).Distinct().Count());
    }

    [Fact]
    public async Task SecondaryDedup_RecognisesTheSameMailsWithMessageIdAndDifferentBytes()
    {
        const bool withMessageId = true;
        var local = _dir.Combine("local"); Directory.CreateDirectory(local);
        var settings = SettingsOf(local, ImapAccount("o1", new RetentionSettings()));
        var index = new InMemorySearchIndex();
        var source = new UnstableSource("o1", UnstableItems(withMessageId));

        async Task<RunReport> RunOnce(bool lostCursors)
        {
            if (lostCursors) Directory.Delete(Path.Combine(local, "cursors"), recursive: true);
            await using var store = RealBackend.CreateStore(settings, new MemoryCredentials());
            var runner = new ArchiveRunner(store, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(_ => source), local, null, _clock);
            return await runner.RunAsync(settings.Accounts.ToList());
        }

        var first = await RunOnce(false);
        Assert.Equal(6, first.Summary.Added);
        var packs = PackCount();

        var second = await RunOnce(lostCursors: false);            // the cursor of the fake source restarts at 0: everything is read again
        Assert.Equal(0, second.Summary.Added);
        Assert.Equal(6, second.Summary.Duplicates);
        Assert.Equal(packs, PackCount());
        Assert.Equal(6, (await index.SearchAsync(new SearchQuery(), default)).TotalCount);
        Assert.Equal(6, (await FlatTreeAsync(index)).Sum(f => f.Count));
    }

    [Fact]
    public async Task SecondaryDedup_DoesNotMergeDifferentMails()
    {
        var local = _dir.Combine("local"); Directory.CreateDirectory(local);
        var settings = SettingsOf(local, ImapAccount("o1", new RetentionSettings()));
        var index = new InMemorySearchIndex();
        var items = UnstableItems(false).ToList();
        var source = new UnstableSource("o1", items);
        await using (var store = RealBackend.CreateStore(settings, new MemoryCredentials()))
            await new ArchiveRunner(store, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(_ => source), local, null, _clock)
                .RunAsync(settings.Accounts.ToList());

        // Same sender and day, but another subject; and the same subject on another day: both are new mails.
        var other = new UnstableSource("o1", [(
            "x1", "Mahnung 1", null, items[0].Item4), ("x2", items[1].Item2, null, items[1].Item4.AddDays(30))], exportBase: 50);
        await using var store2 = RealBackend.CreateStore(settings, new MemoryCredentials());
        var report = await new ArchiveRunner(store2, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(_ => other), local, null, _clock)
            .RunAsync(settings.Accounts.ToList());
        Assert.Equal(2, report.Summary.Added);
    }

    [Fact]
    public async Task SecondaryDedup_AfterRestore_CatchesUnstableExportsOfTheOldPc()
    {
        // Old PC: Outlook-like source, archived once.
        var local = PcA; Directory.CreateDirectory(local);
        var settings = SettingsOf(local, ImapAccount("o1", new RetentionSettings()));
        new SettingsService(Path.Combine(local, "settings.json"), backupToStorages: false).Save(settings);
        var indexA = new InMemorySearchIndex();
        await using (var store = RealBackend.CreateStore(settings, new MemoryCredentials()))
            Assert.Equal(6, (await new ArchiveRunner(store, indexA, new PlainTextMessageParser(),
                new DelegateMailSourceFactory(_ => new UnstableSource("o1", UnstableItems(true))), local, null, _clock).RunAsync(settings.Accounts.ToList())).Summary.Added);
        var packs = PackCount();
        Directory.Delete(PcA, recursive: true);

        // New PC: restore, then the first run exports the same items again with different bytes.
        var indexB = new InMemorySearchIndex();
        var env = NewPc(indexB);
        Assert.Equal(RestoreOutcome.Restored, (await new RestoreService(env).RestoreAsync(Share)).Outcome);
        await using var store2 = RealBackend.CreateStore(env.Saved!, new MemoryCredentials());
        var report = await new ArchiveRunner(store2, indexB, new PlainTextMessageParser(),
            new DelegateMailSourceFactory(_ => new UnstableSource("o1", UnstableItems(true))), PcB, null, _clock).RunAsync(env.Saved!.Accounts.Select(a => a with { Enabled = true }).ToList());

        Assert.Equal(0, report.Summary.Added);
        Assert.Equal(6, report.Summary.Duplicates);
        Assert.Equal(packs, PackCount());
        Assert.Equal(6, (await indexB.SearchAsync(new SearchQuery(), default)).TotalCount);
    }

    [Fact]
    public void DedupKeys_ClassifySizesAndNormalizeHeaders()
    {
        Assert.Equal(SecondaryDedup.SizeClass(1000), SecondaryDedup.SizeClass(1100));
        Assert.NotEqual(SecondaryDedup.SizeClass(1000), SecondaryDedup.SizeClass(100_000));

        using var dedup = new SecondaryDedup(_dir.Combine("dedup"));
        var date = new DateTimeOffset(2025, 3, 1, 9, 0, 0, TimeSpan.Zero);
        var a = new MessageEnvelope { AccountId = "x", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml,
            Date = date, Subject = "Hello   World", From = "A@Example.test", To = ["b@example.test", "c@example.test"] };
        dedup.Record(a, 5000, "sha-1");
        var b = a with { SourceItemId = "99", Subject = "hello world", From = "a@example.test", To = ["c@example.test", "B@example.test"] };
        Assert.Null(dedup.Find(b, 6000));                                  // header-only fingerprints never identify a message ...
        Assert.Equal("sha-1", dedup.FindWeak(b, 6000));                    // ... they only point to a candidate that is reported
        Assert.Null(dedup.FindWeak(b with { AccountId = "other" }, 6000));
        Assert.Null(dedup.FindWeak(b with { Date = date.AddSeconds(1) }, 6000));
        Assert.Null(dedup.FindWeak(b with { Date = null }, 6000));

        var withId = a with { MessageIdHeader = "<Id-1@Example.test>" };
        dedup.Record(withId, 5000, "sha-2");
        Assert.Equal("sha-2", dedup.Find(withId with { SourceItemId = "7", MessageIdHeader = "id-1@example.test" }, 5200));
        Assert.Null(dedup.Find(withId with { MessageIdHeader = "<other@example.test>" }, 5000));
        Assert.Null(dedup.Find(withId, 500_000));                          // same id, very different size: not the same message
        Assert.Null(dedup.FindWeak(withId, 5000));                         // the weak lookup is only for mails without a Message-ID
    }

    // ------------------------------------------------------------------ delete pause

    [Fact]
    public void DeletePause_NeedsOneRunAfterTheRestoreBeforeItCanBeLifted()
    {
        var restored = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        DeletePause.Set(_dir.Path, restored, "id");
        Assert.True(DeletePause.IsActive(_dir.Path));
        Assert.False(DeletePause.CanBeLifted(_dir.Path, null));
        Assert.False(DeletePause.CanBeLifted(_dir.Path, restored.AddHours(-1)));
        Assert.True(DeletePause.CanBeLifted(_dir.Path, restored.AddMinutes(5)));
        DeletePause.Clear(_dir.Path);
        Assert.False(DeletePause.IsActive(_dir.Path));
    }
}

/// <summary>Reports on the calling thread. <see cref="Progress{T}"/> posts to the thread pool, so a test that reads the list right after the call would race.</summary>
internal sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
