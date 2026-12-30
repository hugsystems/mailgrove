using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>U6: the added operators (cc:, body:, attachment:, folder:, before:, after:) in the real FTS5 index, with umlauts and phrases.</summary>
public class U6AdvancedSearchTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public U6AdvancedSearchTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    private async Task<long> Count(string text, Func<SearchQuery, SearchQuery>? f = null)
    {
        var q = new SearchQuery { Text = text };
        return (await _ix.SearchAsync(f?.Invoke(q) ?? q, Ct)).TotalCount;
    }

    private static IndexDocument WithCc(IndexDocument d, params string[] cc) =>
        d with { Message = d.Message with { Envelope = d.Message.Envelope with { Cc = cc } } };

    private async Task Seed()
    {
        await _ix.AddAsync(
        [
            TestMail.Doc("Die Rechnung über die Fußmatte liegt bei.", subject: "Angebot Büro", from: "Jörg Müller <joerg@example.com>",
                to: ["alex.meyer@example.com"], attachments: true, attachmentNames: "Übersicht-2026.pdf", folder: "Posteingang/Projekte",
                date: new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero)),
            WithCc(TestMail.Doc("Treffen am Montag, bitte Zusage senden.", subject: "Einladung", from: "chef@example.com",
                to: ["alex.meyer@example.com"], folder: "Posteingang", date: new DateTimeOffset(2026, 2, 20, 12, 0, 0, TimeSpan.Zero)),
                "Renate Schäfer <renate@example.com>"),
            TestMail.Doc("Nur ein Hallo.", subject: "Hallo Welt", from: "x@example.com", to: ["y@example.com"],
                folder: "Archiv/2020", date: new DateTimeOffset(2026, 3, 30, 12, 0, 0, TimeSpan.Zero)),
        ], Ct);
    }

    [Fact]
    public async Task Body_operator_only_looks_into_the_body()
    {
        await Seed();
        Assert.Equal(1, await Count("body:Fußmatte"));
        Assert.Equal(1, await Count("body:über"));
        Assert.Equal(1, await Count("body:uber"));               // diacritics are folded
    }

    [Fact]
    public async Task Body_operator_does_not_match_the_subject_and_takes_phrases()
    {
        await Seed();
        Assert.Equal(0, await Count("body:Einladung"));           // only in the subject
        Assert.Equal(1, await Count("body:\"bitte Zusage senden\""));
        Assert.Equal(0, await Count("body:\"Zusage bitte\""));    // wrong order
    }

    [Fact]
    public async Task Cc_operator_finds_recipients_with_umlauts()
    {
        await Seed();
        Assert.Equal(1, await Count("cc:Schäfer"));
        Assert.Equal(1, await Count("cc:schafer"));               // diacritics are folded
        Assert.Equal(1, await Count("cc:\"Renate Schäfer\""));
        Assert.Equal(0, await Count("cc:Nobody"));
    }

    [Fact]
    public async Task Attachment_operator_finds_file_names_with_umlauts()
    {
        await Seed();
        Assert.Equal(1, await Count("attachment:Übersicht"));
        Assert.Equal(1, await Count("attachment:ubersicht"));
        Assert.Equal(1, await Count("attachment:\"Übersicht-2026\""));
        Assert.Equal(0, await Count("attachment:Rechnung"));      // the word is in the body, not in an attachment
    }

    [Fact]
    public async Task Folder_operator_matches_folder_subfolders_and_names_anywhere()
    {
        await Seed();
        Assert.Equal(2, await Count("folder:Posteingang"));       // the folder and its subfolder
        Assert.Equal(1, await Count("folder:posteingang/projekte"));
        Assert.Equal(1, await Count("folder:Projekte"));          // a folder of that name below another one
        Assert.Equal(1, await Count("folder:\"Archiv/2020\""));
        Assert.Equal(0, await Count("folder:Gelöscht"));
        Assert.Equal(1, await Count("folder:Posteingang Zusage"));   // combined with words (AND)
    }

    [Fact]
    public async Task Folder_operator_combines_with_the_folder_scope_of_the_tree()
    {
        await Seed();
        Assert.Equal(1, await Count("folder:Projekte", q => q with { AccountId = "acc1" }));
        Assert.Equal(0, await Count("folder:Projekte", q => q with { AccountId = "other" }));
        Assert.Equal(0, await Count("folder:Projekte", q => q with { FolderPath = "Archiv" }));
    }

    [Fact]
    public async Task After_and_before_are_inclusive_ISO_days()
    {
        await Seed();
        Assert.Equal(3, await Count("after:2026-01-01"));
        Assert.Equal(2, await Count("after:2026-02-20"));
        Assert.Equal(1, await Count("after:2026-02-21"));
        Assert.Equal(1, await Count("before:2026-01-10"));
        Assert.Equal(0, await Count("before:2026-01-09"));
        Assert.Equal(1, await Count("after:2026-02-01 before:2026-02-28"));
        Assert.Equal(0, await Count("after:2026-03-01 before:2026-02-01"));
    }

    [Fact]
    public async Task A_bad_date_finds_nothing_and_the_query_dates_are_intersected()
    {
        await Seed();
        Assert.Equal(0, await Count("after:gestern"));                          // showing all mails would look like an answer
        Assert.Equal(0, await Count("after:2026-13-45"));
        // the date range of the query object (the panel before U6) still works, and is narrowed by before:
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeZoneInfo.Local.BaseUtcOffset);
        Assert.Equal(2, await Count("before:2026-02-28", q => q with { From = from }));
        Assert.Equal(1, await Count("after:2026-01-01", q => q with { To = new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeZoneInfo.Local.BaseUtcOffset) }));
    }

    [Fact]
    public async Task All_operators_combine_with_AND()
    {
        await Seed();
        Assert.Equal(1, await Count("from:Müller subject:Büro has:attachment attachment:pdf folder:Projekte after:2026-01-01 before:2026-01-31 Rechnung"));
        Assert.Equal(0, await Count("from:Müller subject:Büro attachment:pdf before:2025-12-31"));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"\"\"")]
    [InlineData("subject:\"a\" OR body:*")]
    [InlineData("NEAR(a b)")]
    [InlineData("body:) OR (")]
    [InlineData("cc:\"x\"\" OR y")]
    [InlineData("attachment:* AND NOT")]
    [InlineData("folder:'; DROP TABLE messages;--")]
    [InlineData("{subject body} : x")]
    [InlineData("^x")]
    [InlineData("before:\"2026-01-01\" OR 1=1")]
    public async Task Hostile_input_never_breaks_the_FTS5_expression(string input)
    {
        await Seed();
        var result = await _ix.SearchAsync(new SearchQuery { Text = input }, Ct);   // must not throw (FTS5 syntax error)
        Assert.True(result.TotalCount >= 0);
        Assert.Equal(3, await Count(""));                                           // nothing was dropped
    }

    [Fact]
    public async Task An_operator_word_in_quotes_is_a_plain_phrase_not_an_operator()
    {
        await Seed();
        Assert.Equal(0, await Count("\"body:Fußmatte\""));
    }
}
