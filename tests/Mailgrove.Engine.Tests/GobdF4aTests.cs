using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>F4a (review fixes before 1.2.0): chain breaks without tampering, audit log robustness, fail-closed gate, anchors, law-based period, export.</summary>
public sealed partial class GobdTests
{
    private static readonly DateTimeOffset Y2020 = new(2020, 3, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Y2019 = new(2019, 3, 12, 0, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- 1. breaks without tampering

    [Fact]
    public async Task ClockSteppedBack_ANewJournalFile_StillSortsAfterTheOneItChainsTo()
    {
        await using (var plain = NewStore(null)) await Flush(plain);                  // a file written before GoBD mode
        var first = JournalList().Single();
        var future = DateTimeOffset.UtcNow.AddHours(3);                                // as if the clock ran ahead and was set back later
        var parts = Path.GetFileName(first.FullPath).Split('-');
        var renamed = Path.Combine(Path.GetDirectoryName(first.FullPath)!, $"{parts[0]}-{future:yyyyMMdd'T'HHmmss'Z'}-{parts[2]}");
        File.Move(first.FullPath, renamed);

        await using (var store = NewStore(On)) { await Flush(store); await Flush(store); }

        var files = JournalList();
        Assert.Equal(3, files.Count);
        Assert.Equal(renamed, files[0].FullPath);                                      // the new files sort after it, not before
        var keys = files.Select(f => JournalFiles.OrderKey(f.FullPath)).ToList();
        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), keys);
        Assert.Equal(3, keys.Select(k => k.Split('|')[0]).Distinct().Count());       // strictly later stamps
        var check = Check();
        Assert.True(check.Ok, string.Join("; ", check.Problems));
    }

    [Fact]
    public void AuditLog_ALastLineWithoutLineEnd_IsACrashRemnant_RecordedAndChainedAround()
    {
        using var _ = Loc.Scope("en");
        AuditLog.Append(Share, AuditEvents.ArchiveRun, new { i = 1 });
        AuditLog.Append(Share, AuditEvents.ArchiveRun, new { i = 2 });
        var path = AuditLog.PathIn(Share);
        var remnant = Encoding.UTF8.GetBytes("{\"seq\":3,\"time\":\"2026-12-1");
        using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write)) fs.Write(remnant);

        var pending = Check();                                                         // before the next write: a note, not an error
        Assert.True(pending.Ok, string.Join("; ", pending.Problems));
        Assert.Contains(pending.Notes, n => n.Contains("cut-off"));

        AuditLog.Append(Share, AuditEvents.Export, new { mails = 1 });

        var entries = AuditLog.Read(Share);
        Assert.Equal([1L, 2L, 3L, 4L], entries.Select(e => e.Seq).ToArray());
        var torn = entries[2];
        Assert.Equal(AuditEvents.TornTail, torn.Event);
        Assert.Equal(JournalChainHash.OfLine(entries[1].Raw), torn.Prev);              // chained to the last valid line, not to the remnant
        Assert.Equal(Convert.ToHexString(SHA256.HashData(remnant)).ToLowerInvariant(), torn.Details!["remnantSha256"]!.GetValue<string>());
        Assert.Equal(remnant.Length, torn.Details["remnantBytes"]!.GetValue<int>());
        Assert.Equal(JournalChainHash.OfLine(torn.Raw), entries[3].Prev);
        Assert.EndsWith("\n", File.ReadAllText(path));

        var check = Check();
        Assert.True(check.Ok, string.Join("; ", check.Problems));                     // a note, not an error
        Assert.Contains(check.Notes, n => n.Contains("cut-off") && n.Contains("entry 3"));

        // A remnant that is changed afterwards no longer matches the hash that was recorded.
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"seq\":3,\"time\":\"2026-12-1", "\"seq\":3,\"time\":\"2026-12-2"));
        Assert.Contains(Check().Problems, p => p.Kind == "audit-unreadable");
    }

    [Fact]
    public async Task AuditLog_TwoWriters_NeverTakeTheSameNumber()
    {
        var writers = Enumerable.Range(0, 2).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++) AuditLog.Append(Share, AuditEvents.ArchiveRun, new { w, i });
        })).ToArray();
        await Task.WhenAll(writers);

        var entries = AuditLog.Read(Share);
        Assert.Equal(Enumerable.Range(1, 50).Select(n => (long)n), entries.Select(e => e.Seq));
        var check = Check();
        Assert.True(check.Ok, string.Join("; ", check.Problems));
    }

    [Fact]
    public async Task ChainOrAuditProblems_AreReported_ButDoNotPauseDeleting_PackProblemsDo()
    {
        // A location with a broken audit log (reported by verify) but sound archive files.
        File.WriteAllText(AuditLog.PathIn(Share), "this is not a log line\n");
        var settings = Settings(On);
        var report = new ReplicaVerifyReport([new TargetVerifyResult(new StoreTarget("local", "Local", Share, true), true, 1, 1, 1, [])], 1);

        var withChain = await VerificationTools.WithExtraChecksAsync(settings, report, Ct);
        Assert.False(withChain.Ok);                                                    // verify exits with 1
        Assert.NotEmpty(withChain.Targets[0].Problems);
        Assert.Empty(withChain.Targets[0].PackProblems);

        VerificationTools.RecordManual(settings, withChain, deep: true, DateTimeOffset.UtcNow);
        Assert.True(new VerificationStateStore(Local).Read("local").LastOk);
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));                   // deleting is not paused

        // The same location with a pack problem: paused.
        var packBroken = report with { Targets = [report.Targets[0] with { Problems = ["Hash stimmt nicht: x.eml"] }] };
        VerificationTools.RecordManual(settings, await VerificationTools.WithExtraChecksAsync(settings, packBroken, Ct), deep: true, DateTimeOffset.UtcNow);
        Assert.False(new VerificationStateStore(Local).Read("local").LastOk);
        Assert.NotNull(VerificationGate.DeleteBlockedReason(settings));
    }

    // ---------------------------------------------------------------- 2. TryAppend never throws

    [Fact]
    public void TryAppend_NeverThrows_NotForAFileAsLocation_NotForADamagedLog()
    {
        var file = Path.Combine(_root, "a-file");
        File.WriteAllText(file, "x");
        Assert.False(AuditLog.TryAppend(file, AuditEvents.Export));                    // the location is a file

        AuditLog.Append(Share, AuditEvents.ArchiveRun);
        File.AppendAllText(AuditLog.PathIn(Share), "not json at all\n");               // a complete but unreadable last line
        Assert.False(AuditLog.TryAppend(Share, AuditEvents.Export));
        Assert.False(AuditLog.TryAppend(@"Q:\no\such\drive", AuditEvents.Export));
    }

    [Fact]
    public async Task Activate_SurvivesADamagedAuditLog_AndSkipsThatLocation()
    {
        await using (var store = NewStore(null)) await Flush(store);
        File.WriteAllText(AuditLog.PathIn(Share), "damaged\n");
        var on = GobdService.TurnOn(Settings(), null, DateTimeOffset.UtcNow);

        var activation = GobdService.Activate(on);                                     // must not throw

        Assert.Equal([Share], activation.Skipped);
        GobdService.RecordOff(on, "test");                                             // nor this
    }

    // ---------------------------------------------------------------- 3. delete gate fails closed

    [Fact]
    public void DeleteGate_MissingStateFile_DoesNotBlock_UnreadableOrCorruptOne_Does()
    {
        var settings = Settings(On);
        var path = Path.Combine(Local, "verify-state.json");
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));                   // nothing checked yet is not a failed check

        foreach (var bad in new[] { "{ not json", "", "null", "[1,2]" })
        {
            File.WriteAllText(path, bad);
            var reason = VerificationGate.DeleteBlockedReason(settings);
            Assert.NotNull(reason);
            Assert.Contains("verify-state.json", reason);
        }

        // A write replaces the damaged file (and keeps it for the user); the gate opens again.
        var now = DateTimeOffset.UtcNow;
        new VerificationStateStore(Local).Write("local", new VerificationState(now, now, now, "full", true));
        Assert.Null(VerificationGate.DeleteBlockedReason(settings));
        Assert.NotEmpty(Directory.GetFiles(Local, "verify-state.json.defekt-*"));
    }

    [Fact]
    public void VerifyState_ConcurrentWriters_DoNotLoseEachOthersTargets()
    {
        var now = DateTimeOffset.UtcNow;
        Parallel.For(0, 24, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => new VerificationStateStore(Local).Write("t" + i, new VerificationState(now, now, now, "full", true)));
        Assert.Equal(24, new VerificationStateStore(Local).ReadEvery().Count);
    }

    // ---------------------------------------------------------------- 4. re-anchoring

    [Fact]
    public async Task ReAnchor_RecordsTheChainResult_AndVerifyStillFindsTheEditInsideTheAnchoredRange()
    {
        await using (var store = NewStore(On)) { await Flush(store, 2); await Flush(store, 1); }
        var clean = ChainAnchors.Create(Share);                                        // a clean chain: re-anchoring is fine and says so
        Assert.True(clean.ChainOk);
        Assert.Equal(0, clean.ChainProblems);
        Assert.True(Check().Ok, string.Join("; ", Check().Problems));

        Rewrite(JournalList()[0].FullPath, l => [l[0].Replace("Invoice 1", "Invoice 9"), l[1]]);
        var sealedOver = ChainAnchors.Create(Share);                                   // the anchor now covers the edit
        Assert.False(sealedOver.ChainOk);
        Assert.True(sealedOver.ChainProblems > 0);
        var entry = AuditLog.Read(Share).Last(e => e.Event == AuditEvents.ChainAnchor);
        Assert.False(entry.Details!["chainOk"]!.GetValue<bool>());

        var check = Check();
        Assert.Contains(check.Problems, p => p.Kind == "journal-prev" && p.Line == 2);  // every existing prev link is checked, anchored or not
        using (Loc.Scope("en")) Assert.Contains(Check().Notes, n => n.Contains("seals"));
    }

    [Fact]
    public async Task TheStoreReadsTheGobdSettingLive()
    {
        var file = Path.Combine(_root, "live", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var service = new SettingsService(file, backupToStorages: false);
        var live = GobdSettingsSource.Live(file, new GobdSettings());
        Assert.False(live().Enabled);

        await using var store = new PackArchiveStore(Share, Local, 512L * 1024 * 1024, "HOSTA") { JournalChain = new GobdJournalChain(live) };
        await Flush(store);
        Assert.Empty(ChainAnchors.Read(Share));                                        // off: nothing chained

        service.Save(Settings(On));                                                    // turned on while the store is open
        Assert.True(live().Enabled);
        await Flush(store);
        Assert.Single(ChainAnchors.Read(Share));
        Assert.NotNull(JournalFiles.PrevOf(JournalFiles.Lines(JournalList()[^1]).First().Line));

        service.Save(GobdService.TurnOff(Settings(On), DateTimeOffset.UtcNow));
        Assert.False(live().Enabled);
        Assert.True(live().LockActive);
    }

    // ---------------------------------------------------------------- 5. retention by law

    [Fact]
    public void Retention_StartsWithTheEndOfTheCalendarYear()
    {
        Assert.Equal(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero), GobdRetention.LockedUntil(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), 10));
        Assert.Equal(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero), GobdRetention.LockedUntil(new DateTimeOffset(2020, 12, 31, 23, 59, 0, TimeSpan.Zero), 10));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), GobdRetention.LockedUntil(new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero), 6));
        Assert.Equal(new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero), GobdRetention.LockedUntil(new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero), 8));
    }

    [Fact]
    public void Retention_BasisIsTheMailDate_UnlessItIsLaterThanTheArchiveTime()
    {
        var archived = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(Y2020, GobdRetention.Basis(Y2020, archived));
        Assert.Equal(archived.AddHours(12), GobdRetention.Basis(archived.AddHours(12), archived));    // within the day of tolerance
        Assert.Equal(archived, GobdRetention.Basis(new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero), archived));   // a date in the future is not trusted
        Assert.Equal(archived, GobdRetention.Basis(null, archived));
    }

    [Fact]
    public async Task Retention_AMailWithAFutureDate_IsLockedFromItsArchiveTime_AndStatusSaysTheSame()
    {
        string sha, old;
        await using (var store = NewStore(On))
        {
            sha = await Archive(store, new DateTimeOffset(2090, 1, 1, 0, 0, 0, TimeSpan.Zero));
            old = await Archive(store, Y2020);
            await store.FlushAsync(Ct);
            var ex = await Assert.ThrowsAsync<ArchiveLockedException>(() => store.TombstoneAsync(sha, "user", Ct));
            Assert.Equal(DateTimeOffset.UtcNow.Year + 10 + 1, ex.Until.Year);
        }
        Assert.Equal(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero), GobdService.EarliestUnlock(Settings(On)));
        Assert.NotEqual(sha, old);
    }

    // ---------------------------------------------------------------- 6. the lock is not only in local settings

    [Fact]
    public async Task Tombstone_UsesTheHighestPeriodOfSettingsAndAuditLog()
    {
        string sha;
        await using (var store = NewStore(On)) { sha = await Archive(store, Y2019); await store.FlushAsync(Ct); }
        var six = new GobdSettings { Enabled = false, RetentionYears = 6, EnabledAt = DateTimeOffset.UtcNow };

        // Without a record in the audit log, six years from 2019 (until 1 Jan 2026) are over: the lock is only as strong as the local settings say.
        await using (var store = NewStore(six)) await store.TombstoneAsync(sha, "user", Ct);

        string again;
        await using (var store = NewStore(On)) { again = await Archive(store, Y2019); await store.FlushAsync(Ct); }
        AuditLog.Append(Share, AuditEvents.GobdOn, new { retentionYears = 10 });
        await using (var store = NewStore(six))
        {
            var ex = await Assert.ThrowsAsync<ArchiveLockedException>(() => store.TombstoneAsync(again, "user", Ct));
            Assert.Equal(2030, ex.Until.Year);
        }
        // Settings lost altogether (a reset PC, a copied settings.json): the audit log still holds the lock.
        await using (var store = NewStore(new GobdSettings())) await Assert.ThrowsAsync<ArchiveLockedException>(() => store.TombstoneAsync(again, "user", Ct));
    }

    [Fact]
    public async Task Audit_KeepsWritingWhileTheLockIsActive_AfterTurningOff()
    {
        await using (var store = NewStore(On)) await Flush(store);
        var off = GobdService.TurnOff(Settings(On), DateTimeOffset.UtcNow);
        Assert.Equal(1, GobdService.Record(off, AuditEvents.Verification, new { ok = true }));
        GobdService.RecordRun(off, new { state = "Succeeded" });
        Assert.Contains(AuditLog.Read(Share), e => e.Event == AuditEvents.ArchiveRun);
        Assert.Equal(0, GobdService.Record(Settings(null), AuditEvents.Verification));   // never used: nothing is written
    }

    [Fact]
    public async Task EveryGobdChangeIsLogged_EvenWhenItIsOffAfterwards()
    {
        await using (var store = NewStore(On)) await Flush(store);
        var service = new SettingsService(Path.Combine(_root, "settings.json"), backupToStorages: false);
        var on = Settings(On);
        service.Save(on);
        var off = GobdService.TurnOff(on, DateTimeOffset.UtcNow);
        service.Save(off);
        service.Save(off with { Schedule = off.Schedule with { Mode = ScheduleMode.Daily } });   // and later changes while locks stay

        var changes = AuditLog.Read(Share).Where(e => e.Event == AuditEvents.SettingsChange).ToList();
        Assert.Equal(2, changes.Count);
        var gobd = changes[0].Details!["changes"]!.AsArray().Single(c => c!["path"]!.GetValue<string>() == "gobd.enabled")!;
        Assert.Equal("true", gobd["old"]!.GetValue<string>());
        Assert.Equal("false", gobd["new"]!.GetValue<string>());
        Assert.Contains(changes[1].Details!["changes"]!.AsArray(), c => c!["path"]!.GetValue<string>() == "schedule.mode");
    }

    [Fact]
    public async Task GobdOff_StoresTheReason()
    {
        await using (var store = NewStore(On)) await Flush(store);
        GobdService.RecordOff(Settings(On), "  business closed  ");
        GobdService.RecordOff(Settings(On));
        var offs = AuditLog.Read(Share).Where(e => e.Event == AuditEvents.GobdOff).ToList();
        Assert.Equal("business closed", offs[0].Details!["reason"]!.GetValue<string>());
        Assert.Null(offs[1].Details!["reason"]);
    }

    // ---------------------------------------------------------------- 7. missing or shortened audit log

    private async Task TwoAnchorsWithAuditHistory()
    {
        await using (var store = NewStore(On)) await Flush(store);                    // anchor 1 + its audit entry
        GobdService.RecordRun(Settings(On), new { n = 1 });
        GobdService.RecordRun(Settings(On), new { n = 2 });
        await using (var off = NewStore(null)) await Flush(off);                       // written while off: no prev
        await using (var on = NewStore(On)) await Flush(on);                           // turned on again: anchor 2
        Assert.Equal(2, ChainAnchors.Read(Share).Count);
        Assert.True(ChainAnchors.Read(Share)[1].AuditLength >= 3);
        Assert.True(Check().Ok, string.Join("; ", Check().Problems));
    }

    [Fact]
    public async Task AuditLog_Missing_IsReported_WhenAnchorsExist()
    {
        await TwoAnchorsWithAuditHistory();
        File.Delete(AuditLog.PathIn(Share));
        Assert.Contains(Check().Problems, p => p.Kind == "audit-missing");
    }

    [Fact]
    public async Task AuditLog_Shortened_IsReported_ByAnchorCountAndByTheAnchorsLength()
    {
        await TwoAnchorsWithAuditHistory();
        var path = AuditLog.PathIn(Share);
        File.WriteAllLines(path, File.ReadAllLines(path).Take(1));                      // only the first entry is left
        var problems = Check().Problems;
        Assert.Contains(problems, p => p.Kind == "audit-anchors-missing");
        Assert.Contains(problems, p => p.Kind == "audit-truncated");
    }

    [Fact]
    public async Task AuditLog_RewrittenWithAConsistentChain_IsStillFoundByTheAnchor()
    {
        await TwoAnchorsWithAuditHistory();
        var path = AuditLog.PathIn(Share);
        var lines = File.ReadAllLines(path).ToList();
        var node = JsonNode.Parse(lines[1])!.AsObject();
        node["details"] = JsonNode.Parse("{\"n\":99}");                                 // change an entry ...
        lines[1] = node.ToJsonString();
        for (var i = 2; i < lines.Count; i++)                                           // ... and fix the chain behind it
        {
            var n = JsonNode.Parse(lines[i])!.AsObject();
            n["prev"] = JournalChainHash.OfLine(lines[i - 1]);
            lines[i] = n.ToJsonString();
        }
        File.WriteAllLines(path, lines);

        Assert.Contains(Check().Problems, p => p.Kind == "audit-anchor");
    }

    // ---------------------------------------------------------------- 8. settings changes with old and new value

    [Fact]
    public void SettingsChanges_NameTheOldAndNewValue_ForRulesFoldersStoragesVerificationAndGobd()
    {
        var office = new AccountSettings { Id = "office", DisplayName = "Office", Kind = SourceKind.Imap, ExcludedFolders = ["Spam"], CredentialTarget = "Mailgrove/office" };
        var a = Settings(On) with { Accounts = [office] };
        var b = a with
        {
            Accounts = [office with { ExcludedFolders = ["Spam", "Trash"], Retention = office.Retention with { DeleteFromSourceAfterArchive = true }, CredentialTarget = "Mailgrove/other" }],
            Storages = [a.Storages[0] with { Path = @"D:\other", Required = false, Enabled = false }],
            Schedule = a.Schedule with { Verification = a.Schedule.Verification with { SampleEveryDays = 3 } },
            Gobd = On with { Enabled = false, DisabledAt = DateTimeOffset.UtcNow },
        };

        var changes = GobdService.Changes(a, b).ToDictionary(c => c.Path);

        Assert.Equal(("[\"Spam\"]", "[\"Spam\",\"Trash\"]"), (changes["accounts[office].excludedFolders"].Old, changes["accounts[office].excludedFolders"].New));
        Assert.Equal(("false", "true"), (changes["accounts[office].retention.deleteFromSourceAfterArchive"].Old, changes["accounts[office].retention.deleteFromSourceAfterArchive"].New));
        Assert.Contains(Share.Replace("\\", "\\\\"), changes["storages[local].path"].Old);
        Assert.Equal("\"D:\\\\other\"", changes["storages[local].path"].New);
        Assert.Equal(("true", "false"), (changes["storages[local].required"].Old, changes["storages[local].required"].New));
        Assert.Equal(("true", "false"), (changes["storages[local].enabled"].Old, changes["storages[local].enabled"].New));
        Assert.Equal("3", changes["schedule.verification.sampleEveryDays"].New);
        Assert.Equal(("true", "false"), (changes["gobd.enabled"].Old, changes["gobd.enabled"].New));
        Assert.Equal(("***", "***"), (changes["accounts[office].credentialTarget"].Old, changes["accounts[office].credentialTarget"].New));   // secrets are never written
        Assert.DoesNotContain(changes.Values, c => (c.Old ?? "").Contains("Mailgrove/office") || (c.New ?? "").Contains("Mailgrove/other"));
        Assert.Empty(GobdService.Changes(a, a));
    }

    [Fact]
    public void SettingsChanges_AnAddedAccount_IsListedWithoutSecrets()
    {
        var a = Settings(On);
        var b = a with { Accounts = [new AccountSettings { Id = "new", DisplayName = "New", Kind = SourceKind.Imap, ImapHost = "imap.example.org", CredentialTarget = "Mailgrove/new" }] };
        var change = Assert.Single(GobdService.Changes(a, b), c => c.Path == "accounts[new]");
        Assert.Null(change.Old);
        Assert.Contains("imap.example.org", change.New);
        Assert.DoesNotContain("Mailgrove/new", change.New);
    }

    // ---------------------------------------------------------------- 9. Z3 export

    [Fact]
    public async Task Export_WritesDescriptionTombstonesFieldsAndChecksums()
    {
        string young, old;
        await using (var store = NewStore(On))
        {
            young = await Archive(store, new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero));
            old = await Archive(store, new DateTimeOffset(2010, 1, 5, 0, 0, 0, TimeSpan.Zero));
            await store.FlushAsync(Ct);
            await store.TombstoneAsync(old, "retention", Ct);
            await store.FlushAsync(Ct);
        }
        var settings = Settings(On);
        var folder = Path.Combine(_root, "export");
        await using var reader = NewStore(null);
        var result = await GobdExporter.ExportAsync(settings, reader, Share, folder, null, null, Ct);
        Assert.Equal(1, result.Mails);

        // index.xml describes both CSV files.
        var xml = new XmlDocument();
        using (var xr = XmlReader.Create(Path.Combine(folder, "index.xml"), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null })) xml.Load(xr);
        var tables = xml.SelectNodes("/DataSet/Media/Table")!.Cast<XmlNode>().ToList();
        Assert.Equal(["index.csv", "tombstones.csv"], tables.Select(t => t.SelectSingleNode("URL")!.InnerText).ToArray());
        var indexColumns = tables[0].SelectNodes("VariableLength/VariableColumn/Name")!.Cast<XmlNode>().Select(n => n.InnerText).ToArray();
        var header = File.ReadAllText(Path.Combine(folder, "index.csv"), Encoding.UTF8).Split("\r\n")[0].Split(';').Select(h => h.Trim('"')).ToArray();
        Assert.Equal(header, indexColumns);                                              // the description matches the file, column by column
        Assert.Equal(";", tables[0].SelectSingleNode("VariableLength/ColumnDelimiter")!.InnerText);
        Assert.NotNull(tables[0].SelectSingleNode("UTF8"));
        Assert.Equal("2", tables[0].SelectSingleNode("Range/From")!.InnerText);

        // tombstones.csv lists the removal.
        var tomb = File.ReadAllText(Path.Combine(folder, "tombstones.csv"), Encoding.UTF8).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, tomb.Length);
        Assert.Contains($"\"{old}\";\"retention\";\"yes\"", tomb[1]);

        Assert.Contains("audit.jsonl", File.ReadAllText(Path.Combine(folder, "FIELDS.txt")));
        Assert.Contains("remnantSha256", File.ReadAllText(Path.Combine(folder, "FIELDS.txt")));

        // SHA256SUMS.txt covers every other file, and every hash is right.
        var sums = File.ReadAllLines(Path.Combine(folder, "SHA256SUMS.txt")).Select(l => (Hash: l[..64], Path: l[66..])).ToList();
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Where(f => f != "SHA256SUMS.txt").OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.Equal(files, sums.Select(s => s.Path).ToList());
        foreach (var (hash, rel) in sums)
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, rel)))).ToLowerInvariant());
        Assert.Contains(sums, s => s.Path == $"mails/2026/{young}.eml");
    }

    [Fact]
    public void ProcedureTemplate_AndReadme_SayWhatTheLawAndTheProgramDo()
    {
        foreach (var german in new[] { false, true })
        {
            var doc = GobdProcedureDoc.Render(Settings(On), german, DateTimeOffset.UtcNow);
            Assert.Contains("§ 147 Abs. 3 Satz 5 AO", doc);                              // suspension of expiry
            Assert.Contains("§ 147 Abs. 4 AO", doc);                                     // year-end rule
            Assert.Contains("6", doc); Assert.Contains("8", doc); Assert.Contains("10", doc);
            Assert.Contains("Rz. 135", doc);
            Assert.DoesNotContain("blocked until the retention period ends", doc);
            Assert.DoesNotContain("ist bis zum Ende der Aufbewahrungsfrist gesperrt", doc);
            var readme = GobdTemplates.Get("export-readme", german);
            Assert.Contains("SHA256SUMS.txt", readme);
            Assert.Contains("tombstones.csv", readme);
        }
    }
}
