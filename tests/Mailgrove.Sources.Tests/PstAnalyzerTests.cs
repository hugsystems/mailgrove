using Mailgrove.Sources.Pst;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>U1: the analysis before an import (mails, size, folders, speed of a quick sample read). Real test OST, see TestData/NOTICE.txt.</summary>
public sealed class PstAnalyzerTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", name);

    [Fact]
    public async Task Analysis_CountsMailsFoldersAndSize_AndMeasuresASample()
    {
        var path = Data("example-2013.ost");

        var a = await PstAnalyzer.AnalyzeAsync(path, sampleSize: 10, CancellationToken.None);

        Assert.Equal(3, a.MailCount);
        Assert.Equal(2, a.FolderCount);                       // Inbox, Sent Items
        Assert.Equal(new FileInfo(path).Length, a.TotalBytes);
        Assert.Equal(3, a.SampleCount);                       // fewer mails than the sample size: all of them
        Assert.True(a.SampleElapsed > TimeSpan.Zero);
    }

    [Fact]
    public async Task Analysis_CountsSendersOfTheSentFolderAndRecipientsOfTheOthers_AsCleanAddresses()
    {
        var a = await PstAnalyzer.AnalyzeAsync(Data("example-2013.ost"), sampleSize: 10, CancellationToken.None);

        var e = a.Evidence!;
        Assert.NotNull(e);
        Assert.Equal(3, e.SentItems + e.ReceivedItems);                      // every mail was looked at once
        Assert.True(e.SentItems >= 1 && e.ReceivedItems >= 1);               // the file has an Inbox and a Sent Items folder
        // only usable addresses: lower case, with an '@', no Exchange legacy DN
        Assert.All(e.SentSenders.Keys.Concat(e.ReceivedRecipients.Keys), k => { Assert.Contains('@', k); Assert.Equal(k.ToLowerInvariant(), k); Assert.DoesNotContain('/', k); });
        Assert.All(e.SentSenders.Values.Concat(e.ReceivedRecipients.Values), n => Assert.True(n >= 1));
    }

    [Theory]
    [InlineData("Sent Items", true)]
    [InlineData("Gesendete Elemente", true)]
    [InlineData("Inbox/Gesendet", true)]
    [InlineData("Archiv/Sent/2019", true)]
    [InlineData("Inbox", false)]
    [InlineData("Sentinel", false)]
    public void SentFolders_AreRecognizedByTheirName(string path, bool sent) =>
        Assert.Equal(sent, Mailgrove.Sources.Pst.PstFolderFilter.IsSentItems(path));

    [Fact]
    public async Task Analysis_SampleIsCapped()
    {
        var a = await PstAnalyzer.AnalyzeAsync(Data("example-2013.ost"), sampleSize: 2, CancellationToken.None);

        Assert.Equal(3, a.MailCount);
        Assert.Equal(2, a.SampleCount);
    }

    [Fact]
    public async Task Analysis_PstWithoutMails_IsEmpty()
    {
        var a = await PstAnalyzer.AnalyzeAsync(Data("dist-list.pst"), sampleSize: 10, CancellationToken.None);   // contacts and calendar only

        Assert.Equal(0, a.MailCount);
        Assert.Equal(0, a.SampleCount);
    }

    [Fact]
    public async Task Analysis_MissingFile_Throws() =>
        await Assert.ThrowsAsync<FileNotFoundException>(() => PstAnalyzer.AnalyzeAsync(Data("gibt-es-nicht.pst"), 10, CancellationToken.None));

    [Fact]
    public async Task Analysis_Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PstAnalyzer.AnalyzeAsync(Data("example-2013.ost"), 10, cts.Token));
    }
}
