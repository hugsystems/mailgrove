using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Real;
using Mailgrove.App.ViewModels;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

/// <summary>IMAP server as a storage target (package A3) in the settings page: nothing of its configuration may be lost by the auto-save.</summary>
public class ImapStorageTargetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-b1-imap-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryCreds _creds = new();
    private readonly ScriptedStorage _storage = new();

    public ImapStorageTargetTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string File_ => Path.Combine(_dir, "settings.json");

    private SettingsViewModel NewVm()
    {
        var service = new RealSettingsService(new RecordingScheduler(), new SettingsService(File_));
        var vm = new SettingsViewModel(service, _storage, new StubMaintenance(), _creds, new StubCatalog(), new UiPreferences());
        vm.AutoSaveDelay = TimeSpan.FromMilliseconds(20);
        return vm;
    }

    private static ImapAccountForm NasForm() => new()
    {
        DisplayName = "Synology", Host = "nas.example.org", User = "archiv", Password = "geheim", Security = ImapSecurity.StartTls, Port = 1143, BaseFolder = "Archiv/Mailgrove",
    };

    [Fact]
    public async Task REGRESSION_An_imap_target_keeps_all_its_fields_through_auto_save_and_reload()
    {
        var vm = NewVm();
        vm.AddImapStorage(NasForm(), "Synology", required: false);
        await vm.FlushSaveAsync();

        var reloaded = NewVm();                                  // the app is loaded again
        reloaded.AutostartInTray = !reloaded.AutostartInTray;    // any later change saves everything once more
        await reloaded.FlushSaveAsync();

        var t = new SettingsService(File_).Load().Storages.Single(x => x.Kind == StorageKind.Imap);
        Assert.Equal("nas.example.org", t.ImapHost);
        Assert.Equal(1143, t.ImapPort);
        Assert.True(t.ImapSsl);
        Assert.Equal("archiv", t.ImapUser);
        Assert.Equal("Archiv/Mailgrove", t.ImapBaseFolder);
        Assert.Equal("Mailgrove/storage-synology", t.CredentialTarget);
        Assert.False(t.Required);
        Assert.Equal("imap://archiv@nas.example.org:1143/Archiv/Mailgrove", t.Path);
        Assert.Equal(t, reloaded.Storages.Single(x => x.Kind == StorageKind.Imap).ToSettings());   // the item hands back exactly what was loaded
    }

    [Fact]
    public void The_storage_item_hands_back_every_imap_field_unchanged_even_after_other_edits()
    {
        var target = StorageTarget.CreateImap("syn", "Synology", "nas.example.org", "Mailgrove/storage-syn", "archiv", 143, ssl: true, "Mailgrove", required: false);
        var item = new StorageItem(target);

        item.Enabled = false; item.Required = true; item.DisplayName = "Neu";

        var back = item.ToSettings();
        Assert.Equal(("nas.example.org", 143, true, "archiv", "Mailgrove", "Mailgrove/storage-syn"),
            (back.ImapHost, back.ImapPort, back.ImapSsl, back.ImapUser, back.ImapBaseFolder, back.CredentialTarget));
        Assert.Equal(("Neu", true, false), (back.DisplayName, back.Required, back.Enabled));
    }

    [Fact]
    public async Task The_password_goes_to_the_credential_store_under_Mailgrove_storage_id_and_never_into_settings_json()
    {
        var vm = NewVm();
        vm.AddImapStorage(NasForm(), "Synology", required: false);
        await vm.FlushSaveAsync();

        Assert.Equal(("archiv", "geheim"), _creds.Read("Mailgrove/storage-synology"));
        var json = await File.ReadAllTextAsync(File_);
        Assert.DoesNotContain("geheim", json);
        Assert.Contains("\"credentialTarget\": \"Mailgrove/storage-synology\"", json);
    }

    [Fact]
    public async Task Without_a_local_folder_or_share_as_a_mandatory_target_nothing_is_saved_and_the_message_is_inline()
    {
        var vm = NewVm();
        vm.Storages[0].Required = false;                          // the only pack target stops being mandatory
        vm.AddImapStorage(NasForm(), "Synology", required: true);
        await vm.FlushSaveAsync();

        Assert.True(vm.SaveFailed);
        Assert.Contains("At least one required storage location must be a local folder or a network share", vm.SaveText);
        Assert.False(File.Exists(File_) && new SettingsService(File_).Load().Storages.Any(t => t.IsImap));

        vm.Storages[0].Required = true;                           // fixed: it saves again
        await vm.FlushSaveAsync();
        Assert.False(vm.SaveFailed);
        Assert.Contains(new SettingsService(File_).Load().Storages, t => t.IsImap);
    }

    [Fact]
    public async Task An_incomplete_imap_target_is_not_saved_and_names_what_is_missing()
    {
        var vm = NewVm();
        vm.AddImapStorage(new ImapAccountForm { Host = "", User = "u", Password = "p" }, "Leer", required: false);
        await vm.FlushSaveAsync();

        Assert.True(vm.SaveFailed);
        Assert.Contains("The IMAP server (host) is missing", vm.SaveText);
    }

    [Fact]
    public async Task Editing_replaces_all_server_fields_and_a_new_password_but_keeps_the_target_id()
    {
        var vm = NewVm();
        var item = vm.AddImapStorage(NasForm(), "Synology", required: false);
        await vm.FlushSaveAsync();

        var form = vm.EditFormFor(item);
        Assert.Equal(("nas.example.org", "archiv", "Archiv/Mailgrove", ImapSecurity.StartTls), (form.Host, form.User, form.BaseFolder, form.Security));
        Assert.Equal("", form.Password);                          // never shown
        form.Host = "nas2.example.org"; form.Password = "neu"; form.BaseFolder = "Mails";
        vm.UpdateImapStorage(item, form, "Synology 2", required: true, enabled: true);
        await vm.FlushSaveAsync();

        var t = new SettingsService(File_).Load().Storages.Single(x => x.IsImap);
        Assert.Equal(("synology", "Synology 2", "nas2.example.org", "Mails", true), (t.Id, t.DisplayName, t.ImapHost, t.ImapBaseFolder, t.Required));
        Assert.Equal(("archiv", "neu"), _creds.Read(t.CredentialTarget!));
    }

    [Fact]
    public void The_candidate_for_the_test_uses_the_credential_name_of_the_final_target_and_cancelling_removes_it()
    {
        var vm = NewVm();
        var candidate = vm.CreateImapCandidate(NasForm(), "Synology", required: false);

        Assert.Equal(StorageKind.Imap, candidate.Kind);
        Assert.Equal(("archiv", "geheim"), _creds.Read(candidate.CredentialTarget!));        // so the test can log in
        vm.DiscardCandidate(candidate);
        Assert.Null(_creds.Read(candidate.CredentialTarget!));
    }

    [Fact]
    public async Task The_add_dialog_tests_and_analyses_the_imap_target_as_it_is()
    {
        var vm = NewVm();
        var candidate = vm.CreateImapCandidate(NasForm(), "Synology", required: false);

        var result = await vm.AnalyzeCandidateAsync(candidate, null, default);

        Assert.True(result.TestOk);
        Assert.Equal(StorageKind.Imap, _storage.Tests.Single().Target.Kind);
    }

    // ---- texts: mails instead of archive files, no free space, folders when verifying

    private static Mailgrove.Store.StoreTarget ImapStoreTarget() =>
        new("imap", "Synology", "imap://x", false, new Mailgrove.Store.ImapStoreOptions("h", 993, true, "u", "Mailgrove", () => ("u", "p")));

    private static Mailgrove.Store.TargetCopyState ImapState(int messages, int total, int missing) =>
        new(ImapStoreTarget(), true, null, false, true, messages, 0, 5 * 1024 * 1024, total, 0, 5 * 1024 * 1024, missing, 0, 0);

    [Fact]
    public void An_imap_target_counts_mails_not_archive_files_and_shows_no_free_space()
    {
        var s = ImapState(90, 124, 34);
        Assert.Equal("90 of 124 emails · 5.0 MB", StorageTexts.CopyLine(s));
        Assert.Equal("34 emails missing", StorageTexts.CopyStatus(s));
        Assert.Equal("1 email missing", StorageTexts.CopyStatus(ImapState(123, 124, 1)));
        Assert.Equal("complete", StorageTexts.CopyStatus(ImapState(124, 124, 0)));
        Assert.Equal("", StorageTexts.SpaceLine(new StorageCopyInfo(s, new DiskSpaceInfo(1, 2))));
        Assert.DoesNotContain("Archivdatei", StorageTexts.CopyLine(s));
    }

    [Fact]
    public void Verify_names_folders_for_an_imap_target()
    {
        var local = new Mailgrove.Store.StoreTarget("lokal", "Lokal", @"C:\A", true);
        var report = new Mailgrove.Store.ReplicaVerifyReport(
        [
            new Mailgrove.Store.TargetVerifyResult(local, true, 2, 124, 124, []),
            new Mailgrove.Store.TargetVerifyResult(ImapStoreTarget(), true, 7, 124, 124, []),
        ], 124);

        Assert.Equal("Lokal: 2 archive files, 124 emails, ok · Synology: 7 folders, 124 emails, ok · distinct: 124 emails", StorageTexts.VerifyLine(report));
    }

    [Fact]
    public void The_analysis_of_an_imap_target_has_no_free_space_row_and_talks_about_mails()
    {
        var target = StorageTarget.CreateImap("syn", "Synology", "h", "t", "u");
        var a = new StorageAnalysis
        {
            Target = target, State = NewTargetState.New, CanAdd = true, CanCopy = true,
            ArchivePacks = 12, ArchiveMessages = 4812, ArchiveBytes = 3L * 1024 * 1024 * 1024,
            MissingPacks = 12, MissingMessages = 4812, MissingBytes = 3L * 1024 * 1024 * 1024,
        };
        var vm = new StorageAnalysisViewModel(a);

        Assert.False(vm.ShowFreeSpace);
        Assert.Equal("4,812 emails · 3.0 GB", vm.ArchiveText);
        Assert.Equal("4,812 emails · 3.0 GB still missing", vm.MissingText);
        Assert.Equal(StorageAnalysisViewModel.CopyNowText, vm.PrimaryText);
        Assert.True(new StorageAnalysisViewModel(a with { Target = StorageTarget.CreateDefaultLocal(@"C:\x") }).ShowFreeSpace);
    }
}
