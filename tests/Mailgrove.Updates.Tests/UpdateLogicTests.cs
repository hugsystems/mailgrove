using Mailgrove.Updates;

namespace Mailgrove.Updates.Tests;

public sealed class UpdateLogicTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-upd-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static UpdateOffer Offer(string version, bool critical = false) =>
        new("1.0.0", version, [new ReleaseNote(version, "- A change")], critical, new object());

    [Fact]
    public void Defaults_check_automatically_but_do_not_install_automatically()
    {
        var p = new UpdatePreferences();
        Assert.True(p.AutoCheck);
        Assert.False(p.AutoInstall);
    }

    [Fact]
    public void A_skipped_version_stays_quiet_until_a_newer_one_comes()
    {
        var p = UpdatePolicy.Skip(new UpdatePreferences(), Offer("1.1.0"));
        Assert.False(UpdatePolicy.ShouldShow(Offer("1.1.0"), p, Now, manual: false));
        Assert.True(UpdatePolicy.ShouldShow(Offer("1.1.1"), p, Now, manual: false));
        Assert.True(UpdatePolicy.ShouldShow(Offer("1.1.0"), p, Now, manual: true));   // "Check for updates" always shows it
    }

    [Fact]
    public void A_critical_release_cannot_be_skipped()
    {
        var critical = Offer("1.1.0", critical: true);
        var p = UpdatePolicy.Skip(new UpdatePreferences(), critical);
        Assert.Null(p.SkippedVersion);
        Assert.True(UpdatePolicy.ShouldShow(critical, new UpdatePreferences { SkippedVersion = "1.1.0" }, Now, manual: false));
    }

    [Fact]
    public void Remind_me_later_waits_24_hours()
    {
        var p = UpdatePolicy.Remind(new UpdatePreferences(), Now);
        Assert.False(UpdatePolicy.ShouldShow(Offer("1.1.0"), p, Now.AddHours(23), manual: false));
        Assert.True(UpdatePolicy.ShouldShow(Offer("1.1.0"), p, Now.AddHours(24), manual: false));
    }

    [Fact]
    public void Versions_compare_numerically()
    {
        Assert.True(UpdatePolicy.CompareVersions("1.10.0", "1.9.9") > 0);
        Assert.True(UpdatePolicy.CompareVersions("1.0.1", "1.0.1-beta") == 0);
        Assert.True(UpdatePolicy.CompareVersions("1.0.0", "1.0.1") < 0);
    }

    [Fact]
    public void Preferences_survive_a_restart_and_a_damaged_file_means_defaults()
    {
        var path = Path.Combine(_dir, "updates.json");
        var store = new UpdatePreferencesStore(path);
        store.Save(new UpdatePreferences { AutoInstall = true, SkippedVersion = "1.2.0", RemindAfter = Now });
        var loaded = new UpdatePreferencesStore(path).Load();
        Assert.True(loaded.AutoInstall);
        Assert.Equal("1.2.0", loaded.SkippedVersion);
        Assert.Equal(Now, loaded.RemindAfter);

        File.WriteAllText(path, "{ not json");
        Assert.Equal(new UpdatePreferences(), new UpdatePreferencesStore(path).Load());
    }

    [Fact]
    public void Path_editing_is_case_and_slash_insensitive()
    {
        Assert.Equal(@"C:\a;C:\b", UserEnvironment.AddFolder(@"C:\a", @"C:\b\"));
        Assert.Equal(@"C:\a;C:\B", UserEnvironment.AddFolder(@"C:\a;C:\B", @"c:\b"));   // already there: unchanged
        Assert.Equal(@"C:\a", UserEnvironment.RemoveFolder(@"C:\a;C:\b\", @"C:\B"));
        Assert.Equal("", UserEnvironment.RemoveFolder("", @"C:\b"));
    }

    [Fact]
    public void Release_notes_become_formatted_blocks()
    {
        const string md = "<!-- mailgrove:critical -->\n## What's Changed\n* Fix **the** crash by @someone in https://github.com/hugsystems/mailgrove/pull/3\n* Add `--demo` and [docs](https://example.com/d)\n\nFull text *here*.\n**Full Changelog**: https://github.com/hugsystems/mailgrove/compare/v1.0.0...v1.0.1";
        var blocks = ReleaseNotes.Parse(md);

        Assert.True(ReleaseNotes.IsCritical(md));
        Assert.Equal(NoteBlockKind.Heading, blocks[0].Kind);
        Assert.Equal(2, blocks[0].Level);
        Assert.Equal("What's Changed", blocks[0].Spans.Single().Text);
        Assert.Equal(NoteBlockKind.Bullet, blocks[1].Kind);
        Assert.Contains(blocks[1].Spans, s => s.Bold && s.Text == "the");
        Assert.Contains(blocks[1].Spans, s => s.Url == "https://github.com/hugsystems/mailgrove/pull/3");
        Assert.Contains(blocks[2].Spans, s => s.Code && s.Text == "--demo");
        Assert.Contains(blocks[2].Spans, s => s.Text == "docs" && s.Url == "https://example.com/d");
        Assert.Contains(blocks[3].Spans, s => s.Italic && s.Text == "here");
        Assert.Contains(blocks[3].Spans, s => s.Bold && s.Text == "Full Changelog");
        Assert.DoesNotContain("mailgrove:critical", ReleaseNotes.ToPlainText(md));
    }

    [Fact]
    public void Only_web_links_become_clickable()
    {
        var spans = ReleaseNotes.Parse("[x](javascript:alert(1)) and [y](file:///c:/a)").Single().Spans;
        Assert.All(spans, s => Assert.Null(s.Url));
    }

    [Fact]
    public void Empty_notes_give_no_blocks()
    {
        Assert.Empty(ReleaseNotes.Parse(null));
        Assert.Empty(ReleaseNotes.Parse("  \n "));
    }
}
