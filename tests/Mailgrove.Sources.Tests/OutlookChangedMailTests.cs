using Mailgrove.Contracts;
using Mailgrove.Engine;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// An email that was archived can be changed in Outlook afterwards. Nothing leads the archive pass to it: its date is before the mark of the folder. So every email is read before it is
/// deleted, and compared with what the archive holds.
/// </summary>
public sealed class OutlookChangedMailTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly OutlookArchive _a = new() { Compares = true, DeleteFromSource = true, ReallyDelete = true };
    private FakeOutlook Outlook => _a.Outlook;
    private readonly List<string> _notHeld = [];

    public OutlookChangedMailTests()
    {
        Outlook.TrashPath = "Deleted Items";
        Outlook.OnDelete = item => { if (!Holds(item)) _notHeld.Add(item.State); };
    }

    public void Dispose()
    {
        _a.Dispose();
        Assert.Empty(_notHeld);                                                 // whatever a test does: nothing is deleted that the archive does not hold as it is now
    }

    /// <summary>The archive holds this text, in a file that is safe there.</summary>
    private bool Holds(FakeOutlook.Item item) => _a.Store.Journal.Where(e => e.Type == JournalEventType.Added).Any(e =>
    {
        string text;
        try { using var s = new StreamReader(_a.Store.OpenAsync(e.Sha256, default).GetAwaiter().GetResult()); text = s.ReadToEnd(); }
        catch (FileNotFoundException) { return false; }                         // the archive has lost it
        return text[..text.LastIndexOf('#')].Split(ComparingParser.MarksSign)[0] == "MSG:" + item.Name + item.Text;
    });

    /// <summary>Archived without deleting, so that the emails are there afterwards.</summary>
    private async Task<List<FakeOutlook.Item>> ArchivedAsync(int count = 3)
    {
        var items = Enumerable.Range(0, count).Select(i => Outlook.Add("Inbox", "E" + i, T0.AddDays(i))).ToList();
        _a.DeleteFromSource = false;
        Assert.Equal(count, (await _a.RunAsync()).Summary.Added);
        _a.DeleteFromSource = true;
        return items;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_changed_email_is_archived_before_it_is_deleted(bool messageId, bool permanent)
    {
        var items = await ArchivedAsync();
        items[1].HasMessageId = messageId;
        items[1].Edit(" with a note of the user");
        _a.Permanent = permanent;

        var run = await _a.RunAsync();

        Assert.Equal((1, 3), (run.Summary.Added, run.Summary.Deleted));
        Assert.Equal(["E0", "E1", "E2"], Outlook.Deleted);
        Assert.Equal((1, 2, 1), (_a.Copies("E0"), _a.Copies("E1"), _a.Copies("E2")));
        Assert.Empty(Outlook["Inbox"].Items);
    }

    /// <summary>The usual case: every email is read once more, and nothing is stored twice.</summary>
    [Fact]
    public async Task An_unchanged_email_is_deleted_and_not_stored_again()
    {
        await ArchivedAsync();
        var read = new List<string>();
        _a.Wrap = s => new HookedSession(s) { BeforeExport = read.Add };
        var run = await _a.RunAsync();
        Assert.Equal((0, 0, 3), (run.Summary.Added, run.Summary.Duplicates, run.Summary.Deleted));
        Assert.Equal(["E0", "E1", "E2"], read);
        Assert.Equal(3, _a.Store.BlobCount);
    }

    /// <summary>The entry of the first folder is still there, and it is proven, but for the content of that time.</summary>
    [Fact]
    public async Task An_email_that_comes_back_changed_to_an_earlier_folder_is_archived_before_it_is_deleted()
    {
        var items = await ArchivedAsync();
        _a.DeleteFromSource = false;
        Outlook.Move(items[1], "Project");
        await _a.RunAsync();
        items[1].Edit(" changed there");
        Outlook.Move(items[1], "Inbox");
        _a.DeleteFromSource = true;

        var run = await _a.RunAsync();

        Assert.Equal((1, 3), (run.Summary.Added, run.Summary.Deleted));
        Assert.True(Holds(items[1]));
    }

    [Fact]
    public async Task An_email_that_cannot_be_read_stays_and_the_others_go()
    {
        var items = await ArchivedAsync();
        items[1].Fail["SaveAs"] = FakeOutlook.Failed;
        var run = await _a.RunAsync();
        Assert.Equal(["E0", "E2"], Outlook.Deleted);
        Assert.Contains(run.Summary.Errors, e => e.Contains("could not be read before deleting"));

        items[1].Fail.Clear();
        await _a.RunAsync();
        Assert.Equal(["E0", "E2", "E1"], Outlook.Deleted);
        Assert.Equal(1, _a.Copies("E1"));
    }

    /// <summary>Between the reading and the deleting the user goes on working.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_email_that_is_changed_after_it_was_read_stays_until_the_next_run(bool onlyMarked)
    {
        var items = await ArchivedAsync();
        _a.Wrap = s => new HookedSession(s) { AfterExport = (id, _) => { if (id == "E1") { if (onlyMarked) items[1].Mark(2, "Follow up"); else items[1].Edit(" in between"); } } };
        var run = await _a.RunAsync();
        Assert.Equal(["E0", "E2"], Outlook.Deleted);
        Assert.Equal(2, run.Summary.Deleted);
        Assert.Contains(run.Summary.Errors, e => e.Contains("changed while"));

        _a.Wrap = null;
        await _a.RunAsync();
        Assert.Equal(["E0", "E2", "E1"], Outlook.Deleted);
    }

    /// <summary>In some stores a moved item keeps its id and its time. The archive knows it in the folder where it was read.</summary>
    [Fact]
    public async Task An_email_that_is_moved_after_it_was_read_stays_until_the_next_run()
    {
        var items = await ArchivedAsync();
        _a.Wrap = s => new HookedSession(s) { AfterExport = (id, _) => { if (id == "E1") Outlook.Move(items[1], "Project"); } };
        await _a.RunAsync();
        Assert.Equal(["E0", "E2"], Outlook.Deleted);
        _a.Wrap = null;
        await _a.RunAsync();
        Assert.Equal(["E0", "E2", "E1"], Outlook.Deleted);
        Assert.Contains(_a.Store.Journal, e => e.Envelope is { FolderPath: "Project", SourceItemId: "E1" });
    }

    /// <summary>The first email of a batch is deleted, and in the same moment the user changes the last one: the look at the start of the batch is not enough.</summary>
    [Fact]
    public async Task An_email_that_is_changed_while_the_batch_is_deleted_stays()
    {
        var items = await ArchivedAsync();
        var check = Outlook.OnDelete!;
        Outlook.OnDelete = item => { check(item); if (item.Name == "E0") items[2].Edit(" in the last moment"); };
        await _a.RunAsync();
        Assert.Equal(["E0", "E1"], Outlook.Deleted);
        Assert.Same(Outlook["Inbox"], items[2].Folder);
    }

    /// <summary>Without a time of the last change nobody can say whether the item is still what was read; saved in the same second, neither.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_email_whose_last_change_says_nothing_stays(bool justNow)
    {
        var items = await ArchivedAsync();
        items[1].Modified = justNow ? DateTime.UtcNow.AddHours(1) : null;
        if (justNow) _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { if (id == "E1") items[1].Modified = DateTime.UtcNow; } };
        await _a.RunAsync();
        Assert.Equal(["E0", "E2"], Outlook.Deleted);
    }

    /// <summary>The archive file is gone. The email cannot be compared, so it stays, and the loss is noticed: the next run archives it again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_copy_is_noticed_and_the_email_is_archived_again(bool compares)
    {
        await ArchivedAsync();
        var lost = _a.Archived("E1").Sha256;
        _a.Compares = compares;
        _a.Store.LoseOnShare(lost);
        File.Delete(PrintCache.PathFor(_a.Dir));                                // or the content is known without the archive
        await _a.RunAsync();
        Assert.DoesNotContain("E1", Outlook.Deleted);
        Assert.Equal(1, _a.Copies("E1"));
        var again = await _a.RunAsync();
        Assert.Equal(2, _a.Copies("E1"));
        if (compares) Assert.True(Outlook.Deleted.Count == 3, string.Join(' ', Outlook.Deleted) + " | " + string.Join(" | ", again.Summary.Errors));
    }

    /// <summary>Exports are never the same bytes. Who cannot compare the content cannot say that it is archived.</summary>
    [Fact]
    public async Task Without_a_comparison_nothing_is_deleted()
    {
        await ArchivedAsync();
        _a.Compares = false;
        var run = await _a.RunAsync();
        Assert.Equal(0, run.Summary.Deleted);
        Assert.Equal(3, _a.Store.BlobCount);
        Assert.Empty(Outlook.Deleted);
    }

    /// <summary>Runs that are stopped again and again get on: what was read is deleted soon after. The mailbox is listed to its end before the first deletion.</summary>
    [Fact]
    public async Task Stopped_delete_passes_do_not_begin_from_the_start_every_time()
    {
        await ArchivedAsync(100);
        _a.IncludeTrash = false;                                                // what is moved there is not read again, so that only the exports of the delete pass count
        var (exports, listing) = (0, 0);
        var check = Outlook.OnDelete!;
        Outlook.OnDelete = item => { check(item); Assert.Equal(0, listing); };
        for (var run = 0; run < 2; run++)
        {
            using var stop = new CancellationTokenSource();
            var here = 0;
            _a.Cancel = stop.Token;
            _a.Wrap = s => new HookedSession(s) { BeforeExport = _ => { exports++; if (++here == 60) stop.Cancel(); }, Listing = n => listing += n };
            await _a.RunAsync();
        }
        Assert.Equal((100, true), (Outlook.Deleted.Count, exports <= 120));
        Assert.Equal(100, _a.Store.BlobCount);
    }

    /// <summary>A required location cannot confirm anything, or a note of an earlier run still waits: no email is read for nothing.</summary>
    [Theory]
    [InlineData("location away")]
    [InlineData("note waits")]
    public async Task Nothing_is_read_while_nothing_can_be_deleted(string why)
    {
        await ArchivedAsync(30);
        if (why == "note waits") _a.Store.ConfirmsNotes = false; else _a.Store.ShareUnreachableForVerify = true;
        var exports = 0;
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _ => exports++ };
        for (var run = 0; run < 3; run++) Assert.True((await _a.RunAsync()).Accounts.Single().DeletePassFailed);
        Assert.Equal((0, 0), (exports, Outlook.Deleted.Count));
        (_a.Store.ConfirmsNotes, _a.Store.ShareUnreachableForVerify) = (true, false);
        await _a.RunAsync();
        Assert.Equal((30, 30), (exports, Outlook.Deleted.Count));
    }

    /// <summary>Outlook exports a damaged file: nobody can say what is in it, so nobody can say that it is what was archived.</summary>
    [Fact]
    public async Task An_email_that_cannot_be_compared_stays()
    {
        var items = await ArchivedAsync();
        items[1].Edit(ComparingParser.DamagedSign);
        var run = await _a.RunAsync();
        Assert.Equal((2, 0), (run.Summary.Deleted, run.Summary.Added));
        Assert.Equal(["E0", "E2"], Outlook.Deleted);
        Assert.Contains(run.Summary.Errors, e => e.Contains("could not be read before deleting"));
    }

    /// <summary>The run ends in the middle of the delete pass, after it has stored something. Outlook writes other bytes the next time, so an email without a Message-ID would be stored once more.</summary>
    [Theory]
    [InlineData("cancelled")]
    [InlineData("outlook gone")]
    public async Task What_the_delete_pass_has_stored_is_not_stored_again_after_a_break(string how)
    {
        for (var i = 0; i < 3; i++) Outlook.Add("Inbox", "E" + i, T0.AddDays(i)).HasMessageId = false;
        Outlook.Add("Inbox", "top", T0.AddDays(50));
        _a.DeleteFromSource = false;
        await _a.RunAsync();
        // Older than the mark of the folder: only the delete pass meets it, and it has no entry.
        for (var i = 0; i < 2; i++) Outlook.Add("Inbox", "late" + i, T0.AddDays(10 + i)).HasMessageId = false;
        _a.DeleteFromSource = true;
        using var stop = new CancellationTokenSource();
        _a.Cancel = stop.Token;
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { if (id != "late1") return; if (how == "cancelled") stop.Cancel(); else throw new TimeoutException("Outlook does not answer"); } };
        await _a.RunAsync();
        Assert.Empty(Outlook.Deleted);

        (_a.Wrap, _a.Cancel) = (null, default);
        await _a.RunAsync();
        Assert.Equal((1, 1), (_a.Copies("late0"), _a.Copies("late1")));
        Assert.Equal(6, Outlook.Deleted.Count);
    }
}
