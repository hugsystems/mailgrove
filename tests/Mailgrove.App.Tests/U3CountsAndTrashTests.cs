using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

internal sealed class StubCounts(Dictionary<string, ArchiveCounts> counts) : IArchiveCountsReader
{
    public ArchiveCounts? Read(AppSettings settings, string accountId) => counts.TryGetValue(accountId, out var c) ? c : null;
}

/// <summary>1.2.1: the archive count with the mailbox count and the duplicates (settings, status bar), and the per-account trash option.</summary>
public class U3CountsAndTrashTests
{
    private static AccountSettings Imap(string id, string name) => new() { Id = id, DisplayName = name, Kind = SourceKind.Imap, ImapHost = "imap.example.test", CredentialTarget = "Mailgrove/" + id };

    private static SettingsViewModel Settings(IArchiveCountsReader? counts, params AccountSettings[] accounts)
    {
        var creds = new MemoryCreds();
        foreach (var a in accounts.Where(a => a.CredentialTarget is not null)) creds.Write(a.CredentialTarget!, "u", "p");
        return new SettingsViewModel(new StubSettings(new AppSettings { Accounts = accounts, Storages = [StorageTarget.CreateDefaultLocal(@"C:\A")] }),
            new StubStorageService(), new StubMaintenance(), creds, new StubCatalog(), new UiPreferences(), counts: counts);
    }

    // ------------------------------------------------------------------ the count line in Settings > Accounts

    [Fact]
    public void The_account_line_shows_the_archive_count_with_mailbox_and_duplicates()
    {
        var vm = Settings(new StubCounts(new() { ["a"] = new(990, 1189, 199), ["b"] = new(40, 40, 0) }), Imap("a", "Alex"), Imap("b", "Bea"), Imap("c", "Carl"));

        Assert.Equal("990 emails (1,189 in the mailbox, 199 duplicates)", vm.Accounts[0].CountText);
        Assert.Equal("40 emails", vm.Accounts[1].CountText);          // no duplicates: only the count
        Assert.Equal("", vm.Accounts[2].CountText);                   // nothing archived yet
    }

    [Fact]
    public void Without_a_reader_there_is_no_count_line_and_a_refresh_follows_a_new_run()
    {
        Assert.Equal("", Settings(null, Imap("a", "Alex")).Accounts[0].CountText);

        var data = new Dictionary<string, ArchiveCounts>();
        var vm = Settings(new StubCounts(data), Imap("a", "Alex"));
        Assert.Equal("", vm.Accounts[0].CountText);
        data["a"] = new(3, 4, 1);
        vm.RefreshCounts();
        Assert.Equal("3 emails (4 in the mailbox, 1 duplicate)", vm.Accounts[0].CountText);
    }

    // ------------------------------------------------------------------ status bar

    private static MainViewModel CreateMain(IArchiveCountsReader? counts, params AccountSettings[] accounts)
    {
        var settings = new StubSettings(new AppSettings { Accounts = accounts });
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        return new MainViewModel(new RecordingRun(), new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService(), counts);
    }

    [Fact]
    public void The_status_bar_shows_what_the_archive_holds_against_the_mailboxes_summed_over_the_accounts()
    {
        var vm = CreateMain(new StubCounts(new() { ["a"] = new(900, 1000, 100), ["b"] = new(90, 189, 99) }), Imap("a", "Alex"), Imap("b", "Bea"));

        Assert.Equal("990 emails (1,189 in the mailbox, 199 duplicates)", vm.ArchiveCountText);
        Assert.Contains("990 emails (1,189 in the mailbox, 199 duplicates)", vm.StatusText);
    }

    [Fact]
    public void The_status_bar_has_no_count_before_anything_is_archived_or_without_a_reader()
    {
        Assert.Equal("", CreateMain(new StubCounts([]), Imap("a", "Alex")).ArchiveCountText);
        Assert.Equal("", CreateMain(null, Imap("a", "Alex")).ArchiveCountText);
    }

    // ------------------------------------------------------------------ the trash option

    [Fact]
    public void Include_trash_is_on_by_default_and_for_a_settings_file_without_the_field()
    {
        var item = new AccountItem(Imap("a", "Alex"));
        Assert.True(item.IncludeTrash);
        Assert.True(item.CanIncludeTrash);
        Assert.True(item.ToSettings().IncludeTrash);
    }

    [Fact]
    public void Switching_include_trash_off_is_saved_with_the_account_and_survives_a_reload()
    {
        var vm = Settings(null, Imap("a", "Alex"));
        vm.Accounts[0].IncludeTrash = false;

        Assert.False(vm.BuildSettings().Accounts.Single().IncludeTrash);
        Assert.False(new AccountItem(vm.BuildSettings().Accounts.Single()).IncludeTrash);
    }

    [Fact]
    public void A_pst_file_that_is_read_directly_has_no_trash_option()
    {
        var pst = new AccountItem(new AccountSettings { Id = "p", DisplayName = "P", Kind = SourceKind.PstFile, PstFilePath = @"D:\p.pst" });
        var outlook = new AccountItem(new AccountSettings { Id = "o", DisplayName = "O", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"D:\o.pst" });
        Assert.False(pst.CanIncludeTrash);
        Assert.True(outlook.CanIncludeTrash);
    }
}
