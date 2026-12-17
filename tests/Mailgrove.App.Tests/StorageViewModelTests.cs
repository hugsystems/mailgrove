using Mailgrove.App.Services;
using Mailgrove.App.Helpers;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

internal sealed class StubStorageService : IStorageService
{
    public Func<AppSettings, IReadOnlyList<StorageStatus>>? Status { get; set; }
    public StorageTestReport? Report { get; set; }
    public int LastMegabytes { get; private set; }

    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct) =>
        Task.FromResult(Status?.Invoke(settings) ?? settings.Storages.Select(t => new StorageStatus(t, true, null, null)).ToList());

    public Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        LastMegabytes = megabytes;
        progress?.Report(new("Schreiben", 0.5));
        return Task.FromResult(Report ?? new StorageTestReport(target, [new("Erreichbar", StorageTestLevel.Ok, target.Path)], 100, 120, "Schnell genug.", null, false));
    }
}

internal sealed class MemoryCreds : ICredentialStore
{
    private readonly Dictionary<string, (string, string)> _store = new();
    public (string User, string Secret)? Read(string target) => _store.TryGetValue(target, out var v) ? v : null;
    public void Write(string target, string user, string secret) => _store[target] = (user, secret);
    public void Delete(string target) => _store.Remove(target);
}

internal sealed class StubMaintenance : IMaintenanceService
{
    public Task RebuildIndexAsync(IProgress<string>? progress, CancellationToken ct) => Task.CompletedTask;
    public Task<VerifyReport> VerifyArchiveAsync(bool deep, CancellationToken ct) => Task.FromResult(new VerifyReport(0, 0, []));
    public Task<long> EstimateDeletionAsync(string accountId, int olderThanDays, CancellationToken ct) => Task.FromResult(0L);
}

internal sealed class StubCatalog : IOutlookStoreCatalog
{
    public Task<IReadOnlyList<OutlookStoreInfo>> ListStoresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OutlookStoreInfo>>([]);
}

public class StorageViewModelTests
{
    private static StorageTarget Local(string id = "lokal", bool required = true, bool enabled = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = @"C:\Archiv\" + id, Required = required, Enabled = enabled };

    private static (SettingsViewModel Vm, MemoryCreds Creds, StubStorageService Storage) Create(params StorageTarget[] targets)
    {
        var creds = new MemoryCreds();
        var storage = new StubStorageService();
        var vm = new SettingsViewModel(new StubSettings(new AppSettings { Storages = targets }), storage, new StubMaintenance(),
            creds, new StubCatalog(), new UiPreferences());
        return (vm, creds, storage);
    }

    [Fact]
    public void LoadsTargets_AndBuildsThemBack_WithoutLegacySharePath()
    {
        var (vm, _, _) = Create(Local("a"), Local("b", required: false));
        var built = vm.BuildSettings();
        Assert.Equal([Local("a"), Local("b", required: false)], built.Storages);
        Assert.Equal("", built.SharePath);
    }

    [Fact]
    public void AddingASmbTargetWithLogon_StoresThePasswordInTheCredentialStore_NotInTheSettings()
    {
        var (vm, creds, _) = Create(Local());

        var item = vm.AddStorage("NAS im Büro", StorageKind.SmbShare, @"\\nas\archiv\mailgrove", required: true, user: @"DOM\carla", password: "geheim!");

        Assert.Equal("Mailgrove/storage/nas-im-b-ro", item.CredentialTarget);
        Assert.Equal((@"DOM\carla", "geheim!"), creds.Read(item.CredentialTarget!));
        var built = vm.BuildSettings();
        var json = System.Text.Json.JsonSerializer.Serialize(built, SettingsService.JsonOptions);
        Assert.DoesNotContain("geheim!", json);
        Assert.Contains("Mailgrove/storage/nas-im-b-ro", json);
        Assert.Equal(2, built.Storages.Count);
    }

    [Fact]
    public void AddingWithoutLogon_UsesTheWindowsLogon()
    {
        var (vm, creds, _) = Create();
        var item = vm.AddStorage("", StorageKind.SmbShare, @"\\nas\archiv\mailgrove", true);
        Assert.Null(item.CredentialTarget);
        Assert.Equal("Network mailgrove", item.DisplayName);
        Assert.Null(creds.Read("Mailgrove/storage/netzwerk-mailgrove"));
    }

    [Fact]
    public void Ids_AreUnique()
    {
        var (vm, _, _) = Create(Local("nas"));
        var item = vm.AddStorage("nas", StorageKind.LocalFolder, @"D:\x", false);
        Assert.Equal("nas-2", item.Id);
    }

    [Fact]
    public void Removing_DeletesOnlyTheConfigurationAndTheStoredLogon()
    {
        var (vm, creds, _) = Create();
        var item = vm.AddStorage("NAS", StorageKind.SmbShare, @"\\nas\a\b", true, "u", "p");
        var target = item.CredentialTarget!;

        vm.RemoveStorage(item);

        Assert.Empty(vm.Storages);
        Assert.Null(creds.Read(target));
    }

    [Fact]
    public void Editing_CanReplaceOrDropTheLogon()
    {
        var (vm, creds, _) = Create();
        var item = vm.AddStorage("NAS", StorageKind.SmbShare, @"\\nas\a\b", true, "u", "p1");
        var target = item.CredentialTarget!;

        vm.UpdateStorage(item, "NAS", StorageKind.SmbShare, @"\\nas\a\b", true, true, useCredentials: true, user: "u2", password: "p2");
        Assert.Equal(("u2", "p2"), creds.Read(target));
        Assert.Equal("u2", vm.StoredUser(item));

        vm.UpdateStorage(item, "NAS", StorageKind.SmbShare, @"\\nas\a\b", true, true, useCredentials: true);   // blank password = unchanged
        Assert.Equal(("u2", "p2"), creds.Read(target));

        vm.UpdateStorage(item, "NAS", StorageKind.SmbShare, @"\\nas\a\b", true, true, useCredentials: false);
        Assert.Null(creds.Read(target));
        Assert.Null(item.CredentialTarget);
    }

    [Fact]
    public void WithoutAnEnabledRequiredTarget_DeletingIsFlaggedAsBlocked()
    {
        var (vm, _, _) = Create(Local("a", required: false), Local("b", required: true, enabled: false));
        Assert.True(vm.NoRequiredTarget);
        Assert.Contains("nothing is deleted from the sources", SettingsViewModel.NoRequiredText);

        vm.AddStorage("neu", StorageKind.LocalFolder, @"D:\neu", required: true);
        Assert.False(vm.NoRequiredTarget);
    }

    [Fact]
    public async Task StatusRefresh_ShowsReachabilityPerTarget_AndTheSummary()
    {
        var (vm, _, storage) = Create(Local("a"), Local("b"), Local("c", enabled: false));
        storage.Status = s => s.Storages.Select(t => new StorageStatus(t, t.Id == "a", new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero),
            t.Id == "a" ? null : "Der Ordner „x“ wurde nicht gefunden.")).ToList();

        await vm.RefreshStorageStatusAsync();

        Assert.True(vm.Storages[0].IsOnline);
        Assert.True(vm.Storages[1].IsOffline);
        Assert.Contains("nicht gefunden", vm.Storages[1].StatusText);
        Assert.True(vm.Storages[2].IsUnknown);                       // disabled: grey dot
        Assert.Equal("1 of 2 storage locations reachable · 1 off", vm.StorageSummary);   // the switched-off target is not counted, and the text says so
        Assert.StartsWith("last confirmed", vm.Storages[0].LastConfirmedText);
    }

    [Fact]
    public async Task Test_ShowsTheResultList_UsingTheChosenSize()
    {
        var (vm, _, storage) = Create(Local());
        vm.TestMegabytes = 64;

        await vm.TestStorageAsync(vm.Storages[0]);

        Assert.Equal(64, storage.LastMegabytes);
        Assert.True(vm.TestHasResult);
        Assert.False(vm.IsTestingStorage);
        Assert.False(vm.TestFailed);
        Assert.Equal("✓", vm.TestLines.Single().Symbol);
        Assert.Equal("Schnell genug.", vm.TestAssessment);
        Assert.True(vm.ShowTestPanel);
    }

    [Fact]
    public async Task Test_WithForeignFiles_OffersTheSuggestedSubfolder()
    {
        var (vm, _, storage) = Create(Local());
        var target = vm.Storages[0].ToSettings();
        storage.Report = new StorageTestReport(target,
            [new("Ordnerinhalt", StorageTestLevel.Warning, "Ordner enthält fremde Dateien – eigenen Unterordner verwenden?")], 1, 1, null, @"C:\Archiv\lokal\Mailgrove", false);

        await vm.TestStorageAsync(vm.Storages[0]);
        Assert.Equal(@"C:\Archiv\lokal\Mailgrove", vm.TestSuggestion);
        Assert.False(vm.TestFailed);                                 // a warning is not a failure

        vm.ApplyTestSuggestion();
        Assert.Equal(@"C:\Archiv\lokal\Mailgrove", vm.Storages[0].Path);
    }

    [Fact]
    public async Task Test_Failure_IsMarked()
    {
        var (vm, _, storage) = Create(Local());
        storage.Report = new StorageTestReport(vm.Storages[0].ToSettings(), [new("Erreichbar", StorageTestLevel.Failed, "weg")], null, null, null, null, false);

        await vm.TestStorageAsync(vm.Storages[0]);

        Assert.True(vm.TestFailed);
        Assert.Equal("✗", vm.TestLines[0].Symbol);
    }

    [Theory]
    [InlineData(StorageKind.LocalFolder, @"C:\Archiv", false, "", "", false, null)]
    [InlineData(StorageKind.LocalFolder, "", false, "", "", false, "path")]
    [InlineData(StorageKind.LocalFolder, @"\\nas\x\y", false, "", "", false, "Network share")]
    [InlineData(StorageKind.LocalFolder, @"Archiv", false, "", "", false, "full folder path")]
    [InlineData(StorageKind.SmbShare, @"\\nas\archiv\x", false, "", "", false, null)]
    [InlineData(StorageKind.SmbShare, @"C:\x", false, "", "", false, "network path")]
    [InlineData(StorageKind.SmbShare, @"\\nas", false, "", "", false, "network path")]
    [InlineData(StorageKind.SmbShare, @"\\nas\a", true, "", "pw", false, "user name")]
    [InlineData(StorageKind.SmbShare, @"\\nas\a", true, "u", "", false, "password")]
    [InlineData(StorageKind.SmbShare, @"\\nas\a", true, "u", "", true, null)]
    [InlineData(StorageKind.SmbShare, @"\\nas\a", true, "u", "pw", false, null)]
    public void Validation(StorageKind kind, string path, bool useCred, string user, string password, bool stored, string? expectedPart)
    {
        var problem = SettingsViewModel.ValidateStorage(kind, path, useCred, user, password, stored);
        if (expectedPart is null) Assert.Null(problem);
        else Assert.Contains(expectedPart, problem);
    }

    [Theory]
    [InlineData(2, 2, "2 storage locations reachable")]
    [InlineData(1, 2, "1 of 2 storage locations reachable")]
    [InlineData(1, 1, "1 storage location reachable")]
    [InlineData(0, 1, "0 of 1 storage location reachable")]
    [InlineData(0, 0, "No storage location active")]
    public void StatusBarText(int reachable, int total, string expected) =>
        Assert.Equal(expected, Formatting.StorageText(reachable, total));
}
