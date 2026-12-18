using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>1.2.1: duplicates next to the archive count in "status", and the per-account trash option.</summary>
[Collection("cli")]
public sealed class U3CliTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private AppSettings Seeded(params AccountSettings[] accounts)
    {
        var settings = new AppSettings { LocalDataDir = _h.Dir, Accounts = accounts };
        _h.Seed(settings);
        return settings;
    }

    private static AccountSettings Anna() => new() { Id = "anna", DisplayName = "Anna", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = 1, ImapSsl = false, CredentialTarget = "Mailgrove/anna" };

    private async Task MapAsync(string account, params (string Folder, string Id, string Sha)[] items)
    {
        using var map = new SourceMap(_h.Dir, account);
        await map.SetBatchAsync(items.Select(i => new SourceMapRecord(i.Folder, i.Id, i.Sha, null)).ToList(), default);
    }

    [Fact]
    public async Task Status_shows_the_archive_count_with_the_mailbox_count_and_the_duplicates()
    {
        Seeded(Anna());
        // 2 different emails; the first sits in three folders: 4 items in the mailbox, 2 of them copies
        await MapAsync("anna", ("INBOX", "1", "a"), ("Sent", "2", "a"), ("Archive", "3", "a"), ("INBOX", "4", "b"));

        var r = await _h.RunAsync("status");

        Assert.Equal(0, r.Exit);
        Assert.Contains("Anna: 2 emails (4 in the mailbox, 2 duplicates)", r.Out);
    }

    [Fact]
    public async Task Status_without_duplicates_shows_only_the_count_and_one_duplicate_is_singular()
    {
        Seeded(Anna());
        await MapAsync("anna", ("INBOX", "1", "a"), ("INBOX", "2", "b"));
        Assert.Contains("Anna: 2 emails", (await _h.RunAsync("status")).Out);
        Assert.DoesNotContain("duplicate", (await _h.RunAsync("status")).Out);

        await MapAsync("anna", ("Sent", "3", "a"));
        Assert.Contains("Anna: 2 emails (3 in the mailbox, 1 duplicate)", (await _h.RunAsync("status")).Out);
    }

    [Fact]
    public async Task Status_with_several_accounts_adds_a_total_and_an_account_without_a_run_shows_nothing()
    {
        Seeded(Anna(), Anna() with { Id = "bernd", DisplayName = "Bernd" }, Anna() with { Id = "carla", DisplayName = "Carla" });
        await MapAsync("anna", ("INBOX", "1", "a"), ("Sent", "2", "a"));
        await MapAsync("bernd", ("INBOX", "1", "c"));

        var r = await _h.RunAsync("status");

        Assert.Contains("Anna: 1 email (2 in the mailbox, 1 duplicate)", r.Out);
        Assert.Contains("Bernd: 1 email", r.Out);
        Assert.DoesNotContain("Carla:", r.Out);
        Assert.Contains("Archive: 2 emails (3 in the mailbox, 1 duplicate)", r.Out);     // no archive to count unique emails in: the sum
    }

    [Fact]
    public async Task Status_json_has_the_numbers_per_account_and_in_total()
    {
        Seeded(Anna());
        await MapAsync("anna", ("INBOX", "1", "a"), ("Sent", "2", "a"), ("INBOX", "3", "b"));

        var json = (await _h.RunAsync("status", "--json")).Json();

        var account = json.GetProperty("accounts")[0];
        Assert.Equal("anna", account.GetProperty("id").GetString());
        Assert.Equal((2, 3, 1), (account.GetProperty("archived").GetInt32(), account.GetProperty("inMailbox").GetInt32(), account.GetProperty("duplicates").GetInt32()));
        Assert.Equal(2, json.GetProperty("archive").GetProperty("archived").GetInt32());
    }

    [Fact]
    public async Task Account_set_switches_the_trash_option_and_account_show_says_so()
    {
        Seeded(Anna());
        Assert.Contains("Include trash: yes", (await _h.RunAsync("account", "show", "anna")).Out);       // on by default

        var off = await _h.RunAsync("account", "set", "anna", "--no-trash");
        Assert.Equal(0, off.Exit);
        Assert.False(new SettingsService(_h.SettingsPath).Load().Accounts.Single().IncludeTrash);
        Assert.Contains("Include trash: no", (await _h.RunAsync("account", "show", "anna")).Out);
        Assert.False((await _h.RunAsync("account", "show", "anna", "--json")).Json().GetProperty("account").GetProperty("includeTrash").GetBoolean());

        Assert.Equal(0, (await _h.RunAsync("account", "set", "anna", "--include-trash")).Exit);
        Assert.True(new SettingsService(_h.SettingsPath).Load().Accounts.Single().IncludeTrash);
        Assert.NotEqual(0, (await _h.RunAsync("account", "set", "anna", "--include-trash", "--no-trash")).Exit);
    }
}
