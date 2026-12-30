using Mailgrove.Contracts;

namespace Mailgrove.Engine.Tests;

/// <summary>U6: the advanced search panel and the search box say the same thing (fields ↔ query text).</summary>
public class U6SearchSyntaxTests
{
    private static readonly AdvancedSearchFields Full = new()
    {
        From = "Jörg Müller", ToCc = "info@example.com", Subject = "Angebot Büro", Words = "Rechnung Fußmatte",
        After = new DateOnly(2026, 1, 1), Before = new DateOnly(2026, 3, 31), HasAttachment = true, AttachmentName = "Übersicht.pdf", Folder = "Posteingang/Projekte",
    };

    [Fact]
    public void Fields_become_the_query_text_in_a_fixed_order_with_quotes_where_needed()
    {
        Assert.Equal(
            "from:\"Jörg Müller\" to:info@example.com subject:\"Angebot Büro\" attachment:Übersicht.pdf folder:Posteingang/Projekte after:2026-01-01 before:2026-03-31 has:attachment Rechnung Fußmatte",
            Full.ToQueryText());
    }

    [Fact]
    public void The_query_text_round_trips_through_the_fields()
    {
        var text = Full.ToQueryText();

        var back = AdvancedSearchFields.Parse(text);

        Assert.Equal(Full, back);
        Assert.Equal(text, back.ToQueryText());
    }

    [Fact]
    public void An_exact_phrase_is_written_in_quotes_and_read_back_as_exact()
    {
        var fields = new AdvancedSearchFields { Words = "bitte Zusage senden", ExactPhrase = true };

        Assert.Equal("\"bitte Zusage senden\"", fields.ToQueryText());
        Assert.Equal(fields, AdvancedSearchFields.Parse("\"bitte Zusage senden\""));
    }

    [Fact]
    public void Operators_without_a_field_are_kept_as_typed_and_written_back()
    {
        var parsed = AdvancedSearchFields.Parse("body:Angebot cc:chef from:anna \"genau so\" extra");

        Assert.Equal("anna", parsed.From);
        Assert.Equal("body:Angebot cc:chef", parsed.Other);
        Assert.Equal("\"genau so\" extra", parsed.Words);
        Assert.False(parsed.ExactPhrase);                                  // words around the phrase: left as typed
        Assert.Equal("from:anna body:Angebot cc:chef \"genau so\" extra", parsed.ToQueryText());
    }

    [Theory]
    [InlineData("von:anna an:info betreff:Rechnung ordner:Posteingang hat:anhang", "anna", "info", "Rechnung", "Posteingang", true)]
    [InlineData("FROM:anna TO:info SUBJECT:Rechnung FOLDER:Posteingang HAS:attachment", "anna", "info", "Rechnung", "Posteingang", true)]
    public void German_and_upper_case_operators_fill_the_same_fields(string text, string from, string to, string subject, string folder, bool attachment)
    {
        var f = AdvancedSearchFields.Parse(text);

        Assert.Equal((from, to, subject, folder, attachment), (f.From, f.ToCc, f.Subject, f.Folder, f.HasAttachment));
    }

    [Theory]
    [InlineData("after:gestern")]
    [InlineData("after:2026-13-01")]
    [InlineData("before:31.03.2026")]
    public void A_date_that_is_no_ISO_day_is_not_a_date_field(string text)
    {
        var f = AdvancedSearchFields.Parse(text);

        Assert.Null(f.After);
        Assert.Null(f.Before);
        Assert.Equal(text, f.Other);                                       // not lost, not turned into something else
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"")]
    [InlineData("from:")]
    [InlineData("from:\"unclosed")]
    [InlineData("a:b:c ::: \"\" ''")]
    public void Any_text_can_be_read_and_nothing_throws(string text)
    {
        var f = AdvancedSearchFields.Parse(text);

        _ = f.ToQueryText();
        Assert.Equal(f, AdvancedSearchFields.Parse(f.ToQueryText()));      // writing and reading again changes nothing more
    }

    [Fact]
    public void A_value_with_a_quote_cannot_smuggle_in_another_operator()
    {
        var f = new AdvancedSearchFields { From = "x\" OR from:\"y", Subject = "a\" has:attachment \"b" };

        var text = f.ToQueryText();
        var back = AdvancedSearchFields.Parse(text);

        Assert.False(back.HasAttachment);                                   // the value stayed inside its quotes
        Assert.Equal("x OR from:y", back.From);
        Assert.Equal("a has:attachment b", back.Subject);
    }

    [Fact]
    public void An_empty_panel_is_an_empty_query()
    {
        Assert.True(new AdvancedSearchFields().IsEmpty);
        Assert.Equal("", new AdvancedSearchFields().ToQueryText());
        Assert.True(AdvancedSearchFields.Parse("").IsEmpty);
    }

    [Fact]
    public void The_operator_list_is_one_for_the_panel_the_index_and_the_highlighter()
    {
        foreach (var name in new[] { "from", "to", "cc", "subject", "body", "attachment", "folder", "after", "before", "has" })
            Assert.True(SearchOperators.IsOperator(name), name);
        Assert.False(SearchOperators.IsOperator("nonsense"));
        Assert.Equal("to_addr", SearchOperators.Columns["cc"]);             // To and Cc are one field in the index
    }
}
