using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

/// <summary>U1: address grouping, import entries, migration of "PST imported once" accounts, import estimate.</summary>
public class U1AddressAndImportTests
{
    private static AccountSettings Imap(string id, string? address = null, string? group = null) =>
        new() { Id = id, DisplayName = id, Kind = SourceKind.Imap, ImapHost = "imap.example.test", EmailAddress = address, AccountGroupId = group };

    private static AccountSettings Outlook(string id, string? address) =>
        new() { Id = id, DisplayName = id, Kind = SourceKind.OutlookStore, OutlookStoreId = "s-" + id, EmailAddress = address };

    private static AccountSettings Pst(string id, string? address = null, bool once = false) =>
        new() { Id = id, DisplayName = id, Kind = SourceKind.PstFile, PstFilePath = @"D:\alt\" + id + ".pst", EmailAddress = address, OneTimeImport = once };

    // ------------------------------------------------------------------ address grouping

    [Fact]
    public void ImapAndOutlook_WithTheSameAddress_ShareOneGroup_CaseInsensitive()
    {
        var s = new AppSettings { Accounts = [Imap("imap", "Me@Example.test"), Outlook("ost", " me@example.TEST ")] };

        var map = AddressGroups.Mappings(s, "Other sources");

        Assert.Equal(2, map.Count);
        Assert.All(map, m => Assert.Equal("addr:me@example.test", m.GroupId));
        Assert.All(map, m => Assert.Equal("me@example.test", m.GroupName));
    }

    [Fact]
    public void ImapWithoutAddress_UsesTheUserName_WhenItIsAnAddress()
    {
        var s = new AppSettings { Accounts = [Imap("a"), Imap("b")] };

        var map = AddressGroups.Mappings(s, "Other sources", a => a.Id == "a" ? "user@example.test" : "just-a-login");

        Assert.Equal("addr:user@example.test", map.Single(m => m.AccountId == "a").GroupId);
        Assert.Equal(AddressGroups.OtherId, map.Single(m => m.AccountId == "b").GroupId);
    }

    [Fact]
    public void PstWithoutAddress_GoesToOtherSources_PstWithAddress_JoinsIt()
    {
        var s = new AppSettings { Accounts = [Imap("imap", "me@example.test"), Pst("pst-a", "me@example.test"), Pst("pst-b")] };

        var map = AddressGroups.Mappings(s, "Andere Quellen");

        Assert.Equal("addr:me@example.test", map.Single(m => m.AccountId == "pst-a").GroupId);
        var other = map.Single(m => m.AccountId == "pst-b");
        Assert.Equal(AddressGroups.OtherId, other.GroupId);
        Assert.Equal("Andere Quellen", other.GroupName);
    }

    [Fact]
    public void Imports_FollowTheirAddress_OrGoToOtherSources()
    {
        var s = new AppSettings
        {
            Accounts = [Imap("imap", "me@example.test")],
            Imports = [new ImportEntry { Id = "i1", DisplayName = "alt.pst", PstFilePath = @"D:\alt.pst", EmailAddress = "me@example.test" },
                       new ImportEntry { Id = "i2", DisplayName = "x.pst", PstFilePath = @"D:\x.pst" }],
        };

        var map = AddressGroups.Mappings(s, "Other sources");

        Assert.Equal("addr:me@example.test", map.Single(m => m.AccountId == "i1").GroupId);
        Assert.Equal(AddressGroups.OtherId, map.Single(m => m.AccountId == "i2").GroupId);
    }

    [Fact]
    public void ManualAccountGroups_TakePrecedenceOverTheAddress()
    {
        var s = new AppSettings
        {
            Accounts = [Imap("a", "me@example.test", group: "g1"), Imap("b", "other@example.test", group: "g1"), Imap("c", "me@example.test")],
            AccountGroups = [new AccountGroupSettings("g1", "Meine Gruppe")],
        };

        var map = AddressGroups.Mappings(s, "Other sources");

        Assert.Equal("g1", map.Single(m => m.AccountId == "a").GroupId);
        Assert.Equal("Meine Gruppe", map.Single(m => m.AccountId == "b").GroupName);
        Assert.Equal("addr:me@example.test", map.Single(m => m.AccountId == "c").GroupId);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("no-at-sign", null)]
    [InlineData("a b@example.test", null)]
    [InlineData("a@@example.test", null)]
    [InlineData("@example.test", null)]
    [InlineData("me@", null)]
    [InlineData(" Me@Example.Test ", "me@example.test")]
    public void Normalize_AcceptsOnlyAddresses(string input, string? expected) => Assert.Equal(expected, AddressGroups.Normalize(input));

    [Fact]
    public void KnownAddresses_AreSortedAndDistinct()
    {
        var s = new AppSettings
        {
            Accounts = [Imap("a", "b@example.test"), Outlook("o", "B@example.test"), Pst("p")],
            Imports = [new ImportEntry { Id = "i", DisplayName = "x.pst", PstFilePath = "x", EmailAddress = "a@example.test" }],
        };

        Assert.Equal(["a@example.test", "b@example.test"], AddressGroups.KnownAddresses(s));
    }

    // ------------------------------------------------------------------ migration of OneTimeImport accounts

    [Fact]
    public void Migration_TurnsOneTimeImportAccountsIntoImportEntries_AndKeepsTheirIds()
    {
        var s = new AppSettings
        {
            Accounts = [Imap("imap", "me@example.test"), Pst("old-pst", "me@example.test", once: true), Pst("ongoing"), Pst("nameless", once: true)],
        };

        var migrated = ImportMigration.Apply(s);

        Assert.Equal(["imap", "ongoing"], migrated.Accounts.Select(a => a.Id).ToArray());
        Assert.Equal(["old-pst", "nameless"], migrated.Imports.Select(i => i.Id).ToArray());
        var entry = migrated.Imports[0];
        Assert.Equal("old-pst.pst", entry.DisplayName);          // the file name
        Assert.Equal(@"D:\alt\old-pst.pst", entry.PstFilePath);
        Assert.Equal("me@example.test", entry.EmailAddress);
        Assert.Null(migrated.Imports[1].EmailAddress);
        // the runner still gets an account with the same id, so the archived mails and their folder paths stay
        Assert.Equal("old-pst", entry.ToAccount().Id);
        Assert.True(entry.ToAccount().OneTimeImport);
    }

    [Fact]
    public void Migration_IsIdempotent_AndLeavesOtherSettingsAlone()
    {
        var s = new AppSettings { Accounts = [Pst("old", once: true), Imap("imap")] };

        var once = ImportMigration.Apply(s);
        var twice = ImportMigration.Apply(once);

        Assert.Same(once, twice);
        var plain = new AppSettings { Accounts = [Imap("imap")] };
        Assert.Same(plain, ImportMigration.Apply(plain));
    }

    [Fact]
    public void LoadingAnOldSettingsFile_MigratesTheImport()
    {
        const string json = """
            { "schemaVersion": 2, "storages": [ { "id": "lokal", "displayName": "Lokal", "kind": "LocalFolder", "path": "C:\\x" } ],
              "accounts": [ { "id": "alt", "displayName": "PST-Import alt", "kind": "PstFile", "pstFilePath": "D:\\alt.pst", "oneTimeImport": true } ] }
            """;

        var loaded = SettingsService.Parse(json, "test");

        Assert.Empty(loaded.Accounts);
        var entry = Assert.Single(loaded.Imports);
        Assert.Equal("alt", entry.Id);
        Assert.Equal("alt.pst", entry.DisplayName);
        // and it survives a round trip
        var again = SettingsService.Parse(System.Text.Json.JsonSerializer.Serialize(loaded, SettingsService.JsonOptions), "test");
        Assert.Equal("alt", Assert.Single(again.Imports).Id);
    }

    // ------------------------------------------------------------------ import planning and estimate

    [Fact]
    public void Estimate_IsARange_FromTheSampleSpeed()
    {
        // 100 mails in 10 s = 0.1 s per mail; 6,000 mails = 600 s raw, the run is 1.5x to 3x slower
        var estimate = ImportEstimate.From(new PstAnalysis(6000, 1_200_000_000, 12, 100, TimeSpan.FromSeconds(10)));

        Assert.NotNull(estimate);
        Assert.Equal(TimeSpan.FromMinutes(15), estimate!.Low);
        Assert.Equal(TimeSpan.FromMinutes(30), estimate.High);
        Assert.True(estimate.Low < estimate.High);
    }

    [Fact]
    public void Estimate_SmallPst_IsAtLeastOneMinuteWide_AndNeverNegative()
    {
        var estimate = ImportEstimate.From(new PstAnalysis(50, 1_000_000, 3, 50, TimeSpan.FromSeconds(1)))!;

        Assert.Equal(TimeSpan.Zero, estimate.Low);                      // under a minute: "less than"
        Assert.Equal(TimeSpan.FromMinutes(1), estimate.High);
    }

    [Theory]
    [InlineData(0, 10, 1)]      // no mails
    [InlineData(100, 0, 1)]     // sample empty
    [InlineData(100, 10, 0)]    // no time measured
    public void Estimate_WithoutUsableSample_IsNull(long mails, int sample, int seconds) =>
        Assert.Null(ImportEstimate.From(new PstAnalysis(mails, 1000, 1, sample, TimeSpan.FromSeconds(seconds))));
}
