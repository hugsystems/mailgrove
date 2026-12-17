using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Sources.Pst;
using MimeKit;
using Xunit;
using XstReader;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Real PST/OST files from java-libpst (Apache-2.0, see TestData/NOTICE.txt):
/// example-2013.ost = 3 mails (2 in "Inbox", 1 in "Sent Items"); dist-list.pst = contacts/calendar only.
/// </summary>
public sealed class PstFileSourceTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", name);

    [Theory]
    [InlineData("Deleted Items", true)]
    [InlineData("deleted items/Alt", true)]
    [InlineData("Gelöschte Elemente", true)]
    [InlineData("Gelöschte Elemente/2019/Rechnungen", true)]
    [InlineData("Inbox/Deleted Items", false)]
    [InlineData("Deleted Items Archiv", false)]
    [InlineData("Inbox", false)]
    public void DeletedItemsFolders_AreRecognised(string path, bool expected) =>
        Assert.Equal(expected, PstFolderFilter.IsDeletedItems(path));

    private static PstFileSource Ost() => new("pst-test", Data("example-2013.ost"));

    [Fact]
    public async Task ReadsMailsFromRealOst_WithEnvelopeFields()
    {
        var all = await Ost().ReadAllAsync(null);
        Assert.Equal(3, all.Count);
        Assert.Equal(["Inbox", "Inbox", "Sent Items"], all.Select(i => i.Envelope.FolderPath).ToArray());
        Assert.All(all, i => Assert.Equal("pst-test", i.Envelope.AccountId));

        var sent = all.Single(i => i.Envelope.FolderPath == "Sent Items").Envelope;
        Assert.Equal("Test 2", sent.Subject);
        Assert.Equal("Bernard Chung <bernard.chung@apogeephysicians.com>", sent.From);

        var items = all.Where(i => i.Envelope.FolderPath == "Inbox").ToList();
        Assert.All(items, i =>
        {
            Assert.Equal(SourceKind.PstFile, i.Envelope.Source);
            Assert.Equal(MessageFormat.Eml, i.Envelope.Format);
            Assert.Equal("Microsoft Outlook Test Message", i.Envelope.Subject);
            Assert.Equal("Microsoft Outlook <arc.test1@apogeephysicians.com>", i.Envelope.From);
            Assert.Single(i.Envelope.To, t => t.EndsWith("<arc.test1@apogeephysicians.com>"));
            Assert.False(i.Envelope.HasAttachments);
        });
        Assert.Contains(items, i => i.Envelope.MessageIdHeader == "<B9.03.22673.84990935@smtp69.gate.dfw1a.rsapps.net>");
        Assert.Contains(items, i => i.Envelope.Date == new DateTimeOffset(2014, 6, 5, 16, 22, 32, TimeSpan.Zero));
        Assert.Equal(2, items.Select(i => i.Envelope.SourceItemId).Distinct().Count());
    }

    [Fact]
    public async Task ExportedEml_IsValidMime_KeepsOriginalHeadersAndBody()
    {
        var items = await Ost().ReadAllAsync(null);
        var item = items.Single(i => i.Envelope.MessageIdHeader!.StartsWith("<B9."));

        using var ms = new MemoryStream(item.Content);
        var mime = await MimeMessage.LoadAsync(ms);

        Assert.Equal("Microsoft Outlook Test Message", mime.Subject);
        Assert.Equal("<B9.03.22673.84990935@smtp69.gate.dfw1a.rsapps.net>", "<" + mime.MessageId + ">");
        Assert.Equal(4, mime.Headers.Count(h => h.Id == HeaderId.Received));            // original transport headers kept
        Assert.Equal("text/html", mime.Body!.ContentType.MimeType);
        var raw = System.Text.Encoding.ASCII.GetString(item.Content);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(raw, "(?im)^Content-Type:"));   // regenerated once
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(raw, "(?im)^MIME-Version:"));
        Assert.DoesNotContain("\n", raw.Replace("\r\n", ""));                                            // CRLF only
        Assert.Single(mime.Headers, h => h.Id == HeaderId.Date);
        Assert.Contains("testing the settings for your account", mime.HtmlBody);
        Assert.Equal("arc.test1@apogeephysicians.com", mime.From.Mailboxes.Single().Address);
    }

    [Fact]
    public async Task Export_IsDeterministic_SoStoreCanDeduplicate()
    {
        var a = await Ost().ReadAllAsync(null);
        var b = await Ost().ReadAllAsync(null);
        for (var i = 0; i < a.Count; i++)
            Assert.Equal(a[i].Content, b[i].Content);
    }

    [Fact]
    public async Task Cursor_ResumesAfterFirstMessage_AndEndsAtEof()
    {
        // Consume only the first message, then "crash".
        var first = Ost();
        string firstId;
        await using (var e = first.EnumerateAsync(null, new SourceFilter(), CancellationToken.None).GetAsyncEnumerator())
        {
            Assert.True(await e.MoveNextAsync());
            firstId = e.Current.Envelope.SourceItemId;
            // Moving on marks the first message as handled.
            Assert.True(await e.MoveNextAsync());
        }
        var cursor = first.CurrentCursor;
        Assert.False(string.IsNullOrEmpty(cursor.State));
        Assert.Equal("pst-test", cursor.AccountId);
        var state = JsonSerializer.Deserialize<JsonElement>(cursor.State);
        Assert.Equal("Inbox", state.GetProperty("folderPath").GetString());
        Assert.Equal(1, state.GetProperty("index").GetInt32());

        var rest = await Ost().EnvelopesAsync(cursor);
        Assert.Equal(2, rest.Count);                       // second Inbox mail + the Sent Items mail
        Assert.DoesNotContain(rest, r => r.SourceItemId == firstId);

        // Full run leaves a cursor from which nothing more is produced.
        var full = Ost();
        await full.EnvelopesAsync(null);
        Assert.Empty(await Ost().EnvelopesAsync(full.CurrentCursor));
    }

    [Fact]
    public async Task OlderThan_FiltersByDate()
    {
        var filter = new SourceFilter { OlderThan = new DateTimeOffset(2014, 5, 1, 0, 0, 0, TimeSpan.Zero) };
        var items = await Ost().EnvelopesAsync(null, filter);
        Assert.Equal(2, items.Count);                      // the June mail is excluded
        Assert.All(items, i => Assert.True(i.Date < new DateTimeOffset(2014, 5, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.DoesNotContain(items, i => i.Date == new DateTimeOffset(2014, 6, 5, 16, 22, 32, TimeSpan.Zero));
    }

    [Fact]
    public async Task ExcludedFolders_AreSkipped()
    {
        var items = await Ost().EnvelopesAsync(null, new SourceFilter { ExcludedFolders = ["Inbox"] });
        Assert.Equal(["Sent Items"], items.Select(i => i.FolderPath).ToArray());
        Assert.Empty(await Ost().EnvelopesAsync(null, new SourceFilter { ExcludedFolders = ["Inbox", "sent items"] }));
    }

    [Fact]
    public async Task ContactsAndCalendarItems_AreNotExported()
    {
        var items = await new PstFileSource("pst-test", Data("dist-list.pst")).EnvelopesAsync(null);
        Assert.Empty(items);
    }

    [Fact]
    public void EmlBuilder_KeepsAttachments_AndIsDeterministic()
    {
        // dist-list.pst has a calendar item with an attachment: not a mail, but good material for the MIME builder.
        using var handle = new XstFileHandle(Data("dist-list.pst"));
        var calendar = PstFileSource.WalkFolders(handle.File.RootFolder, "").Single(f => f.Path == "Calendar").Folder;
        var message = calendar.Messages.Single();
        Assert.True(message.Attachments.Any());

        byte[] Export()
        {
            using var s = PstEmlBuilder.Export(message, "seed");
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        var bytes = Export();
        Assert.Equal(bytes, Export());

        using var parsed = new MemoryStream(bytes);
        var mime = MimeMessage.Load(parsed);
        Assert.Equal("Test appointment", mime.Subject);
        Assert.NotEmpty(mime.Attachments);
        Assert.Contains(mime.BodyParts, p => p is TextPart { ContentType.MediaSubtype: "rtf" });
    }

    [Theory]
    [InlineData("Root - Mailbox/IPM_SUBTREE/Inbox/Testing", "Inbox/Testing")]
    [InlineData("Top of Personal Folders/Sent Items", "Sent Items")]
    [InlineData("Top of Personal Folders", "Top of Personal Folders")]
    [InlineData("Archiv/2019", "Archiv/2019")]
    public void StripTechnicalRoots_RemovesContainerSegments(string input, string expected) =>
        Assert.Equal(expected, PstFileSource.StripTechnicalRoots(input));

    [Fact]
    public async Task MissingFile_FailsWithFileNotFound() =>
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            new PstFileSource("x", Data("does-not-exist.pst")).EnvelopesAsync(null));

    [Fact]
    public async Task RepeatedRuns_DoNotCrashHost_AndReleaseFile()
    {
        // Regression: XstFile.Dispose() used to crash the process via a background clear thread.
        for (var i = 0; i < 5; i++)
            await Ost().EnvelopesAsync(null);
        await Task.Delay(300);   // give any stray library thread time to blow up
        using var exclusive = new FileStream(Data("example-2013.ost"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // file handle is released: exclusive open succeeded
    }

    [Fact]
    public async Task ChangedStructure_WithOldCursor_StartsOverInsteadOfSkippingMails()
    {
        // A PST that keeps growing (running source) may shift its folder numbering. A cursor that no longer fits is not trusted:
        // everything is read again (the store de-duplicates by hash), nothing is skipped and the run does not fail for good.
        var bad = new SourceCursor("pst-test", JsonSerializer.Serialize(new { folderIndex = 0, folderPath = "gone", index = 1 }));
        var all = await Ost().EnvelopesAsync(null);
        var again = await Ost().EnvelopesAsync(bad);
        Assert.Equal(all.Select(e => e.SourceItemId), again.Select(e => e.SourceItemId));
    }
}
