using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

public class SettingsServiceTests
{
    [Fact]
    public void Roundtrip_PreservesAllFields()
    {
        using var dir = new TempDir();
        var svc = new SettingsService(dir.Combine("sub", "settings.json"));
        var settings = new AppSettings
        {
            Storages =
            [
                new StorageTarget { Id = "lokal", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = @"D:\Archiv" },
                new StorageTarget
                {
                    Id = "nas", DisplayName = "NAS", Kind = StorageKind.SmbShare, Path = @"\\nas\archiv\mailgrove",
                    CredentialTarget = "Mailgrove/storage/nas", Required = false, Enabled = false,
                },
            ],
            LocalDataDir = dir.Combine("data"),
            PackTargetBytes = 123_456_789,
            Schedule = new ScheduleSettings
            {
                Enabled = false,
                DailyAt = new TimeOnly(3, 30),
                RunAtLogon = false,
                RunOnIdle = false,
                CatchUpMissedRuns = false,
                MinHoursBetweenRuns = 7,
            },
            Accounts =
            [
                new AccountSettings
                {
                    Id = "lima-info",
                    DisplayName = "Example Mail Info",
                    Kind = SourceKind.Imap,
                    ImapHost = "imap.example.test",
                    ImapPort = 143,
                    ImapSsl = false,
                    CredentialTarget = "Mailgrove/lima-info",
                    Retention = new RetentionSettings
                    {
                        ArchiveOlderThanDays = 30,
                        DeleteFromSourceAfterArchive = true,
                        DeleteOlderThanDays = 400,
                        PermanentDelete = true,
                    },
                    ExcludedFolders = ["Spam", "Papierkorb"],
                },
                new AccountSettings { Id = "pst", DisplayName = "PST", Kind = SourceKind.PstFile, PstFilePath = @"D:\alt.pst" },
            ],
        };

        svc.Save(settings);
        var loaded = svc.Load();

        Assert.Equal(settings.Storages, loaded.Storages);
        Assert.Equal("", loaded.SharePath);
        Assert.Equal(settings.LocalDataDir, loaded.LocalDataDir);
        Assert.Equal(settings.PackTargetBytes, loaded.PackTargetBytes);
        Assert.Equal(settings.Schedule, loaded.Schedule);
        Assert.Equal(new TimeOnly(3, 30), loaded.Schedule.DailyAt);
        Assert.Equal(2, loaded.Accounts.Count);
        Assert.Equal(settings.Accounts[0] with { ExcludedFolders = [] }, loaded.Accounts[0] with { ExcludedFolders = [] });
        Assert.Equal(["Spam", "Papierkorb"], loaded.Accounts[0].ExcludedFolders);
        Assert.Equal(SourceKind.PstFile, loaded.Accounts[1].Kind);
        Assert.Equal(@"D:\alt.pst", loaded.Accounts[1].PstFilePath);
    }

    [Fact]
    public void Json_IsCamelCaseWithReadableEnumsAndTimes()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        new SettingsService(path).Save(new AppSettings
        {
            Schedule = new ScheduleSettings { DailyAt = new TimeOnly(2, 5) },
            Accounts = [new AccountSettings { Id = "x", DisplayName = "X", Kind = SourceKind.OutlookStore }],
        });

        var json = File.ReadAllText(path);

        Assert.Contains("\"storages\"", json);
        Assert.DoesNotContain("sharePath", json);   // legacy field is never written
        Assert.Contains("\"dailyAt\": \"02:05:00\"", json);
        Assert.Contains("\"kind\": \"OutlookStore\"", json);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults_WithOneLocalTarget()
    {
        using var dir = new TempDir();

        var loaded = new SettingsService(dir.Combine("none.json")).Load();

        Assert.Equal(new TimeOnly(1, 0), loaded.Schedule.DailyAt);
        Assert.Empty(loaded.Accounts);
        var target = Assert.Single(loaded.Storages);
        Assert.Equal(StorageKind.LocalFolder, target.Kind);
        Assert.True(target.Required);
        Assert.True(target.Enabled);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Mailgrove"), target.Path);
    }

    [Fact]
    public void Load_LegacySharePath_BecomesAStorageTarget_AndIsNotWrittenAgain()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, """{ "sharePath": "\\\\nas\\archiv\\mailgrove", "packTargetBytes": 1000 }""");
        var svc = new SettingsService(path);

        var loaded = svc.Load();

        var target = Assert.Single(loaded.Storages);
        Assert.Equal(StorageKind.SmbShare, target.Kind);
        Assert.Equal(@"\\nas\archiv\mailgrove", target.Path);
        Assert.True(target.Required);
        Assert.Null(target.CredentialTarget);
        Assert.Equal("", loaded.SharePath);
        Assert.Equal(1000, loaded.PackTargetBytes);

        svc.Save(loaded);
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("sharePath", json);
        Assert.Equal(loaded.Storages, svc.Load().Storages);   // stable: no second migration
    }

    [Fact]
    public void Load_LegacyLocalPath_BecomesALocalTarget()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, """{ "sharePath": "D:\\Archiv" }""");

        var target = Assert.Single(new SettingsService(path).Load().Storages);

        Assert.Equal(StorageKind.LocalFolder, target.Kind);
        Assert.Equal(@"D:\Archiv", target.Path);
    }

    [Fact]
    public void Load_OldFileWithoutAnyPath_GetsTheDefaultLocalTarget()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, """{ "sharePath": "", "schedule": { "enabled": false } }""");

        var loaded = new SettingsService(path).Load();

        Assert.Equal(StorageTarget.LegacyDefaultLocalPath, Assert.Single(loaded.Storages).Path);   // an old file keeps the old default folder
        Assert.False(loaded.Schedule.Enabled);
    }

    [Fact]
    public void Load_ExplicitEmptyStorages_StaysEmpty_SoDeletingIsBlocked()
    {
        using var dir = new TempDir();
        var svc = new SettingsService(dir.Combine("settings.json"));
        svc.Save(new AppSettings { Storages = [] });

        var loaded = svc.Load();

        Assert.Empty(loaded.Storages);
        Assert.False(loaded.CanDeleteFromSources());
    }

    [Fact]
    public void RequiredAndActiveStorages_FollowEnabledAndRequiredFlags()
    {
        StorageTarget T(string id, bool required, bool enabled) => new()
        {
            Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = @"C:\" + id, Required = required, Enabled = enabled,
        };
        var s = new AppSettings { Storages = [T("a", true, true), T("b", false, true), T("c", true, false)] };

        Assert.Equal(["a", "b"], s.ActiveStorages().Select(t => t.Id));
        Assert.Equal(["a"], s.RequiredStorages().Select(t => t.Id));
        Assert.True(s.CanDeleteFromSources());
        Assert.False((s with { Storages = [T("b", false, true), T("c", true, false)] }).CanDeleteFromSources());
    }

    [Fact]
    public void Save_IsAtomic_LeavesNoTempFileAndOverwrites()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        var svc = new SettingsService(path);

        svc.Save(new AppSettings { PackTargetBytes = 1 });
        svc.Save(new AppSettings { PackTargetBytes = 2 });

        Assert.Equal(2, svc.Load().PackTargetBytes);
        // D-03: the previous valid file stays as settings.json.bak; there must be no temp file besides it.
        Assert.Equal([path, svc.BackupPath], Directory.GetFiles(dir.Path).Order(StringComparer.Ordinal));
        Assert.Equal(1, SettingsService.Parse(File.ReadAllText(svc.BackupPath), "bak").PackTargetBytes);
    }

    [Fact]
    public void Save_LegacySharePathOnAnUnloadedObject_IsWrittenAsStorageTarget()
    {
        using var dir = new TempDir();
        var svc = new SettingsService(dir.Combine("settings.json"));

        svc.Save(new AppSettings { SharePath = @"\\nas\x\y" });

        Assert.Equal(@"\\nas\x\y", Assert.Single(svc.Load().Storages).Path);
    }

    [Fact]
    public void Load_CorruptFile_Throws()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, "{ not json");

        Assert.Throws<InvalidDataException>(() => new SettingsService(path).Load());
    }
}
