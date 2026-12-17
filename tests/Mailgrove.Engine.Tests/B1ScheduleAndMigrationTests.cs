using System.Xml.Linq;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Package B1: defaults (hourly schedule, deleting at most once a day, check plan) and migration alter settings.json.</summary>
public class B1ScheduleAndMigrationTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string Exe = @"C:\Program Files\Mailgrove\Mailgrove.Agent.exe";

    // ---------------------------------------------------------------- Standards

    [Fact]
    public void Defaults_AreHourlyWithCatchUp_AutostartOn_PstAuto_VerificationWeeklyAndMonthly()
    {
        var s = new AppSettings();

        Assert.Equal(ScheduleMode.Hourly, s.Schedule.Mode);
        Assert.True(s.Schedule.IsActive);
        Assert.True(s.Schedule.RunAtLogon);
        Assert.True(s.Schedule.CatchUpMissedRuns);
        Assert.Equal(new TimeOnly(1, 0), s.Schedule.DailyAt);
        Assert.True(s.Schedule.DeleteAtMostOncePerDay);
        Assert.True(s.Integration.AutostartInTray);
        Assert.Equal(PstImportMode.Auto, s.PstImport);
        Assert.Equal(7, s.Schedule.Verification.SampleEveryDays);
        Assert.Equal(7, s.Schedule.Verification.SampleRecentDays);
        Assert.Equal(2, s.Schedule.Verification.SamplePercent);
        Assert.Equal(30, s.Schedule.Verification.FullEveryDays);
        Assert.False(new AccountSettings { Id = "a", DisplayName = "a", Kind = SourceKind.Imap }.Retention.DeleteFromSourceAfterArchive);
        Assert.Equal(365, new RetentionSettings().DeleteOlderThanDays);
        Assert.False(new RetentionSettings().PermanentDelete);
    }

    [Fact]
    public void Load_MissingFile_GivesDocumentsMailgroveAsLocalTarget()
    {
        using var dir = new TempDir();

        var loaded = new SettingsService(dir.Combine("none.json")).Load();

        var target = Assert.Single(loaded.Storages);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Mailgrove"), target.Path);
        Assert.Equal(ScheduleMode.Hourly, loaded.Schedule.Mode);
    }

    [Theory]
    [InlineData(ScheduleMode.Hourly, 30)]
    [InlineData(ScheduleMode.Daily, 20 * 60)]
    public void EffectiveMinGap_HourlyIsHalfAnHour_DailyFollowsMinHours(ScheduleMode mode, int minutes)
    {
        var s = new ScheduleSettings { Mode = mode, MinHoursBetweenRuns = 20 };
        Assert.Equal(TimeSpan.FromMinutes(minutes), s.EffectiveMinGap);
    }

    // ---------------------------------------------------------------- Task-XML

    private static XDocument Build(ScheduleSettings s) => XDocument.Parse(SchedulerService.BuildTaskXml(s, Exe));

    [Fact]
    public void Xml_Hourly_HasRepeatingTimeTriggerAndLogonTrigger_NoDailyNoIdle()
    {
        var triggers = Build(new ScheduleSettings { Mode = ScheduleMode.Hourly }).Root!.Element(T + "Triggers")!;

        var time = triggers.Element(T + "TimeTrigger")!;
        Assert.Equal("PT1H", time.Element(T + "Repetition")!.Element(T + "Interval")!.Value);
        Assert.Null(time.Element(T + "Repetition")!.Element(T + "Duration"));   // without Duration: forever
        Assert.NotNull(triggers.Element(T + "LogonTrigger"));
        Assert.Null(triggers.Element(T + "CalendarTrigger"));
        Assert.Null(triggers.Element(T + "IdleTrigger"));
    }

    [Fact]
    public void Xml_Hourly_WithoutLogon_HasNoLogonTrigger()
    {
        var triggers = Build(new ScheduleSettings { Mode = ScheduleMode.Hourly, RunAtLogon = false }).Root!.Element(T + "Triggers")!;
        Assert.Null(triggers.Element(T + "LogonTrigger"));
        Assert.NotNull(triggers.Element(T + "TimeTrigger"));
    }

    [Fact]
    public void Xml_Daily_StillHasCalendarTriggerAtTheChosenTime()
    {
        var triggers = Build(new ScheduleSettings { Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(1, 0) }).Root!.Element(T + "Triggers")!;

        Assert.EndsWith("T01:00:00", triggers.Element(T + "CalendarTrigger")!.Element(T + "StartBoundary")!.Value);
        Assert.Null(triggers.Element(T + "TimeTrigger"));
        Assert.NotNull(triggers.Element(T + "IdleTrigger"));
    }

    [Theory]
    [InlineData(ScheduleMode.Hourly)]
    [InlineData(ScheduleMode.Daily)]
    public void Xml_IsAcceptedByTaskSchedulerSchema_WithoutInstalling(ScheduleMode mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null) return;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        dynamic definition = service.NewTask(0);
        definition.XmlText = SchedulerService.BuildTaskXml(new ScheduleSettings { Mode = mode }, Exe);   // throws on a schema error
        Assert.Equal(Exe, (string)definition.Actions[1].Path);
    }

    [Fact]
    public async Task Apply_Manual_RemovesTheTask_Hourly_InstallsIt()
    {
        var runner = new RecordingRunner();
        var svc = new SchedulerService(runner);

        await svc.ApplyAsync(new ScheduleSettings { Mode = ScheduleMode.Manual }, Exe, default);
        await svc.ApplyAsync(new ScheduleSettings { Mode = ScheduleMode.Hourly }, Exe, default);
        await svc.ApplyAsync(new ScheduleSettings { Enabled = false }, Exe, default);

        Assert.Equal(["/Delete", "/Create", "/Delete"], runner.Calls.Select(c => c[0]).ToArray());
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(new ProcessResult(0, ""));
        }
    }

    [Theory]
    [InlineData("2026-12-16T10:20:00Z", "2026-12-16T11:00:00Z")]
    [InlineData("2026-12-16T10:00:00Z", "2026-12-16T11:00:00Z")]
    [InlineData("2026-12-16T23:59:00Z", "2026-12-17T00:00:00Z")]
    public void NextRun_Hourly_IsTheNextFullHour(string now, string expected)
    {
        var next = SchedulerService.ComputeNextRun(new TestClock(DateTimeOffset.Parse(now)), new ScheduleSettings { Mode = ScheduleMode.Hourly });
        Assert.Equal(DateTimeOffset.Parse(expected), next);
    }

    [Fact]
    public void NextRun_Manual_IsNull()
    {
        Assert.Null(SchedulerService.ComputeNextRun(new TestClock(DateTimeOffset.UtcNow), new ScheduleSettings { Mode = ScheduleMode.Manual }));
    }

    // ---------------------------------------------------------------- Lauf-Koordinator: Abstand, Löschen einmal täglich

    private sealed class NoopLock : IDisposable { public void Dispose() { } }

    private static RunCoordinator Coordinator(Fixture f, AppSettings settings) =>
        new(settings, f.Runner(), new RunStatusStore(f.Dir.Path), new RunHistory(f.Dir.Path), () => true, () => new NoopLock(), f.Clock);

    private static AppSettings Hourly(params AccountSettings[] accounts) =>
        new() { Storages = [StorageTarget.CreateDefaultLocal(@"C:\x")], Accounts = accounts, Schedule = new ScheduleSettings { Mode = ScheduleMode.Hourly } };

    [Fact]
    public async Task ScheduledHourlyRun_WithinHalfAnHourOfTheLastSuccess_IsSkipped_AfterwardsItRuns()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var c = Coordinator(f, Hourly(Account("a")));

        Assert.Equal(CoordinatorOutcome.Completed, (await c.RunAsync(new RunRequest { Scheduled = true }, default)).Outcome);
        f.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(CoordinatorOutcome.Skipped, (await c.RunAsync(new RunRequest { Scheduled = true }, default)).Outcome);
        f.Clock.Advance(TimeSpan.FromMinutes(45));
        Assert.Equal(CoordinatorOutcome.Completed, (await c.RunAsync(new RunRequest { Scheduled = true }, default)).Outcome);
    }

    [Fact]
    public async Task Deleting_RunsAtMostOncePerDay_EvenWithHourlyRuns()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-900)));
        var c = Coordinator(f, Hourly(Account("a", DeleteAfter(365))));

        // archive (manual runs), then the first scheduled run deletes
        await c.RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await c.RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await c.RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Contains("1", src.Deleted);
        var callsAfterFirstDeletePass = src.DeleteCalls;

        // a second old mail arrives: the hourly runs archive it, but nothing is deleted for the next 24 hours
        src.Items.Add(Item("2", date: f.Clock.GetUtcNow().AddDays(-900)));
        f.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(CoordinatorOutcome.Completed, (await c.RunAsync(new RunRequest { Scheduled = true }, default)).Outcome);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await c.RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Equal(callsAfterFirstDeletePass, src.DeleteCalls);
        Assert.DoesNotContain("2", src.Deleted);

        // more than 24 hours after the delete pass the next scheduled run deletes again
        f.Clock.Advance(TimeSpan.FromHours(23));
        await c.RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.True(src.DeleteCalls > callsAfterFirstDeletePass);
        Assert.Contains("2", src.Deleted);
    }

    [Fact]
    public async Task ManualRun_DeletesEvenWhenAScheduledRunDeletedToday()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-900)));
        var c = Coordinator(f, Hourly(Account("a", DeleteAfter(365))));
        await c.RunAsync(new RunRequest(), default);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await c.RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Contains("1", src.Deleted);

        src.Items.Add(Item("2", date: f.Clock.GetUtcNow().AddDays(-900)));
        f.Clock.Advance(TimeSpan.FromHours(1));
        await c.RunAsync(new RunRequest(), default);          // archives 2
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await c.RunAsync(new RunRequest(), default);          // manual: no limit

        Assert.Contains("2", src.Deleted);
    }

    // ---------------------------------------------------------------- PST: ongoing source, one-time import

    [Fact]
    public async Task PstAccount_WithDeletableSource_IsDeletedFromAfterTheRetention()
    {
        using var f = new Fixture();
        var src = f.AddDeletable("a", Item("1", date: f.Clock.GetUtcNow().AddDays(-900)));
        var account = Account("a", DeleteAfter(365)) with { Kind = SourceKind.PstFile };

        await f.Runner().RunAsync([account]);
        await f.Runner().RunAsync([account]);

        Assert.Contains("1", src.Deleted);
    }

    [Fact]
    public async Task OneTimeImportAccount_IsLeftOutOfScheduledRuns_ButTakenByManualRuns()
    {
        using var f = new Fixture();
        var live = f.Add("live", Item("1"));
        var once = f.Add("once", Item("2"));
        var c = Coordinator(f, Hourly(Account("live"), Account("once") with { OneTimeImport = true }));

        await c.RunAsync(new RunRequest { Scheduled = true }, default);
        Assert.Equal(1, live.EnumerateCalls);
        Assert.Equal(0, once.EnumerateCalls);

        f.Clock.Advance(TimeSpan.FromHours(2));
        await c.RunAsync(new RunRequest(), default);
        Assert.Equal(1, once.EnumerateCalls);
    }

    // ---------------------------------------------------------------- Check plan

    [Fact]
    public void VerificationPlan_FirstTime_FullBecauseNothingWasChecked_ThenWeeklySampleAndMonthlyFull()
    {
        var v = new VerificationSettings();
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(VerificationKind.Full, VerificationPlanner.Due(v, new VerificationState(null, null), now));
        Assert.Equal(VerificationKind.None, VerificationPlanner.Due(v, new VerificationState(now.AddDays(-3), now.AddDays(-3)), now));
        Assert.Equal(VerificationKind.Sample, VerificationPlanner.Due(v, new VerificationState(now.AddDays(-8), now.AddDays(-20)), now));
        Assert.Equal(VerificationKind.Full, VerificationPlanner.Due(v, new VerificationState(now.AddDays(-8), now.AddDays(-31)), now));
        Assert.Equal(VerificationKind.None, VerificationPlanner.Due(v with { Enabled = false }, new VerificationState(null, null), now));
    }

    [Fact]
    public void VerificationSample_TakesAllRecentPacksPlusTwoPercentOfTheRest()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var packs = Enumerable.Range(0, 500).Select(i => ($"p{i:D3}", now.AddDays(-(i < 5 ? 1 : 30 + i)))).ToList();

        var sample = VerificationPlanner.PickSample(new VerificationSettings(), packs, now, new Random(1));

        Assert.True(Enumerable.Range(0, 5).All(i => sample.Contains($"p{i:D3}")));      // last 7 days: all
        Assert.Equal(5 + (int)Math.Ceiling(495 * 0.02), sample.Count);                    // plus 2 % of the 495 older ones
        Assert.Equal(sample.Count, sample.Distinct().Count());
    }

    [Fact]
    public void VerificationState_Roundtrip()
    {
        using var dir = new TempDir();
        var store = new VerificationStateStore(dir.Path);
        var at = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);

        Assert.Equal(new VerificationState(null, null), store.Read("nas"));
        store.Write("nas", new VerificationState(at, null));
        store.Write("lokal", new VerificationState(null, at));

        Assert.Equal(new VerificationState(at, null), store.Read("nas"));
        Assert.Equal(new VerificationState(null, at), store.Read("lokal"));
    }

    // ---------------------------------------------------------------- Migration

    private static AppSettings LoadJson(TempDir dir, string json)
    {
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, json);
        return new SettingsService(path).Load();
    }

    private const string V1Storages = """ "storages": [ { "id": "lokal", "displayName": "Lokal", "kind": "LocalFolder", "path": "D:\\Archiv", "required": true, "enabled": true } ] """;

    [Fact]
    public void Migration_V1WithDefaultSchedule_BecomesHourly_AndIsMarkedV2()
    {
        using var dir = new TempDir();

        var s = LoadJson(dir, "{" + V1Storages + """, "schedule": { "enabled": true, "dailyAt": "02:00:00", "runAtLogon": true, "runOnIdle": true, "catchUpMissedRuns": true, "minHoursBetweenRuns": 20 } }""");

        Assert.Equal(ScheduleMode.Hourly, s.Schedule.Mode);
        Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        Assert.Equal(@"D:\Archiv", s.Storages.Single().Path);   // paths of existing archives stay
    }

    [Fact]
    public void Migration_V1WithSwitchedOffSchedule_StaysManual_NoDecisionOverwritten()
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, "{" + V1Storages + """, "schedule": { "enabled": false, "dailyAt": "02:00:00" } }""");
        Assert.Equal(ScheduleMode.Manual, s.Schedule.Mode);
        Assert.False(s.Schedule.IsActive);
    }

    [Fact]
    public void Migration_V1WithOwnDailyTime_StaysDailyAtThatTime()
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, "{" + V1Storages + """, "schedule": { "enabled": true, "dailyAt": "03:30:00", "minHoursBetweenRuns": 12, "runOnIdle": false } }""");

        Assert.Equal(ScheduleMode.Daily, s.Schedule.Mode);
        Assert.Equal(new TimeOnly(3, 30), s.Schedule.DailyAt);
        Assert.Equal(12, s.Schedule.MinHoursBetweenRuns);
        Assert.False(s.Schedule.RunOnIdle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Migration_V1_KeepsTheStoredAutostartValue(bool stored)
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, "{" + V1Storages + $$""", "integration": { "autostartInTray": {{stored.ToString().ToLowerInvariant()}}, "quickSearchHotkey": "Ctrl+Alt+Y" } }""");
        Assert.Equal(stored, s.Integration.AutostartInTray);
        Assert.Equal("Ctrl+Alt+Y", s.Integration.QuickSearchHotkey);
    }

    [Fact]
    public void Migration_V1_KeepsPstModeAndRetentionAndAccounts()
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, "{" + V1Storages + """
            , "pstImport": "Reconstruct",
              "accounts": [ { "id": "a", "displayName": "A", "kind": "Imap", "imapHost": "h", "credentialTarget": "Mailgrove/a",
                              "retention": { "deleteFromSourceAfterArchive": true, "deleteOlderThanDays": 90 } } ] }
            """);

        Assert.Equal(PstImportMode.Reconstruct, s.PstImport);
        var a = Assert.Single(s.Accounts);
        Assert.True(a.Retention.DeleteFromSourceAfterArchive);
        Assert.Equal(90, a.Retention.DeleteOlderThanDays);
        Assert.Equal("Mailgrove/a", a.CredentialTarget);
    }

    [Fact]
    public void Migration_FileThatAlreadyIsV2_IsTakenAsItIs()
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, "{" + V1Storages + """, "schemaVersion": 2, "schedule": { "mode": "Daily", "enabled": true, "dailyAt": "02:00:00" }, "integration": { "autostartInTray": false } }""");

        Assert.Equal(ScheduleMode.Daily, s.Schedule.Mode);
        Assert.Equal(new TimeOnly(2, 0), s.Schedule.DailyAt);
        Assert.False(s.Integration.AutostartInTray);
    }

    [Fact]
    public void Migration_FileWithoutStoragesAndSharePath_KeepsTheOldDefaultFolder()
    {
        using var dir = new TempDir();
        var s = LoadJson(dir, """{ "packTargetBytes": 1000 }""");
        Assert.Equal(StorageTarget.LegacyDefaultLocalPath, s.Storages.Single().Path);
    }

    [Fact]
    public async Task Save_OfAMigratedV1File_KeepsABackupOfTheOriginalOnce()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        const string original = "{" + V1Storages + """, "schedule": { "enabled": false } }""";
        File.WriteAllText(path, original);
        var svc = new SettingsService(path);

        await svc.SaveAsync(svc.Load());
        await svc.SaveAsync(svc.Load() with { OnboardingSkipped = true });

        Assert.Equal(original, File.ReadAllText(path + ".v1.bak"));
        Assert.Contains("\"schemaVersion\": 2", File.ReadAllText(path));
        Assert.Contains("\"mode\": \"Manual\"", File.ReadAllText(path));
    }

    [Fact]
    public void Roundtrip_PreservesNewFields()
    {
        using var dir = new TempDir();
        var svc = new SettingsService(dir.Combine("settings.json"));
        var settings = new AppSettings
        {
            Storages = [StorageTarget.CreateDefaultLocal(@"D:\A")],
            OnboardingSkipped = true,
            Schedule = new ScheduleSettings
            {
                Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(4, 15),
                Verification = new VerificationSettings { SamplePercent = 5, FullEveryDays = 60 },
            },
            Accounts = [Account("a") with { OneTimeImport = true }],
        };

        svc.Save(settings);
        var loaded = svc.Load();

        Assert.True(loaded.OnboardingSkipped);
        Assert.Equal(ScheduleMode.Daily, loaded.Schedule.Mode);
        Assert.Equal(new TimeOnly(4, 15), loaded.Schedule.DailyAt);
        Assert.Equal(5, loaded.Schedule.Verification.SamplePercent);
        Assert.Equal(60, loaded.Schedule.Verification.FullEveryDays);
        Assert.True(loaded.Accounts.Single().OneTimeImport);
    }
}
