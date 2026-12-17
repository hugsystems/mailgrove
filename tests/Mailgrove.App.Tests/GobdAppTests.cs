using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;

namespace Mailgrove.App.Tests;

internal sealed class NoRuns : IRunService
{
    public RunStatus Status { get; } = new(false, null, null, true, null);
    public event EventHandler<RunStatus>? StatusChanged { add { } remove { } }
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public void Cancel() { }
    public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>([]);
}

/// <summary>GoBD mode in the app (W4/P4): the settings card and the "Audit" filter of the runs page.</summary>
public sealed class GobdAppTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mg-gobd-app-" + Guid.NewGuid().ToString("N")[..8]);
    private string Archive => Path.Combine(_root, "archive");

    public GobdAppTests() => Directory.CreateDirectory(Archive);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private AppSettings Settings(GobdSettings? gobd = null, bool withArchive = true)
    {
        if (withArchive) File.WriteAllText(Path.Combine(Archive, "format.json"), "{\"format\":\"mailtresor\",\"version\":1,\"archiveId\":\"a\"}");
        return new AppSettings
        {
            LocalDataDir = _root,
            Storages = [new StorageTarget { Id = "lokal", DisplayName = "Local", Kind = StorageKind.LocalFolder, Path = Archive }],
            Gobd = gobd,
        };
    }

    private static SettingsViewModel Form(ISettingsService s) =>
        new(s, new StubStorageService(), new StubMaintenance(), new MemoryCreds(), new StubCatalog(), new UiPreferences());

    [Fact]
    public async Task TurnOn_SurvivesADamagedAuditLog()
    {
        var settings = new StubSettings(Settings());
        File.WriteAllText(AuditLog.PathIn(Archive), "damaged\n");
        var vm = new GobdViewModel(settings);
        await vm.ApplyAsync(on: true);          // must not throw
        Assert.True(vm.IsOn);
        await vm.ApplyAsync(on: false);
        Assert.False(vm.IsOn);
        Assert.False(vm.HasError);
    }

    // ---------------------------------------------------------------- settings card

    [Fact]
    public async Task TurnOn_SavesPeriod_AnchorsArchive_AndShowsStatus()
    {
        var settings = new StubSettings(Settings());
        var vm = new GobdViewModel(settings);
        Assert.False(vm.IsOn);
        Assert.Equal("GoBD mode is off.", vm.StatusText);
        Assert.Equal(["6 years", "8 years", "10 years"], vm.YearsChoices);
        Assert.Equal(10, vm.SelectedYears);   // default

        vm.YearsIndex = 1;
        await vm.ApplyAsync(on: true);

        Assert.True(vm.IsOn);
        Assert.True(settings.Current.GobdMode.Enabled);
        Assert.Equal(8, settings.Current.GobdMode.RetentionYears);
        Assert.Equal("GoBD mode is on. Retention period: 8 years.", vm.StatusText);
        Assert.False(vm.CanTurnOn);
        Assert.True(vm.CanTurnOff);
        Assert.False(vm.CanChooseYears);
        Assert.Single(ChainAnchors.Read(Archive));
        Assert.Contains(AuditLog.Read(Archive), e => e.Event == AuditEvents.GobdOn);
    }

    [Fact]
    public async Task TurnOff_StopsProtection_KeepsLocks_AndPeriodCannotBeShortenedAfterwards()
    {
        var settings = new StubSettings(Settings(new GobdSettings { Enabled = true, RetentionYears = 8, EnabledAt = DateTimeOffset.UtcNow }));
        var vm = new GobdViewModel(settings);
        Assert.True(vm.IsOn);

        await vm.ApplyAsync(on: false);
        Assert.False(vm.IsOn);
        Assert.True(vm.LocksStay);
        Assert.True(settings.Current.GobdMode.LockActive);
        Assert.Contains("The lock stays", vm.StatusText);
        Assert.Contains("8 years", vm.StatusText);
        Assert.Contains(AuditLog.Read(Archive), e => e.Event == AuditEvents.GobdOff);

        vm.YearsIndex = 0;   // 6 years: shorter than the lock
        await vm.ApplyAsync(on: true);
        Assert.True(vm.HasError);
        Assert.Contains("cannot be shortened", vm.ErrorText);
        Assert.False(settings.Current.GobdMode.Enabled);

        vm.YearsIndex = 2;   // 10 years: longer is fine
        await vm.ApplyAsync(on: true);
        Assert.False(vm.HasError);
        Assert.True(settings.Current.GobdMode.Enabled);
        Assert.Equal(10, settings.Current.GobdMode.RetentionYears);
    }

    [Fact]
    public void Texts_AreEnglishAndGerman_AndSayNotCertified()
    {
        var vm = new GobdViewModel(new StubSettings(Settings()));
        Assert.Contains("not certified", vm.Notice);
        Assert.Contains("Retention period", vm.YearsLabel);
        using (Loc.Scope("de"))
        {
            Assert.Contains("nicht zertifiziert", vm.Notice);
            Assert.Equal("Aufbewahrungsfrist", vm.YearsLabel);
            Assert.Equal("GoBD-Modus einschalten", vm.TurnOnText);
        }
    }

    [Fact]
    public async Task FormSave_NeverUndoesGobd_EvenWithAnOlderSnapshotInTheForm()
    {
        var settings = new StubSettings(Settings());
        var form = Form(settings);                       // the form loaded GoBD mode "never used"
        await form.Gobd.ApplyAsync(on: true);            // the card turned it on after that
        Assert.True(settings.Current.GobdMode.Enabled);

        form.RequestSave();
        form.AutoSaveDelay = TimeSpan.FromMilliseconds(10);
        await form.FlushSaveAsync();
        Assert.True(form.BuildSettings().GobdMode.Enabled);
        Assert.True(settings.Current.GobdMode.Enabled);
        Assert.Equal(10, settings.Current.GobdMode.RetentionYears);
    }

    // ---------------------------------------------------------------- runs page filter

    [Fact]
    public void AuditFilter_ShowsEntriesNewestFirst_WithUserMachineAndEvent_AndSwitchesPanels()
    {
        var settings = new StubSettings(Settings(new GobdSettings { Enabled = true, EnabledAt = DateTimeOffset.UtcNow }));
        AuditLog.Append(Archive, AuditEvents.GobdOn, new { retentionYears = 10 });
        AuditLog.Append(Archive, AuditEvents.Export, new { mails = 3 });
        var vm = new RunsViewModel(new NoRuns(), settings);
        Assert.True(vm.ShowRuns);
        Assert.False(vm.ShowAudit);
        Assert.Empty(vm.AuditLines);

        vm.ShowAudit = true;
        Assert.False(vm.ShowRuns);
        Assert.Equal(2, vm.AuditLines.Count);
        Assert.False(vm.AuditIsEmpty);
        Assert.Contains("Export for a tax audit", vm.AuditLines[0].Text);              // newest first, a readable text per event
        Assert.Contains("GoBD mode turned on", vm.AuditLines[1].Text);
        Assert.DoesNotContain("gobdOn", vm.AuditLines[1].Text);
        Assert.Contains(Environment.UserName, vm.AuditLines[0].Text);
        Assert.Contains(Environment.MachineName, vm.AuditLines[0].Text);
        Assert.DoesNotContain("{", vm.AuditLines[0].Text);                             // no raw JSON in the line ...
        Assert.Contains("\"mails\":3", vm.AuditLines[0].Tooltip);                      // ... the details are in the tooltip

        vm.ShowAudit = false;
        Assert.True(vm.ShowRuns);
    }

    [Fact]
    public void AuditFilter_WithoutLogOrSettings_IsEmptyWithHint()
    {
        var vm = new RunsViewModel(new NoRuns(), new StubSettings(Settings()));
        vm.ShowAudit = true;
        Assert.True(vm.AuditIsEmpty);
        Assert.Contains("GoBD mode", vm.AuditEmptyText);

        var none = new RunsViewModel(new NoRuns());
        none.ShowAudit = true;
        Assert.True(none.AuditIsEmpty);
    }

    [Fact]
    public void Resources_HaveTheGobdKeysInBothLanguages()
    {
        var en = L10n.Keys("en-US");
        var de = L10n.Keys("de-DE");
        foreach (var key in en.Keys.Where(k => k.StartsWith("Gobd.", StringComparison.Ordinal) || k.StartsWith("Runs.Filter", StringComparison.Ordinal) || k.StartsWith("Runs.Audit", StringComparison.Ordinal)))
            Assert.True(de.ContainsKey(key), "missing German text: " + key);
        Assert.Contains("not certified", en["Gobd.Notice"]);
        Assert.Contains("nicht zertifiziert", de["Gobd.Notice"]);
    }

    [Fact]
    public void EveryAuditEvent_HasAReadableTextInBothLanguages()
    {
        var en = L10n.Keys("en-US");
        var de = L10n.Keys("de-DE");
        var events = typeof(AuditEvents).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.NotEmpty(events);
        foreach (var name in events)
        {
            Assert.True(en.ContainsKey("Audit.Event." + name), "missing English text: " + name);
            Assert.True(de.ContainsKey("Audit.Event." + name), "missing German text: " + name);
        }
    }

    [Fact]
    public void AnUnknownAuditEvent_ShowsItsNameInsteadOfAKey()
    {
        var settings = new StubSettings(Settings(new GobdSettings { Enabled = true, EnabledAt = DateTimeOffset.UtcNow }));
        AuditLog.Append(Archive, "somethingNew");
        var vm = new RunsViewModel(new NoRuns(), settings) { ShowAudit = true };
        Assert.Contains("somethingNew", vm.AuditLines[0].Text);
        Assert.DoesNotContain("[", vm.AuditLines[0].Text);
    }
}
