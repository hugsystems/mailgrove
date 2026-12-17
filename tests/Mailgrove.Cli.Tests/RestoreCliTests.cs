using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// "mailgrove restore" is a thin command on P2's <see cref="RestoreService"/>: a real archive (real store, SQLite index and parser, synthetic mail)
/// is made on "PC A", then the command restores it into the temp data folder of the harness ("PC B").
/// </summary>
[Collection("cli")]
public sealed class RestoreCliTests : IDisposable
{
    private const int Mails = SyntheticSource.Count;
    private readonly CliHarness _h = new();
    private string Archive => Path.Combine(_h.Dir, "nas-archive");
    private string PcA => Path.Combine(_h.Dir, "pc-a");

    public void Dispose() => _h.Dispose();

    private AppSettings OldPc() => new()
    {
        LocalDataDir = PcA,
        Storages = [new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.LocalFolder, Path = Archive, Required = true }],
        Accounts = [new AccountSettings { Id = "anna", DisplayName = "Anna", Kind = SourceKind.Imap, ImapHost = "imap.example.test", CredentialTarget = "Mailgrove/anna",
            Retention = new RetentionSettings { DeleteFromSourceAfterArchive = true, DeleteOlderThanDays = 365 } }],
    };

    /// <summary>Archives the synthetic mail the way a real run does (store, index, parser), so the archive holds packs and the configuration backup.</summary>
    private async Task ArchiveOnOldPcAsync()
    {
        Directory.CreateDirectory(PcA);
        var settings = OldPc();
        new SettingsService(Path.Combine(PcA, "settings.json"), backupToStorages: false).Save(settings);
        Assert.Equal(Mails, await SyntheticArchive.ArchiveAsync(settings, _h.Credentials));
    }

    [Fact]
    public async Task Dry_run_shows_the_plan_and_writes_nothing()
    {
        await ArchiveOnOldPcAsync();
        var r = await _h.RunAsync("restore", Archive, "--dry-run", "--json");
        Assert.Equal(0, r.Exit);
        var j = r.Json();
        Assert.Equal("dryrun", j.GetProperty("outcome").GetString());
        Assert.True(j.GetProperty("ok").GetBoolean());
        Assert.Equal(Mails, j.GetProperty("indexedMessages").GetInt32());
        Assert.Equal("anna", j.GetProperty("plan").GetProperty("accounts")[0].GetProperty("id").GetString());
        Assert.True(j.GetProperty("plan").GetProperty("accounts")[0].GetProperty("needsPassword").GetBoolean());
        Assert.False(File.Exists(_h.SettingsPath));
        Assert.Empty(_h.Credentials.Entries);
        Assert.False(DeletePause.IsActive(_h.Dir));
    }

    [Fact]
    public async Task Restore_on_a_new_pc_brings_back_settings_and_index_and_pauses_deleting()
    {
        await ArchiveOnOldPcAsync();
        var r = await _h.RunAsync("restore", Archive, "--json");
        Assert.Equal(0, r.Exit);
        Assert.Equal("restored", r.Json().GetProperty("outcome").GetString());
        Assert.True(r.Json().GetProperty("deletePaused").GetBoolean());

        var s = _h.Settings;
        Assert.Equal("anna", s.Accounts.Single().Id);
        Assert.True(s.Accounts.Single().Retention.DeleteFromSourceAfterArchive);   // the retention comes back as it was ...
        Assert.Equal(_h.Dir, s.LocalDataDir);                                     // ... on the data folder of this PC
        Assert.Equal(Archive, s.Storages.Single().Path);
        Assert.True(DeletePause.IsActive(_h.Dir));
        Assert.Empty(_h.Credentials.Entries);                                      // passwords are asked for afterwards, never restored

        // The rebuilt index answers searches through the normal command.
        var hits = await _h.RunAsync("search", "Betreff", "--json");
        Assert.Equal(0, hits.Exit);
        Assert.Equal(Mails, hits.Json().GetProperty("total").GetInt32());

        // Turning deleting on again is refused while the pause lasts (same shared rule as in the app).
        var paused = await _h.RunAsync("retention", "set", "anna", "--delete", "--yes", "--json");
        Assert.Equal(1, paused.Exit);
    }

    [Fact]
    public async Task Restore_on_a_pc_with_accounts_needs_yes_and_keeps_the_old_settings_as_bak()
    {
        await ArchiveOnOldPcAsync();
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir, Accounts = [new AccountSettings { Id = "alt", DisplayName = "Alt", Kind = SourceKind.Imap, ImapHost = "h.example.test", CredentialTarget = "t" }] });

        var refused = await _h.RunAsync("restore", Archive, "--json");
        Assert.Equal(2, refused.Exit);
        Assert.Equal("confirmation-required", refused.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("alt", _h.Settings.Accounts.Single().Id);

        var ok = await _h.RunAsync("restore", Archive, "--yes", "--json");
        Assert.Equal(0, ok.Exit);
        Assert.Equal("anna", _h.Settings.Accounts.Single().Id);
        Assert.Contains("alt", File.ReadAllText(_h.SettingsPath + ".bak"));
    }

    [Fact]
    public async Task A_folder_that_is_no_archive_is_refused_and_nothing_is_written()
    {
        var empty = Path.Combine(_h.Dir, "empty");
        Directory.CreateDirectory(empty);
        File.WriteAllText(Path.Combine(empty, "photo.jpg"), "x");
        foreach (var path in new[] { empty, Path.Combine(_h.Dir, "does-not-exist") })
        {
            var r = await _h.RunAsync("restore", path, "--json");
            Assert.Equal(1, r.Exit);
            Assert.False(string.IsNullOrEmpty(r.Json().GetProperty("error").GetProperty("message").GetString()));
        }
        Assert.False(File.Exists(_h.SettingsPath));
        Assert.False(DeletePause.IsActive(_h.Dir));
        Assert.Equal(2, (await _h.RunAsync("restore")).Exit);   // the path is required
    }
}
