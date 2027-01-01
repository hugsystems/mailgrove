using System.Text;
using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Index.Tests;

/// <summary>An email is found by the address it was delivered to, with the search there is: as a word, or with to:.</summary>
public sealed class DeliverySearchTests : IDisposable
{
    private readonly TempDir _dir = new();
    private SqliteSearchIndex _index;
    public DeliverySearchTests() => _index = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _index.Dispose(); _dir.Dispose(); }

    private async Task<long> FoundAsync(string text) => (await _index.SearchAsync(new SearchQuery { Text = text }, default)).TotalCount;
    private static MessageEnvelope At(string folder, params string[] to) => TestMail.Env("acc1", folder, itemId: folder) with { DeliveredTo = to.Length == 0 ? null : to };

    [Fact]
    public async Task A_noted_address_is_found_and_nothing_else_changes()
    {
        var mail = TestMail.Doc("Hello", subject: "Offer");
        await _index.AddAsync([mail, TestMail.Doc("other")], default);
        await _index.AddLocationAsync(mail.Message.Sha256, At("Old", "sales-team@example.test", "Büro <@"), default);
        await _index.AddLocationAsync(mail.Message.Sha256, At("New", "SALES-team@example.test", "office@example.test"), default);
        foreach (var text in new[] { "to:sales-team@example.test", "sales-team@example.test", "cc:office", "an:sales", "to:\"sales-team@example.test\"", "office@example.test subject:offer", "to:buro" })
            Assert.Equal(1, await FoundAsync(text));
        foreach (var text in new[] { "from:sales", "subject:office", "body:office", "to:sales-other@example.test" }) Assert.Equal(0, await FoundAsync(text));
        Assert.Equal((1, 1), (await FoundAsync("Hello"), await FoundAsync("subject:offer")));
        var hit = (await _index.SearchAsync(new SearchQuery { Text = "to:office@example.test" }, default)).Hits.Single();
        Assert.Contains("office", hit.Snippet.Replace(SnippetMarkers.Start.ToString(), "").Replace(SnippetMarkers.End.ToString(), ""));
        Assert.Equal(mail.Message.Envelope.To, hit.Message.Envelope.To);        // the recipients of the email stay what they are
    }

    /// <summary>The document is written again (a stopped run), and removed.</summary>
    [Fact]
    public async Task It_stays_when_the_document_is_written_again_and_goes_with_it()
    {
        var mail = TestMail.Doc("Hello");
        await _index.AddAsync([mail], default);
        await _index.AddLocationAsync(mail.Message.Sha256, At("Old", "sales@example.test"), default);
        await _index.AddAsync([mail], default);
        Assert.Equal(1, await FoundAsync("to:sales@example.test"));
        await _index.RemoveAsync(mail.Message.Sha256, default);
        Assert.Equal(0, await FoundAsync("sales"));
        using (var c = new SqliteConnection($"Data Source={_dir.File("index.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM deliveries";
            Assert.Equal(0L, cmd.ExecuteScalar());
        }
        await _index.AddAsync([mail], default);
        Assert.Equal(0, await FoundAsync("sales"));
        Assert.Empty(await _index.GetDeliveredToAsync(mail.Message.Sha256, "acc1", default));
        await _index.AddAsync([mail with { Message = mail.Message with { Sha256 = new string('b', 64), Envelope = At("Old", "sales@example.test") } }], default);
        Assert.Equal(1, await FoundAsync("sales"));
    }

    /// <summary>What the headers of the file itself say comes from the parser, for both kinds of files.</summary>
    [Fact]
    public void The_parser_reads_the_addresses_of_the_file()
    {
        var eml = Encoding.ASCII.GetBytes("X-Original-To: alias@example.test\r\nDelivered-To: box@example.test\r\nFrom: a@example.test\r\nTo: list@example.test\r\nSubject: s\r\n\r\ntext\r\n");
        var parsed = new MessageParser().Parse(new MemoryStream(eml), MessageFormat.Eml);
        Assert.Equal(["alias@example.test", "box@example.test"], parsed.DeliveredTo);
        Assert.Equal(["alias@example.test", "box@example.test"], IndexDocumentFactory.Create(new ArchivedMessage(new string('a', 64), 1, parsed.Envelope, ""), parsed).DeliveredTo);
        Assert.Equal(["alias@example.test"], MsgPrintTests.ParsedWithHeaders("Received: from a by b\r\nX-Original-To:\r\n <alias@example.test>\r\n").DeliveredTo);
        Assert.Empty(MsgPrintTests.ParsedWithHeaders(null).DeliveredTo);
    }

    [Fact]
    public async Task The_address_of_the_file_is_found_and_not_written_twice()
    {
        var mail = TestMail.Doc("Hello");
        var env = mail.Message.Envelope with { To = ["Info Desk <info@example.test>"] };
        await _index.AddAsync([mail with { Message = mail.Message with { Envelope = env }, DeliveredTo = ["INFO@example.test", "alias@example.test", "fo@example.test"] }], default);
        await _index.AddLocationAsync(mail.Message.Sha256, At("Old", "alias@example.test"), default);
        foreach (var text in new[] { "to:alias@example.test", "to:info@example.test", "to:fo@example.test" }) Assert.Equal(1, await FoundAsync(text));
        Assert.Empty(await _index.GetDeliveredToAsync(mail.Message.Sha256, "acc1", default) is { Count: 1 } noted && noted[0] == "alias@example.test" ? [] : new[] { "wrong" });
        using var c = new SqliteConnection($"Data Source={_dir.File("index.db")}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT to_addr FROM fts";
        Assert.Equal("Info Desk <info@example.test>\nalias@example.test\nfo@example.test", cmd.ExecuteScalar());
    }

    /// <summary>A file of an earlier version: it opens as it is, nothing is made again, and its emails are found as before. New addresses are found.</summary>
    [Fact]
    public async Task An_index_of_an_earlier_version_is_used_as_it_is()
    {
        var mail = TestMail.Doc("Hello");
        await _index.AddAsync([mail], default);
        _index.Dispose();
        SqliteConnection.ClearAllPools();
        using (var c = new SqliteConnection($"Data Source={_dir.File("index.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE deliveries; DROP TABLE marks";
            cmd.ExecuteNonQuery();
        }
        _index = new SqliteSearchIndex(_dir.File("index.db"));
        Assert.False(_index.RecoveredFromCorruption);
        Assert.Equal(1, await FoundAsync("Hello"));
        await _index.AddLocationAsync(mail.Message.Sha256, At("Old", "sales@example.test"), default);
        Assert.Equal(1, await FoundAsync("to:sales@example.test"));
    }
}
