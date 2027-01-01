using System.Security.Cryptography;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// The archive in the storage location is another one than before: replaced by an empty folder, or restored from an older state. What the local
/// index, the source map and the cursor say about it is out of date. Everything the source still has must end up in the archive that is there now,
/// once, and an outage must never be taken for a replaced archive. The store of the agent and the real runner; Outlook exports are never byte-identical.
/// </summary>
public sealed class ReplacedArchiveTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly IDisposable _language = Loc.Scope("en");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutlook _outlook = new() { UniqueExports = true };
    private readonly InMemorySearchIndex _index = new();
    private readonly List<string> _exported = [];
    private bool _import;

    private string First => Path.Combine(_dir, "archive");
    private string Second => Path.Combine(_dir, "second");
    private string Local => Path.Combine(_dir, "local");

    public ReplacedArchiveTests() => Directory.CreateDirectory(First);

    public void Dispose()
    {
        _outlook.Dispose();
        _language.Dispose();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Add(string id, int day, bool messageId) => _outlook.Add("F", id, T0.AddDays(day)).HasMessageId = messageId;

    private static AccountSettings Account(bool delete = false) => new()
    {
        Id = "acc", DisplayName = "acc", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst",
        Retention = new RetentionSettings { DeleteFromSourceAfterArchive = delete, DeleteOlderThanDays = 30 },
    };

    private IArchiveStore NewStore(params string[] folders) => RealBackend.CreateStore(new AppSettings
    {
        LocalDataDir = Local, Storages = folders.Select((f, i) => new StorageTarget { Id = "s" + i, DisplayName = "s" + i, Kind = StorageKind.LocalFolder, Path = f }).ToList(),
    });

    /// <summary>One run with a store of its own, like one start of the agent.</summary>
    private async Task<AccountRunResult> RunAsync(IArchiveStore store, bool delete = false)
    {
        _exported.Clear();
        await using (store)
        {
            var runner = new ArchiveRunner(store, _index, new PlainTextMessageParser(), new DelegateMailSourceFactory(a =>
                new OutlookComMailSource(a, () => new HookedSession(new OutlookComSession(_outlook.Namespace)) { BeforeExport = _exported.Add },
                    Path.Combine(_dir, "export"), () => false)), Local);
            var options = _import ? new AccountRunOptions { CursorKey = "acc.pst-1-outlook", IgnoreRetention = true, AllowDelete = false, ContinuesAfterCancel = true } : new AccountRunOptions();
            return await runner.RunAccountAsync(Account(delete), options, null, CancellationToken.None);
        }
    }

    private async Task RunTwiceAsync(params string[] folders)
    {
        await RunAsync(NewStore(folders));
        await RunAsync(NewStore(folders));
    }

    /// <summary>How often each mail is in the journal of this location (Added events, by the id in the source).</summary>
    private async Task<Dictionary<string, int>> InArchiveAsync(string folder)
    {
        await using var s = new PackArchiveStore(folder, Path.Combine(_dir, "look-" + Guid.NewGuid().ToString("N")), 1 << 30, "PC");
        var list = new List<string>();
        await foreach (var e in s.ReadJournalAsync(default)) if (e is { Type: JournalEventType.Added, Envelope: { } env }) list.Add(env.SourceItemId);
        Assert.True((await s.VerifyAsync(true, default)).Ok);
        return list.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
    }

    private async Task AssertEachOnceAsync(string folder, params string[] ids) =>
        Assert.Equal(ids.Order().Select(i => i + " x1"), (await InArchiveAsync(folder)).OrderBy(x => x.Key).Select(x => $"{x.Key} x{x.Value}"));

    private void Seed()
    {
        Add("M1", 1, true); Add("N1", 2, false); Add("M2", 3, true); Add("N2", 4, false);
    }

    private static readonly string[] All = ["M1", "N1", "M2", "N2"];

    private static void Empty(string folder) { Directory.Delete(folder, true); Directory.CreateDirectory(folder); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_an_emptied_location_everything_the_source_still_has_is_in_the_new_archive_once(bool import)
    {
        _import = import;
        Seed();
        await RunAsync(NewStore(First));
        await AssertEachOnceAsync(First, All);
        Empty(First);

        await RunTwiceAsync(First);
        await AssertEachOnceAsync(First, All);
        await RunAsync(NewStore(First));                                       // and it stays that way
        Assert.Empty(_exported);
        await AssertEachOnceAsync(First, All);
    }

    /// <summary>The user hears about it, nothing is deleted in the run that notices it, and the entries of the search are not thrown away.</summary>
    [Fact]
    public async Task The_run_that_notices_it_says_so_and_deletes_nothing()
    {
        Seed();
        await RunAsync(NewStore(First));
        var indexed = _index.Count;
        Empty(First);

        var noticed = await RunAsync(NewStore(First), delete: true);
        Assert.Equal(0, noticed.Deleted);
        Assert.Contains(noticed.Errors, e => !RunNotice.IsNotice(e) && e.Contains("not confirmed in the storage locations"));
        Assert.True(_index.Count >= indexed);
        Assert.NotNull(ArchiveChangeNotice.Read(Local));

        var next = await RunAsync(NewStore(First), delete: true);
        Assert.DoesNotContain(next.Errors, e => e.Contains("not confirmed"));
        Assert.True(next.DeletePassRan);                                       // only the run that notices it holds back (deleting itself: Fx1Tests, E2E section 10)
    }

    [Fact]
    public async Task An_unreachable_location_is_no_replaced_archive()
    {
        Seed();
        await RunAsync(NewStore(First));
        Directory.Move(First, First + "-away");

        await RunAsync(NewStore(First));
        Assert.Empty(_exported);                                               // nothing is archived again
        Assert.Null(ArchiveChangeNotice.Read(Local));

        // Not even when this PC has forgotten what the archive holds: without the location nobody can say what is missing.
        // (The store alone: for a folder on this PC that it has never seen, the agent would make a new one.)
        Directory.Delete(Path.Combine(Local, "state"), true);
        await RunAsync(new PackArchiveStore(First, Local, 1 << 30, "PC"));
        Assert.Empty(_exported);

        Directory.Move(First + "-away", First);
        Add("N3", 5, false);
        await RunAsync(NewStore(First));
        await AssertEachOnceAsync(First, [.. All, "N3"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task One_of_two_locations_is_replaced_and_filled_from_the_other_without_doubles(int replaced)
    {
        Directory.CreateDirectory(Second);
        Seed();
        await RunAsync(NewStore(First, Second));
        Empty(replaced == 0 ? First : Second);
        Add("N3", 5, false);

        await RunTwiceAsync(First, Second);

        await AssertEachOnceAsync(First, [.. All, "N3"]);
        await AssertEachOnceAsync(Second, [.. All, "N3"]);
        Assert.Null(ArchiveChangeNotice.Read(Local));
    }

    /// <summary>A backup of the location from before the last run is played back: same archive id, but the newer packs and journal files are gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_state_of_the_same_archive_gets_what_it_lacks_and_nothing_twice(bool import)
    {
        _import = import;
        Add("M1", 1, true); Add("N1", 2, false);
        await RunAsync(NewStore(First));
        Copy(First, First + "-backup");
        Add("M2", 3, true); Add("N2", 4, false);
        await RunAsync(NewStore(First));
        await AssertEachOnceAsync(First, All);

        Directory.Delete(First, true);
        Copy(First + "-backup", First);
        await RunTwiceAsync(First);

        await AssertEachOnceAsync(First, All);
        await RunAsync(NewStore(First));
        Assert.Empty(_exported);
    }

    /// <summary>The old archive comes back after a new one was started: again only what it lacks is added.</summary>
    [Fact]
    public async Task The_old_archive_comes_back()
    {
        Seed();
        await RunAsync(NewStore(First));
        Directory.Move(First, First + "-old");
        Directory.CreateDirectory(First);
        await RunTwiceAsync(First);
        Add("M3", 5, true);
        await RunAsync(NewStore(First));

        Directory.Move(First, First + "-new");
        Directory.Move(First + "-old", First);
        await RunTwiceAsync(First);

        var held = await InArchiveAsync(First);
        Assert.Equal(["M1", "M2", "M3", "N1", "N2"], held.Keys.Order());
        Assert.Equal((1, 1, 1), (held["M1"], held["M2"], held["M3"]));         // recognised by the Message-ID
    }

    private static string[] Journals(string folder) => Directory.GetFiles(Path.Combine(folder, "journal"), "*.jsonl", SearchOption.AllDirectories).Order().ToArray();

    /// <summary>Two runs, so that there are two journal files.</summary>
    private async Task SeedTwoJournalsAsync()
    {
        Add("M1", 1, true); Add("N1", 2, false);
        await RunAsync(NewStore(First));
        await Task.Delay(1100);                                                // the journal files are named after the second
        Add("M2", 3, true); Add("N2", 4, false);
        await RunAsync(NewStore(First));
        Assert.Equal(2, Journals(First).Length);
    }

    private static FileStream Locked(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.None);

    private void AssertNothingForgotten(AccountRunResult r)
    {
        Assert.Empty(_exported);
        Assert.Null(ArchiveChangeNotice.Read(Local));
        Assert.DoesNotContain(r.Errors, e => e.Contains("not confirmed"));
    }

    /// <summary>The archive was moved to another path, so this PC reads all journal files anew, and one of them cannot be read in the first run.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_journal_file_that_cannot_be_read_is_no_replaced_archive(int journal)
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);

        AccountRunResult locked;
        using (Locked(Journals(Second)[journal])) locked = await RunAsync(NewStore(Second));
        AssertNothingForgotten(locked);

        Add("N3", 5, false); Add("M3", 6, true);
        await RunAsync(NewStore(Second));
        Assert.Equal(["M3", "N3"], _exported.Order());
        await AssertEachOnceAsync(Second, [.. All, "M3", "N3"]);
    }

    /// <summary>With deleting on, the delete pass cannot confirm the mails either. That must not make it forget them, or a later one archives them again.</summary>
    [Fact]
    public async Task The_delete_pass_forgets_nothing_while_a_journal_file_cannot_be_read()
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);

        AccountRunResult locked;
        using (Locked(Journals(Second)[1])) locked = await RunAsync(NewStore(Second), delete: true);
        using (var map = new SourceMap(Local, "acc")) Assert.Equal(4, map.ReadHashes().Sum(p => p.Count));
        Assert.Equal(2, _exported.Count);                                      // the two that the readable file vouches for are read before deleting, the others are not
        Assert.True(locked.Deleted <= 2, "deleted " + locked.Deleted);         // only what the readable file vouches for

        await RunAsync(NewStore(Second), delete: true);
        Assert.Equal(All.Order(), _exported.Order());                          // every one read once before deleting, and not stored again
        await AssertEachOnceAsync(Second, All);
    }

    /// <summary>A part of an import asks the archive about every mail that its source map knows.</summary>
    [Fact]
    public async Task An_import_takes_nothing_for_missing_while_a_journal_file_cannot_be_read()
    {
        _import = true;
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);
        foreach (var cursor in Directory.GetFiles(Path.Combine(Local, "cursors"))) File.Delete(cursor);

        using (Locked(Journals(Second)[1])) await RunAsync(NewStore(Second));
        Assert.Empty(_exported);

        await RunAsync(NewStore(Second));
        Assert.Empty(_exported);
        await AssertEachOnceAsync(Second, All);
    }

    /// <summary>The same, but the file is free again right after the store has looked at it.</summary>
    [Fact]
    public async Task A_journal_file_that_is_locked_for_a_moment_is_no_replaced_archive()
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);
        var store = NewStore(Second);
        using (Locked(Journals(Second)[1])) await store.IsDurableAsync(new string('0', 64), default);

        AssertNothingForgotten(await RunAsync(store));
        await AssertEachOnceAsync(Second, All);
    }

    /// <summary>Cut off anywhere, also where the rest is still valid: what the missing part said is unknown.</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("in a line")]
    [InlineData("before a line end")]
    [InlineData("zeros")]
    public async Task A_journal_file_that_was_cut_off_is_no_replaced_archive(string cut)
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);
        var file = Journals(Second)[1];
        var bytes = File.ReadAllBytes(file);
        var firstLine = Array.IndexOf(bytes, (byte)'\n');
        Assert.InRange(firstLine, 1, bytes.Length - 2);                        // two lines at least
        File.WriteAllBytes(file, cut switch
        {
            "empty" => [],
            "in a line" => bytes[..(firstLine + 40)],
            "before a line end" => bytes[..firstLine],
            _ => new byte[bytes.Length],
        });

        AssertNothingForgotten(await RunAsync(NewStore(Second)));

        File.WriteAllBytes(file, bytes);
        AssertNothingForgotten(await RunAsync(NewStore(Second)));
        await AssertEachOnceAsync(Second, All);
    }

    /// <summary>The local copy of what the journals say is damaged: before anything counts as missing, the journals themselves are asked.</summary>
    [Fact]
    public async Task A_damaged_local_cache_is_no_replaced_archive()
    {
        await SeedTwoJournalsAsync();
        foreach (var f in Directory.GetFiles(Path.Combine(Local, "state"), "lookup.txt", SearchOption.AllDirectories)) File.Delete(f);

        AssertNothingForgotten(await RunAsync(NewStore(First)));
        await AssertEachOnceAsync(First, All);
    }

    /// <summary>One of two locations cannot say what it holds, the other one is new and empty: that proves nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_two_locations_one_unreadable_journal_file_is_enough_to_know_nothing(bool unreadableFirst)
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, Second);
        var third = Path.Combine(_dir, "third");
        Directory.CreateDirectory(third);
        string[] folders = unreadableFirst ? [Second, third] : [third, Second];

        AccountRunResult locked;
        using (Locked(Journals(Second)[1])) locked = await RunAsync(NewStore(folders));
        AssertNothingForgotten(locked);

        await RunTwiceAsync(folders);
        await AssertEachOnceAsync(Second, All);
        await AssertEachOnceAsync(third, All);
    }

    /// <summary>Another archive id, but its journals cannot be read: what it lacks is found out by a later run, mail by mail.</summary>
    [Fact]
    public async Task Another_archive_whose_journal_cannot_be_read_waits_for_the_next_run()
    {
        await SeedTwoJournalsAsync();
        Directory.Move(First, First + "-old");
        Directory.CreateDirectory(First);
        await RunTwiceAsync(First);
        Directory.Move(First, First + "-new");
        Directory.Move(First + "-old", First);

        AccountRunResult locked;
        using (Locked(Journals(First)[1])) locked = await RunAsync(NewStore(First), delete: true);
        Assert.Empty(_exported);
        Assert.Equal(0, locked.Deleted);
        using (var map = new SourceMap(Local, "acc")) Assert.Equal(4, map.ReadHashes().Sum(p => p.Count));

        await RunTwiceAsync(First);
        var held = await InArchiveAsync(First);
        Assert.Equal(All.Order(), held.Keys.Order());
        Assert.Equal((1, 1), (held["M1"], held["M2"]));
    }

    /// <summary>
    /// The main location was replaced by an empty folder while the optional copy is offline and lacks the last mails. Until the copy is back nobody
    /// can say what is missing, over many runs. New mail must still be archived once, not once per run, and the user hears why old mail is missing.
    /// </summary>
    [Fact]
    public async Task While_an_offline_copy_leaves_it_open_new_mail_is_archived_only_once()
    {
        IArchiveStore Two() => new ReplicatedArchiveStore(
            [new StoreTarget("a", "a", First, true), new StoreTarget("b", "b", Second, false)], Local, 1 << 30, "PC");
        Directory.CreateDirectory(Second);
        Add("M1", 1, true); Add("N1", 2, false);
        await RunAsync(Two());
        Directory.Move(Second, Second + "-offline");
        Add("M2", 3, true); Add("N2", 4, false);
        await RunAsync(Two());
        Empty(First);
        Add("N3", 5, false); Add("M3", 6, true);

        var exported = new List<string>();
        AccountRunResult last = null!;
        for (var run = 0; run < 4; run++)
        {
            last = await RunAsync(Two(), delete: true);
            Assert.Equal(0, last.Deleted);
            exported.AddRange(_exported);
        }
        Assert.Equal(["M3", "N3"], exported.Order());
        Assert.Contains(last.Errors, e => RunNotice.IsNotice(e) && e.Contains("cannot tell"));

        Directory.Move(Second + "-offline", Second);
        for (var run = 0; run < 3; run++) await RunAsync(Two());
        await AssertEachOnceAsync(First, [.. All, "M3", "N3"]);
        await AssertEachOnceAsync(Second, "M1", "N1");                         // it belongs to the old archive and is not mixed with the new one (FORMAT.md)
    }

    /// <summary>The folder is there, but format.json cannot be seen for a moment (network, backup program): the archive is still the same.</summary>
    [Fact]
    public async Task A_format_file_that_is_invisible_for_a_moment_is_no_replaced_archive()
    {
        await SeedTwoJournalsAsync();
        var format = Path.Combine(First, "format.json");
        var store = NewStore(First);
        File.Move(format, format + ".x");
        await store.IsDurableAsync(new string('0', 64), default);
        File.Move(format + ".x", format);

        AssertNothingForgotten(await RunAsync(store));
        await AssertEachOnceAsync(First, All);
    }

    /// <summary>A pack that is really gone: a run that wants to delete finds out, deletes nothing, and the next one archives its mails again.</summary>
    [Fact]
    public async Task A_lost_pack_is_noticed_and_its_mails_are_archived_again()
    {
        Seed();
        await RunAsync(NewStore(First));
        File.Delete(Assert.Single(Directory.GetFiles(First, "*.zip", SearchOption.AllDirectories)));

        var noticed = await RunAsync(NewStore(First), delete: true);
        Assert.Equal(0, noticed.Deleted);

        await RunAsync(NewStore(First), delete: true);
        Assert.Equal(All.Order(), _exported.Order());
        Assert.Single(Directory.GetFiles(First, "*.zip", SearchOption.AllDirectories));
    }

    private static void Copy(string from, string to)
    {
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).Prepend(from)) Directory.CreateDirectory(d.Replace(from, to));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, f.Replace(from, to));
    }
}
