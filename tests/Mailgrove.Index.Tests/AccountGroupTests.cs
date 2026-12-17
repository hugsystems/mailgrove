using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

public class AccountGroupIndexTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public AccountGroupIndexTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    private Task Group(params (string Account, string Group, string Name)[] m) =>
        _ix.SetAccountGroupsAsync(m.Select(x => new AccountGroupMapping(x.Account, x.Group, x.Name)).ToList(), Ct);

    private async Task<long> Count(string text, string? group = null, string? account = null, string? folder = null) =>
        (await _ix.SearchAsync(new SearchQuery { Text = text, AccountGroupId = group, AccountId = account, FolderPath = folder }, Ct)).TotalCount;

    [Fact]
    public async Task GroupedTree_CountsAndFolders()
    {
        var shared = TestMail.Doc("gleiche Mail", account: "imap", folder: "Posteingang");
        var a = TestMail.Doc("nur imap", account: "imap", folder: "Posteingang");
        var b = TestMail.Doc("nur pst", account: "pst", folder: "posteingang");
        var c = TestMail.Doc("archiv", account: "pst", folder: "Archiv/2020");
        await _ix.AddAsync([shared, a, b, c], Ct);
        await _ix.AddLocationAsync(shared.Message.Sha256, shared.Message.Envelope with { AccountId = "pst", FolderPath = "Posteingang", SourceItemId = "pst-1" }, Ct);
        await Group(("imap", "g1", "Konto"), ("pst", "g1", "Konto"));

        var root = Assert.Single(await ((IAccountGrouping)_ix).GetGroupedFolderTreeAsync(Ct));

        Assert.Equal(4, root.MessageCount);                                   // 4 distinct messages
        var inbox = Assert.Single(root.Children, n => n.FolderPath.Equals("Posteingang", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, inbox.MessageCount);                                  // shared (once) + imap + pst
        var archive = Assert.Single(root.Children, n => n.FolderPath == "Archiv");
        Assert.Equal(1, archive.MessageCount);
        Assert.Equal("Archiv/2020", Assert.Single(archive.Children).FolderPath);
        Assert.Equal(2, root.Children.Count);                                 // "Posteingang" and "posteingang" are one folder
    }

    [Fact]
    public async Task UngroupedAccounts_AreTheirOwnGroup()
    {
        await _ix.AddAsync([TestMail.Doc("eins", account: "a"), TestMail.Doc("zwei", account: "b")], Ct);
        await Group(("a", "a", "a"));

        var tree = await ((IAccountGrouping)_ix).GetGroupedFolderTreeAsync(Ct);

        Assert.Equal(["a", "b"], tree.Select(t => t.AccountId).ToArray());
        Assert.All(tree, t => Assert.Equal(1, t.MessageCount));
        Assert.Equal(["a"], tree[0].MemberAccountIds);
    }

    [Fact]
    public async Task Search_ByGroup_FindsAllMembers_AndRespectsFolderAndAccountFilters()
    {
        var shared = TestMail.Doc("wort gemeinsam", account: "imap", folder: "Posteingang");
        await _ix.AddAsync([shared, TestMail.Doc("wort imap", account: "imap", folder: "Archiv"), TestMail.Doc("wort pst", account: "pst", folder: "archiv"),
                            TestMail.Doc("wort fremd", account: "other", folder: "Archiv")], Ct);
        await _ix.AddLocationAsync(shared.Message.Sha256, shared.Message.Envelope with { AccountId = "pst", FolderPath = "Posteingang", SourceItemId = "p" }, Ct);
        await Group(("imap", "g1", "G"), ("pst", "g1", "G"));

        Assert.Equal(3, await Count("wort", group: "g1"));                    // shared counted once
        Assert.Equal(2, await Count("wort", group: "g1", folder: "Archiv"));  // case-insensitive folder union
        Assert.Equal(1, await Count("wort", group: "g1", account: "pst", folder: "Archiv"));
        Assert.Equal(1, await Count("wort", group: "other"));                 // ungrouped account: its own id is the group id
        Assert.Equal(0, await Count("wort", group: "imap"));                  // a grouped account is no group of its own
        Assert.Equal(3, await Count("", group: "g1"));                        // browsing without text
        Assert.Equal(2, await Count("", group: "g1", folder: "archiv"));
    }

    [Fact]
    public async Task SameMailFromTwoSources_IsOneMessage()
    {
        var doc = TestMail.Doc("dopplung", account: "imap");
        await _ix.AddAsync([doc], Ct);
        // second source delivers the identical bytes (same hash): the runner adds a location, never a second document
        await _ix.AddLocationAsync(doc.Message.Sha256, doc.Message.Envelope with { AccountId = "pst", SourceItemId = "x" }, Ct);
        await _ix.AddLocationAsync(doc.Message.Sha256, doc.Message.Envelope with { AccountId = "pst", SourceItemId = "x" }, Ct);   // idempotent
        await Group(("imap", "g", "G"), ("pst", "g", "G"));

        Assert.Equal(1, await Count("dopplung"));
        Assert.Equal(1, await Count("dopplung", group: "g"));
        Assert.Equal(1, (await ((IAccountGrouping)_ix).GetGroupedFolderTreeAsync(Ct)).Single().MessageCount);
    }

    [Fact]
    public async Task Groups_SurviveClear_AndCanBeReplaced()
    {
        await _ix.AddAsync([TestMail.Doc("x", account: "a")], Ct);
        await Group(("a", "g", "G"), ("b", "g", "G"));
        await _ix.ClearAsync(Ct);                                             // rebuild-index starts with Clear
        await _ix.AddAsync([TestMail.Doc("y", account: "a")], Ct);
        Assert.Equal(1, await Count("y", group: "g"));
        await Group();                                                        // mapping removed
        Assert.Equal(0, await Count("y", group: "g"));
        Assert.Equal(1, await Count("y", group: "a"));
    }
}
