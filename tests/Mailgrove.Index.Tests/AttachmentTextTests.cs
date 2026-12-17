using System.IO.Compression;
using System.Text;
using Mailgrove.Contracts;
using MimeKit;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Mailgrove.Index.Tests;

public class AttachmentTextExtractorTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static string Ex(string name, byte[] data, int max = 100_000) => AttachmentTextExtractor.Extract(name, null, data, max, Ct);

    private static byte[] Zip(params (string Name, string Xml)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, xml) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
        return ms.ToArray();
    }

    private static byte[] Pdf(string text)
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        b.AddPage(595, 842).AddText(text, 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        return b.Build();
    }

    [Fact]
    public void Txt_Utf8_Utf16_And_Windows1252_Are_Decoded()
    {
        Assert.Contains("Zahnbürste", Ex("a.txt", Encoding.UTF8.GetBytes("Eine Zahnbürste")));
        Assert.Contains("Zahnbürste", Ex("a.txt", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Zahnbürste")).ToArray()));
        Assert.Contains("Zahnbürste", Ex("a.txt", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("Zahnbürste")).ToArray()));
        Assert.Contains("Zahnbürste", Ex("a.txt", Encoding.GetEncoding(1252).GetBytes("Zahnbürste")));
    }

    [Fact]
    public void Csv_And_Html_Give_Text_Without_Markup()
    {
        Assert.Contains("Müller", Ex("t.csv", Encoding.UTF8.GetBytes("Name;Ort\nMüller;Köln")));
        var html = Ex("a.html", Encoding.UTF8.GetBytes("<html><head><style>.x{}</style></head><body><p>Hallo <b>Welt</b></p><script>boese()</script></body></html>"));
        Assert.Contains("Hallo", html);
        Assert.Contains("Welt", html);
        Assert.DoesNotContain("boese", html);
        Assert.DoesNotContain("<b>", html);
    }

    [Fact]
    public void Pdf_Text_Is_Extracted()
    {
        Assert.Contains("Zahnbuerste", Ex("rechnung.pdf", Pdf("Rechnung Zahnbuerste 42")));
    }

    [Fact]
    public void Docx_Xlsx_Pptx_Text_Is_Extracted()
    {
        const string w = "xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'";
        var docx = Zip(("word/document.xml", $"<w:document {w}><w:body><w:p><w:r><w:t>Erste</w:t></w:r><w:r><w:t xml:space='preserve'> Zeile</w:t></w:r></w:p><w:p><w:r><w:t>Zahnbürste</w:t></w:r></w:p></w:body></w:document>"));
        var d = Ex("a.docx", docx);
        Assert.Contains("Erste Zeile", d);
        Assert.Contains("Zahnbürste", d);

        const string s = "xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'";
        var xlsx = Zip(
            ("xl/sharedStrings.xml", $"<sst {s}><si><t>Artikel</t></si><si><r><t>Zahn</t></r><r><t>bürste</t></r></si></sst>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet {s}><sheetData><row><c t='s'><v>0</v></c><c t='inlineStr'><is><t>Inline Text</t></is></c><c><v>12345</v></c></row></sheetData></worksheet>"));
        var x = Ex("a.xlsx", xlsx);
        Assert.Contains("Artikel", x);
        Assert.Contains("Inline Text", x);
        Assert.DoesNotContain("12345", x);   // numbers are not text cells

        const string p = "xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main'";
        var pptx = Zip(
            ("ppt/slides/slide2.xml", $"<p:sld {p}><a:p><a:r><a:t>Folie zwei</a:t></a:r></a:p></p:sld>"),
            ("ppt/slides/slide1.xml", $"<p:sld {p}><a:p><a:r><a:t>Folie eins</a:t></a:r></a:p></p:sld>"));
        var t = Ex("a.pptx", pptx);
        Assert.True(t.IndexOf("Folie eins", StringComparison.Ordinal) < t.IndexOf("Folie zwei", StringComparison.Ordinal));
    }

    [Fact]
    public void Adjacent_Runs_Are_Not_Skipped()
    {
        const string w = "xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'";
        var docx = Zip(("word/document.xml", $"<w:document {w}><w:p><w:t>eins</w:t><w:t>zwei</w:t><w:t>drei</w:t></w:p></w:document>"));
        var d = Ex("a.docx", docx);
        Assert.Contains("eins", d); Assert.Contains("zwei", d); Assert.Contains("drei", d);
    }

    [Fact]
    public void Unsupported_Types_Give_Nothing_And_Broken_Files_Throw()
    {
        Assert.Equal("", Ex("bild.png", [1, 2, 3]));
        Assert.Equal("", Ex("archiv.zip", [1, 2, 3]));
        Assert.ThrowsAny<Exception>(() => Ex("kaputt.pdf", Encoding.ASCII.GetBytes("%PDF-1.4 das ist kein PDF")));
        Assert.ThrowsAny<Exception>(() => Ex("kaputt.docx", [1, 2, 3, 4, 5]));
    }

    [Fact]
    public void Size_And_Text_Limits_Apply()
    {
        Assert.Throws<InvalidDataException>(() => Ex("gross.txt", new byte[(int)AttachmentTextExtractor.MaxAttachmentBytes + 1]));
        var big = Ex("a.txt", Encoding.UTF8.GetBytes(new string('x', 5000)), max: 100);
        Assert.Equal(100, big.Length);
    }

    [Fact]
    public void Xml_Bomb_And_Dtd_Are_Rejected()
    {
        var evil = Zip(("word/document.xml", "<!DOCTYPE d [<!ENTITY a 'aaaa'>]><d>&a;</d>"));
        Assert.ThrowsAny<Exception>(() => Ex("a.docx", evil));
    }
}

public class MessageAttachmentTextTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static MemoryStream Eml(params (string Name, string Type, byte[] Data)[] atts)
    {
        var m = TestMail.Simple("Rechnung", "Text ohne das Wort");
        var b = new BodyBuilder { TextBody = "Text ohne das Wort" };
        foreach (var (name, type, data) in atts) b.Attachments.Add(name, data, ContentType.Parse(type));
        m.Body = b.ToMessageBody();
        return TestMail.ToStream(m);
    }

    [Fact]
    public async Task Eml_TxtAttachment_Is_Found()
    {
        var parser = new MessageParser();
        var result = await parser.ExtractAttachmentTextAsync(Eml(("liste.txt", "text/plain", Encoding.UTF8.GetBytes("Einkauf: Zahnbürste"))), MessageFormat.Eml, Ct);
        Assert.Contains("Zahnbürste", result.Text);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public async Task Eml_BrokenAttachment_IsReported_AndOthersStillRead()
    {
        var parser = new MessageParser();
        var raw = Eml(("kaputt.pdf", "application/pdf", Encoding.ASCII.GetBytes("kein pdf")), ("ok.txt", "text/plain", Encoding.UTF8.GetBytes("Zahnbürste")));
        var result = await parser.ExtractAttachmentTextAsync(raw, MessageFormat.Eml, Ct);
        Assert.Contains("Zahnbürste", result.Text);
        var problem = Assert.Single(result.Problems);
        Assert.Contains("kaputt.pdf", problem);
    }

    [Fact]
    public async Task Eml_TextIsLimitedPerMessage()
    {
        var parser = new MessageParser();
        var line = new string('a', 1000) + " ";
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, 1500)));   // 1.5 MB per file
        var result = await parser.ExtractAttachmentTextAsync(Eml(("a.txt", "text/plain", data), ("b.txt", "text/plain", data), ("c.txt", "text/plain", data)), MessageFormat.Eml, Ct);
        Assert.InRange(result.Text.Length, 1, AttachmentTextExtractor.MaxTextCharsPerMessage + 10);
    }

    [Fact]
    public async Task Msg_TxtAttachment_Is_Found()
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), "Rechnung", draft: false);
        email.Recipients.AddTo("info@example.test", "Info");
        email.BodyText = "Nur ein Text";
        email.Attachments.Add(new MemoryStream(Encoding.UTF8.GetBytes("Zahnbürste im Anhang")), "liste.txt");
        using var ms = new MemoryStream();
        email.Save(ms);
        ms.Position = 0;

        var result = await new MessageParser().ExtractAttachmentTextAsync(ms, MessageFormat.Msg, Ct);

        Assert.Contains("Zahnbürste", result.Text);
    }

    [Fact]
    public async Task Msg_StreamStaysOpen_ForParseAndThenAttachmentText()
    {
        // Measured live: MsgReader closed the stream after Parse, the second read for attachment text failed (ObjectDisposedException).
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), "Rechnung", draft: false);
        email.Recipients.AddTo("info@example.test", "Info");
        email.BodyText = "Nur ein Text";
        email.Attachments.Add(new MemoryStream(Encoding.UTF8.GetBytes("Zahnbürste")), "liste.txt");
        using var ms = new MemoryStream();
        email.Save(ms);
        ms.Position = 0;
        var parser = new MessageParser();

        parser.Parse(ms, MessageFormat.Msg);
        ms.Position = 0;
        var result = await parser.ExtractAttachmentTextAsync(ms, MessageFormat.Msg, Ct);
        ms.Position = 0;
        await parser.ExtractAttachmentAsync(ms, MessageFormat.Msg, 0, new MemoryStream(), Ct);

        Assert.Contains("Zahnbürste", result.Text);
        Assert.Empty(result.Problems);
        Assert.True(ms.CanRead);
    }

    [Fact]
    public async Task GarbageInput_NeverThrows()
    {
        var result = await new MessageParser().ExtractAttachmentTextAsync(new MemoryStream([1, 2, 3, 4]), MessageFormat.Msg, Ct);
        Assert.Equal("", result.Text);
    }
}

public class AttachmentIndexTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteSearchIndex _ix;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public AttachmentIndexTests() => _ix = new SqliteSearchIndex(_dir.File("index.db"));
    public void Dispose() { _ix.Dispose(); _dir.Dispose(); }

    [Fact]
    public async Task AttachmentText_IsSearchable_ButNotMixedUpWithBody()
    {
        var doc = TestMail.Doc("Rechnung im Anhang", attachments: true, attachmentNames: "liste.txt\nZahnbürste steht hier drin");
        await _ix.AddAsync([doc], Ct);
        Assert.Equal(1, (await _ix.SearchAsync(new SearchQuery { Text = "Zahnbürste" }, Ct)).TotalCount);
        Assert.Equal(1, (await _ix.SearchAsync(new SearchQuery { Text = "zahnburste" }, Ct)).TotalCount);   // diacritics folded
        Assert.Equal(0, (await _ix.SearchAsync(new SearchQuery { Text = "Zahnpasta" }, Ct)).TotalCount);
    }

    [Fact]
    public async Task OldIndexWithoutMarker_ReportsNoAttachmentText_UntilCleared()
    {
        Assert.True(await _ix.HasAttachmentTextAsync(Ct));   // fresh index
        var path = _dir.File("alt.db");
        using (var old = new SqliteSearchIndex(path))
            await old.AddAsync([TestMail.Doc("alt")], Ct);
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM meta WHERE key = 'att_text'";   // what an index of an older version looks like
            cmd.ExecuteNonQuery();
        }
        using var reopened = new SqliteSearchIndex(path);
        Assert.False(await reopened.HasAttachmentTextAsync(Ct));
        await reopened.ClearAsync(Ct);
        Assert.True(await reopened.HasAttachmentTextAsync(Ct));
    }
}
