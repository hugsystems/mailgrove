using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

[Collection("cli")]
public sealed class CliSafetyTests : IDisposable
{
    private const string Secret = "S3cret-P4ssw0rd-xyz";   // throw-away value for a fake credential store; the tests check that it never reaches a file or the output (gitleaks:allow)
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private StorageTarget Local(string id, bool required = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = Path.Combine(_h.Dir, id), Required = required };

    private AppSettings Base(params StorageTarget[] storages) => new()
    {
        LocalDataDir = _h.Dir,
        Storages = storages.Length == 0 ? [Local("lokal")] : storages,
        Accounts = [new AccountSettings { Id = "mail", DisplayName = "Mail", Kind = SourceKind.Imap, ImapHost = "imap.example.test", CredentialTarget = "Mailgrove/mail" }],
    };

    [Fact]
    public async Task Imap_account_with_password_on_stdin_stores_the_password_only_in_the_credential_store()
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir, Storages = [Local("lokal")] });
        var r = await _h.RunAsync(["account", "add", "imap", "--host", "imap.example.test", "--user", "anna@example.test", "--id", "anna", "--password-stdin", "--json"], Secret + "\n");
        Assert.Equal(0, r.Exit);
        Assert.Equal(Secret, _h.Credentials.Entries["Mailgrove/anna"].Secret);
        Assert.Equal("anna@example.test", _h.Credentials.Entries["Mailgrove/anna"].User);
        Assert.True(_h.Json(r, "credentialStored").GetBoolean());
        Assert.DoesNotContain(Secret, File.ReadAllText(_h.SettingsPath));
        Assert.DoesNotContain(Secret, r.All);
        Assert.Equal("Mailgrove/anna", _h.Settings.Accounts.Single().CredentialTarget);
    }

    [Fact]
    public async Task A_password_is_never_accepted_as_an_argument_value()
    {
        _h.Seed(Base());
        foreach (var args in new[]
        {
            new[] { "credential", "set", "mail", "--password", Secret },
            new[] { "credential", "set", "mail", "--password=" + Secret },
            new[] { "account", "add", "imap", "--host", "h.example.test", "--pass", Secret },
        })
        {
            var r = await _h.RunAsync(args);
            Assert.Equal(2, r.Exit);
            Assert.DoesNotContain(Secret, r.All);   // not even in the error message
        }
        Assert.Empty(_h.Credentials.Entries);
    }

    [Fact]
    public async Task Password_from_an_environment_variable_works_and_stays_out_of_output_and_files()
    {
        _h.Seed(Base());
        Environment.SetEnvironmentVariable("MG_TEST_PW", Secret);
        try
        {
            var r = await _h.RunAsync("credential", "set", "mail", "--user", "u@example.test", "--password-env", "MG_TEST_PW", "--json");
            Assert.Equal(0, r.Exit);
            Assert.Equal(Secret, _h.Credentials.Entries["Mailgrove/mail"].Secret);
            Assert.DoesNotContain(Secret, r.All);
            Assert.DoesNotContain(Secret, string.Join('\n', Directory.EnumerateFiles(_h.Dir, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
        }
        finally { Environment.SetEnvironmentVariable("MG_TEST_PW", null); }
    }

    [Fact]
    public async Task Missing_or_empty_password_source_is_a_usage_or_input_error()
    {
        _h.Seed(Base());
        Assert.Equal(2, (await _h.RunAsync("credential", "set", "mail", "--user", "u")).Exit);
        var empty = await _h.RunAsync(["credential", "set", "mail", "--user", "u", "--password-stdin"], "");
        Assert.NotEqual(0, empty.Exit);
        Assert.Empty(_h.Credentials.Entries);
    }

    [Fact]
    public async Task Turning_deleting_on_without_a_terminal_and_without_yes_is_refused_with_exit_2()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("retention", "set", "--delete", "--json");
        Assert.Equal(2, r.Exit);
        Assert.Equal("confirmation-required", r.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.False(_h.Settings.Accounts[0].Retention.DeleteFromSourceAfterArchive);
    }

    [Fact]
    public async Task Turning_deleting_on_with_yes_saves_and_warns_about_the_copy_count()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("retention", "set", "--delete", "--yes", "--json");
        Assert.Equal(0, r.Exit);
        Assert.True(_h.Settings.Accounts[0].Retention.DeleteFromSourceAfterArchive);
        var warnings = r.Json().GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToList();
        Assert.Contains(warnings, w => w!.Contains("1 required copy"));
        Assert.Contains(warnings, w => w!.Contains("Only one required copy"));
    }

    [Fact]
    public async Task At_a_terminal_the_question_is_asked_and_yes_goes_on_anything_else_cancels()
    {
        _h.Seed(Base());
        var no = await _h.RunAsync(["retention", "set", "--delete"], "n\n", interactive: true);
        Assert.Equal(130, no.Exit);
        Assert.False(_h.Settings.Accounts[0].Retention.DeleteFromSourceAfterArchive);
        var yes = await _h.RunAsync(["retention", "set", "--delete"], "y\n", interactive: true);
        Assert.Equal(0, yes.Exit);
        Assert.True(_h.Settings.Accounts[0].Retention.DeleteFromSourceAfterArchive);
    }

    [Fact]
    public async Task Dry_run_changes_nothing_and_asks_nothing()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("retention", "set", "--delete", "--dry-run", "--json");
        Assert.Equal(0, r.Exit);
        Assert.True(r.Json().GetProperty("dryRun").GetBoolean());
        Assert.False(_h.Settings.Accounts[0].Retention.DeleteFromSourceAfterArchive);
    }

    [Fact]
    public async Task The_wait_before_deleting_is_at_least_one_day()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("retention", "set", "--delete", "--delete-older-than", "0", "--yes", "--json");
        Assert.Equal(0, r.Exit);
        Assert.Equal(1, _h.Settings.Accounts[0].Retention.DeleteOlderThanDays);
        Assert.Contains(r.Json().GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("at least 1 day"));
    }

    [Fact]
    public async Task Permanent_delete_needs_two_required_locations()
    {
        _h.Seed(Base(Local("a")));
        var one = await _h.RunAsync("retention", "set", "--delete", "--permanent", "--yes", "--json");
        Assert.Equal(1, one.Exit);
        Assert.Equal("blocked", one.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.False(_h.Settings.Accounts[0].Retention.PermanentDelete);

        _h.Seed(Base(Local("a"), Local("b")));
        var two = await _h.RunAsync("retention", "set", "--delete", "--permanent", "--yes", "--json");
        Assert.Equal(0, two.Exit);
        Assert.True(_h.Settings.Accounts[0].Retention.PermanentDelete);
    }

    [Fact]
    public async Task Optional_locations_do_not_count_as_copies_for_permanent_delete()
    {
        _h.Seed(Base(Local("a"), Local("b", required: false)));
        Assert.Equal(1, (await _h.RunAsync("retention", "set", "--delete", "--permanent", "--yes")).Exit);
    }

    [Fact]
    public async Task Deleting_is_refused_for_a_one_time_import_and_while_paused_after_a_restore()
    {
        var pst = Path.Combine(_h.Dir, "old.pst");
        File.WriteAllText(pst, "x");
        _h.Seed(Base());
        Assert.Equal(0, (await _h.RunAsync("account", "add", "pst", pst, "--once")).Exit);
        Assert.DoesNotContain(_h.Settings.Accounts, a => a.OneTimeImport);   // U1: a one-time import is an import entry, not an account
        var import = Assert.Single(_h.Settings.Imports);
        // An import is no account: there is nothing to switch deleting on for.
        var once = await _h.RunAsync("retention", "set", import.Id, "--delete", "--yes");
        Assert.Equal(1, once.Exit);
        Assert.DoesNotContain(_h.Settings.Accounts, a => a.Retention.DeleteFromSourceAfterArchive);

        DeletePause.Set(_h.Dir, DateTimeOffset.UtcNow, "archive-1");
        var paused = await _h.RunAsync("retention", "set", "mail", "--delete", "--yes", "--json");
        Assert.Equal(1, paused.Exit);
        Assert.Contains("paused", paused.Json().GetProperty("error").GetProperty("message").GetString());
        // Switching deleting off stays possible while paused.
        Assert.Equal(0, (await _h.RunAsync("retention", "set", "mail", "--no-delete")).Exit);
    }

    [Fact]
    public async Task Archive_age_can_be_changed_without_confirmation()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("retention", "set", "mail", "--archive-older-than", "30");
        Assert.Equal(0, r.Exit);
        Assert.Equal(30, _h.Settings.Accounts[0].Retention.ArchiveOlderThanDays);
    }

    [Fact]
    public async Task Config_import_needs_yes_and_never_takes_the_local_data_folder_from_the_file()
    {
        _h.Seed(Base());
        var file = Path.Combine(_h.Dir, "import.json");
        var imported = Base() with { LocalDataDir = @"C:\somewhere\else", Accounts = [new AccountSettings { Id = "neu", DisplayName = "Neu", Kind = SourceKind.Imap, ImapHost = "h.example.test", CredentialTarget = "Mailgrove/neu" }] };
        File.WriteAllText(file, JsonSerializer.Serialize(imported, SettingsService.JsonOptions));

        Assert.Equal(2, (await _h.RunAsync("config", "import", file)).Exit);
        Assert.Equal("mail", _h.Settings.Accounts.Single().Id);
        Assert.Equal(0, (await _h.RunAsync("config", "import", file, "--dry-run")).Exit);
        Assert.Equal("mail", _h.Settings.Accounts.Single().Id);

        var r = await _h.RunAsync("config", "import", file, "--yes", "--json");
        Assert.Equal(0, r.Exit);
        Assert.Equal("neu", _h.Settings.Accounts.Single().Id);
        Assert.Equal(_h.Dir, _h.Settings.LocalDataDir);
        Assert.Contains("Mailgrove/neu", r.Json().GetProperty("missingCredentials").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Config_import_refuses_an_invalid_file_before_saving()
    {
        _h.Seed(Base());
        var file = Path.Combine(_h.Dir, "bad.json");
        File.WriteAllText(file, JsonSerializer.Serialize(Base() with { Storages = [] , Accounts = [new AccountSettings { Id = "x", DisplayName = "X", Kind = SourceKind.Imap, ImapHost = "", CredentialTarget = null }] }, SettingsService.JsonOptions));
        var r = await _h.RunAsync("config", "import", file, "--yes", "--json");
        Assert.Equal(1, r.Exit);
        Assert.Equal("mail", _h.Settings.Accounts.Single().Id);
        File.WriteAllText(file, "{ not json");
        Assert.Equal(1, (await _h.RunAsync("config", "import", file, "--yes")).Exit);
    }

    [Fact]
    public async Task Removing_accounts_and_storage_locations_needs_yes_and_keeps_the_last_required_pack_location()
    {
        _h.Seed(Base(Local("a"), Local("b")));
        Assert.Equal(2, (await _h.RunAsync("storage", "remove", "b")).Exit);
        Assert.Equal(2, _h.Settings.Storages.Count);
        Assert.Equal(0, (await _h.RunAsync("storage", "remove", "b", "--yes")).Exit);
        var last = await _h.RunAsync("storage", "remove", "a", "--yes", "--json");
        Assert.Equal(0, last.Exit);   // no storage left is a valid (empty) setup, nothing deletes then
        Assert.Equal(2, (await _h.RunAsync("account", "remove", "mail")).Exit);
        Assert.Equal(0, (await _h.RunAsync("account", "remove", "mail", "--yes")).Exit);
        Assert.Empty(_h.Settings.Accounts);
    }

    [Fact]
    public async Task A_storage_location_that_deleting_depends_on_cannot_be_removed_or_switched_off()
    {
        _h.Seed(Base(Local("a")) with { Accounts = [new AccountSettings { Id = "mail", DisplayName = "Mail", Kind = SourceKind.Imap, ImapHost = "h.example.test", CredentialTarget = "t",
            Retention = new RetentionSettings { DeleteFromSourceAfterArchive = true } }] });
        Assert.Equal(1, (await _h.RunAsync("storage", "remove", "a", "--yes")).Exit);
        Assert.Equal(1, (await _h.RunAsync("storage", "set", "a", "--disable")).Exit);
        Assert.Single(_h.Settings.Storages);
        Assert.True(_h.Settings.Storages[0].Enabled);
    }

    [Fact]
    public async Task Permanent_delete_keeps_its_two_required_locations_against_set_disable_and_remove()
    {
        var permanent = Base(Local("a"), Local("b")) with { Accounts = [new AccountSettings { Id = "mail", DisplayName = "Mail", Kind = SourceKind.Imap, ImapHost = "h.example.test", CredentialTarget = "t",
            Retention = new RetentionSettings { DeleteFromSourceAfterArchive = true, PermanentDelete = true, DeleteOlderThanDays = 7 } }] };
        _h.Seed(permanent);
        foreach (var args in new[] { new[] { "storage", "set", "b", "--optional" }, new[] { "storage", "set", "b", "--disable" }, new[] { "storage", "remove", "b", "--yes" } })
        {
            var r = await _h.RunAsync(args.Append("--json").ToArray());
            Assert.Equal(1, r.Exit);
            Assert.Equal("blocked", r.Json().GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(2, _h.Settings.Storages.Count(s => s.Required && s.Enabled));
        }

        // Plain (recoverable) deleting only needs one location: the same change is fine there.
        _h.Seed(permanent with { Accounts = [permanent.Accounts[0] with { Retention = permanent.Accounts[0].Retention with { PermanentDelete = false } }] });
        Assert.Equal(0, (await _h.RunAsync("storage", "set", "b", "--optional")).Exit);
        Assert.False(_h.Settings.Storages.Single(s => s.Id == "b").Required);
    }

    [Fact]
    public async Task Credential_remove_needs_yes()
    {
        _h.Seed(Base());
        _h.Credentials.Write("Mailgrove/mail", "u", Secret);
        Assert.Equal(2, (await _h.RunAsync("credential", "remove", "mail")).Exit);
        Assert.NotEmpty(_h.Credentials.Entries);
        Assert.Equal(0, (await _h.RunAsync("credential", "remove", "mail", "--yes")).Exit);
        Assert.Empty(_h.Credentials.Entries);
    }

    [Fact]
    public async Task Schedule_hotkey_language_autostart_and_plain_config_values_change_through_the_shared_rules()
    {
        _h.Seed(Base());
        Assert.Equal(0, (await _h.RunAsync("schedule", "set", "daily", "--at", "03:30")).Exit);
        Assert.Equal(ScheduleMode.Daily, _h.Settings.Schedule.Mode);
        Assert.Equal(new TimeOnly(3, 30), _h.Settings.Schedule.DailyAt);
        Assert.Equal(ScheduleMode.Daily, _h.Platform.AppliedSchedules.Last().Mode);
        Assert.Equal(1, (await _h.RunAsync("schedule", "set", "daily", "--at", "25:99")).Exit);
        Assert.Equal(1, (await _h.RunAsync("schedule", "set", "weekly")).Exit);
        Assert.Equal(0, (await _h.RunAsync("schedule", "set", "manual", "--dry-run")).Exit);
        Assert.Equal(ScheduleMode.Daily, _h.Settings.Schedule.Mode);

        Assert.Equal(0, (await _h.RunAsync("hotkey", "set", "ctrl+alt+k")).Exit);
        Assert.Equal("Ctrl+Alt+K", _h.Settings.Integration.QuickSearchHotkey);
        Assert.Equal(1, (await _h.RunAsync("hotkey", "set", "K")).Exit);

        Assert.Equal(0, (await _h.RunAsync("language", "set", "de")).Exit);
        Assert.Equal("de", _h.Settings.Ui.Language);
        Assert.Equal(1, (await _h.RunAsync("language", "set", "fr")).Exit);

        Assert.Equal(0, (await _h.RunAsync("autostart", "off")).Exit);
        Assert.False(_h.Settings.Integration.AutostartInTray);

        Assert.Equal(0, (await _h.RunAsync("config", "set", "schedule.runAtLogon", "false")).Exit);
        Assert.False(_h.Settings.Schedule.RunAtLogon);
        // Accounts, storage locations and the data folder have their own commands.
        Assert.Equal(1, (await _h.RunAsync("config", "set", "accounts", "[]")).Exit);
        Assert.Equal(1, (await _h.RunAsync("config", "set", "localDataDir", "X")).Exit);
        Assert.Equal(1, (await _h.RunAsync("config", "set", "nothing.here", "1")).Exit);
        Assert.Equal("false", (await _h.RunAsync("config", "get", "schedule.runAtLogon")).Out.Trim());
    }

    [Fact]
    public async Task Merging_accounts_and_unknown_ids_are_handled()
    {
        _h.Seed(Base() with { Accounts =
        [
            new AccountSettings { Id = "a", DisplayName = "A", Kind = SourceKind.Imap, ImapHost = "h.example.test", CredentialTarget = "t" },
            new AccountSettings { Id = "b", DisplayName = "B", Kind = SourceKind.PstFile, PstFilePath = "x.pst" },
        ] });
        Assert.Equal(1, (await _h.RunAsync("account", "show", "zzz")).Exit);
        Assert.Equal(0, (await _h.RunAsync("account", "group", "merge", "a", "b", "--name", "Privat")).Exit);
        var s = _h.Settings;
        Assert.NotNull(s.Accounts[0].AccountGroupId);
        Assert.Equal(s.Accounts[0].AccountGroupId, s.Accounts[1].AccountGroupId);
        Assert.Equal(0, (await _h.RunAsync("account", "group", "rename", s.Accounts[0].AccountGroupId!, "Familie")).Exit);
        Assert.Equal("Familie", _h.Settings.AccountGroups.Single().DisplayName);
        Assert.Equal(0, (await _h.RunAsync("account", "group", "unmerge", "b")).Exit);
        Assert.Equal(2, (await _h.RunAsync("account", "group", "merge", "a")).Exit);
    }

    [Fact]
    public async Task Setup_creates_storage_account_and_schedule_and_refuses_to_overwrite_without_yes()
    {
        var share = Path.Combine(_h.Dir, "share");
        var r = await _h.RunAsync(["setup", "--storage", share, "--imap-host", "imap.example.test", "--user", "u@example.test", "--password-stdin", "--schedule", "daily", "--at", "02:15", "--json"], Secret + "\n");
        Assert.Equal(0, r.Exit);
        var s = _h.Settings;
        Assert.Equal(share, s.Storages.Single().Path);
        Assert.Equal("imap.example.test", s.Accounts.Single().ImapHost);
        Assert.Equal(ScheduleMode.Daily, s.Schedule.Mode);
        Assert.Equal(Secret, _h.Credentials.Entries[s.Accounts.Single().CredentialTarget!].Secret);
        Assert.DoesNotContain(Secret, r.All);
        // The settings file now exists: a second setup replaces storage locations and needs --yes.
        Assert.Equal(2, (await _h.RunAsync("setup", "--storage", share + "2")).Exit);
        Assert.Equal(share, _h.Settings.Storages.Single().Path);
        Assert.Equal(2, (await _h.RunAsync("setup")).Exit);   // nothing to do and no --accept-defaults
    }

    [Fact]
    public async Task No_password_ends_up_in_any_file_or_output_after_a_whole_session_including_failures()
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir, Storages = [Local("lokal")] });
        var outputs = new List<string>();
        foreach (var (args, stdin) in new (string[], string?)[]
        {
            (["account", "add", "imap", "--host", "127.0.0.1", "--port", "1", "--no-ssl", "--user", "u", "--id", "x", "--password-stdin", "--json"], Secret),
            (["credential", "test", "x", "--json"], null),
            (["account", "test", "x", "--json"], null),
            (["credential", "set", "x", "--user", "u", "--password-stdin"], Secret),
            (["config", "show", "--json"], null),
            (["config", "export"], null),
            (["status", "--json"], null),
        })
        {
            var r = await _h.RunAsync(args, stdin == null ? null : stdin + "\n");
            outputs.Add(r.All);
        }
        Assert.DoesNotContain(Secret, string.Join('\n', outputs));
        foreach (var f in Directory.EnumerateFiles(_h.Dir, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Secret, File.ReadAllText(f));
    }

    [Fact]
    public async Task Global_options_may_stand_in_front_of_the_command()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync("--json", "account", "list");
        Assert.Equal(0, r.Exit);
        Assert.Equal(1, r.Json().GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Usage_errors_are_exit_2_in_text_and_in_json_and_help_works_on_every_level()
    {
        _h.Seed(Base());
        Assert.Equal(2, (await _h.RunAsync("frobnicate")).Exit);
        var json = await _h.RunAsync("frobnicate", "--json");
        Assert.Equal(2, json.Exit);
        Assert.Equal("usage", json.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(2, (await _h.RunAsync("account")).Exit);
        Assert.Equal(2, (await _h.RunAsync("run", "--bogus")).Exit);
        Assert.Equal(2, (await _h.RunAsync("account", "show")).Exit);

        Assert.Equal(0, (await _h.RunAsync("--help")).Exit);
        var group = await _h.RunAsync("account", "--help");
        Assert.Equal(0, group.Exit);
        Assert.Contains("account add imap", group.Out);
        var cmd = await _h.RunAsync("account", "add", "imap", "--help");
        Assert.Equal(0, cmd.Exit);
        Assert.Contains("--password-stdin", cmd.Out);
        Assert.DoesNotContain("--password ", cmd.Out.Replace("--password-stdin", "").Replace("--password-env", "") + " ");
    }

    [Fact]
    public async Task Every_command_has_a_help_text_and_every_option_a_description()
    {
        // The five flat commands of the first agent are kept for old scripts and are hidden from the help on purpose, and so is the import queue
        // worker (the app and "import-pst --queue" start it); nothing else may be hidden.
        Assert.Equal(["accounts", "import worker", "import-pst", "rebuild-index", "sync", "test-storage"],
            Mailgrove.Agent.Cli.CliRegistry.All.Where(c => c.Hidden).Select(c => c.Path).OrderBy(p => p, StringComparer.Ordinal));
        foreach (var c in Mailgrove.Agent.Cli.CliRegistry.All.Where(c => !c.Hidden))
        {
            Assert.False(string.IsNullOrEmpty(Mailgrove.Agent.Cli.CliHelp.Summary(c)), "no help text for " + c.Path);
            foreach (var o in c.Options.Concat(Mailgrove.Agent.Cli.CliArgs.Global))
                Assert.False(Mailgrove.Localization.Loc.Get("Help.Opt." + o.Name).StartsWith('['), $"no description for --{o.Name} of {c.Path}");
        }
        await Task.CompletedTask;
    }
}

internal static class HarnessJson
{
    public static JsonElement Json(this CliHarness _, CliResult r, string property) => r.Json().GetProperty(property);
}
