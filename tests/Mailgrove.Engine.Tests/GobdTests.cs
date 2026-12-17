using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>The journal event exactly as version 1.1.0 knew it (no "prev"): what an old reader deserializes into.</summary>
internal sealed record JournalEvent110
{
    public required JournalEventType Type { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required string Sha256 { get; init; }
    public MessageEnvelope? Envelope { get; init; }
    public string? PackId { get; init; }
    public string? Reason { get; init; }
}

/// <summary>GoBD mode (W4/P4): hash chain, anchor, audit log, deletion lock, export, procedure documentation, switching rules.</summary>
public sealed partial class GobdTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mg-gobd-" + Guid.NewGuid().ToString("N")[..8]);
    private string Share => Path.Combine(_root, "share");
    private string Local => Path.Combine(_root, "local");
    private static CancellationToken Ct => CancellationToken.None;
    private int _n;

    public GobdTests()
    {
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Local);
    }

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (!Directory.Exists(_root)) return;
                foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, true);
                return;
            }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static readonly GobdSettings On = new() { Enabled = true, RetentionYears = 10, EnabledAt = DateTimeOffset.UtcNow };

    private PackArchiveStore NewStore(GobdSettings? gobd)
    {
        var store = new PackArchiveStore(Share, Local, 512L * 1024 * 1024, "HOSTA");
        if (gobd is not null) store.JournalChain = new GobdJournalChain(() => gobd);
        return store;
    }

    private static MessageEnvelope Env(int i, DateTimeOffset? date = null) => new()
    {
        AccountId = "acc1", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
        Subject = "Invoice " + i, From = "a@example.org", To = ["b@example.org"], MessageIdHeader = $"<{i}@test>",
        Date = date ?? new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
    };

    private static byte[] Mail(int i) => Encoding.ASCII.GetBytes($"Message-ID: <{i}@test>\r\nSubject: Invoice {i}\r\n\r\nBody of mail {i}\r\n");
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private async Task<string> Archive(PackArchiveStore store, DateTimeOffset? date = null)
    {
        var i = ++_n;
        var data = Mail(i);
        await store.PutAsync(Env(i, date), new MemoryStream(data), Ct);
        return Sha(data);
    }

    /// <summary>One flush = one journal file with the given number of mails.</summary>
    private async Task Flush(PackArchiveStore store, int mails = 1, DateTimeOffset? date = null)
    {
        for (var k = 0; k < mails; k++) await Archive(store, date);
        await store.FlushAsync(Ct);
    }

    private static void Unlock(string path) => File.SetAttributes(path, FileAttributes.Normal);

    private static void Rewrite(string path, Func<string[], string[]> change)
    {
        Unlock(path);
        File.WriteAllLines(path, change(File.ReadAllLines(path)), new UTF8Encoding(false));
    }

    private List<JournalFiles.JournalFile> JournalList() => JournalFiles.List(Share);

    private IntegrityCheckResult Check(bool enabled = true) => GobdChainCheck.Instance.Check(Share, new IntegrityCheckOptions(enabled));

    private AppSettings Settings(GobdSettings? gobd = null) => new()
    {
        Storages = [new StorageTarget { Id = "local", DisplayName = "Local", Kind = StorageKind.LocalFolder, Path = Share }],
        LocalDataDir = Local,
        Gobd = gobd,
    };

    // ---------------------------------------------------------------- hash chain

    [Fact]
    public async Task Chain_EveryNewLineCarriesHashOfPreviousLine_AndCheckIsOk()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); await Flush(store, 1); }

        var lines = JournalList().SelectMany(f => JournalFiles.Lines(f).Select(l => l.Line)).ToList();
        Assert.Equal(3, lines.Count);
        var anchor = Assert.Single(ChainAnchors.Read(Share));
        Assert.Equal(anchor.Sha256, JournalFiles.PrevOf(lines[0]));
        Assert.Equal(JournalChainHash.OfLine(lines[0]), JournalFiles.PrevOf(lines[1]));
        Assert.Equal(JournalChainHash.OfLine(lines[1]), JournalFiles.PrevOf(lines[2]));
        var check = Check();
        Assert.True(check.Applicable);
        Assert.True(check.Ok, string.Join("; ", check.Problems));
        Assert.Equal(3, check.JournalLines);
    }

    [Fact]
    public async Task WithoutGobd_JournalIsUnchanged_NoPrev_NoGobdFolder_NotApplicable()
    {
        await using (var store = NewStore(null)) await Flush(store, 2);

        var lines = JournalList().SelectMany(f => JournalFiles.Lines(f).Select(l => l.Line)).ToList();
        Assert.All(lines, l => Assert.DoesNotContain("\"prev\"", l));
        Assert.False(Directory.Exists(Path.Combine(Share, "gobd")));
        Assert.False(File.Exists(Path.Combine(Share, "audit.jsonl")));
        Assert.False(Check(false).Applicable);
    }

    [Fact]
    public async Task OldReader_StillReadsChainedJournal()
    {
        await using (var store = NewStore(On)) await Flush(store, 2);
        // A reader of format 1.1.0 knows no "prev": its journal event has no such member, and it reads the same lines (unknown members are skipped).
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
        foreach (var l in JournalList().SelectMany(f => JournalFiles.Lines(f)))
        {
            Assert.Contains("\"prev\"", l.Line);
            var ev = JsonSerializer.Deserialize<JournalEvent110>(l.Line, options)!;
            Assert.Equal(JournalEventType.Added, ev.Type);
            Assert.StartsWith("Invoice ", ev.Envelope!.Subject);
            Assert.False(string.IsNullOrEmpty(ev.PackId));
        }
        await using var reopened = NewStore(null);   // GoBD off again: the archive is still fully readable
        var events = new List<JournalEvent>();
        await foreach (var e in reopened.ReadJournalAsync(Ct)) events.Add(e);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task Anchor_HashesExistingJournal_ThenChainContinues_EditOfOldEntryIsFoundWithFile()
    {
        await using (var plain = NewStore(null)) await Flush(plain, 2);   // before GoBD mode
        var oldFile = JournalList().Single();
        await using (var store = NewStore(On)) { await Flush(store, 1); await Flush(store, 1); }

        var anchor = ChainAnchors.Read(Share).Single();
        Assert.Equal(oldFile.Key, anchor.UpToFile);
        Assert.Equal(2, anchor.Lines);
        Assert.True(Check().Ok, string.Join("; ", Check().Problems));

        Rewrite(oldFile.FullPath, l => [l[0].Replace("Invoice 1", "Invoice 9"), l[1]]);
        var problem = Assert.Single(Check().Problems);
        Assert.Equal("journal-anchor", problem.Kind);
        Assert.EndsWith(Path.GetFileName(oldFile.FullPath), problem.File);
    }

    [Fact]
    public async Task Chain_EditedEntry_IsReportedWithPosition()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); await Flush(store, 1); }
        var first = JournalList()[0];
        Rewrite(first.FullPath, l => [l[0].Replace("Invoice 1", "Invoice 7"), l[1]]);

        var problem = Assert.Single(Check().Problems);
        Assert.Equal("journal-prev", problem.Kind);
        Assert.EndsWith(Path.GetFileName(first.FullPath), problem.File);
        Assert.Equal(2, problem.Line);   // the line after the edited one no longer matches
        Assert.Contains(Path.GetFileName(first.FullPath) + ", line 2", problem.ToString());
    }

    [Fact]
    public async Task Chain_RemovedMiddleFile_IsReportedAtTheNextFile()
    {
        await using (var store = NewStore(On)) { await Flush(store); await Flush(store); await Flush(store); }
        var files = JournalList();
        Assert.Equal(3, files.Count);
        Unlock(files[1].FullPath);
        File.Delete(files[1].FullPath);

        var problem = Assert.Single(Check().Problems);
        Assert.Equal("journal-prev", problem.Kind);
        Assert.EndsWith(Path.GetFileName(files[2].FullPath), problem.File);
        Assert.Equal(1, problem.Line);
    }

    [Fact]
    public async Task Chain_InsertedLine_IsReported()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); }
        var f = JournalList()[0];
        Rewrite(f.FullPath, l => [l[0], l[0], l[1]]);   // a duplicated entry
        Assert.Contains(Check().Problems, p => p.Kind == "journal-prev");
    }

    [Fact]
    public async Task Chain_LineWithoutPrev_AfterChainStart_IsAProblemOnlyWhileGobdIsOn()
    {
        await using (var store = NewStore(On)) { await Flush(store); }
        await using (var plain = NewStore(null)) { await Flush(plain); }   // written while GoBD mode was off

        var onResult = Check(enabled: true);
        Assert.Contains(onResult.Problems, p => p.Kind == "journal-unchained");
        var offResult = Check(enabled: false);
        Assert.True(offResult.Ok, string.Join("; ", offResult.Problems));
        Assert.Contains(offResult.Notes, n => n.Contains("not protected"));
    }

    [Fact]
    public async Task TurnedOnAgain_AfterUnchainedEntries_NewAnchorCoversThem_AndCheckIsOk()
    {
        await using (var store = NewStore(On)) { await Flush(store); }
        await using (var plain = NewStore(null)) { await Flush(plain); }
        await using (var again = NewStore(On)) { await Flush(again); }

        Assert.Equal(2, ChainAnchors.Read(Share).Count);
        var check = Check();
        Assert.True(check.Ok, string.Join("; ", check.Problems));
    }

    [Fact]
    public async Task Audit_RecordedJournalEnd_RemovedTailFileIsFound()
    {
        var settings = Settings(On);
        await using (var store = NewStore(On)) { await Flush(store); await Flush(store); }
        GobdService.RecordRun(settings, new { state = "Succeeded" });
        Assert.True(Check().Ok);

        var last = JournalList()[^1];
        Unlock(last.FullPath);
        File.Delete(last.FullPath);
        Assert.Contains(Check().Problems, p => p.Kind == "journal-truncated");
    }

    // ---------------------------------------------------------------- audit log

    [Fact]
    public void Audit_AppendsChainedEntries_WithTimeMachineAndUser()
    {
        AuditLog.Append(Share, AuditEvents.GobdOn, new { retentionYears = 10 });
        AuditLog.Append(Share, AuditEvents.Export, new { mails = 3 });
        var entries = AuditLog.Read(Share);
        Assert.Equal([1L, 2L], entries.Select(e => e.Seq).ToArray());
        Assert.Equal(AuditLog.Genesis, entries[0].Prev);
        Assert.Equal(JournalChainHash.OfLine(entries[0].Raw), entries[1].Prev);
        Assert.Equal(Environment.MachineName, entries[0].Machine);
        Assert.Equal(Environment.UserName, entries[0].User);
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - entries[0].Time).TotalMinutes) < 5);
        Assert.Equal(10, entries[0].Details!["retentionYears"]!.GetValue<int>());
        Assert.True(Check().Ok);
    }

    [Fact]
    public void Audit_EditedOrRemovedEntry_IsReportedWithLine()
    {
        for (var i = 0; i < 4; i++) AuditLog.Append(Share, AuditEvents.ArchiveRun, new { i });
        var path = AuditLog.PathIn(Share);
        File.WriteAllLines(path, File.ReadAllLines(path).Where((_, idx) => idx != 1));   // remove entry 2

        var problems = Check().Problems;
        Assert.Contains(problems, p => p.Kind == "audit-prev" && p.Line == 2);
        Assert.Contains(problems, p => p.Kind == "audit-seq" && p.Line == 2);
    }

    [Fact]
    public async Task Audit_SettingsChangeAndRun_OnlyWhileGobdIsOn()
    {
        await using (var store = NewStore(On)) await Flush(store);   // creates format.json
        Assert.Equal(0, GobdService.Record(Settings(null), AuditEvents.SettingsChange));
        Assert.Equal(1, GobdService.Record(Settings(On), AuditEvents.SettingsChange, new { areas = new[] { "schedule" } }));
        Assert.Equal("settingsChange", AuditLog.Read(Share).Single(e => e.Event == "settingsChange").Event);
    }

    [Fact]
    public async Task SettingsService_Save_RecordsOldAndNewValueOfWhatChanged_NothingElse()
    {
        await using (var store = NewStore(On)) await Flush(store);
        var file = Path.Combine(_root, "settings.json");
        var service = new SettingsService(file);
        var s = Settings(On);
        service.Save(s);
        service.Save(s with { Schedule = s.Schedule with { Mode = ScheduleMode.Daily } });

        var entry = AuditLog.Read(Share).Single(e => e.Event == AuditEvents.SettingsChange);
        Assert.Equal("schedule", entry.Details!["areas"]![0]!.GetValue<string>());
        var all = entry.Details["changes"]!.AsArray();
        var change = Assert.Single(all, c => c!["path"]!.GetValue<string>() == "schedule.mode")!;
        Assert.All(all, c => Assert.StartsWith("schedule.", c!["path"]!.GetValue<string>()));   // derived values of the schedule may follow; nothing else
        Assert.Equal("schedule.mode", change["path"]!.GetValue<string>());
        Assert.Equal("\"Daily\"", change["new"]!.GetValue<string>());
        Assert.DoesNotContain(Share.Replace("\\", "\\\\"), entry.Raw);   // what did not change is not written
    }

    // ---------------------------------------------------------------- deletion lock

    [Fact]
    public async Task Tombstone_BeforePeriodEnds_IsRefused_WithDate_AfterwardsAllowed()
    {
        string young, old;
        await using (var store = NewStore(On))
        {
            young = await Archive(store, new DateTimeOffset(2020, 3, 12, 0, 0, 0, TimeSpan.Zero));
            old = await Archive(store, new DateTimeOffset(2010, 1, 5, 0, 0, 0, TimeSpan.Zero));
            await store.FlushAsync(Ct);

            var ex = await Assert.ThrowsAsync<ArchiveLockedException>(() => store.TombstoneAsync(young, "user", Ct));
            Assert.Equal(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero), ex.Until);   // end of 2020 + 10 years: 1 Jan 2031
            Assert.Contains("2031", ex.Message);
            await store.TombstoneAsync(old, "retention", Ct);   // 2010 + 10 years < now
            await store.FlushAsync(Ct);
        }
        var tombstones = new List<string>();
        await using (var reopened = NewStore(null)) await foreach (var e in reopened.ReadJournalAsync(Ct)) if (e.Type == JournalEventType.Tombstoned) tombstones.Add(e.Sha256);
        Assert.Equal([old], tombstones);
        Assert.NotEqual(young, old);
    }

    [Fact]
    public async Task Tombstone_AfterTurningOff_LockStays()
    {
        var off = On with { Enabled = false, DisabledAt = DateTimeOffset.UtcNow };
        Assert.True(off.LockActive);
        string sha;
        await using (var store = NewStore(On)) { sha = await Archive(store, new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero)); await store.FlushAsync(Ct); }
        await using (var store = NewStore(off)) await Assert.ThrowsAsync<ArchiveLockedException>(() => store.TombstoneAsync(sha, "user", Ct));
    }

    [Fact]
    public async Task Tombstone_WithGobdNeverUsed_IsNotBlocked()
    {
        string sha;
        await using (var store = NewStore(new GobdSettings())) { sha = await Archive(store, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)); await store.FlushAsync(Ct); await store.TombstoneAsync(sha, "user", Ct); }
    }

    [Fact]
    public void ArchiveLockedException_TextIsLocalized()
    {
        var until = new DateTimeOffset(2030, 3, 12, 0, 0, 0, TimeSpan.Zero);
        using (Loc.Scope("de")) Assert.Contains("nicht aus dem Archiv entfernt", new ArchiveLockedException("abc", until).Message);
        using (Loc.Scope("en")) Assert.Contains("cannot be removed from the archive", new ArchiveLockedException("abc", until).Message);
    }

    // ---------------------------------------------------------------- switching

    [Fact]
    public void TurnOn_DefaultsToTenYears_AcceptsSixEightTen_RefusesOthers()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(10, GobdService.TurnOn(new AppSettings(), null, now).GobdMode.RetentionYears);
        foreach (var y in new[] { 6, 8, 10 }) Assert.Equal(y, GobdService.TurnOn(new AppSettings(), y, now).GobdMode.RetentionYears);
        foreach (var y in new[] { 0, 5, 7, 11, -1 }) Assert.Equal("invalid", Assert.Throws<GobdException>(() => GobdService.TurnOn(new AppSettings(), y, now)).Code);
        var on = GobdService.TurnOn(new AppSettings(), 8, now);
        Assert.True(on.GobdMode.Enabled);
        Assert.Equal(now, on.GobdMode.EnabledAt);
        Assert.Null(on.GobdMode.DisabledAt);
    }

    [Fact]
    public void TurnOff_StopsProtection_ButLocksStay_AndPeriodCannotBeShortened()
    {
        var now = DateTimeOffset.UtcNow;
        var on = GobdService.TurnOn(new AppSettings(), 8, now);
        var off = GobdService.TurnOff(on, now.AddDays(1));
        Assert.False(off.GobdMode.Enabled);
        Assert.True(off.GobdMode.LockActive);
        Assert.Equal(now, off.GobdMode.EnabledAt);
        Assert.Equal(now.AddDays(1), off.GobdMode.DisabledAt);
        Assert.Equal(8, off.GobdMode.RetentionYears);

        Assert.Equal("shorten", Assert.Throws<GobdException>(() => GobdService.TurnOn(off, 6, now)).Code);
        var again = GobdService.TurnOn(off, 10, now.AddDays(2));   // extending is fine
        Assert.Equal(10, again.GobdMode.RetentionYears);
        Assert.Equal(now, again.GobdMode.EnabledAt);   // the first start stays on record
        Assert.Null(again.GobdMode.DisabledAt);
        Assert.False(GobdService.TurnOff(new AppSettings(), now).GobdMode.LockActive);   // never used: nothing to keep
    }

    [Fact]
    public async Task Activate_AnchorsExistingJournal_AndWritesGobdOnEntry_SkipsLocationWithoutArchive()
    {
        await using (var plain = NewStore(null)) await Flush(plain, 2);
        var other = Path.Combine(_root, "empty");
        Directory.CreateDirectory(other);
        var s = GobdService.TurnOn(Settings() with { Storages = [.. Settings().Storages, new StorageTarget { Id = "x", DisplayName = "X", Kind = StorageKind.LocalFolder, Path = other }] }, 10, DateTimeOffset.UtcNow);

        var result = GobdService.Activate(s);
        Assert.Equal([Share], result.Anchored);
        Assert.Equal([other], result.Skipped);
        Assert.Equal(2, ChainAnchors.Read(Share).Single().Lines);
        Assert.Contains(AuditLog.Read(Share), e => e.Event == AuditEvents.GobdOn);
        Assert.False(Directory.Exists(Path.Combine(other, "gobd")));
    }

    [Fact]
    public void Settings_WithoutGobd_AreWrittenWithoutTheKey_AndOldFilesLoad()
    {
        var service = new SettingsService(Path.Combine(_root, "s.json"));
        service.Save(Settings(null));
        Assert.DoesNotContain("\"gobd\"", File.ReadAllText(Path.Combine(_root, "s.json")), StringComparison.OrdinalIgnoreCase);
        Assert.False(service.Load().GobdMode.Enabled);
        service.Save(Settings(On));
        var loaded = service.Load();
        Assert.True(loaded.GobdMode.Enabled);
        Assert.Equal(10, loaded.GobdMode.RetentionYears);
    }

    // ---------------------------------------------------------------- storage protection

    [Fact]
    public async Task FinishedPacksAndJournalFiles_GetReadOnlyAttribute_OnlyWhileGobdIsOn()
    {
        await using (var store = NewStore(On)) await Flush(store);
        var files = Directory.EnumerateFiles(Share, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".zip") || f.EndsWith(".jsonl") && f.Contains("journal")).ToList();
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.True(File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly), f));

        var other = Path.Combine(_root, "plain");
        Directory.CreateDirectory(other);
        await using (var plain = new PackArchiveStore(other, Path.Combine(_root, "local2"), 512L * 1024 * 1024, "HOSTA"))
        {
            await plain.PutAsync(Env(1), new MemoryStream(Mail(1)), Ct);
            await plain.FlushAsync(Ct);
        }
        Assert.All(Directory.EnumerateFiles(other, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".zip") || f.EndsWith(".jsonl")),
            f => Assert.False(File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly), f));
    }

    [Fact]
    public void StorageProbe_ReportsKind_AndReadOnlyAttribute_AndLeavesNothingBehind()
    {
        var p = GobdStorageProbe.Probe(Share);
        Assert.Equal("local", p.Kind);
        Assert.True(p.ReadOnlyAttribute);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Share));
        Assert.Equal("network", GobdStorageProbe.Probe(@"\\nas\archive\mailgrove").Kind);
    }

    // ---------------------------------------------------------------- export

    [Fact]
    public async Task Export_WritesOriginalsIndexAuditJournalAndReport()
    {
        string a, b;
        await using (var store = NewStore(On))
        {
            a = await Archive(store, new DateTimeOffset(2025, 2, 1, 8, 0, 0, TimeSpan.Zero));
            b = await Archive(store, new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero));
            await store.FlushAsync(Ct);
        }
        var settings = Settings(On);
        GobdService.RecordRun(settings, new { state = "Succeeded" });
        var folder = Path.Combine(_root, "export");

        await using var reader = NewStore(null);
        var result = await GobdExporter.ExportAsync(settings, reader, Share, folder, null, null, Ct);

        Assert.Equal(2, result.Mails);
        Assert.Equal(0, result.Problems);
        Assert.True(result.ChainOk);
        Assert.Equal(Mail(1), File.ReadAllBytes(Path.Combine(folder, "mails", "2025", a + ".eml")));
        Assert.Equal(Sha(File.ReadAllBytes(Path.Combine(folder, "mails", "2026", b + ".eml"))), b);

        var csv = File.ReadAllText(Path.Combine(folder, "index.csv"), Encoding.UTF8).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("\"date\";\"from\";\"to\";\"subject\";\"message-id\";\"sha256\";\"pack\";\"account\";\"file\"", csv[0]);
        Assert.Equal(3, csv.Length);
        Assert.Contains($"\"2025-02-01T08:00:00Z\";\"a@example.org\";\"b@example.org\";\"Invoice 1\";\"<1@test>\";\"{a}\";\"pack-", csv[1]);
        Assert.Contains(";\"acc1\";\"mails/2025/" + a + ".eml\"", csv[1]);

        Assert.True(File.Exists(Path.Combine(folder, "audit", "audit.jsonl")));
        Assert.True(File.Exists(Path.Combine(folder, "audit", "anchors.jsonl")));
        Assert.Equal(JournalList().Count, Directory.EnumerateFiles(Path.Combine(folder, "journal"), "*.jsonl", SearchOption.AllDirectories).Count());
        Assert.Contains("no problems", File.ReadAllText(Path.Combine(folder, "verification-report.txt")));
        Assert.Contains("not certified", File.ReadAllText(Path.Combine(folder, "verification-report.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "README.txt")));
        Assert.Contains(AuditLog.Read(Share), e => e.Event == AuditEvents.Export);
    }

    [Fact]
    public async Task Export_DateRange_FiltersByMailDate_AndRefusesNonEmptyFolder()
    {
        await using (var store = NewStore(On))
        {
            await Archive(store, new DateTimeOffset(2025, 2, 1, 8, 0, 0, TimeSpan.Zero));
            await Archive(store, new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero));
            await store.FlushAsync(Ct);
        }
        await using var reader = NewStore(null);
        var folder = Path.Combine(_root, "export");
        var r = await GobdExporter.ExportAsync(Settings(On), reader, Share, folder, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero), Ct);
        Assert.Equal(1, r.Mails);
        Assert.Single(File.ReadAllLines(Path.Combine(folder, "index.csv")).Skip(1));

        var ex = await Assert.ThrowsAsync<GobdException>(() => GobdExporter.ExportAsync(Settings(On), reader, Share, folder, null, null, Ct));
        Assert.Equal("not-empty", ex.Code);
    }

    [Fact]
    public async Task Export_AfterTamperingWithJournal_ReportsProblem()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); await Flush(store, 1); }
        Rewrite(JournalList()[0].FullPath, l => [l[0].Replace("Invoice 1", "Invoice 5"), l[1]]);
        await using var reader = NewStore(null);
        var r = await GobdExporter.ExportAsync(Settings(On), reader, Share, Path.Combine(_root, "export"), null, null, Ct);
        Assert.False(r.ChainOk);
        Assert.True(r.Problems > 0);
        Assert.DoesNotContain("no problems", File.ReadAllText(Path.Combine(_root, "export", "verification-report.txt")));
    }

    // ---------------------------------------------------------------- procedure documentation

    [Fact]
    public void ProcedureDoc_IsFilledWithRealSettings_AndKeepsPlaceholders_EnglishAndGerman()
    {
        var s = Settings(On with { RetentionYears = 8 }) with
        {
            Accounts = [new AccountSettings { Id = "office", DisplayName = "Office Mueller", Kind = SourceKind.Imap, EmailAddress = "o@example.org" }],
            Schedule = new ScheduleSettings { Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(2, 30) },
        };
        var en = GobdProcedureDoc.Render(s, german: false, DateTimeOffset.Parse("2026-12-17T10:00:00Z"));
        var de = GobdProcedureDoc.Render(s, german: true, DateTimeOffset.Parse("2026-12-17T10:00:00Z"));

        foreach (var text in new[] { en, de })
        {
            Assert.Contains("Office Mueller", text);
            Assert.Contains(Share, text);
            Assert.Contains("8", text);
            Assert.Contains("02:30", text);
            Assert.Contains("2026-12-17", text);
            Assert.Contains("[TODO", text);
            Assert.DoesNotContain("{{", text);
        }
        Assert.Contains("not certified", en);
        Assert.Contains("nicht zertifiziert", de);
        Assert.Contains("Procedure documentation", en);
        Assert.Contains("Verfahrensdokumentation", de);
        Assert.NotEqual(en, de);
    }

    // ---------------------------------------------------------------- interface for verify (P3)

    [Fact]
    public async Task IIntegrityCheck_IsTheOnlyThingVerifyNeedsToCall()
    {
        await using (var store = NewStore(On)) await Flush(store);
        IIntegrityCheck check = GobdChainCheck.Instance;
        var result = await check.CheckAsync(Share, new IntegrityCheckOptions(true), Ct);
        Assert.Equal("gobd-chain", check.Name);
        Assert.True(result.Applicable);
        Assert.True(result.Ok);
        var none = await check.CheckAsync(Path.Combine(_root, "nothing-here"), new IntegrityCheckOptions(true), Ct);
        Assert.False(none.Applicable);
        Assert.True(none.Ok);
    }

    [Fact]
    public async Task ProblemText_IsLocalized()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); }
        Rewrite(JournalList()[0].FullPath, l => [l[0].Replace("Invoice 1", "Invoice 7"), l[1]]);
        using (Loc.Scope("de"))
        {
            var p = Check().Problems.Single();
            Assert.Contains("Kette unterbrochen", p.Message);
            Assert.Contains("Zeile 2", p.ToString());
        }
        using (Loc.Scope("en"))
        {
            var p = Check().Problems.Single();
            Assert.Contains("Chain broken", p.Message);
            Assert.Contains("line 2", p.ToString());
        }
    }

    // --- review RV4-M1: every save path keeps the GoBD lock -------------------------------------------------------------------------------

    [Fact]
    public void A_save_without_a_gobd_block_keeps_the_lock_and_the_period()
    {
        var on = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z") };
        var imported = new AppSettings();                                    // e.g. "config import" of a file without "gobd"
        var kept = SettingsService.KeepGobdLock(on, imported).GobdMode;
        Assert.True(kept.Enabled);
        Assert.True(kept.LockActive);
        Assert.Equal(on.EnabledAt, kept.EnabledAt);
        Assert.Equal(10, kept.RetentionYears);
    }

    [Fact]
    public void A_save_can_not_shorten_the_period_or_clear_the_start()
    {
        var on = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z") };
        var next = new AppSettings { Gobd = new GobdSettings { Enabled = true, RetentionYears = 6, EnabledAt = null } };
        var kept = SettingsService.KeepGobdLock(on, next).GobdMode;
        Assert.Equal(10, kept.RetentionYears);
        Assert.Equal(on.EnabledAt, kept.EnabledAt);
    }

    [Fact]
    public void Turning_off_the_documented_way_still_works_and_the_lock_stays()
    {
        var before = new AppSettings { Gobd = new GobdSettings { Enabled = true, RetentionYears = 8, EnabledAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z") } };
        var off = GobdService.TurnOff(before, DateTimeOffset.Parse("2026-06-01T00:00:00Z"));
        var kept = SettingsService.KeepGobdLock(before.GobdMode, off).GobdMode;
        Assert.False(kept.Enabled);
        Assert.True(kept.LockActive);
        Assert.Equal(8, kept.RetentionYears);
    }

    [Fact]
    public void Without_gobd_ever_used_a_save_is_unchanged()
    {
        var next = new AppSettings();
        Assert.Same(next, SettingsService.KeepGobdLock(new GobdSettings(), next));
    }
}
