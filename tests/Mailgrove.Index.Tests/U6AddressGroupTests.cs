using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>U6: an account (an import) can be in several address groups; the address view lists it under each address.</summary>
public class U6AddressGroupTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public U6AddressGroupTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    private Task Group(params (string Account, string Group, string Name)[] m) =>
        _ix.SetAccountGroupsAsync(m.Select(x => new AccountGroupMapping(x.Account, x.Group, x.Name)).ToList(), Ct);

    private async Task<long> Count(string? group = null, string? account = null, bool collapse = false) =>
        (await _ix.SearchAsync(new SearchQuery { AccountGroupId = group, AccountId = account, CollapseDuplicates = collapse }, Ct)).TotalCount;

    private static IndexDocument WithId(IndexDocument d, string id) =>
        d with { Message = d.Message with { Envelope = d.Message.Envelope with { MessageIdHeader = id } } };

    private async Task Seed()
    {
        var day = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
        // the same mail (Message-ID and date) once from the IMAP account and once from the import, with different bytes
        var dup1 = WithId(TestMail.Doc("gleiche Mail, imap", account: "imap", folder: "Posteingang", date: day), "m1@example.com");
        var dup2 = WithId(TestMail.Doc("gleiche Mail, import", account: "imp", folder: "Posteingang/Alt", date: day), "m1@example.com");
        await _ix.AddAsync(
        [
            dup1, dup2,
            TestMail.Doc("nur imap", account: "imap", folder: "Posteingang"),
            TestMail.Doc("nur import", account: "imp", folder: "Posteingang/Alt"),
            TestMail.Doc("zweite im import", account: "imp", folder: "Gesendet"),
        ], Ct);
    }

    [Fact]
    public async Task An_account_in_two_groups_is_counted_in_both()
    {
        await Seed();
        await Group(("imap", "addr:alex.meyer@example.com", "alex.meyer@example.com"),
                    ("imp", "addr:alex.meyer@example.com", "alex.meyer@example.com"),
                    ("imp", "addr:a.meyer@example.org", "a.meyer@example.org"));

        var totals = await ((IAccountGrouping)_ix).GetGroupTotalsAsync(false, Ct);

        var main = Assert.Single(totals, n => n.AccountId == "addr:alex.meyer@example.com");
        var alias = Assert.Single(totals, n => n.AccountId == "addr:a.meyer@example.org");
        Assert.Equal(5, main.MessageCount);                    // IMAP: 2, import: 3
        Assert.Equal(["imap", "imp"], main.MemberAccountIds!.OrderBy(x => x));
        Assert.Equal(["imp"], alias.MemberAccountIds);
        Assert.Equal(3, alias.MessageCount);                   // the import's own mails; they are not split per email
        Assert.Empty(main.Children);                           // roots only: the folders come per source
        Assert.Equal(2, totals.Count);
    }

    [Fact]
    public async Task Searching_a_group_finds_the_mails_of_all_its_accounts_and_a_second_group_of_the_same_account_too()
    {
        await Seed();
        await Group(("imap", "addr:a", "a"), ("imp", "addr:a", "a"), ("imp", "addr:b", "b"));

        Assert.Equal(5, await Count(group: "addr:a"));
        Assert.Equal(3, await Count(group: "addr:b"));
        Assert.Equal(3, await Count(account: "imp"));
    }

    [Fact]
    public async Task Duplicates_collapse_inside_every_group_that_has_both_sources()
    {
        await Seed();
        await Group(("imap", "addr:a", "a"), ("imp", "addr:a", "a"), ("imp", "addr:b", "b"));

        // the same mail from the IMAP account and the import counts once in address a (both sources are in it); address b only has the import
        var all = await ((IAccountGrouping)_ix).GetGroupTotalsAsync(true, Ct);
        Assert.Equal(4, Assert.Single(all, n => n.AccountId == "addr:a").MessageCount);
        Assert.Equal(3, Assert.Single(all, n => n.AccountId == "addr:b").MessageCount);
        Assert.Equal(4, await Count(group: "addr:a", collapse: true));
        Assert.Equal(3, await Count(group: "addr:b", collapse: true));
        Assert.Equal(4, await Count(collapse: true));
    }

    [Fact]
    public async Task Old_indexes_with_one_group_per_account_are_migrated_by_the_next_assignment()
    {
        await Seed();
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dir.File("index.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE account_groups; CREATE TABLE account_groups (account_id TEXT PRIMARY KEY, group_id TEXT NOT NULL, group_name TEXT NOT NULL) WITHOUT ROWID;";
            cmd.ExecuteNonQuery();
        }

        await Group(("imp", "addr:a", "a"), ("imp", "addr:b", "b"));

        Assert.Equal(3, await Count(group: "addr:a"));
        Assert.Equal(3, await Count(group: "addr:b"));
    }
}
