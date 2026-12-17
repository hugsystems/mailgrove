using Mailgrove.App.Services;
using Mailgrove.App.Services.Integration;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;

namespace Mailgrove.App.Tests;

/// <summary>Mailgrove works without Outlook: no discovery, no Outlook choices, IMAP and PST files only.</summary>
public class NoOutlookTests
{
    /// <summary>Fails the test as soon as anything asks Outlook for accounts.</summary>
    private sealed class ThrowingDiscovery : IOutlookAccountDiscovery
    {
        public int Calls;
        public Task<IReadOnlyList<DiscoveredAccount>> DiscoverAsync(CancellationToken ct) { Calls++; throw new InvalidOperationException("Outlook was called"); }
    }

    private sealed class ThrowingCatalog : IOutlookStoreCatalog
    {
        public int Calls;
        public Task<IReadOnlyList<OutlookStoreInfo>> ListStoresAsync(CancellationToken ct) { Calls++; throw new InvalidOperationException("Outlook was called"); }
    }

    private static OnboardingViewModel Onboarding(OutlookPresenceState state, IOutlookAccountDiscovery discovery, StubSettings? settings = null) =>
        new(settings ?? new StubSettings(new AppSettings()), new ScriptedStorage(), new MemoryCreds(), discovery, new RecordingRun(), new ScriptedImapTester(),
            new MappedDrives(), new FixedOutlookPresence(state));

    // ---- presence detection

    [Theory]
    [InlineData(true, true, OutlookPresenceState.Classic)]
    [InlineData(true, false, OutlookPresenceState.Classic)]
    [InlineData(false, true, OutlookPresenceState.NewOnly)]
    [InlineData(false, false, OutlookPresenceState.None)]
    public void Presence_is_classic_when_classic_is_there_new_only_when_just_the_new_one_is_there_else_none(bool classic, bool newOutlook, OutlookPresenceState expected)
    {
        Assert.Equal(expected, new WindowsOutlookPresence(() => classic, () => newOutlook).State);
    }

    [Fact]
    public void Presence_never_throws_and_is_asked_only_once()
    {
        var classicCalls = 0;
        var presence = new WindowsOutlookPresence(() => { classicCalls++; throw new UnauthorizedAccessException(); }, () => throw new IOException());
        Assert.Equal(OutlookPresenceState.None, presence.State);
        Assert.Equal(OutlookPresenceState.None, presence.State);
        Assert.Equal(1, classicCalls);
    }

    [Fact]
    public void The_real_probe_answers_without_throwing()
    {
        Assert.True(Enum.IsDefined(new WindowsOutlookPresence().State));
    }

    // ---- wizard

    [Theory]
    [InlineData(OutlookPresenceState.None)]
    [InlineData(OutlookPresenceState.NewOnly)]
    public async Task The_wizard_without_classic_outlook_does_not_look_for_accounts_and_shows_one_hint_instead_of_an_empty_result(OutlookPresenceState state)
    {
        var discovery = new ThrowingDiscovery();
        var vm = Onboarding(state, discovery);

        await vm.LoadSuggestionsAsync();

        Assert.Equal(0, discovery.Calls);
        Assert.False(vm.HasOutlook);
        Assert.True(vm.NoOutlook);
        Assert.False(vm.NoAccountsFound);
        Assert.Empty(vm.Accounts);
        Assert.Contains(state == OutlookPresenceState.NewOnly ? "new Outlook" : "Outlook (classic) isn't installed", vm.OutlookHint);
    }

    [Fact]
    public async Task With_classic_outlook_the_wizard_discovers_accounts_and_has_no_hint()
    {
        var vm = Onboarding(OutlookPresenceState.Classic, new FakeOutlookAccountDiscovery());
        await vm.LoadSuggestionsAsync();
        Assert.True(vm.HasOutlook);
        Assert.Null(vm.OutlookHint);
        Assert.NotEmpty(vm.Accounts);
    }

    [Fact]
    public void A_PST_file_can_be_added_without_outlook_and_nothing_asks_outlook()
    {
        var discovery = new ThrowingDiscovery();
        var vm = Onboarding(OutlookPresenceState.None, discovery);
        var added = vm.AddPstFiles([@"C:\mail\archive.pst"], once: false);
        var item = Assert.Single(added).Item;
        Assert.Equal(SourceKind.PstFile, item.Kind);
        Assert.Equal(0, discovery.Calls);
        Assert.Contains("PST", added[0].Subtitle);
    }

    [Fact]
    public async Task The_full_imap_only_setup_works_without_any_outlook_call()
    {
        var discovery = new ThrowingDiscovery();
        var settings = new StubSettings(new AppSettings());
        var vm = Onboarding(OutlookPresenceState.None, discovery, settings);
        vm.LocalPath = Path.Combine(Path.GetTempPath(), "mailgrove-imap-only-" + Guid.NewGuid().ToString("N"));

        Assert.True(await vm.NextAsync());                       // 1. storage location
        Assert.Equal(OnboardingStep.Accounts, vm.Step);
        await vm.LoadSuggestionsAsync();

        var account = vm.AddManualImap();
        account.Form!.DisplayName = "Alex Meyer";
        account.Form.Host = "imap.example.com";
        account.Form.User = "alex.meyer@example.com";
        Assert.False(vm.CanGoNext);                              // password still empty
        Assert.False(string.IsNullOrEmpty(vm.NextHint));         // and the reason is said under the button
        account.Form.Password = "secret";
        vm.NotifyAccountEdited();
        Assert.True(vm.CanGoNext);

        Assert.True(await vm.NextAsync());                       // 2. IMAP account
        Assert.Equal(OnboardingStep.Schedule, vm.Step);
        Assert.True(await vm.NextAsync());                       // 3. schedule
        Assert.Equal(OnboardingStep.Start, vm.Step);
        Assert.True(await vm.NextAsync());                       // 4. summary
        await vm.FinishAsync(startFirstRun: false);

        Assert.Equal(0, discovery.Calls);
        var saved = Assert.Single(settings.Current.Accounts);
        Assert.Equal(SourceKind.Imap, saved.Kind);
        Assert.Equal("imap.example.com", saved.ImapHost);
    }

    // ---- settings

    private sealed class NotInstalledAddin : IOutlookAddinService
    {
        public Task<AddinStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(new AddinStatus(AddinState.NotInstalled, true, "Not installed"));
        public Task<AddinOperationResult> InstallAsync(CancellationToken ct) => throw new InvalidOperationException("must not be called");
        public Task<AddinOperationResult> UninstallAsync(CancellationToken ct) => throw new InvalidOperationException("must not be called");
    }

    private static SettingsViewModel Settings(OutlookPresenceState state, IOutlookStoreCatalog catalog) =>
        new(new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")] }), new StubStorageService(), new StubMaintenance(), new MemoryCreds(),
            catalog, new UiPreferences(), addin: new NotInstalledAddin(), presence: new FixedOutlookPresence(state));

    [Theory]
    [InlineData(OutlookPresenceState.None, false, "Requires Outlook (classic)")]
    [InlineData(OutlookPresenceState.NewOnly, false, "The new Outlook isn't supported")]
    [InlineData(OutlookPresenceState.Classic, true, null)]
    public void Settings_hide_the_outlook_only_choices_without_classic_outlook(OutlookPresenceState state, bool hasOutlook, string? textStart)
    {
        var vm = Settings(state, new ThrowingCatalog());
        Assert.Equal(hasOutlook, vm.HasOutlook);
        Assert.Equal(!hasOutlook, vm.NoOutlook);
        if (textStart is not null) Assert.StartsWith(textStart, vm.OutlookMissingText);
    }

    [Fact]
    public async Task The_add_in_switch_is_disabled_and_says_why_and_no_outlook_call_is_made()
    {
        var catalog = new ThrowingCatalog();
        var vm = Settings(OutlookPresenceState.None, catalog);
        await vm.RefreshAddinAsync();
        Assert.False(vm.AddinCanToggle);
        Assert.Equal(vm.OutlookMissingText, vm.AddinStatusText);
        Assert.Equal(0, catalog.Calls);
    }
}
