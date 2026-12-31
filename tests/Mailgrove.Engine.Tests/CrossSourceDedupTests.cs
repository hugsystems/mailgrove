using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>The same email from several accounts and PST files is stored once and shown under every source. When in doubt, both copies stay.</summary>
public sealed class CrossSourceDedupTests
{
    private static BenchMail[] Mails() =>
    [
        new("m1"),
        new("m2") { Attachments = [("offer.pdf", "offer content")], Cc = "Cleo Example <cleo@example.com>" },
        new("m3") { Subject = "Grüße aus Köln", Text = "Schöne Grüße\r\nAnna" },
    ];

    /// <summary>The cause of the report: two PST files with the same emails, imported one after the other, and Outlook writes other bytes each time.</summary>
    [Fact]
    public async Task Two_imports_of_the_same_mails_with_other_bytes_are_stored_once_and_shown_under_both()
    {
        using var b = new DedupBench();
        foreach (var (m, i) in Mails().Select((m, i) => (m, i)))
        {
            b.Put("pst-a", "a" + i, m, export: 1, folder: "Inbox");
            b.Put("pst-b", "b" + i, m, export: 2, folder: "Old/Inbox");
        }

        var first = await b.RunAsync("pst-a", import: true);
        var second = await b.RunAsync("pst-b", import: true);

        Assert.Equal((3, 0), (first.Added, first.Duplicates));
        Assert.Equal((0, 3), (second.Added, second.Duplicates));
        var expected = Mails().SelectMany(m => new[] { "pst-a/Inbox", "pst-b/Old/Inbox" }.Select(l => DedupBench.ShaOf(m, 1) + " " + l)).Order().ToList();
        Assert.Equal(expected, b.Visible().Order());
        Assert.Equal(expected, (await b.RebuiltAsync()).Order());              // the further places are in the journal, not only in the index
        Assert.Equal(3, (await b.JournalAsync()).Count(e => e.Type == JournalEventType.Added));
    }

    /// <summary>Versions of one email that share the Message-ID and still are not the same.</summary>
    internal static BenchMail Variant(string what)
    {
        var m = new BenchMail("v") { Attachments = [("offer.pdf", "offer content")] };
        return what switch
        {
            "original" => m,
            "text" => m with { Text = "Text of v, changed later" },
            "attachment content" => m with { Attachments = [("offer.pdf", "offer content 2")] },
            "attachment name" => m with { Attachments = [("offer2.pdf", "offer content")] },
            "attachment removed" => m with { Attachments = [] },
            "recipient" => m with { To = "Cleo Example <cleo@example.com>" },
            "bcc" => m with { Bcc = "Dora Example <dora@example.com>" },
            "sent copy" => m with { Received = false },
            "sent copy with bcc" => m with { Received = false, Bcc = "Dora Example <dora@example.com>" },
            "mailing list" => m with { ListId = "<news.example.com>" },
            "mailing list with footer" => m with { Text = "Text of v\r\n-- \r\nunsubscribe" },
            "sender" => m with { From = "Eva Example <eva@example.com>" },
            "subject" => m with { Subject = "[news] Subject v" },
            "date" => m with { Date = m.Date.AddMinutes(1) },
            "unreadable" => m with { Garbage = true },
            "charset 1" => m with { Attachments = [], Charset = "us-ascii", Text = "Price \u00FE" },
            "charset 2" => m with { Attachments = [], Charset = "us-ascii", Text = "Price \u00FF" },
            "preamble" => m with { Preamble = "Text in front of the parts" },
            "importance" => m with { Importance = "high" },
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
    }

    public static TheoryData<string> OtherVersions => ["text", "attachment content", "attachment name", "attachment removed", "recipient", "bcc", "sent copy", "sent copy with bcc",
        "mailing list", "mailing list with footer", "sender", "subject", "date", "unreadable", "charset 1", "charset 2", "preamble", "importance"];

    [Theory]
    [MemberData(nameof(OtherVersions))]
    public async Task Another_version_with_the_same_message_id_is_stored_as_well(string what)
    {
        foreach (var second in new[] { "pst-b", "pst-a" })                      // from another source, and from the same one
            foreach (var firstIsOriginal in new[] { true, false })
            {
                using var b = new DedupBench();
                b.Put("pst-a", "1", Variant(firstIsOriginal ? "original" : what), 1);
                b.Put(second, "2", Variant(firstIsOriginal ? what : "original"), 2, "Other");
                await b.RunAsync("pst-a");
                if (second != "pst-a") await b.RunAsync(second);

                Assert.Equal(2, b.VisibleMails());
                await b.AssertNothingLostAsync(b.Visible());
                Assert.Equal(b.Visible(), await b.RebuiltAsync());
            }
    }

    /// <summary>Two texts that a careless decoder shows as the same one.</summary>
    [Fact]
    public async Task Two_texts_that_cannot_be_decoded_are_two_emails()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Variant("charset 1"), 1);
        b.Put("pst-b", "1", Variant("charset 2"), 2);
        b.Put("pst-b", "2", Variant("charset 1"), 3, "Other");
        await b.RunAsync("pst-a");
        Assert.Equal((1, 1), await b.RunAsync("pst-b") is var r ? (r.Added, r.Duplicates) : default);
        await b.AssertNothingLostAsync(await b.RebuiltAsync());
    }

    /// <summary>Not the first copy that comes along is taken, but the one with the same content.</summary>
    [Fact]
    public async Task The_copy_with_the_same_content_is_found_among_several_versions()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Variant("sent copy"), 1, "Sent");
        b.Put("pst-a", "2", Variant("text"), 1, "Drafts");
        b.Put("pst-a", "3", Variant("original"), 1);
        b.Put("pst-b", "1", Variant("original"), 2);
        await b.RunAsync("pst-a");
        var second = await b.RunAsync("pst-b");

        Assert.Equal((0, 1), (second.Added, second.Duplicates));
        Assert.Contains(DedupBench.ShaOf(Variant("original"), 1) + " pst-b/Inbox", b.Visible());
    }

    /// <summary>Without a Message-ID the same content is enough, but nothing less.</summary>
    [Theory]
    [MemberData(nameof(OtherVersions))]
    [InlineData("original")]
    public async Task Without_a_message_id_only_the_same_content_is_stored_once(string what)
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Variant("original") with { MessageId = null }, 1);
        b.Put("pst-b", "1", Variant(what) with { MessageId = null }, 2);
        await b.RunAsync("pst-a");
        await b.RunAsync("pst-b");
        Assert.Equal(what == "original" ? 1 : 2, b.VisibleMails());
        await b.AssertNothingLostAsync(b.Visible());
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
    }

    /// <summary>
    /// Several emails with the same sender, second and subject: each one finds the copy with its content, not the first one. Two with the same content in one
    /// folder stay two, in both files, also when everything is read again with other bytes.
    /// </summary>
    [Fact]
    public async Task Several_candidates_without_a_message_id_are_compared_one_by_one()
    {
        using var b = new DedupBench();
        BenchMail Notice(int n) => new BenchMail("notice") { MessageId = null, Text = "Text " + n };
        foreach (var (account, export) in new[] { ("pst-a", 1), ("pst-b", 50) })
            for (var i = 0; i < 6; i++) b.Put(account, account + i, Notice(account == "pst-a" ? i / 2 : (5 - i) / 2), export + i);   // three contents, each twice, in another order
        Assert.Equal((6, 0), await b.RunAsync("pst-a") is var x ? (x.Added, x.Duplicates) : default);
        Assert.Equal((0, 6), await b.RunAsync("pst-b") is var y ? (y.Added, y.Duplicates) : default);
        var visible = b.Visible();
        Assert.Equal((6, 12), (b.VisibleMails(), visible.Count));

        foreach (var account in new[] { "pst-a", "pst-b" })
        {
            b.Reexport(account);
            b.ForgetCursor(account);
            Assert.Equal((0, 6), await b.RunAsync(account) is var z ? (z.Added, z.Duplicates) : default);
        }
        Assert.Equal(visible, b.Visible());
        Assert.Equal(visible, await b.RebuiltAsync());
    }

    /// <summary>An archive from before this version: nothing is known about the content of its emails, so they are read once.</summary>
    [Fact]
    public async Task Mails_archived_by_an_older_version_are_compared_with_the_bytes_in_the_archive()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Mails()[1], 1);
        b.Put("pst-b", "1", Mails()[1], 2);
        await b.RunAsync("pst-a");
        File.Delete(PrintCache.PathFor(b.Local));
        SecondaryDedup.Delete(b.Local);
        Assert.Equal(1, (await b.RunAsync("pst-b")).Duplicates);
        Assert.Equal(1, b.VisibleMails());
    }

    [Fact]
    public async Task When_the_archived_copy_cannot_be_read_both_stay()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Mails()[1], 1);
        b.Put("pst-b", "1", Mails()[1], 2);
        await b.RunAsync("pst-a");
        File.Delete(PrintCache.PathFor(b.Local));
        var pack = Directory.GetFiles(b.PathOf("one"), "*.zip", SearchOption.AllDirectories).Single();
        using (new FileStream(pack, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await using var store = b.OpenStore();
            using var index = b.OpenIndex();
            using var dedup = RunDedup.TryOpen(b.Local, index, store, new Mailgrove.Index.MessageParser(), NullLog.Instance)!;
            var envelope = new MessageEnvelope { AccountId = "pst-b", FolderPath = "Inbox", Source = SourceKind.PstFile, SourceItemId = "1", Format = MessageFormat.Eml, Date = Mails()[1].Date, MessageIdHeader = "<m2@example.com>" };
            Assert.Null(await dedup.TryResolveAsync(new MemoryStream(Mails()[1].Bytes(2)), envelope, new HashSet<string>(), default));
        }
    }

    /// <summary>The keys of older versions name the account. They stay valid, and the file gets its new table without losing them.</summary>
    [Fact]
    public void Keys_of_an_older_dedup_db_stay_valid()
    {
        using var dir = new TempDir();
        var e = new MessageEnvelope { AccountId = "x", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml, Date = Mails()[0].Date, From = "a", MessageIdHeader = "<old@example.com>" };
        using (var db = new SecondaryDedup(dir.Path)) db.Record(e, 5000, "sha-old");
        using (var c = new SqliteConnection($"Data Source={SecondaryDedup.PathFor(dir.Path)};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE hidden";                              // as version 1.3.0 leaves it
            cmd.ExecuteNonQuery();
        }
        using var reopened = new SecondaryDedup(dir.Path);
        Assert.Equal("sha-old", reopened.Find(e, 5100));
        Assert.Null(reopened.SurvivorOf("sha-old"));
        reopened.SetHidden([("sha-old", "sha-new"), ("sha-new", "sha-newest")]);
        Assert.Equal("sha-newest", reopened.SurvivorOf("sha-old"));
        reopened.SetHidden([("sha-newest", "sha-old")]);                        // a circle in a damaged file ends as "not known"
        Assert.Null(reopened.SurvivorOf("sha-old"));
    }

    /// <summary>Outlook hands out the newest item in every run: that must not write a journal entry every hour.</summary>
    [Fact]
    public async Task An_item_that_is_read_again_adds_nothing_to_the_journal()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Mails()[0], 1);
        await b.RunAsync("pst-a");
        b.Put("pst-b", "1", Mails()[0], 2);
        await b.RunAsync("pst-b");
        var events = (await b.JournalAsync()).Count;
        for (var n = 0; n < 3; n++)
        {
            b.Reexport("pst-b");
            b.ForgetCursor("pst-b");
            Assert.Equal((0, 1), await b.RunAsync("pst-b") is var r ? (r.Added, r.Duplicates) : default);
        }
        Assert.Equal(events, (await b.JournalAsync()).Count);
        Assert.Equal(b.Visible(), await b.RebuiltAsync());
    }

    /// <summary>In the trash of one account, archived from another one: it was shown under this account so far and still is.</summary>
    [Fact]
    public async Task A_mail_in_the_trash_that_only_another_account_has_is_shown_under_this_one()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Mails()[0], 1);
        b.Put("pst-b", "1", Mails()[0], 2, "Trash");
        await b.RunAsync("pst-a");
        await b.RunAsync("pst-b");
        Assert.Contains(DedupBench.ShaOf(Mails()[0], 1) + " pst-b/Trash", b.Visible());
        b.Put("pst-b", "2", Mails()[0], 3, "Trash");                           // now this account has it: skipped as before
        Assert.Equal(1, (await b.RunAsync("pst-b")).TrashSkipped);
    }

    /// <summary>Deleting in the source needs the same proof as before, for the copy that is in the archive.</summary>
    [Fact]
    public async Task A_duplicate_is_deleted_in_the_source_only_when_the_stored_copy_is_confirmed()
    {
        using var b = new DedupBench(("one", true), ("two", true));
        b.Put("pst-a", "1", Mails()[1], 1);
        b.Put("pst-b", "7", Mails()[1], 2);
        await b.RunAsync("pst-a");
        await b.RunAsync("pst-b");

        Directory.Move(b.PathOf("two"), b.PathOf("two-away"));
        Assert.Equal(0, (await b.RunAsync("pst-b", deleteAfterDays: 30)).Deleted);
        Directory.Move(b.PathOf("two-away"), b.PathOf("two"));

        // Damaged: the length is right, the content is not.
        var pack = Directory.GetFiles(b.PathOf("two"), "*.zip", SearchOption.AllDirectories).Single();
        var intact = File.ReadAllBytes(pack);
        var broken = intact.ToArray();
        for (var i = 60; i < 200; i++) broken[i] ^= 0x55;
        File.WriteAllBytes(pack, broken);
        Assert.Equal(0, (await b.RunAsync("pst-b", deleteAfterDays: 30)).Deleted);
        Assert.Single(b.Mailboxes["pst-b"]);

        await b.RunAsync("pst-b");                                             // the damaged copy is replaced from the other location
        var run = await b.RunAsync("pst-b", deleteAfterDays: 30);
        Assert.Equal(1, run.Deleted);
        var asked = Assert.Single(b.LastSource!.Deleted);
        Assert.Equal(("pst-b", "Inbox", "7", Mails()[1].Date), (asked.AccountId, asked.FolderPath, asked.SourceItemId, asked.Date));
        await b.AssertNothingLostAsync(b.Visible());
    }

    /// <summary>The source compares its item with the archive before it deletes. The copy came from another mailbox and arrived at another second.</summary>
    [Fact]
    public async Task The_source_is_asked_with_the_date_of_its_own_item()
    {
        using var b = new DedupBench();
        b.Put("pst-a", "1", Mails()[0], 1);
        b.Put("pst-b", "7", Mails()[0], 2);
        b.ReceivedLater["pst-b"] = TimeSpan.FromSeconds(42);
        await b.RunAsync("pst-a");
        Assert.Equal(1, (await b.RunAsync("pst-b")).Duplicates);
        await b.RunAsync("pst-b", deleteAfterDays: 30);
        Assert.Equal(Mails()[0].Date.AddSeconds(42), Assert.Single(b.LastSource!.Deleted).Date);
    }
}
