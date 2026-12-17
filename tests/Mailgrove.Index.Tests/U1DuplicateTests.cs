using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>U1: in the address view the same mail from two sources (IMAP .eml and Outlook .msg) is listed once.</summary>
public class U1DuplicateTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset Day = new(2026, 3, 12, 10, 0, 0, TimeSpan.Zero);

    public U1DuplicateTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    private static IndexDocument WithId(string body, string account, string? messageId, DateTimeOffset? date = null, string folder = "Posteingang")
    {
        var d = TestMail.Doc(body, account: account, folder: folder, date: date ?? Day);
        return d with { Message = d.Message with { Envelope = d.Message.Envelope with { MessageIdHeader = messageId } } };
    }

    private Task Group(params (string Account, string Group, string Name)[] m) =>
        _ix.SetAccountGroupsAsync(m.Select(x => new AccountGroupMapping(x.Account, x.Group, x.Name)).ToList(), Ct);

    private async Task<long> Count(string text, bool collapse, string? group = null) =>
        (await _ix.SearchAsync(new SearchQuery { Text = text, AccountGroupId = group, CollapseDuplicates = collapse }, Ct)).TotalCount;

    [Fact]
    public async Task SameMessageIdAndDate_InOneAddress_IsListedOnce_OnlyWhenCollapsing()
    {
        await _ix.AddAsync([WithId("rechnung imap", "imap", "<a@x>"), WithId("rechnung outlook", "outlook", "<a@x>")], Ct);
        await Group(("imap", "addr:me@example.test", "me@example.test"), ("outlook", "addr:me@example.test", "me@example.test"));

        Assert.Equal(2, await Count("rechnung", collapse: false));
        Assert.Equal(1, await Count("rechnung", collapse: true));
        Assert.Equal(1, await Count("rechnung", collapse: true, group: "addr:me@example.test"));
        Assert.Equal(1, await Count("", collapse: true, group: "addr:me@example.test"));   // browsing without text
        var hits = (await _ix.SearchAsync(new SearchQuery { Text = "rechnung", CollapseDuplicates = true }, Ct)).Hits;
        Assert.Single(hits);                                                                 // the list agrees with the count
    }

    [Fact]
    public async Task OtherAddress_OrOtherDate_OrNoMessageId_IsNotAduplicate()
    {
        await _ix.AddAsync([
            WithId("wort eins", "imap", "<a@x>"), WithId("wort zwei", "other", "<a@x>"),                           // other address
            WithId("wort drei", "imap", "<b@x>"), WithId("wort vier", "outlook", "<b@x>", Day.AddDays(1)),         // other date
            WithId("wort fuenf", "imap", null), WithId("wort sechs", "outlook", null),                             // no Message-ID
        ], Ct);
        await Group(("imap", "g", "G"), ("outlook", "g", "G"));   // "other" has no mapping: its own group

        Assert.Equal(6, await Count("wort", collapse: true));
    }

    [Fact]
    public async Task GroupedTree_CountsACollapsedMailOnce()
    {
        await _ix.AddAsync([WithId("a", "imap", "<a@x>"), WithId("b", "outlook", "<a@x>"), WithId("c", "outlook", "<c@x>")], Ct);
        await Group(("imap", "g", "G"), ("outlook", "g", "G"));
        var grouping = (IAccountGrouping)_ix;

        Assert.Equal(3, (await grouping.GetGroupedFolderTreeAsync(false, Ct)).Single().MessageCount);
        var collapsed = Assert.Single(await grouping.GetGroupedFolderTreeAsync(true, Ct));
        Assert.Equal(2, collapsed.MessageCount);
        Assert.Equal(2, Assert.Single(collapsed.Children).MessageCount);
    }
}
