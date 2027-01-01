using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine.InMemory;
using Mailgrove.Localization;
using Xunit;

namespace Mailgrove.App.Tests;

/// <summary>The reading pane shows what an email was marked with in Outlook, and no row for one without marks.</summary>
public class MarksDisplayTests
{
    private sealed class MarkedParser(MailMarks inFile) : IMessageParser, IMessageComparer
    {
        public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) => new() { Envelope = knownEnvelope!, TextBody = "text" };
        public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => new("<p>text</p>", 0);
        public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct) => Task.CompletedTask;
        public ContentPrint Print(Stream raw, MessageFormat format) => new("", "") { Marks = inFile };
    }

    private static async Task<ReadingPaneViewModel> ShowAsync(MailMarks inFile, MailMarks? noted, MessageFormat format = MessageFormat.Msg)
    {
        var (store, index) = (new InMemoryArchiveStore(), new InMemorySearchIndex());
        var env = new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = format, Subject = "s", From = "x" };
        var put = await store.PutAsync(env, new MemoryStream([1]), default);
        var message = new ArchivedMessage(put.Sha256, 1, env, "");
        await index.AddAsync([new IndexDocument(message, "", "")], default);
        if (noted is not null) await index.SetMarksAsync(put.Sha256, "a", "Inbox", noted, default);
        var pane = new ReadingPaneViewModel(store, new MarkedParser(inFile), new RecordingLauncher(), index);
        await pane.LoadAsync(new MessageListItem(new SearchHit(message, "", 0)));
        Assert.Null(pane.ErrorText);
        return pane;
    }

    [Theory]
    [InlineData("en", "Follow up · due 1/15/2027")]
    [InlineData("de", "Zur Nachverfolgung · fällig am 15.01.2027")]
    public async Task Flag_and_categories_of_the_last_note_are_shown(string language, string expected)
    {
        using var _ = Loc.Scope(language);
        var pane = await ShowAsync(new MailMarks { Categories = ["old"] }, new MailMarks { Flag = MailMarks.Flagged, Due = "2027-01-15", Categories = ["Customer", "Project"] });
        Assert.Equal((expected, "Customer, Project"), (pane.FlagText, pane.CategoriesText));
    }

    [Fact]
    public async Task Without_a_note_the_file_says_it_and_without_marks_there_is_nothing()
    {
        Assert.Equal("old", (await ShowAsync(new MailMarks { Categories = ["old"] }, null)).CategoriesText);
        foreach (var pane in new[] { await ShowAsync(MailMarks.None, null), await ShowAsync(new MailMarks { Flag = MailMarks.Flagged }, MailMarks.None), await ShowAsync(new MailMarks { Categories = ["x"] }, null, MessageFormat.Eml) })
            Assert.Equal(("", ""), (pane.FlagText, pane.CategoriesText));
    }
}
