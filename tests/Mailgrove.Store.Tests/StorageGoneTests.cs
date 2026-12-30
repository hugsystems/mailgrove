using System.IO.Compression;
using Mailgrove.Contracts;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>
/// A storage location that disappears in the middle of a flush is an outage: the old path is not created again, nothing counts as saved there,
/// and everything is caught up when the location is back. Creating a new archive and starting over in an emptied folder still work.
/// </summary>
public sealed class StorageGoneTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mtstore-gone-" + Guid.NewGuid().ToString("N")[..10]);
    private string Share => Path.Combine(_root, "share");
    private string Away => Share + "-away";
    private string Local => Path.Combine(_root, "local");

    public StorageGoneTests()
    {
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Local);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    /// <summary>Called right after a pack or a journal file was renamed into place.</summary>
    private sealed class Hook : IJournalChain
    {
        public Action? AfterRename;
        public string? NextPrev(string p) => null;
        public bool ProtectFinishedFiles { get { AfterRename?.Invoke(); return false; } }
        public void BeforeTombstone(string p, string s) { }
    }

    private static async Task<string> PutAsync(IArchiveStore s, int n)
    {
        var bytes = new byte[2000];
        new Random(n).NextBytes(bytes);
        return (await s.PutAsync(new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = n.ToString(), Format = MessageFormat.Eml },
            new MemoryStream(bytes), default)).Sha256;
    }

    private static HashSet<string> Held(string dir) => Directory.GetFiles(dir, "*.zip", SearchOption.AllDirectories).SelectMany(z =>
    {
        using var a = ZipFile.OpenRead(z);
        return a.Entries.Where(e => e.Name.Length > 64).Select(e => e.Name[..64]).ToList();
    }).ToHashSet();

    [Theory]
    [InlineData("before the pack is renamed")]
    [InlineData("before the journal")]
    [InlineData("before the journal is renamed")]
    public async Task A_location_that_disappears_during_a_flush_is_not_created_again(string moment)
    {
        await using var s = new PackArchiveStore(Share, Local, 1 << 30, "PC");
        var hook = new Hook();
        s.JournalChain = hook;
        var shas = new List<string> { await PutAsync(s, 1) };
        await s.FlushAsync(default);
        Assert.Null(s.LastFlushError);

        void Move() { if (Directory.Exists(Share)) Directory.Move(Share, Away); }
        switch (moment)
        {
            case "before the journal": hook.AfterRename = Move; break;
            case "before the pack is renamed": s.FaultHook = (stage, _) => { if (stage == StoreStage.BeforePackRename) Move(); }; break;
            default: s.FaultHook = (stage, _) => { if (stage == StoreStage.BeforeJournalRename) Move(); }; break;
        }
        shas.Add(await PutAsync(s, 2));
        await s.FlushAsync(default);

        Assert.NotNull(s.LastFlushError);
        Assert.False(Directory.Exists(Share), "the old path was created again");
        Assert.False(await s.IsDurableAsync(shas[1], default));
        Assert.Empty(await s.VerifyDurableOnShareAsync(shas, default));

        // Still gone: another flush creates nothing.
        shas.Add(await PutAsync(s, 3));
        await s.FlushAsync(default);
        Assert.False(Directory.Exists(Share));

        hook.AfterRename = null;
        s.FaultHook = null;
        Directory.Move(Away, Share);
        await s.FlushAsync(default);
        Assert.Null(s.LastFlushError);
        Assert.Equal(shas.Order(), Held(Share).Order());
        Assert.Equal(3, (await s.VerifyDurableOnShareAsync(shas, default)).Count);
    }

    /// <summary>The same path comes back empty while a run uses it (a drive that was mounted again): no second archive in the middle of a run.</summary>
    [Fact]
    public async Task A_location_that_is_empty_or_another_archive_in_the_middle_of_a_run_is_an_outage()
    {
        await using var s = new PackArchiveStore(Share, Local, 1 << 30, "PC");
        await PutAsync(s, 1);
        await s.FlushAsync(default);

        Directory.Move(Share, Away);
        Directory.CreateDirectory(Share);
        await PutAsync(s, 2);
        await s.FlushAsync(default);
        Assert.NotNull(s.LastFlushError);
        Assert.Empty(Directory.GetFileSystemEntries(Share));

        File.WriteAllText(Path.Combine(Share, "format.json"), File.ReadAllText(Path.Combine(Away, "format.json"))
            .Replace(await IdOf(Away), Guid.NewGuid().ToString("D")));
        await s.FlushAsync(default);
        Assert.NotNull(s.LastFlushError);
        Assert.Single(Directory.GetFileSystemEntries(Share));
    }

    private async Task<string> IdOf(string dir)
    {
        await using var s = new PackArchiveStore(dir, Path.Combine(_root, "other-local"), 1 << 30, "PC");
        return (await s.GetArchiveIdAsync(default))!;
    }

    /// <summary>Emptied between two runs (on purpose): the next run starts a new archive there.</summary>
    [Fact]
    public async Task An_emptied_location_gets_a_new_archive_with_the_next_run()
    {
        await using (var s = new PackArchiveStore(Share, Local, 1 << 30, "PC")) { await PutAsync(s, 1); await s.FlushAsync(default); }
        var before = File.ReadAllText(Path.Combine(Share, "format.json"));
        Directory.Delete(Share, true);
        Directory.CreateDirectory(Share);

        await using var next = new PackArchiveStore(Share, Local, 1 << 30, "PC");
        var sha = await PutAsync(next, 1);
        await next.FlushAsync(default);

        Assert.Null(next.LastFlushError);
        Assert.NotEqual(before, File.ReadAllText(Path.Combine(Share, "format.json")));
        Assert.Equal([sha], Held(Share));
    }

    [Fact]
    public async Task One_of_two_locations_disappears_and_is_not_created_again()
    {
        var second = Path.Combine(_root, "second");
        Directory.CreateDirectory(second);
        await using var s = new ReplicatedArchiveStore([new StoreTarget("1", "one", Share, true), new StoreTarget("2", "two", second, true)], Local, 1 << 30, "PC");
        var hook = new Hook();
        s.JournalChain = hook;
        var shas = new List<string> { await PutAsync(s, 1) };
        await s.FlushAsync(default);

        // The second rename in this flush is the pack of the second location.
        var renames = 0;
        hook.AfterRename = () => { if (Directory.GetFiles(second, "*.zip", SearchOption.AllDirectories).Length == 2 && ++renames == 1) Directory.Move(second, second + "-away"); };
        shas.Add(await PutAsync(s, 2));
        await s.FlushAsync(default);

        Assert.Equal(1, renames);
        Assert.False(Directory.Exists(second), "the second location was created again");
        Assert.NotEmpty(s.LastFlushWarnings);
        Assert.Empty(await s.VerifyDurableOnShareAsync(shas, default));               // a required copy is missing: nothing may be deleted

        hook.AfterRename = null;
        Directory.Move(second + "-away", second);
        await s.FlushAsync(default);
        Assert.Equal(2, (await s.VerifyDurableOnShareAsync(shas, default)).Count);
        Assert.Equal(shas.Order(), Held(second).Order());
    }

    /// <summary>format.json is missing but packs or journal files are there: that is an archive that cannot be seen completely, never an empty folder.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_format_json_a_folder_with_an_archive_is_not_taken_for_an_empty_one(bool knownPc)
    {
        string first;
        await using (var s = new PackArchiveStore(Share, Local, 1 << 30, "PC")) { first = await PutAsync(s, 1); await s.FlushAsync(default); }
        var format = Path.Combine(Share, "format.json");
        var before = File.ReadAllText(format);
        File.Move(format, format + ".x");

        await using var next = new PackArchiveStore(Share, knownPc ? Local : Path.Combine(_root, "other"), 1 << 30, "PC");
        var second = await PutAsync(next, 2);
        await next.FlushAsync(default);
        Assert.Contains("format.json", next.LastFlushError);
        Assert.False(File.Exists(format), "a new archive was started in the folder of the old one");
        Assert.Single(Held(Share));
        Assert.Null(await next.MissingAsync([new string('0', 64)], default));
        if (knownPc) Assert.True(await next.IsDurableAsync(first, default));

        File.Move(format + ".x", format);
        await next.FlushAsync(default);
        Assert.Null(next.LastFlushError);
        Assert.Equal(before, File.ReadAllText(format));
        Assert.Equal(2, (await next.VerifyDurableOnShareAsync([first, second], default)).Count);
    }

    /// <summary>A second location that is still empty must not get an archive set id of its own meanwhile: it could never be joined with the first one.</summary>
    [Fact]
    public async Task While_format_json_cannot_be_seen_a_new_location_gets_no_other_set_id()
    {
        await using (var s = new PackArchiveStore(Share, Local, 1 << 30, "PC")) { await PutAsync(s, 1); await s.FlushAsync(default); }
        var second = Path.Combine(_root, "second");
        Directory.CreateDirectory(second);
        var format = Path.Combine(Share, "format.json");
        File.Move(format, format + ".x");

        await using var both = new ReplicatedArchiveStore([new StoreTarget("1", "one", Share, true), new StoreTarget("2", "two", second, true)], Local, 1 << 30, "PC");
        await PutAsync(both, 2);
        await both.FlushAsync(default);
        Assert.NotNull(both.LastFlushError);

        File.Move(format + ".x", format);
        await both.FlushAsync(default);
        Assert.Null(both.LastFlushError);
        Assert.Empty(both.LastFlushWarnings);
        Assert.Equal(Held(Share).Order(), Held(second).Order());
        Assert.Equal(2, Held(second).Count);
    }

    /// <summary>The location says for a moment that a file is not there. Everything up to the second look runs before the call returns.</summary>
    [Theory]
    [InlineData("pack")]
    [InlineData("journal")]
    [InlineData("damaged")]
    public async Task A_pack_that_is_missing_for_a_moment_is_not_discarded(string what)
    {
        await using var s = new PackArchiveStore(Share, Local, 1 << 30, "PC");
        var shas = new List<string> { await PutAsync(s, 1), await PutAsync(s, 2) };
        await s.FlushAsync(default);
        var file = Directory.GetFiles(Share, what == "journal" ? "*.jsonl" : "*.zip", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(file);
        if (what == "damaged") File.WriteAllBytes(file, new byte[bytes.Length]);
        else File.Move(file, file + ".x");

        var check = s.VerifyDurableOnShareAsync(shas, default);
        if (what == "damaged") File.WriteAllBytes(file, bytes);
        else File.Move(file + ".x", file);

        Assert.Equal(2, (await check).Count);
        Assert.True(await s.IsDurableAsync(shas[0], default));
        Assert.Empty(Directory.GetFiles(Local, "invalid-packs.txt", SearchOption.AllDirectories));
        Assert.Empty((await s.MissingAsync(shas, default))!);
    }

    /// <summary>The same for a journal file that is not in the listing when a run starts.</summary>
    [Fact]
    public async Task A_journal_file_that_is_missing_for_a_moment_does_not_discard_its_packs()
    {
        string sha;
        await using (var s = new PackArchiveStore(Share, Local, 1 << 30, "PC")) { sha = await PutAsync(s, 1); await s.FlushAsync(default); }
        var file = Directory.GetFiles(Share, "*.jsonl", SearchOption.AllDirectories).Single();
        File.Move(file, file + ".x");

        await using var next = new PackArchiveStore(Share, Local, 1 << 30, "PC") { LossRecheckDelay = TimeSpan.FromSeconds(4) };
        var start = Task.Run(() => next.IsDurableAsync(sha, default));
        await Task.Delay(700);
        File.Move(file + ".x", file);

        Assert.True(await start);
        Assert.Empty(Directory.GetFiles(Local, "invalid-packs.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_check_of_a_location_that_disappears_does_not_create_it_again()
    {
        await using var s = new PackArchiveStore(Share, Local, 1 << 30, "PC");
        await PutAsync(s, 1);
        await s.FlushAsync(default);
        s.FaultHook = (stage, _) => { if (stage == StoreStage.VerifyingPack) Directory.Move(Share, Away); };

        var report = await s.VerifyAsync(false, default);

        Assert.False(report.Ok);
        Assert.False(Directory.Exists(Share));
    }
}
