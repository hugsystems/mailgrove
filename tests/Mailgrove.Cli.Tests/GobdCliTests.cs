using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Store;

namespace Mailgrove.Cli.Tests;

/// <summary><c>mailgrove gobd on|off|status|export|procedure-doc</c> through the real CLI host and the real store (scratch folders only).</summary>
[Collection("cli")]
public sealed class GobdCliTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private string Archive => _h.StorageDir;

    private AppSettings Base() => new()
    {
        LocalDataDir = _h.Dir,
        Storages = [new StorageTarget { Id = "lokal", DisplayName = "Local", Kind = StorageKind.LocalFolder, Path = Archive }],
        Accounts = [new AccountSettings { Id = "mail", DisplayName = "Mail", Kind = SourceKind.Imap, ImapHost = "imap.example.test", CredentialTarget = "Mailgrove/mail" }],
    };

    /// <summary>An archive with the given mails (flushed, so format.json, one pack and one journal file exist).</summary>
    private async Task SeedArchiveAsync(AppSettings settings, params DateTimeOffset[] dates)
    {
        Directory.CreateDirectory(Archive);
        await using var store = new PackArchiveStore(Archive, Path.Combine(_h.Dir, "seed-local"), 512L * 1024 * 1024, "HOSTA");
        store.JournalChain = new GobdJournalChain(() => settings.GobdMode);
        var i = 0;
        foreach (var d in dates)
        {
            i++;
            var env = new MessageEnvelope
            {
                AccountId = "mail", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Subject = "Mail " + i, From = "a@example.org", To = ["b@example.org"], Date = d, MessageIdHeader = $"<{i}@t>",
            };
            await store.PutAsync(env, new MemoryStream(Encoding.ASCII.GetBytes($"Subject: Mail {i}\r\n\r\nbody {i}\r\n")), default);
        }
        await store.FlushAsync(default);
    }

    [Fact]
    public async Task On_with_years_saves_the_period_and_dry_run_saves_nothing()
    {
        _h.Seed(Base());
        var dry = await _h.RunAsync(["gobd", "on", "--years", "8", "--dry-run", "--json"]);
        Assert.Equal(0, dry.Exit);
        Assert.False(_h.Settings.GobdMode.Enabled);
        Assert.DoesNotContain("\"gobd\"", File.ReadAllText(_h.SettingsPath));

        var r = await _h.RunAsync(["gobd", "on", "--years", "8", "--yes", "--json"]);
        Assert.Equal(0, r.Exit);
        Assert.True(_h.Settings.GobdMode.Enabled);
        Assert.Equal(8, _h.Settings.GobdMode.RetentionYears);
        Assert.Equal(8, r.Json().GetProperty("gobd").GetProperty("retentionYears").GetInt32());
    }

    [Fact]
    public async Task On_asks_for_the_period_at_a_terminal_and_defaults_to_ten_years()
    {
        _h.Seed(Base());
        var r = await _h.RunAsync(["gobd", "on"], stdin: "\ny\n", interactive: true);   // empty answer = default, then confirm
        Assert.Equal(0, r.Exit);
        Assert.Equal(10, _h.Settings.GobdMode.RetentionYears);
        Assert.Contains("6, 8 or 10", r.Err);

        // A fresh data folder: a save can never undo a GoBD lock (review RV4-M1), so reseeding the same one would keep 10 years.
        using var fresh = new CliHarness();
        fresh.Seed(Base());
        var six = await fresh.RunAsync(["gobd", "on"], stdin: "6\ny\n", interactive: true);
        Assert.Equal(0, six.Exit);
        Assert.Equal(6, fresh.Settings.GobdMode.RetentionYears);
    }

    [Fact]
    public async Task On_refuses_other_periods_and_needs_confirmation_without_a_terminal()
    {
        _h.Seed(Base());
        foreach (var bad in new[] { "5", "7", "12", "0", "abc" })
        {
            var r = await _h.RunAsync(["gobd", "on", "--years", bad, "--yes"]);
            Assert.Equal(2, r.Exit);
            Assert.Contains("6, 8 or 10", r.Err);
        }
        Assert.False(_h.Settings.GobdMode.Enabled);
        var unconfirmed = await _h.RunAsync(["gobd", "on", "--years", "10"]);
        Assert.Equal(2, unconfirmed.Exit);
        Assert.False(_h.Settings.GobdMode.Enabled);
    }

    [Fact]
    public async Task On_anchors_an_existing_archive_and_logs_the_switch()
    {
        var s = Base();
        _h.Seed(s);
        await SeedArchiveAsync(s, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var r = await _h.RunAsync(["gobd", "on", "--yes", "--json"]);
        Assert.Equal(0, r.Exit);
        Assert.Equal(Archive, r.Json().GetProperty("anchored")[0].GetString());
        Assert.Equal(2, ChainAnchors.Read(Archive).Single().Lines);
        Assert.Contains(AuditLog.Read(Archive), e => e.Event == AuditEvents.GobdOn);
    }

    [Fact]
    public async Task Config_set_refuses_the_gobd_block()
    {
        _h.Seed(Base());
        await _h.RunAsync(["gobd", "on", "--years", "10", "--yes"]);
        foreach (var key in new[] { "gobd.retentionYears", "gobd.enabled", "gobd.enabledAt" })
            Assert.Equal(1, (await _h.RunAsync(["config", "set", key, "6"])).Exit);
        Assert.Equal(10, _h.Settings.GobdMode.RetentionYears);
        Assert.True(_h.Settings.GobdMode.Enabled);
    }

    [Fact]
    public async Task Off_stores_the_reason_in_the_audit_log()
    {
        var s = Base();
        _h.Seed(s);
        await SeedArchiveAsync(s, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await _h.RunAsync(["gobd", "on", "--yes"]);
        var r = await _h.RunAsync(["gobd", "off", "--yes", "--reason", "closing the business"]);
        Assert.Equal(0, r.Exit);
        var off = AuditLog.Read(Archive).Single(e => e.Event == AuditEvents.GobdOff);
        Assert.Equal("closing the business", off.Details!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Off_needs_confirmation_stops_protection_and_keeps_the_locks()
    {
        _h.Seed(Base());
        await _h.RunAsync(["gobd", "on", "--years", "8", "--yes"]);

        var refused = await _h.RunAsync(["gobd", "off"]);
        Assert.Equal(2, refused.Exit);
        Assert.True(_h.Settings.GobdMode.Enabled);

        var r = await _h.RunAsync(["gobd", "off", "--yes", "--json"]);
        Assert.Equal(0, r.Exit);
        var g = _h.Settings.GobdMode;
        Assert.False(g.Enabled);
        Assert.True(g.LockActive);
        Assert.Equal(8, g.RetentionYears);
        Assert.NotNull(g.DisabledAt);

        // Off again is a no-op; a shorter period is refused afterwards, a longer one is fine.
        Assert.Contains("already off", (await _h.RunAsync(["gobd", "off"])).Out);
        var shorter = await _h.RunAsync(["gobd", "on", "--years", "6", "--yes"]);
        Assert.Equal(2, shorter.Exit);
        Assert.Contains("cannot be shortened", shorter.Err);
        Assert.Equal(0, (await _h.RunAsync(["gobd", "on", "--years", "10", "--yes"])).Exit);
        Assert.Equal(10, _h.Settings.GobdMode.RetentionYears);
    }

    [Fact]
    public async Task Status_shows_mode_earliest_unlock_chain_result_and_the_notice()
    {
        var s = Base();
        _h.Seed(s);
        var off = await _h.RunAsync(["gobd", "status"]);   // off, never used
        Assert.Contains("GoBD mode: off.", off.Out);
        Assert.DoesNotContain("Retention period", off.Out);   // a period only while on or while locks stay
        var on = s with { Gobd = new GobdSettings { Enabled = true, RetentionYears = 10, EnabledAt = DateTimeOffset.UtcNow } };
        _h.Seed(on);
        await SeedArchiveAsync(on, new DateTimeOffset(2020, 6, 15, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var r = await _h.RunAsync(["gobd", "status", "--json"]);
        Assert.Equal(0, r.Exit);
        var json = r.Json();
        Assert.True(json.GetProperty("gobd").GetProperty("enabled").GetBoolean());
        Assert.StartsWith("2031-01-01", json.GetProperty("earliestUnlock").GetString());   // end of 2020 + 10 years
        var loc = json.GetProperty("locations")[0];
        Assert.True(loc.GetProperty("ok").GetBoolean());
        Assert.True(loc.GetProperty("chainChecked").GetBoolean());

        var text = await _h.RunAsync(["gobd", "status"]);
        Assert.Contains("GoBD mode: on", text.Out);
        Assert.Contains("not certified", text.Out);
    }

    [Fact]
    public async Task Status_exits_1_and_names_the_position_when_the_journal_was_edited()
    {
        var s = Base() with { Gobd = new GobdSettings { Enabled = true, EnabledAt = DateTimeOffset.UtcNow } };
        _h.Seed(s);
        await SeedArchiveAsync(s, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var file = Directory.EnumerateFiles(Path.Combine(Archive, "journal"), "*.jsonl", SearchOption.AllDirectories).Single();
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllText(file, File.ReadAllText(file).Replace("Mail 1", "Mail 9"));

        var r = await _h.RunAsync(["gobd", "status"]);
        Assert.Equal(1, r.Exit);
        Assert.Contains("line 2", r.Out);
        Assert.Contains(Path.GetFileName(file), r.Out);
    }

    [Fact]
    public async Task Verify_runs_the_chain_check_and_reports_the_position_of_an_edit()
    {
        var s = Base() with { Gobd = new GobdSettings { Enabled = true, EnabledAt = DateTimeOffset.UtcNow } };
        _h.Seed(s);
        await SeedArchiveAsync(s, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));

        var ok = await _h.RunAsync(["verify", "--json"]);
        Assert.Equal(0, ok.Exit);

        var file = Directory.EnumerateFiles(Path.Combine(Archive, "journal"), "*.jsonl", SearchOption.AllDirectories).Single();
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllText(file, File.ReadAllText(file).Replace("Mail 1", "Mail 9"));

        var bad = await _h.RunAsync(["verify"]);
        Assert.Equal(1, bad.Exit);
        Assert.Contains("line 2", bad.Err);
        Assert.Contains(Path.GetFileName(file), bad.Err);
        Assert.Equal(1, (await _h.RunAsync(["verify", "--deep"])).Exit);
    }

    [Fact]
    public async Task Export_writes_the_handover_folder_and_json_summary()
    {
        var s = Base() with { Gobd = new GobdSettings { Enabled = true, EnabledAt = DateTimeOffset.UtcNow } };
        _h.Seed(s);
        await SeedArchiveAsync(s, new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var folder = Path.Combine(_h.Dir, "handover");

        var r = await _h.RunAsync(["gobd", "export", folder, "--from", "2026-01-01", "--to", "2026-12-31", "--json"]);
        Assert.Equal(0, r.Exit);
        Assert.Equal(1, r.Json().GetProperty("mails").GetInt32());
        Assert.Single(File.ReadAllLines(Path.Combine(folder, "index.csv")).Skip(1));
        Assert.True(File.Exists(Path.Combine(folder, "verification-report.txt")));
        Assert.Contains(AuditLog.Read(Archive), e => e.Event == AuditEvents.Export);

        var again = await _h.RunAsync(["gobd", "export", folder]);
        Assert.Equal(2, again.Exit);   // not empty any more
        Assert.Equal(2, (await _h.RunAsync(["gobd", "export", Path.Combine(_h.Dir, "h2"), "--from", "31.12.2026"])).Exit);
    }

    [Fact]
    public async Task ProcedureDoc_writes_the_template_in_the_language_of_the_run()
    {
        var s = Base() with { Gobd = new GobdSettings { Enabled = true, RetentionYears = 6, EnabledAt = DateTimeOffset.UtcNow } };
        _h.Seed(s);
        var en = Path.Combine(_h.Dir, "doc-en.md");
        var r = await _h.RunAsync(["gobd", "procedure-doc", en, "--json"]);
        Assert.Equal(0, r.Exit);
        var text = File.ReadAllText(en);
        Assert.Contains("Procedure documentation", text);
        Assert.Contains("| mail | Mail | Imap |", text);
        Assert.Contains(Archive, text);
        Assert.Contains("6 years", text);
        Assert.True(r.Json().GetProperty("placeholders").GetInt32() > 5);

        var de = Path.Combine(_h.Dir, "doc-de.md");
        var all = new[] { "gobd", "procedure-doc", de, "--settings", _h.SettingsPath, "--lang", "de" };
        var o = new StringWriter();
        Assert.Equal(0, await Mailgrove.Agent.Cli.CliHost.RunAsync(all, new StringReader(""), o, new StringWriter(), false));
        Assert.Contains("Verfahrensdokumentation", File.ReadAllText(de));

        var again = await _h.RunAsync(["gobd", "procedure-doc", en]);
        Assert.Equal(2, again.Exit);   // existing file: needs --yes
        Assert.Equal(0, (await _h.RunAsync(["gobd", "procedure-doc", en, "--yes"])).Exit);
    }
}
