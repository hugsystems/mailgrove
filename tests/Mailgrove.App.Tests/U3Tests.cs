using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.App.Tests;

/// <summary>Credential store that remembers every target that was ever written (the test credential is deleted again afterwards).</summary>
internal sealed class RecordingCreds : ICredentialStore
{
    private readonly Dictionary<string, (string, string)> _store = new();
    public List<string> EverWritten { get; } = [];
    public (string User, string Secret)? Read(string target) => _store.TryGetValue(target, out var v) ? v : null;
    public void Write(string target, string user, string secret) { _store[target] = (user, secret); EverWritten.Add(target); }
    public void Delete(string target) => _store.Remove(target);
}

/// <summary>Storage service that looks into the credential store while it tests, like the real test does, and answers per logon.</summary>
internal sealed class LogonAwareStorage(ICredentialStore creds, string requiredUser, string failure) : IStorageService
{
    public List<(StorageTarget Target, (string User, string Secret)? Logon)> Tests { get; } = [];
    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StorageStatus>>([]);

    public Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        var logon = string.IsNullOrEmpty(target.CredentialTarget) ? null : creds.Read(target.CredentialTarget);
        Tests.Add((target, logon));
        var ok = logon is { } l && l.User == requiredUser;
        var steps = ok ? new List<StorageTestStep> { new("Reachable and sign-in", StorageTestLevel.Ok, target.Path) }
                       : [new("Reachable", StorageTestLevel.Failed, failure)];
        return Task.FromResult(new StorageTestReport(target, steps, 100, 100, "", null, false));
    }
}

public class U3MappedDriveTests
{
    private static readonly MappedDrives Drives = new(("Z:", @"\\nas\archive"));

    private static OnboardingViewModel Wizard(IStorageService? storage = null, MemoryCreds? creds = null, StubSettings? settings = null) =>
        new(settings ?? new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] }), storage ?? new ScriptedStorage(), creds ?? new MemoryCreds(),
            new FakeOutlookAccountDiscovery(), new RecordingRun(), new ScriptedImapTester(), Drives);

    [Fact]
    public async Task Wizard_a_mapped_drive_typed_into_the_share_box_is_stored_as_unc_with_the_note()
    {
        var storage = new ScriptedStorage();
        var vm = Wizard(storage);
        vm.UseNetwork = true;
        vm.NetworkPath = @"Z:\mailgrove";

        Assert.Null(vm.StorageProblem);                       // was "refused" before the fix
        Assert.True(await vm.NextAsync());

        Assert.Equal(@"\\nas\archive\mailgrove", vm.NetworkPath);
        Assert.Equal(@"\\nas\archive\mailgrove", Assert.Single(storage.Tests).Target.Path);
        var s = vm.BuildSettings(new AppSettings(), out _);
        Assert.Contains(s.Storages, t => t.Kind == StorageKind.SmbShare && t.Path == @"\\nas\archive\mailgrove");
        Assert.DoesNotContain(s.Storages, t => t.Path.StartsWith("Z:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Wizard_a_mapped_drive_picked_gets_the_existing_note()
    {
        var vm = Wizard();
        await vm.SetNetworkPathAsync(@"Z:\mailgrove");
        Assert.Equal(@"\\nas\archive\mailgrove", vm.NetworkPath);
        Assert.Contains(@"Drive Z:", vm.NetworkNote);
        Assert.Contains(@"\\nas\archive\mailgrove", vm.NetworkNote);
    }

    [Fact]
    public async Task Wizard_a_mapped_drive_typed_into_the_local_box_moves_to_the_share_card()
    {
        var storage = new ScriptedStorage();
        var vm = Wizard(storage);
        vm.LocalPath = @"Z:\Archive";

        Assert.True(await vm.NextAsync());

        Assert.True(vm.UseNetwork);
        Assert.Equal(@"\\nas\archive\Archive", vm.NetworkPath);
        Assert.Equal(StorageTarget.DefaultLocalPath, vm.LocalPath);
        Assert.Contains("Drive Z:", vm.NetworkNote);
        Assert.Equal(OnboardingStep.Accounts, vm.Step);
    }

    [Fact]
    public async Task Wizard_a_normal_local_path_is_left_alone()
    {
        var vm = Wizard();
        vm.LocalPath = @"D:\Archiv";
        Assert.False(await vm.AdoptMappedLocalPathAsync());
        Assert.Equal(@"D:\Archiv", vm.LocalPath);
        Assert.False(vm.UseNetwork);
    }

    private static SettingsViewModel Settings() =>
        new(new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")] }), new StubStorageService(), new StubMaintenance(), new MemoryCreds(),
            new StubCatalog(), new UiPreferences(), names: Drives);

    [Theory]
    [InlineData(StorageKind.LocalFolder)]
    [InlineData(StorageKind.SmbShare)]
    public void Settings_dialog_a_mapped_drive_becomes_a_share_with_its_unc_path_whatever_kind_was_chosen(StorageKind chosen)
    {
        var r = Settings().NormalizeStoragePath(chosen, @"Z:\mailgrove");
        Assert.Equal(StorageKind.SmbShare, r.Kind);
        Assert.Equal(@"\\nas\archive\mailgrove", r.Path);
        Assert.Contains("Z:", r.Note);
        Assert.Null(SettingsViewModel.ValidateStorage(r.Kind, r.Path, false, null, null, false));
    }

    [Fact]
    public void Settings_dialog_other_paths_stay_as_typed()
    {
        var vm = Settings();
        Assert.Equal(new SettingsViewModel.StoragePathChoice(StorageKind.LocalFolder, @"D:\x", null), vm.NormalizeStoragePath(StorageKind.LocalFolder, @" D:\x "));
        Assert.Equal(new SettingsViewModel.StoragePathChoice(StorageKind.SmbShare, @"\\nas\a\b", null), vm.NormalizeStoragePath(StorageKind.SmbShare, @"\\nas\a\b"));
        Assert.Equal(StorageKind.Imap, vm.NormalizeStoragePath(StorageKind.Imap, "").Kind);
    }

    [Fact]
    public void Settings_dialog_a_mapped_drive_without_normalizing_is_what_the_old_code_refused()
    {
        // The dialog validates the normalized path: a raw "Z:\x" as share has no server and share.
        Assert.NotNull(SettingsViewModel.ValidateStorage(StorageKind.SmbShare, @"Z:\x", false, null, null, false));
    }
}

public class U3ShareSignInTests
{
    private const string Share = @"\\nas\archiv\mailgrove";

    private readonly RecordingCreds _creds = new();
    private readonly StubSettings _settings = new(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] });

    private OnboardingViewModel Wizard(IStorageService storage) =>
        new(_settings, storage, _creds, new FakeOutlookAccountDiscovery(), new RecordingRun(), new ScriptedImapTester(), new MappedDrives());

    [Fact]
    public async Task Without_user_and_password_the_windows_signin_is_used_and_nothing_is_stored()
    {
        var storage = new LogonAwareStorage(_creds, "DOM\\carla", "Access to the share was denied.");
        var vm = Wizard(new ScriptedStorage());
        await vm.SetNetworkPathAsync(Share);
        var s = vm.BuildSettings(_settings.Current, out var secrets);

        Assert.False(vm.HasShareLogon);
        Assert.Empty(secrets);
        Assert.Null(s.Storages.Single(t => t.Kind == StorageKind.SmbShare).CredentialTarget);
        Assert.Empty(_creds.EverWritten);
        _ = storage;
    }

    [Fact]
    public async Task The_test_uses_the_typed_logon_through_a_temporary_credential_that_is_removed_afterwards()
    {
        var storage = new LogonAwareStorage(_creds, @"DOM\carla", "x");
        var vm = Wizard(storage);
        vm.NetworkUser = @"DOM\carla"; vm.NetworkPassword = "geheim!";

        await vm.SetNetworkPathAsync(Share);

        Assert.Equal(CheckState.Ok, vm.ConnectionState);
        var (target, logon) = Assert.Single(storage.Tests);
        Assert.Equal(StorageKind.SmbShare, target.Kind);
        Assert.False(string.IsNullOrEmpty(target.CredentialTarget));
        Assert.Equal((@"DOM\carla", "geheim!"), logon);
        Assert.Null(_creds.Read(target.CredentialTarget!));             // gone again
    }

    [Fact]
    public async Task A_wrong_user_fails_the_test_and_the_temporary_credential_is_still_removed()
    {
        var storage = new LogonAwareStorage(_creds, @"DOM\carla", "x");
        var vm = Wizard(storage);
        vm.NetworkUser = "other"; vm.NetworkPassword = "pw";
        await vm.SetNetworkPathAsync(Share);
        Assert.Equal(CheckState.Failed, vm.ConnectionState);
        Assert.Null(_creds.Read(Assert.Single(storage.Tests).Target.CredentialTarget!));
    }

    [Fact]
    public async Task Access_denied_without_a_logon_tells_to_enter_user_and_password()
    {
        var denied = SmbErrors.Translate(5, StorageConnections.ShareRoot(Share)!);
        var vm = Wizard(new LogonAwareStorage(_creds, "u", denied));
        await vm.SetNetworkPathAsync(Share);

        Assert.Equal(CheckState.Failed, vm.ConnectionState);
        Assert.Contains(denied, vm.ConnectionText);
        Assert.Contains("Enter user name and password for the share above.", vm.ConnectionText);
    }

    [Fact]
    public async Task Another_failure_does_not_get_the_logon_hint_and_neither_does_a_failure_with_a_logon()
    {
        var vm = Wizard(new LogonAwareStorage(_creds, "u", SmbErrors.Translate(53, StorageConnections.ShareRoot(Share)!)));
        await vm.SetNetworkPathAsync(Share);
        Assert.DoesNotContain("user name and password", vm.ConnectionText);

        var withLogon = Wizard(new LogonAwareStorage(_creds, "u", SmbErrors.Translate(5, StorageConnections.ShareRoot(Share)!)));
        withLogon.NetworkUser = "x"; withLogon.NetworkPassword = "y";
        await withLogon.SetNetworkPathAsync(Share);
        Assert.DoesNotContain("Enter user name and password", withLogon.ConnectionText);
    }

    [Fact]
    public void Half_a_signin_blocks_next_and_names_what_is_missing()
    {
        var vm = Wizard(new ScriptedStorage());
        vm.UseNetwork = true; vm.NetworkPath = Share;
        vm.NetworkUser = "carla";
        Assert.Contains("password", vm.StorageProblem, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.CanGoNext);
        vm.NetworkUser = ""; vm.NetworkPassword = "pw";
        Assert.Contains("user", vm.StorageProblem, StringComparison.OrdinalIgnoreCase);
        vm.NetworkUser = "carla";
        Assert.Null(vm.StorageProblem);
    }

    [Fact]
    public async Task Changing_the_logon_resets_the_connection_test()
    {
        var vm = Wizard(new ScriptedStorage());
        await vm.SetNetworkPathAsync(Share);
        Assert.Equal(CheckState.Ok, vm.ConnectionState);
        vm.NetworkUser = "a";
        Assert.Equal(CheckState.None, vm.ConnectionState);
    }

    [Fact]
    public async Task Finish_writes_the_logon_to_the_credential_store_and_the_target_refers_to_it_by_name_only()
    {
        var vm = Wizard(new ScriptedStorage());
        await vm.SetNetworkPathAsync(Share);
        vm.NetworkUser = @"DOM\carla"; vm.NetworkPassword = "geheim!";
        await vm.LoadSuggestionsAsync();
        vm.Accounts.ToList().ForEach(a => a.IsSelected = false);

        await vm.FinishAsync(startFirstRun: false);

        var smb = _settings.Current.Storages.Single(t => t.Kind == StorageKind.SmbShare);
        Assert.Equal(SettingsViewModel.StorageCredentialTarget(smb.Id), smb.CredentialTarget);
        Assert.Equal((@"DOM\carla", "geheim!"), _creds.Read(smb.CredentialTarget!));

        using var dir = new TempFolder();
        new SettingsService(dir.File("settings.json")).Save(_settings.Current);
        var json = File.ReadAllText(dir.File("settings.json"));
        Assert.DoesNotContain("geheim!", json);
        Assert.DoesNotContain("carla", json);
        Assert.Contains(smb.CredentialTarget!, json);
    }

    [Fact]
    public async Task Finish_without_a_logon_stores_no_credential_for_the_share()
    {
        var vm = Wizard(new ScriptedStorage());
        await vm.SetNetworkPathAsync(Share);
        await vm.LoadSuggestionsAsync();
        vm.Accounts.ToList().ForEach(a => a.IsSelected = false);
        await vm.FinishAsync(startFirstRun: false);

        Assert.Null(_settings.Current.Storages.Single(t => t.Kind == StorageKind.SmbShare).CredentialTarget);
        Assert.Empty(_creds.EverWritten);
    }

    [Fact]
    public async Task Reset_clears_the_typed_logon()
    {
        var vm = Wizard(new ScriptedStorage());
        vm.NetworkUser = "a"; vm.NetworkPassword = "b";
        vm.Reset();
        Assert.Equal("", vm.NetworkUser);
        Assert.Equal("", vm.NetworkPassword);
        await Task.CompletedTask;
    }
}

public class U3InlinePasswordTests
{
    private static OnboardingViewModel Wizard(params DiscoveredAccount[] accounts) =>
        new(new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] }), new ScriptedStorage(), new MemoryCreds(),
            accounts.Length == 0 ? new FakeOutlookAccountDiscovery() : new ScriptedDiscovery(accounts), new RecordingRun(), new ScriptedImapTester(), new MappedDrives());

    /// <summary>The IMAP account of the fake Outlook profile, with or without the server data (Outlook sometimes has none).</summary>
    private static DiscoveredAccount Imap(string host)
    {
        var d = new FakeOutlookAccountDiscovery().DiscoverAsync(default).Result.First(x => x.Type == OutlookAccountType.Imap);
        return host.Length == 0 ? d with { Imap = null } : d;
    }

    [Fact]
    public async Task Only_the_password_missing_shows_the_field_on_the_card_and_keeps_the_details_collapsed()
    {
        var vm = Wizard();
        await vm.LoadSuggestionsAsync();
        var card = vm.Accounts.First(a => a.IsImap);

        Assert.True(card.ShowPasswordInline);
        Assert.False(card.IsExpanded);
        Assert.False(card.FormShowsPassword);                            // no second password field inside the details
        Assert.Equal("Password for alex.meyer@example.com", card.PasswordLabel);
        Assert.Contains("password", card.NotReadyReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Typing_into_the_inline_field_makes_the_card_ready_and_keeps_the_field()
    {
        var vm = Wizard();
        await vm.LoadSuggestionsAsync();
        var card = vm.Accounts.First(a => a.IsImap);
        Assert.NotNull(vm.AccountsProblem);

        card.Form!.Password = "geheim";                                  // what the PasswordBox on the card does

        Assert.Null(card.NotReadyReason);
        Assert.Null(vm.AccountsProblem);
        Assert.True(card.ShowPasswordInline);                            // does not jump away while typing
        Assert.True(vm.CanGoNext);
    }

    [Fact]
    public async Task More_than_the_password_missing_opens_the_details_which_then_hold_the_password()
    {
        var vm = Wizard(Imap(host: ""));
        await vm.LoadSuggestionsAsync();
        var card = vm.Accounts.Single();

        Assert.False(card.ShowPasswordInline);
        Assert.True(card.IsExpanded);
        Assert.True(card.FormShowsPassword);
    }

    [Fact]
    public async Task A_manual_account_has_everything_in_the_open_details()
    {
        var vm = Wizard();
        var card = vm.AddManualImap();
        Assert.False(card.ShowPasswordInline);
        Assert.True(card.IsExpanded);
        Assert.True(card.FormShowsPassword);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_ost_fallback_hides_the_inline_field_and_pst_cards_have_none()
    {
        var vm = Wizard();
        await vm.LoadSuggestionsAsync();
        var card = vm.Accounts.First(a => a.IsImap);
        if (card.HasFallback)
        {
            card.UseFallback = true;
            Assert.False(card.ShowPasswordInline);
        }
        var pst = vm.AddPstFiles([@"C:\x\a.pst"], once: false).Single();
        Assert.False(pst.ShowPasswordInline);
        Assert.False(pst.HasInlinePassword);
    }

    [Fact]
    public async Task The_inline_password_ends_up_in_the_credential_store_not_in_the_settings()
    {
        var creds = new MemoryCreds();
        var settings = new StubSettings(new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()] });
        var vm = new OnboardingViewModel(settings, new ScriptedStorage(), creds, new FakeOutlookAccountDiscovery(), new RecordingRun(), new ScriptedImapTester(), new MappedDrives());
        await vm.LoadSuggestionsAsync();
        var card = vm.Accounts.First(a => a.IsImap);
        card.Form!.Password = "geheim";

        await vm.FinishAsync(startFirstRun: false);

        var account = settings.Current.Accounts.Single(a => a.Kind == SourceKind.Imap);
        Assert.Equal("geheim", creds.Read(account.CredentialTarget!)?.Secret);
    }
}
