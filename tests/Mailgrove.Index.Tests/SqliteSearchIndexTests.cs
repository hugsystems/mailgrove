using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

public class SqliteSearchIndexTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public SqliteSearchIndexTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));

    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    private Task Add(params IndexDocument[] d) => _ix.AddAsync(d, Ct);
    private Task<SearchResult> Q(string text, Func<SearchQuery, SearchQuery>? f = null)
    {
        var q = new SearchQuery { Text = text };
        return _ix.SearchAsync(f?.Invoke(q) ?? q, Ct);
    }

    [Fact]
    public async Task Fts5_Is_Available_And_Wal_Is_On()
    {
        await Add(TestMail.Doc("hallo welt"));
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dir.File("index.db")}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", (string)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task Add_Contains_Get_Remove()
    {
        var d = TestMail.Doc("Inhalt eins", subject: "Eins");
        await Add(d);
        Assert.True(await _ix.ContainsAsync(d.Message.Sha256, Ct));
        var got = await _ix.GetAsync(d.Message.Sha256, Ct);
        Assert.NotNull(got);
        Assert.Equal("Eins", got!.Envelope.Subject);
        Assert.Equal("pack-1", got.PackId);
        Assert.Equal(1000, got.Size);
        Assert.Equal("acc1", got.Envelope.AccountId);

        await _ix.RemoveAsync(d.Message.Sha256, Ct);
        Assert.False(await _ix.ContainsAsync(d.Message.Sha256, Ct));
        Assert.Null(await _ix.GetAsync(d.Message.Sha256, Ct));
        Assert.Empty((await Q("Inhalt")).Hits);
    }

    [Fact]
    public async Task Duplicate_Add_Is_Idempotent()
    {
        var d = TestMail.Doc("einmalig");
        await Add(d); await Add(d);
        Assert.Equal(1, (await Q("einmalig")).TotalCount);
    }

    private static IndexDocument Variant(IndexDocument d, string body, string subject, string pack, string folder = "Posteingang", string attachmentNames = "")
    {
        var e = d.Message.Envelope with { Subject = subject, FolderPath = folder };
        return new IndexDocument(d.Message with { Envelope = e, PackId = pack }, body, attachmentNames);
    }

    [Fact]
    public async Task AddAsync_IsUpsert_SameHashReplacesDocument_AndKeepsLocations()
    {
        var first = TestMail.Doc("erster Inhalt Zebra", subject: "Alt");
        await Add(first);
        await _ix.AddLocationAsync(first.Message.Sha256, TestMail.Env("acc1", "Archiv/2019", itemId: "x"), Ct);

        await Add(Variant(first, "zweiter Inhalt Giraffe", "Neu", "pack-2", attachmentNames: "bild.png"));

        Assert.Equal(0, (await Q("Zebra")).TotalCount);              // old body gone from FTS
        var hit = Assert.Single((await Q("Giraffe")).Hits);          // new body searchable
        Assert.Equal("Neu", hit.Message.Envelope.Subject);
        Assert.Equal("pack-2", hit.Message.PackId);
        Assert.Equal(1, (await Q("bild")).TotalCount);               // attachment names replaced too
        Assert.Equal(1, (await Q("", q => q with { FolderPath = "Archiv/2019" })).TotalCount); // location kept
        Assert.Equal(1, (await Q("", q => q with { FolderPath = "Posteingang" })).TotalCount);
        Assert.Equal(1, (await Q("")).TotalCount);                   // still exactly one message
    }

    [Fact]
    public async Task AddAsync_Upsert_EmptyPackId_KeepsKnownPackId()
    {
        var d = TestMail.Doc("inhalt", subject: "S");
        await Add(d);
        await Add(Variant(d, "inhalt neu", "S", pack: ""));
        Assert.Equal("pack-1", (await _ix.GetAsync(d.Message.Sha256, Ct))!.PackId);
    }

    [Fact]
    public async Task AddAsync_SameHashTwiceInOneBatch_IsOneMessage()
    {
        var d = TestMail.Doc("doppelt");
        await _ix.AddAsync([d, Variant(d, "doppelt aktualisiert", "Betreff", "pack-1")], Ct);
        Assert.Equal(1, (await Q("doppelt")).TotalCount);
        Assert.Equal(1, (await Q("aktualisiert")).TotalCount);
    }

    [Fact]
    public async Task AddLocationAsync_IsIdempotent()
    {
        var d = TestMail.Doc("ortstest");
        await Add(d);
        var env = TestMail.Env("acc2", "Sonstiges", itemId: "5");
        await _ix.AddLocationAsync(d.Message.Sha256, env, Ct);
        await _ix.AddLocationAsync(d.Message.Sha256, env, Ct);
        await _ix.AddLocationAsync(d.Message.Sha256, env, Ct);

        var tree = await _ix.GetFolderTreeAsync(Ct);
        var acc2 = Assert.Single(tree, n => n.AccountId == "acc2");
        Assert.Equal(1, acc2.MessageCount);
        Assert.Equal(1, (await Q("ortstest")).TotalCount);
    }

    [Fact]
    public async Task AddLocationAsync_UnknownHash_IsNoOp()
    {
        await _ix.AddLocationAsync(new string('a', 64), TestMail.Env("acc9", "Nirgends"), Ct);
        Assert.Empty(await _ix.GetFolderTreeAsync(Ct));
        Assert.False(await _ix.ContainsAsync(new string('a', 64), Ct));
    }

    [Fact]
    public async Task Free_Text_Search_Finds_Body_Subject_And_Attachment_Names()
    {
        await Add(TestMail.Doc("im Körper steht Dachbau", subject: "A"),
                  TestMail.Doc("nichts", subject: "Angebot Dachbau"),
                  TestMail.Doc("nichts", subject: "C", attachments: true, attachmentNames: "Rechnung_Dachbau.pdf"),
                  TestMail.Doc("ganz anderes", subject: "D"));
        var r = await Q("dachbau");
        Assert.Equal(3, r.TotalCount);
        Assert.Equal(3, r.Hits.Count);
        Assert.True(r.Elapsed >= TimeSpan.Zero);
    }

    [Fact]
    public async Task Diacritics_Are_Folded()
    {
        await Add(TestMail.Doc("Herr Müller ruft an", subject: "Anruf"));
        Assert.Equal(1, (await Q("muller")).TotalCount);
        Assert.Equal(1, (await Q("Müller")).TotalCount);
        Assert.Equal(1, (await Q("MÜLLER")).TotalCount);
        Assert.Equal(0, (await Q("mueller")).TotalCount); // documented: no transliteration
    }

    [Fact]
    public async Task Phrase_Search()
    {
        await Add(TestMail.Doc("das rote Haus am See"), TestMail.Doc("am See steht ein Haus, rot"));
        Assert.Equal(1, (await Q("\"rote Haus\"")).TotalCount);
        Assert.Equal(1, (await Q("rote Haus See")).TotalCount); // AND semantics: only the first doc has 'rote'
    }

    [Fact]
    public async Task Field_Operators_From_To_Subject()
    {
        await Add(TestMail.Doc("x", subject: "Alpha", from: "Max Müller <max@example.test>", to: ["anna@example.test"]),
                  TestMail.Doc("x", subject: "Beta", from: "Eva <eva@example.test>", to: ["max@example.test"]),
                  TestMail.Doc("Alpha steht nur im Text", subject: "Gamma", from: "z@example.test"));
        Assert.Equal(1, (await Q("from:max")).TotalCount);
        Assert.Equal(1, (await Q("from:max@example.test")).TotalCount);
        Assert.Equal(1, (await Q("to:max@example.test")).TotalCount);
        Assert.Equal(1, (await Q("to:anna")).TotalCount);
        Assert.Equal(1, (await Q("subject:alpha")).TotalCount);          // not the body-only hit
        Assert.Equal(0, (await Q("alpha OR x")).TotalCount); // OR is a plain word (AND semantics), must not throw
        Assert.Equal(1, (await Q("from:\"Max Müller\"")).TotalCount);
        Assert.Equal(1, (await Q("from:muller subject:alpha")).TotalCount);
    }

    [Fact]
    public async Task Has_Attachment_Operator_And_Filter()
    {
        await Add(TestMail.Doc("bericht", attachments: true), TestMail.Doc("bericht", attachments: false));
        Assert.Equal(1, (await Q("bericht has:attachment")).TotalCount);
        Assert.Equal(1, (await Q("has:attachment")).TotalCount);
        Assert.Equal(1, (await Q("bericht", q => q with { HasAttachments = true })).TotalCount);
        Assert.Equal(1, (await Q("bericht", q => q with { HasAttachments = false })).TotalCount);
        Assert.Equal(2, (await Q("bericht")).TotalCount);
    }

    [Fact]
    public async Task Prefix_Search_On_Last_Word_Only()
    {
        await Add(TestMail.Doc("Rechnungsnummer 4711 Dachdecker"));
        Assert.Equal(1, (await Q("rechn")).TotalCount);
        Assert.Equal(1, (await Q("rechnungsnummer dach")).TotalCount);
        Assert.Equal(0, (await Q("rechn dachdecker ")).TotalCount); // trailing space = finished word, no prefix
        Assert.Equal(1, (await Q("rechnungsnummer ")).TotalCount);
        Assert.Equal(1, (await Q("\"rechnungsnummer 4711\"")).TotalCount);
        Assert.Equal(1, (await Q("\"rechnungsnummer 47")).TotalCount); // unclosed phrase while typing: prefix on last word
    }

    [Fact]
    public async Task Hostile_Input_Never_Throws()
    {
        await Add(TestMail.Doc("normal text with c++ and foo-bar and (klammern) AND OR NOT"));
        string[] inputs =
        [
            "\"", "\"\"", "\"unclosed", "(", ")", "((a)", "*", "a*", "NEAR(a b)", "a AND", "OR", "NOT", "-", "--", "^a", "a:b:c",
            "{a b}: c", "col:", "from:", "from:\"", "subject:(", ":", "::", "'", "a'b", "\\", "%", "_", "a OR", "AND OR NOT",
            "foo-bar", "c++", "x\0y", "\u0001", "😀", "from:*", "has:", "has:foo", "\"a\" \"b", "a\"b", "NEAR/3", "+a", "~a",
            new string('a', 5000), string.Join(" ", Enumerable.Repeat("wort", 500)),
        ];
        foreach (var s in inputs)
        {
            var r = await Q(s);
            Assert.NotNull(r);
        }
        Assert.Equal(1, (await Q("foo-bar")).TotalCount);
        Assert.Equal(1, (await Q("(klammern)")).TotalCount);
        Assert.Equal(1, (await Q("c++")).TotalCount);
    }

    [Fact]
    public async Task Empty_Text_Lists_Everything_Newest_First()
    {
        await Add(TestMail.Doc("a", subject: "alt", date: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)),
                  TestMail.Doc("b", subject: "neu", date: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var r = await Q("");
        Assert.Equal(2, r.TotalCount);
        Assert.Equal("neu", r.Hits[0].Message.Envelope.Subject);
        var asc = await Q("", q => q with { Sort = SearchSort.DateAsc });
        Assert.Equal("alt", asc.Hits[0].Message.Envelope.Subject);
    }

    [Fact]
    public async Task Filters_Account_Folder_Date()
    {
        await Add(TestMail.Doc("bericht", account: "a1", folder: "Posteingang", date: new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero)),
                  TestMail.Doc("bericht", account: "a1", folder: "Posteingang/Rechnungen", date: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
                  TestMail.Doc("bericht", account: "a1", folder: "PosteingangXtra", date: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
                  TestMail.Doc("bericht", account: "a2", folder: "Posteingang", date: new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(4, (await Q("bericht")).TotalCount);
        Assert.Equal(3, (await Q("bericht", q => q with { AccountId = "a1" })).TotalCount);
        Assert.Equal(2, (await Q("bericht", q => q with { AccountId = "a1", FolderPath = "Posteingang" })).TotalCount); // itself + subfolder, not "PosteingangXtra"
        Assert.Equal(1, (await Q("bericht", q => q with { FolderPath = "Posteingang/Rechnungen" })).TotalCount);
        Assert.Equal(2, (await Q("bericht", q => q with { From = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) , To = new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero) })).TotalCount);
        Assert.Equal(1, (await Q("", q => q with { To = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero) })).TotalCount);
    }

    [Fact]
    public async Task Folder_Browse_Without_Text_Counts_Each_Message_Once()
    {
        var d = TestMail.Doc("x", account: "a1", folder: "Archiv/A", date: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Add(d, TestMail.Doc("y", account: "a1", folder: "Archiv", date: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
                  TestMail.Doc("z", account: "a2", folder: "Archiv", date: new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)));
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("a1", "Archiv/B", itemId: "dup"), Ct); // same message in 2 subfolders
        var r = await Q("", q => q with { AccountId = "a1", FolderPath = "Archiv" });
        Assert.Equal(2, r.TotalCount);
        Assert.Equal(2, r.Hits.Count);
        Assert.Equal(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero), r.Hits[0].Message.Envelope.Date); // newest first
        var withDate = await Q("", q => q with { AccountId = "a1", FolderPath = "Archiv", From = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero) });
        Assert.Equal(1, withDate.TotalCount);
        var att = await Q("", q => q with { AccountId = "a1", HasAttachments = true });
        Assert.Equal(0, att.TotalCount);
    }

    [Fact]
    public async Task Messages_Without_Date_Sort_Last_And_Are_Excluded_By_Date_Filters()
    {
        var undated = TestMail.Doc("bericht", subject: "ohne");
        undated = undated with { Message = undated.Message with { Envelope = undated.Message.Envelope with { Date = null } } };
        await Add(undated, TestMail.Doc("bericht", subject: "mit", date: new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var all = await Q("bericht");
        Assert.Equal("mit", all.Hits[0].Message.Envelope.Subject);
        Assert.Equal("ohne", all.Hits[1].Message.Envelope.Subject);
        Assert.Null(all.Hits[1].Message.Envelope.Date);
        Assert.Equal(1, (await Q("bericht", q => q with { To = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) })).TotalCount);
    }

    [Fact]
    public async Task Folder_Filter_Treats_Like_Wildcards_Literally()
    {
        await Add(TestMail.Doc("bericht", folder: "100%_Ordner"), TestMail.Doc("bericht", folder: "100xyOrdner"));
        Assert.Equal(1, (await Q("bericht", q => q with { FolderPath = "100%_Ordner" })).TotalCount);
    }

    [Fact]
    public async Task Additional_Location_Is_Found_By_Folder_Filter()
    {
        var d = TestMail.Doc("doppelt", folder: "Posteingang");
        await Add(d);
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("acc1", "Archiv/2019", itemId: "x9"), Ct);
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("acc1", "Archiv/2019", itemId: "x9"), Ct); // idempotent
        Assert.Equal(1, (await Q("doppelt", q => q with { FolderPath = "Archiv" })).TotalCount);
        Assert.Equal(1, (await Q("doppelt")).TotalCount); // one message, two locations
        var tree = await _ix.GetFolderTreeAsync(Ct);
        var acc = Assert.Single(tree);
        Assert.Equal(1, Flatten(acc).Single(n => n.FolderPath == "Archiv/2019").MessageCount);
        Assert.Equal(1, Flatten(acc).Single(n => n.FolderPath == "Posteingang").MessageCount);
    }

    [Fact]
    public async Task Add_Location_For_Unknown_Message_Is_Ignored()
    {
        await _ix.AddLocationAsync(new string('0', 64), TestMail.Env(), Ct);
        Assert.Empty(await _ix.GetFolderTreeAsync(Ct));
    }

    [Fact]
    public async Task Sort_By_Relevance_Puts_Better_Match_First()
    {
        await Add(TestMail.Doc("tisch " + string.Join(" ", Enumerable.Repeat("filler", 80)), subject: "x"),
                  TestMail.Doc("tisch tisch tisch", subject: "tisch"));
        var r = await Q("tisch", q => q with { Sort = SearchSort.Relevance });
        Assert.Equal("tisch", r.Hits[0].Message.Envelope.Subject);
        Assert.True(r.Hits[0].Rank >= r.Hits[1].Rank);
    }

    [Fact]
    public async Task Snippet_Contains_Markers()
    {
        await Add(TestMail.Doc("Der Handwerker kommt am Dienstag wegen der Heizung vorbei."));
        var h = (await Q("heizung")).Hits.Single();
        Assert.Contains(SnippetMarkers.Start + "Heizung" + SnippetMarkers.End, h.Snippet);
    }

    [Fact]
    public async Task Skip_Take_Paging_And_TotalCount()
    {
        var docs = Enumerable.Range(0, 25).Select(i => TestMail.Doc("seite", subject: $"S{i:00}",
            date: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i))).ToArray();
        await Add(docs);
        var p1 = await Q("seite", q => q with { Skip = 0, Take = 10 });
        var p3 = await Q("seite", q => q with { Skip = 20, Take = 10 });
        Assert.Equal(25, p1.TotalCount);
        Assert.Equal(10, p1.Hits.Count);
        Assert.Equal(5, p3.Hits.Count);
        Assert.Equal("S24", p1.Hits[0].Message.Envelope.Subject);
    }

    [Fact]
    public async Task Folder_Tree_Per_Account_With_Counts()
    {
        await Add(TestMail.Doc("a", account: "lima", folder: "Posteingang"),
                  TestMail.Doc("b", account: "lima", folder: "Posteingang"),
                  TestMail.Doc("c", account: "lima", folder: "Posteingang/Rechnungen/2026"),
                  TestMail.Doc("d", account: "pst", folder: "Gesendet"));
        var tree = await _ix.GetFolderTreeAsync(Ct);
        Assert.Equal(2, tree.Count);
        var lima = tree.Single(n => n.AccountId == "lima");
        Assert.Equal(3, lima.MessageCount);
        var inbox = lima.Children.Single(c => c.FolderPath == "Posteingang");
        Assert.Equal(3, inbox.MessageCount);                       // FX1/M6: including subfolders
        var rech = inbox.Children.Single();
        Assert.Equal("Posteingang/Rechnungen", rech.FolderPath);
        Assert.Equal(1, rech.MessageCount);
        Assert.Equal(1, rech.Children.Single().MessageCount);
        Assert.Equal("Posteingang/Rechnungen/2026", rech.Children.Single().FolderPath);
    }

    // ---- FX1 / M6: one counting rule for folders and accounts: mails in this folder incl. subfolders, each mail once

    [Fact]
    public async Task M6_MailInTwoFolders_IsCountedOncePerAccountAndPerCommonParent()
    {
        var d = TestMail.Doc("zwei Orte", account: "lima", folder: "Projekte/Dachbau");
        await Add(d, TestMail.Doc("nur Dach", account: "lima", folder: "Projekte/Dachbau"),
                  TestMail.Doc("nur Sonst", account: "lima", folder: "Projekte/Sonst"),
                  TestMail.Doc("oben", account: "lima", folder: "Posteingang"));
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("lima", "Projekte/Sonst", itemId: "77"), Ct);   // second folder, same parent
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("lima", "Posteingang", itemId: "78"), Ct);      // and a folder elsewhere

        var lima = Assert.Single(await _ix.GetFolderTreeAsync(Ct));
        Assert.Equal(4, lima.MessageCount);                                                                        // 4 mails, not 6 locations
        Assert.Equal(3, lima.Children.Single(c => c.FolderPath == "Projekte").MessageCount);                       // two locations, only Dach, only Sonst
        Assert.Equal(2, Flatten(lima).Single(n => n.FolderPath == "Projekte/Dachbau").MessageCount);
        Assert.Equal(2, Flatten(lima).Single(n => n.FolderPath == "Projekte/Sonst").MessageCount);
        Assert.Equal(2, lima.Children.Single(c => c.FolderPath == "Posteingang").MessageCount);
    }

    [Fact]
    public async Task M6_MailInTwoAccounts_CountsOncePerAccount_AndAllAccountsIsTheUnfilteredList()
    {
        var d = TestMail.Doc("gleiche Mail", account: "a1", folder: "Inbox");
        await Add(d, TestMail.Doc("nur a2", account: "a2", folder: "Inbox"));
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("a2", "Inbox", itemId: "9"), Ct);

        var tree = await _ix.GetFolderTreeAsync(Ct);
        Assert.Equal(1, tree.Single(n => n.AccountId == "a1").MessageCount);
        Assert.Equal(2, tree.Single(n => n.AccountId == "a2").MessageCount);
        Assert.Equal(2, (await Q("")).TotalCount);                                                                 // "All accounts" = distinct mails
        Assert.Equal(3, tree.Sum(n => n.MessageCount));                                                            // the old (wrong) way to add up
    }

    [Fact]
    public async Task M6_EveryTreeCount_EqualsTheSearchTotalOfThatNode()
    {
        var d = TestMail.Doc("x", account: "lima", folder: "A/B/C");
        await Add(d, TestMail.Doc("y", account: "lima", folder: "A/B"), TestMail.Doc("z", account: "lima", folder: "A"),
                  TestMail.Doc("w", account: "pst", folder: "A/B"), TestMail.Doc("v", account: "lima", folder: "A_B"),
                  TestMail.Doc("u", account: "lima", folder: "A-B/Sub"), TestMail.Doc("t", account: "lima", folder: "A0"));
        await _ix.AddLocationAsync(d.Message.Sha256, TestMail.Env("lima", "A", itemId: "5"), Ct);

        foreach (var acc in await _ix.GetFolderTreeAsync(Ct))
            foreach (var node in Flatten(acc))
            {
                var expected = (await _ix.SearchAsync(new SearchQuery
                {
                    AccountId = node.AccountId,
                    FolderPath = node.FolderPath.Length == 0 ? null : node.FolderPath,
                    Take = 0,
                }, Ct)).TotalCount;
                Assert.True(expected == node.MessageCount, $"{node.AccountId}:{node.FolderPath} tree={node.MessageCount} search={expected}");
            }
    }

    [Fact]
    public async Task Remove_Updates_Folder_Tree()
    {
        var d = TestMail.Doc("a", folder: "X");
        await Add(d);
        await _ix.RemoveAsync(d.Message.Sha256, Ct);
        Assert.Empty(await _ix.GetFolderTreeAsync(Ct));
    }

    [Fact]
    public async Task Clear_Empties_Everything_And_Index_Stays_Usable()
    {
        await Add(TestMail.Doc("weg"));
        await _ix.ClearAsync(Ct);
        Assert.Equal(0, (await Q("weg")).TotalCount);
        Assert.Empty(await _ix.GetFolderTreeAsync(Ct));
        await Add(TestMail.Doc("neu"));
        Assert.Equal(1, (await Q("neu")).TotalCount);
    }

    [Fact]
    public async Task Reopen_Keeps_Data()
    {
        var d = TestMail.Doc("persistent");
        await Add(d);
        _ix.Dispose();
        using var ix2 = new SqliteSearchIndex(_dir.File("index.db"));
        Assert.True(await ix2.ContainsAsync(d.Message.Sha256, Ct));
        Assert.Equal(1, (await ix2.SearchAsync(new SearchQuery { Text = "persistent" }, Ct)).TotalCount);
    }

    [Fact]
    public async Task Cancellation_Is_Honoured()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _ix.SearchAsync(new SearchQuery { Text = "a" }, cts.Token));
    }

    [Fact]
    public async Task Large_Batch_In_One_Call()
    {
        var docs = Enumerable.Range(0, 3000).Select(i => TestMail.Doc("batch eintrag " + i)).ToArray();
        await Add(docs);
        Assert.Equal(3000, (await Q("batch")).TotalCount);
    }

    [Fact]
    public async Task IndexDocumentFactory_Builds_From_Parsed_Message()
    {
        var parser = new MessageParser();
        var m = TestMail.Simple("Fabrik", "Text mit Schrauben");
        var b = new MimeKit.BodyBuilder { TextBody = "Text mit Schrauben" };
        b.Attachments.Add("liste.xlsx", new byte[10], MimeKit.ContentType.Parse("application/octet-stream"));
        m.Body = b.ToMessageBody();
        var p = parser.Parse(TestMail.ToStream(m), MessageFormat.Eml);
        var doc = IndexDocumentFactory.Create(new ArchivedMessage(new string('a', 64), 10, p.Envelope, "p1"), p);
        await Add(doc);
        Assert.Equal(1, (await Q("schrauben")).TotalCount);
        Assert.Equal(1, (await Q("liste")).TotalCount);
        Assert.Equal(1, (await Q("has:attachment fabrik")).TotalCount);
    }

    private static IEnumerable<FolderNode> Flatten(FolderNode n) =>
        new[] { n }.Concat(n.Children.SelectMany(Flatten));
}
