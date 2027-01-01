using Mailgrove.Contracts;
using Mailgrove.Engine;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>Flags and categories: one file in the archive, and a note in the journal for every change that Mailgrove meets. Nothing is deleted before its last marks are noted.</summary>
public sealed class OutlookMarkedMailTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly OutlookArchive _a = new() { Compares = true, ReallyDelete = true, Index = new() { FindsSimilar = true } };
    private FakeOutlook Outlook => _a.Outlook;
    private readonly List<string> _wrong = [];

    public OutlookMarkedMailTests()
    {
        Outlook.TrashPath = "Deleted Items";
        Outlook.OnDelete = item => { if (_a.WhatIsWrong(item, exactly: !Outlook.Copied.Contains(item.Name)) is { } wrong) _wrong.Add(wrong); };
    }

    public void Dispose()
    {
        _a.Dispose();
        Assert.Empty(_wrong);
    }

    private List<JournalEvent> Notes => _a.Store.Journal.Where(e => e.Marks is not null).ToList();

    private async Task<FakeOutlook.Item> ArchivedAsync(Action<FakeOutlook.Item>? before = null)
    {
        var item = Outlook.Add("Inbox", "E0", T0);
        before?.Invoke(item);
        Outlook.Add("Inbox", "top", T0.AddDays(50));
        await _a.RunAsync();
        return item;
    }

    [Theory]
    [InlineData("flag")]
    [InlineData("complete")]
    [InlineData("categories")]
    [InlineData("all")]
    public async Task Marks_are_noted_before_deleting_and_the_file_is_stored_once(string what)
    {
        var item = await ArchivedAsync();
        if (what is "flag" or "all") item.Mark(2, "Follow up", new DateTime(2027, 1, 15));
        if (what == "complete") item.Mark(1, "Follow up");
        if (what is "categories" or "all") item.Categorize("Customer", "Größe");
        _a.DeleteFromSource = true;

        var run = await _a.RunAsync();

        Assert.Equal((0, 2), (run.Summary.Added, run.Summary.Deleted));
        Assert.Equal(2, _a.Store.BlobCount);
        var note = Assert.Single(Notes);
        Assert.Equal((JournalEventType.Located, "ol", "Inbox", "E0"), (note.Type, note.Envelope!.AccountId, note.Envelope.FolderPath, note.Envelope.SourceItemId));
        Assert.Equal(ComparingParser.MarksOf(item.Marks).Key, note.Marks!.Key);
        Assert.NotNull(note.Marks.SeenAt);
        // The index knows it too, without a rebuild.
        Assert.Contains(await _a.Index.GetMarksAsync(note.Sha256, default), p => p.FolderPath == "Inbox" && p.Marks?.Key == note.Marks.Key);
    }

    /// <summary>The archived file holds a flag, and the user has taken it away.</summary>
    [Fact]
    public async Task A_flag_that_was_taken_away_is_noted_too()
    {
        var item = await ArchivedAsync(i => i.Mark(2, "Follow up"));
        item.Mark(0);
        _a.DeleteFromSource = true;
        await _a.RunAsync();
        Assert.True(Assert.Single(Notes).Marks!.IsEmpty);
    }

    /// <summary>Marked from the beginning and never changed: the file says it, and the journal gets no line.</summary>
    [Fact]
    public async Task What_the_file_says_is_not_noted()
    {
        await ArchivedAsync(i => i.Categorize("Customer"));
        _a.DeleteFromSource = true;
        Assert.Equal(2, (await _a.RunAsync()).Summary.Deleted);
        Assert.Empty(Notes);
    }

    /// <summary>In a PST file a moved item is a new one. It was flagged as well: one more place, one note, no second file. The last state counts, and the history stays.</summary>
    [Fact]
    public async Task A_moved_and_marked_email_gets_a_note_with_its_new_place()
    {
        Outlook.NewIdOnMove = true;
        var item = await ArchivedAsync();
        item.Mark(2, "Follow up");
        Outlook.Move(item, "Project");
        Assert.Equal(0, (await _a.RunAsync()).Summary.Added);
        Assert.Equal("Project", Assert.Single(Notes).Envelope!.FolderPath);
        item.Mark(1, "Follow up");
        Outlook.Move(item, "Done");
        await _a.RunAsync();
        // Flag taken away in another folder: without a note there the old flag would be shown for ever.
        item.Mark(0);
        Outlook.Move(item, "Old");
        await _a.RunAsync();
        Assert.Equal(["Project flagged", "Done complete", "Old none"], Notes.Select(n => n.Envelope!.FolderPath + " " + n.Marks!.Flag));
        Assert.Equal(1, _a.Copies("E0"));
        Assert.True(MailMarks.Shown(null, await _a.Index.GetMarksAsync(Notes[0].Sha256, default)).IsEmpty);

        _a.DeleteFromSource = true;
        await _a.RunAsync();
        Assert.Equal(3, Notes.Count);                                           // nothing new to say
        Assert.Equal(["E0", "top"], Outlook.Deleted.Order());
    }

    [Fact]
    public async Task Text_and_flag_changed_together_make_a_new_file_that_holds_both()
    {
        var item = await ArchivedAsync();
        item.Edit(" changed");
        item.Mark(2, "Follow up");
        _a.DeleteFromSource = true;
        Assert.Equal(1, (await _a.RunAsync()).Summary.Added);
        Assert.Empty(Notes);
    }

    /// <summary>A required location does not take the note: nothing is deleted, also not what needs no note. When it is back, the run goes on.</summary>
    [Fact]
    public async Task Nothing_is_deleted_while_a_note_is_not_confirmed()
    {
        var item = await ArchivedAsync();
        item.Mark(2, "Follow up");
        (_a.DeleteFromSource, _a.Store.ConfirmsNotes) = (true, false);
        var run = await _a.RunAsync();
        Assert.Empty(Outlook.Deleted);
        Assert.True(run.Accounts.Single().DeletePassFailed);
        _a.Store.ConfirmsNotes = true;
        await _a.RunAsync();
        Assert.Equal(2, Outlook.Deleted.Count);
        Assert.Single(Notes);                                                   // noted once
    }

    /// <summary>The index says that the note is there, but the location was restored from an older state and lacks it. The journal counts.</summary>
    [Fact]
    public async Task The_journal_and_not_the_index_decides_before_deleting()
    {
        var item = await ArchivedAsync();
        item.Categorize("Customer");
        var sha = _a.Archived("E0").Sha256;
        await _a.Index.SetMarksAsync(sha, "ol", "Inbox", ComparingParser.MarksOf(item.Marks), default);
        _a.DeleteFromSource = true;
        await _a.RunAsync();
        Assert.Single(Notes);
    }

    // ------------------------------------------------------------------ the same email twice in one account

    /// <summary>What the program shows for the email E0, from a new index that is made from the journal.</summary>
    private async Task<MailMarks> ShownAsync()
    {
        var index = new Mailgrove.Engine.InMemory.InMemorySearchIndex();
        await new IndexRebuilder(_a.Store, index, new ComparingParser()).RebuildAsync(null, default);
        var sha = _a.Archived("E0").Sha256;
        using var file = new StreamReader(await _a.Store.OpenAsync(sha, default));
        var text = await file.ReadToEndAsync();
        var parts = text[..text.LastIndexOf('#')].Split(ComparingParser.MarksSign);
        var inFile = parts.Length == 1 ? MailMarks.None : ComparingParser.MarksOf(parts[1]);
        var rebuilt = MailMarks.Shown(inFile, await index.GetMarksAsync(sha, default));
        Assert.Equal(MailMarks.Shown(inFile, await _a.Index.GetMarksAsync(sha, default)).Key, rebuilt.Key);
        return rebuilt;
    }

    public static TheoryData<bool, string, bool> Copies()
    {
        var d = new TheoryData<bool, string, bool>();
        foreach (var markedFirst in new[] { true, false }) foreach (var folder in new[] { "Inbox", "Project" }) foreach (var together in new[] { true, false }) d.Add(markedFirst, folder, together);
        return d;
    }

    /// <summary>One copy is marked and the other one is not, in one folder or in two, read in either order, marked before the first run (together) or after it. The unmarked one takes nothing away.</summary>
    [Theory]
    [MemberData(nameof(Copies))]
    public async Task An_unmarked_copy_does_not_hide_the_marks_of_the_other_one(bool markedFirst, string folder, bool together)
    {
        var first = Outlook.Add("Inbox", "E0", T0);
        var second = Outlook.Copy(first, folder, "E0-copy");
        var marked = markedFirst ? first : second;
        void Mark() { marked.Mark(2, "Follow up"); marked.Categorize("Customer"); }
        if (together) Mark();
        await _a.RunAsync();
        if (together) Assert.Equal("Customer", string.Join(',', (await ShownAsync()).Categories));
        else Mark();
        _a.DeleteFromSource = true;
        await _a.RunAsync();
        Assert.Equal(2, Outlook.Deleted.Count);
        var shown = await ShownAsync();
        Assert.Equal((MailMarks.Flagged, "Customer"), (shown.Flag, string.Join(',', shown.Categories)));
        await _a.RunAsync();                                                    // both are read again in the trash
        Assert.Equal(shown.Key, (await ShownAsync()).Key);
    }

    /// <summary>The marked copy is deleted in one run and the unmarked one, which was held up, in the next: nobody can ask the first one any more.</summary>
    [Theory]
    [InlineData("Inbox", false)]
    [InlineData("Project", false)]
    [InlineData("Project", true)]
    public async Task An_unmarked_copy_that_is_deleted_in_a_later_run_does_not_hide_the_marks(string folder, bool errorAfterDeleting)
    {
        (Outlook.NewIdOnMove, _a.IncludeTrash) = (true, false);
        var first = Outlook.Add("Inbox", "E0", T0);
        var second = Outlook.Copy(first, folder, "E0-copy");
        await _a.RunAsync();
        first.Categorize("Customer");
        second.Fail["SaveAs"] = FakeOutlook.Failed;
        _a.DeleteFromSource = true;
        _a.Wrap = s => new HookedSession(s) { FailsAfterDeleting = errorAfterDeleting };
        await _a.RunAsync();
        _a.Wrap = null;
        Assert.Single(Outlook.Deleted);
        second.Fail.Clear();
        await _a.RunAsync();
        Assert.Equal(2, Outlook.Deleted.Count);
        Assert.Equal(["Customer"], (await ShownAsync()).Categories);
    }

    /// <summary>Two copies with different marks: all of them are shown, and a run that cannot delete does not write the same thing again and again.</summary>
    [Theory]
    [InlineData("Inbox")]
    [InlineData("Project")]
    public async Task Copies_with_different_marks_show_all_of_them_and_are_noted_once(string folder)
    {
        var first = Outlook.Add("Inbox", "E0", T0);
        var second = Outlook.Copy(first, folder, "E0-copy");
        await _a.RunAsync();
        first.Mark(2, "Call");
        first.Categorize("Customer");
        second.Mark(1, "Write");
        second.Categorize("Project");
        _a.DeleteFromSource = true;
        _a.Wrap = s => new HookedSession(s) { AfterExport = (_, _) => throw new System.Runtime.InteropServices.COMException("busy", unchecked((int)0x80004005)) };
        await _a.RunAsync();
        _a.Wrap = s => new HookedSession(s) { KeepsEverything = true };
        for (var run = 0; run < 4; run++) await _a.RunAsync();
        Assert.Empty(Outlook.Deleted);
        Assert.InRange(Notes.Count, 1, 2);
        _a.Wrap = null;
        await _a.RunAsync();
        Assert.Equal(2, Outlook.Deleted.Count);
        Assert.InRange(Notes.Count, 1, 2);
        var shown = await ShownAsync();
        Assert.Equal(["Customer", "Project"], shown.Categories.Order());
        var line = MarksText.Flag(shown);
        Assert.Contains("Call", line);
        Assert.Contains("ompleted", line.Replace("complete", "completed"));
    }

    /// <summary>A single email: marked, moved and unmarked, moved back and marked the same way again. Every step is a new state.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_single_email_that_comes_back_to_an_earlier_folder_shows_its_marks_of_now(bool newIds)
    {
        Outlook.NewIdOnMove = newIds;
        var item = await ArchivedAsync();
        async Task Step(string folder, bool marked)
        {
            if (marked) item.Mark(2, "Follow up"); else item.Mark(0);
            Outlook.Move(item, folder);
            (_a.DeleteFromSource, _a.Wrap) = (true, s => new HookedSession(s) { KeepsEverything = true });
            await _a.RunAsync();
            Assert.Equal(marked, !(await ShownAsync()).IsEmpty);
        }
        await Step("Project", true);
        await Step("Done", false);
        await Step("Project", true);
        await Step("Project", false);
        await Step("Inbox", true);
        Assert.Equal(1, _a.Copies("E0"));
    }

    /// <summary>Done, and thrown away before the next run: the last thing the user did with it is only to be seen in the trash.</summary>
    [Fact]
    public async Task Marks_of_an_email_in_the_trash_are_noted_once()
    {
        Outlook.NewIdOnMove = true;
        var item = await ArchivedAsync();
        item.Mark(1, "Follow up");
        Outlook.Move(item, "Deleted Items");
        for (var run = 0; run < 3; run++) Assert.Equal(0, (await _a.RunAsync()).Summary.Added);
        Assert.Equal(MailMarks.Complete, Assert.Single(Notes).Marks!.Flag);
        Assert.Equal(1, _a.Copies("E0"));
    }

    /// <summary>What the delete pass has moved to the trash is read there again. It was noted before, so there is nothing to say and no further place.</summary>
    [Fact]
    public async Task What_the_program_has_moved_to_the_trash_gets_no_second_note()
    {
        Outlook.NewIdOnMove = true;
        var item = await ArchivedAsync();
        item.Categorize("Customer");
        _a.DeleteFromSource = true;
        for (var run = 0; run < 3; run++) await _a.RunAsync();
        Assert.Single(Notes);
        Assert.DoesNotContain(_a.Store.Journal, e => e.Envelope?.FolderPath == "Deleted Items");
    }
}
