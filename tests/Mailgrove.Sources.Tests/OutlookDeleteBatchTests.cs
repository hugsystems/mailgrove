using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>The delete pass, batch by batch: one email that is not confirmed does not stop the others, and after a deletion that failed Mailgrove still knows what is in the mailbox.</summary>
public sealed class OutlookDeleteBatchTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly OutlookArchive _a = new() { Compares = true, ReallyDelete = true, IncludeTrash = false, Index = new() { FindsSimilar = true } };
    private readonly List<string> _wrong = [];
    private int _exports;
    private FakeOutlook Outlook => _a.Outlook;
    private static COMException ServerGone => new("The RPC server is unavailable.", unchecked((int)0x800706BA));

    public OutlookDeleteBatchTests()
    {
        (Outlook.TrashPath, Outlook.NewIdOnMove) = ("Deleted Items", true);
        Outlook.OnDelete = item => { if (_a.WhatIsWrong(item, exactly: !Outlook.Copied.Contains(item.Name)) is { } wrong) _wrong.Add(wrong); };
        _a.Wrap = s => new HookedSession(s) { BeforeExport = _ => _exports++ };
    }

    public void Dispose()
    {
        _a.Dispose();
        Assert.Empty(_wrong);
    }

    /// <summary>Archived without deleting. The next run deletes.</summary>
    private async Task<List<FakeOutlook.Item>> ArchivedAsync(int count)
    {
        var items = Enumerable.Range(0, count).Select(i => Outlook.Add("Inbox", "E" + i, T0.AddHours(i))).ToList();
        await _a.RunAsync();
        (_a.DeleteFromSource, _exports) = (true, 0);
        return items;
    }

    private void DoNotConfirm(IEnumerable<FakeOutlook.Item> items) => _a.Store.NeverConfirms.UnionWith(items.Select(i => _a.Archived(i.Name).Sha256));
    private long InMailbox => SourceMap.ReadCounts(_a.Dir, "ol")!.InMailbox;

    // ---- not confirmed

    /// <summary>A location answers, but it cannot confirm some of the emails. They stay, and all others are deleted in the same run, also when a whole batch or more is not confirmed.</summary>
    [Theory]
    [InlineData(3, 1)]
    [InlineData(0, 1)]
    [InlineData(0, 25)]
    [InlineData(0, 60)]
    [InlineData(20, 40)]
    public async Task Emails_that_are_never_confirmed_do_not_stop_the_others(int first, int count)
    {
        var items = await ArchivedAsync(110);
        var held = items.Skip(first).Take(count).ToList();
        DoNotConfirm(held);

        var run = await _a.RunAsync();

        Assert.Equal((110 - count, 110 - count), (run.Summary.Deleted, _exports));
        Assert.True(run.Accounts.Single().DeletePassFailed);
        Assert.Contains(run.Summary.Errors, e => e.Contains($"{count}") && e.Contains("not confirmed"));
        Assert.Equal(held.Select(i => i.Name), Outlook["Inbox"].Items.Select(i => i.Name));

        _a.Store.NeverConfirms.Clear();
        await _a.RunAsync();
        Assert.Empty(Outlook["Inbox"].Items);
    }

    /// <summary>The location answers for the first batch and not any more after that.</summary>
    [Fact]
    public async Task A_location_that_goes_away_in_the_middle_ends_the_reading()
    {
        await ArchivedAsync(110);
        _a.Store.OnVerifyDurable = _ => _a.Store.ShareUnreachableForVerify = Outlook.Deleted.Count > 0;
        await _a.RunAsync();
        Assert.Equal((25, 25), (Outlook.Deleted.Count, _exports));
    }

    /// <summary>It answers before a batch is read and never after it: that is not tried for the whole mailbox.</summary>
    [Fact]
    public async Task A_location_that_confirms_only_before_reading_does_not_let_everything_be_read()
    {
        await ArchivedAsync(110);
        _a.Store.OnVerifyDurable = _ => _a.Store.ShareUnreachableForVerify = _exports % 25 == 0 && _exports > 0 && !_a.Store.ShareUnreachableForVerify;
        await _a.RunAsync();
        Assert.Equal((0, 25), (Outlook.Deleted.Count, _exports));
    }

    // ---- confirmed once more after reading

    /// <summary>The location confirms before the batch is read and no longer after it: the note that was written in between is not on it.</summary>
    [Fact]
    public async Task A_note_that_is_written_in_the_batch_must_be_confirmed_before_deleting()
    {
        var item = (await ArchivedAsync(1))[0];
        item.Categorize("Customer");
        _a.Wrap = s => new HookedSession(s) { AfterExport = (_, _) => _a.Store.ConfirmsNotes = false };
        await _a.RunAsync();
        Assert.Empty(Outlook.Deleted);

        (_a.Wrap, _a.Store.ConfirmsNotes) = (null, true);
        await _a.RunAsync();
        Assert.Equal(["E0"], Outlook.Deleted);
    }

    /// <summary>The email was changed, so its new content is stored in the batch. The location does not confirm that file.</summary>
    [Fact]
    public async Task Content_that_is_stored_in_the_batch_must_be_confirmed_before_deleting()
    {
        var items = await ArchivedAsync(2);
        var known = _a.Store.Journal.Select(e => e.Sha256).ToHashSet();
        items[0].Edit(" changed");
        _a.Store.AfterFlush = () => _a.Store.NeverConfirms.UnionWith(_a.Store.Journal.Select(e => e.Sha256).Where(sha => !known.Contains(sha)));
        await _a.RunAsync();
        Assert.Equal(["E1"], Outlook.Deleted);

        _a.Store.AfterFlush = null;
        _a.Store.NeverConfirms.Clear();
        await _a.RunAsync();
        Assert.Equal(["E1", "E0"], Outlook.Deleted);
    }

    // ---- a deletion that failed

    /// <summary>The number of emails in the mailbox is right after a deletion that failed or was stopped, with nothing or a part of it deleted.</summary>
    [Theory]
    [InlineData("error", 0)]
    [InlineData("error", 2)]
    [InlineData("stopped", 0)]
    [InlineData("stopped", 2)]
    [InlineData("another email was moved", 0)]
    [InlineData("another email was moved after the first deletion", 0)]
    public async Task What_is_still_there_after_a_failed_deletion_counts_as_there(string how, int gone)
    {
        var items = await ArchivedAsync(6);
        var moved = how.StartsWith("another", StringComparison.Ordinal);
        if (how.EndsWith("deletion", StringComparison.Ordinal)) Outlook.OnDelete += item => { if (item == items[0]) Outlook.Move(items[5], "Project"); };
        using var stop = new CancellationTokenSource();
        _a.Cancel = stop.Token;
        _a.Wrap = s => new HookedSession(s)
        {
            DeleteInstead = (delete, targets) =>
            {
                if (how == "another email was moved") Outlook.Move(items[5], "Project");
                if (moved) return delete(targets);
                if (gone > 0) delete(targets.Take(gone).ToList());
                if (how == "error") throw FakeOutlook.Failed();
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            },
        };
        var run = await _a.RunAsync();
        Assert.Equal((moved ? 0 : 6 - gone, moved ? 1L : 6L - gone), (Outlook["Inbox"].Items.Count, InMailbox));
        if (moved) Assert.Equal(5, run.Summary.Deleted);

        (_a.Wrap, _a.Cancel) = (null, default);
        await _a.RunAsync();
        // An email that was moved to another folder keeps its old entry, whenever that was.
        Assert.Equal((6, moved ? 1L : 0L), (Outlook.Deleted.Count, InMailbox));
    }

    /// <summary>Outlook does not answer any more: nobody can say what is deleted, so what was to be deleted counts as deleted until the mailbox is listed again. Outlook is not started once more for that.</summary>
    [Fact]
    public async Task After_Outlook_went_away_while_deleting_nothing_is_asked()
    {
        await ArchivedAsync(6);
        var opened = 0;
        _a.Wrap = s => { opened++; return new HookedSession(s) { DeleteInstead = (_, _) => throw ServerGone }; };
        var run = await _a.RunAsync();
        Assert.Equal((0L, 1), (InMailbox, opened));
        Assert.Contains(run.Summary.Errors, e => e.Contains("Outlook"));

        _a.Wrap = null;
        await _a.RunAsync();
        Assert.Equal((6, 0L), (Outlook.Deleted.Count, InMailbox));
    }

    /// <summary>What is asked after an error can fail as well. The run still names the first error.</summary>
    [Fact]
    public async Task An_error_while_looking_what_is_still_there_does_not_hide_the_first_one()
    {
        await ArchivedAsync(3);
        var failed = false;
        _a.Wrap = s => new HookedSession(s)
        {
            BeforeRetry = _ => { if (failed) throw new COMException("second error", unchecked((int)0x80004005)); },
            DeleteInstead = (_, _) => { failed = true; throw new COMException("first error", unchecked((int)0x80004005)); },
        };
        var run = await _a.RunAsync();
        Assert.Contains(run.Summary.Errors, e => e.Contains("first error"));
        Assert.DoesNotContain(run.Summary.Errors, e => e.Contains("second error"));
        Assert.Equal(3, Outlook["Inbox"].Items.Count);
    }

    /// <summary>The user stops the run, and Outlook does not answer: the run ends soon.</summary>
    [Fact]
    public async Task Stopping_does_not_wait_long_for_an_Outlook_that_does_not_answer()
    {
        await ArchivedAsync(6);
        using var stop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        _a.Cancel = stop.Token;
        _a.Wrap = s => new HookedSession(s)
        {
            BeforeRetry = _ => { if (stop.IsCancellationRequested) release.Wait(TimeSpan.FromSeconds(40)); },
            DeleteInstead = (_, _) => { stop.Cancel(); throw new OperationCanceledException(stop.Token); },
        };
        var time = System.Diagnostics.Stopwatch.StartNew();
        await _a.RunAsync();
        var took = time.Elapsed;
        release.Set();
        Assert.InRange(took.TotalSeconds, 0, 20);
        Assert.Equal(6, Outlook["Inbox"].Items.Count);
    }

    /// <summary>A single email whose deletion failed. The user takes its category away and moves it, so that it gets a new id: it is no second copy of a deleted one, and the archive does not show the category any more.</summary>
    [Theory]
    [InlineData("error")]
    [InlineData("it was moved")]
    public async Task A_mark_that_is_taken_away_after_a_failed_deletion_is_not_shown_any_more(string how)
    {
        var item = (await ArchivedAsync(1))[0];
        item.Categorize("Customer");
        _a.Wrap = s => new HookedSession(s)
        {
            DeleteInstead = (delete, targets) => { if (how == "error") throw FakeOutlook.Failed(); Outlook.Move(item, "Old"); return delete(targets); },
        };
        await _a.RunAsync();
        Assert.Empty(Outlook.Deleted);

        _a.Wrap = null;
        item.Categorize();
        Outlook.Move(item, "Project");
        await _a.RunAsync();
        Assert.Equal(["E0"], Outlook.Deleted);                                  // and the check of every deletion: exactly the marks it has
    }

    /// <summary>
    /// Two copies were moved, and both are read while the mailbox is listed. The marked one is deleted, and then Outlook reports an error. The other one follows in the next run: the mark of the deleted one must stay.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_that_was_read_while_listing_leaves_a_trace_of_what_was_deleted(bool anotherInTheBatch)
    {
        var first = Outlook.Add("Inbox", "E0", T0);
        var second = Outlook.Copy(first, "Inbox", "E0c");
        Outlook.Add("Project", "top", DateTimeOffset.UtcNow.AddHours(-1));
        if (anotherInTheBatch) Outlook.Add("Inbox", "E9", T0.AddDays(1));
        await _a.RunAsync();
        first.Categorize("Customer");
        Outlook.Move(first, "Project");
        Outlook.Move(second, "Project");
        second.Fail["SaveAs"] = FakeOutlook.Failed;
        _a.DeleteFromSource = true;
        _a.Wrap = s => new HookedSession(s) { FailsAfterDeleting = true };
        await _a.RunAsync();

        _a.Wrap = null;
        second.Fail.Clear();
        await _a.RunAsync();

        Assert.Equal(2, Outlook.Deleted.Count(name => name == "E0"));
        Assert.Null(_a.WhatIsHidden("E0", "", "0;;;Customer"));
    }

    // ---- moved since it was listed

    /// <summary>The user moves an email into another folder after the mailbox was listed, or into the trash, and Outlook keeps its id. It is not in the folder any more for which it was listed: it stays until the next run lists it there.</summary>
    [Theory]
    [InlineData("Project")]
    [InlineData("Deleted Items")]
    public async Task An_email_that_was_moved_after_it_was_listed_is_not_deleted_in_this_run(string to)
    {
        Outlook.NewIdOnMove = false;
        _ = Outlook[to];                                                        // the folder is there when the mailbox is listed
        var items = await ArchivedAsync(2);
        var read = new List<string>();
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { read.Add(id); if (id == "E0") Outlook.Move(items[1], to); } };
        await _a.RunAsync();
        Assert.Equal(["E0"], Outlook.Deleted);
        Assert.Equal(["E0"], read);
        Assert.Equal(to, items[1].Folder.Name);
        if (to == "Deleted Items") return;

        await _a.RunAsync();
        Assert.Equal(["E0", "E1"], Outlook.Deleted);
    }
}
