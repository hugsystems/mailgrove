using System.Text;
using Mailgrove.Contracts;
using MimeKit;

namespace Mailgrove.Index.Tests;

public class MessageParserTests
{
    private readonly MessageParser _parser = new();

    [Fact]
    public void Eml_Envelope_And_Umlauts()
    {
        var m = TestMail.Simple("Grüße aus Köln – Übergrößenträger", "Schöne Grüße, Müller & Söhne", to: "Anna <anna@example.test>");
        m.Cc.Add(MailboxAddress.Parse("cc@example.test"));
        var p = _parser.Parse(TestMail.ToStream(m), MessageFormat.Eml);

        Assert.Equal("Grüße aus Köln – Übergrößenträger", p.Envelope.Subject);
        Assert.Contains("max@example.test", p.Envelope.From);
        Assert.Contains("Müller", p.Envelope.From);
        Assert.Single(p.Envelope.To);
        Assert.Contains("anna@example.test", p.Envelope.To[0]);
        Assert.Single(p.Envelope.Cc);
        Assert.Equal(m.MessageId, p.Envelope.MessageIdHeader);
        Assert.Equal(new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero), p.Envelope.Date);
        Assert.False(p.Envelope.HasAttachments);
        Assert.Contains("Müller & Söhne", p.TextBody);
        Assert.Equal(MessageFormat.Eml, p.Envelope.Format);
    }

    [Fact]
    public void Eml_Attachment_Listed_And_HasAttachments()
    {
        var m = TestMail.Simple("Rechnung", "siehe Anhang");
        var b = new BodyBuilder { TextBody = "siehe Anhang" };
        b.Attachments.Add("rechnung März.pdf", new byte[1000], ContentType.Parse("application/pdf"));
        m.Body = b.ToMessageBody();
        var p = _parser.Parse(TestMail.ToStream(m), MessageFormat.Eml);

        Assert.True(p.Envelope.HasAttachments);
        var a = Assert.Single(p.Attachments);
        Assert.Equal("rechnung März.pdf", a.FileName);
        Assert.Equal("application/pdf", a.ContentType);
        Assert.False(a.IsInline);
        Assert.InRange(a.Size, 900, 1100);
    }

    [Fact]
    public void Eml_Html_Only_Gets_Text_Extracted()
    {
        var m = TestMail.Simple("Html", "");
        m.Body = new TextPart("html")
        {
            Text = "<html><head><style>p{color:red}</style><script>var x=1;</script></head>" +
                   "<body><h1>Titel</h1><p>Hallo&nbsp;Welt &amp; Co</p><p>Zweite Zeile</p></body></html>"
        };
        var p = _parser.Parse(TestMail.ToStream(m), MessageFormat.Eml);

        Assert.Contains("Titel", p.TextBody);
        Assert.Contains("Hallo Welt & Co", p.TextBody.Replace('\u00A0', ' '));
        Assert.DoesNotContain("color:red", p.TextBody);
        Assert.DoesNotContain("var x", p.TextBody);
        Assert.NotNull(p.HtmlBody);
        // block elements must not glue words together
        Assert.DoesNotContain("TitelHallo", p.TextBody);
    }

    [Fact]
    public void Eml_Inline_Image_Is_Not_Counted_As_Attachment_But_Listed()
    {
        var m = TestMail.Simple("Inline", "");
        var b = new BodyBuilder { HtmlBody = "<p>Bild: <img src=\"cid:logo1\"></p>" };
        var img = b.LinkedResources.Add("logo.png", TinyPng(), ContentType.Parse("image/png"));
        img.ContentId = "logo1";
        m.Body = b.ToMessageBody();
        var p = _parser.Parse(TestMail.ToStream(m), MessageFormat.Eml);

        Assert.False(p.Envelope.HasAttachments);
        var a = Assert.Single(p.Attachments);
        Assert.True(a.IsInline);
        Assert.Equal("logo1", a.ContentId);
    }

    [Fact]
    public void Eml_Broken_Charset_Does_Not_Throw()
    {
        var raw = "From: a@example.test\r\nTo: b@example.test\r\nSubject: =?x-unknown-charset?Q?Gr=FC=DFe?=\r\n" +
                  "Date: Thu, 12 Mar 2026 10:00:00 +0000\r\nMIME-Version: 1.0\r\n" +
                  "Content-Type: text/plain; charset=\"does-not-exist-42\"\r\nContent-Transfer-Encoding: 8bit\r\n\r\n";
        var bytes = Encoding.Latin1.GetBytes(raw).Concat(Encoding.Latin1.GetBytes("Grüße aus dem Nirgendwo")).ToArray();
        var p = _parser.Parse(new MemoryStream(bytes), MessageFormat.Eml);

        Assert.Contains("Nirgendwo", p.TextBody);
        Assert.False(string.IsNullOrEmpty(p.Envelope.Subject));
        var html = _parser.RenderSafeHtml(new MemoryStream(bytes), MessageFormat.Eml).Html;
        Assert.Contains("Nirgendwo", html);
    }

    [Fact]
    public void Eml_Without_Date_Gives_Null_Date()
    {
        var raw = "From: a@example.test\r\nTo: b@example.test\r\nSubject: x\r\n\r\nbody";
        var p = _parser.Parse(new MemoryStream(Encoding.ASCII.GetBytes(raw)), MessageFormat.Eml);
        Assert.Null(p.Envelope.Date);
    }

    [Fact]
    public void KnownEnvelope_Keeps_Source_Fields_And_Fills_Gaps()
    {
        var known = TestMail.Env("lima", "Posteingang/Sub", itemId: "77:5");
        var p = _parser.Parse(TestMail.ToStream(TestMail.Simple("Betreff X", "t")), MessageFormat.Eml, known);

        Assert.Equal("lima", p.Envelope.AccountId);
        Assert.Equal("Posteingang/Sub", p.Envelope.FolderPath);
        Assert.Equal("77:5", p.Envelope.SourceItemId);
        Assert.Equal("Betreff X", p.Envelope.Subject);
    }

    [Fact]
    public void Garbage_Input_Does_Not_Throw()
    {
        var p = _parser.Parse(new MemoryStream(new byte[] { 0, 1, 2, 3, 255, 254 }), MessageFormat.Eml);
        Assert.NotNull(p);
    }

    [Fact]
    public void Msg_Roundtrip_If_Writer_Available()
    {
        // MSG created with MsgKit (test-only dependency).
        using var tmp = new TempDir();
        var msgPath = tmp.File("test.msg");
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max Müller"), "Grüße MSG", draft: false)
        {
            BodyText = "Hallo aus der MSG, Größe 5",
            SentOn = new DateTime(2026, 3, 12, 10, 0, 0, DateTimeKind.Utc),
        };
        email.Recipients.AddTo("anna@example.test", "Anna");
        email.Recipients.AddCc("cc@example.test", "Cc Person");
        email.Attachments.Add(new MemoryStream(new byte[300]), "datei.txt");
        using (var fs = File.Create(msgPath)) email.Save(fs);

        MemoryStream Open() => new(File.ReadAllBytes(msgPath));
        var p = _parser.Parse(Open(), MessageFormat.Msg);
        Assert.Equal("Grüße MSG", p.Envelope.Subject);
        Assert.Contains("max@example.test", p.Envelope.From);
        Assert.Contains(p.Envelope.To, t => t.Contains("anna@example.test"));
        Assert.Contains(p.Envelope.Cc, t => t.Contains("cc@example.test"));
        Assert.Contains("Hallo aus der MSG", p.TextBody);
        Assert.True(p.Envelope.HasAttachments);
        Assert.Contains(p.Attachments, a => a.FileName == "datei.txt");
        Assert.Equal(MessageFormat.Msg, p.Envelope.Format);

        var html = _parser.RenderSafeHtml(Open(), MessageFormat.Msg).Html;
        Assert.Contains("Hallo aus der MSG", html);
    }

    private static async Task<byte[]> Extract(MessageParser parser, Stream raw, MessageFormat format, int index)
    {
        using var dest = new MemoryStream();
        await parser.ExtractAttachmentAsync(raw, format, index, dest, CancellationToken.None);
        return dest.ToArray();
    }

    [Fact]
    public async Task Eml_ExtractAttachment_ReturnsDecodedBytes_ByIndex()
    {
        var m = TestMail.Simple("Anhänge", "siehe Anhang");
        var b = new BodyBuilder { HtmlBody = "<p>Bild <img src=\"cid:logo1\"></p>", TextBody = "siehe Anhang" };
        b.LinkedResources.Add("logo.png", TinyPng(), ContentType.Parse("image/png")).ContentId = "logo1";
        var pdf = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
        b.Attachments.Add("rechnung März.pdf", pdf, ContentType.Parse("application/pdf"));
        b.Attachments.Add("notiz.txt", Encoding.UTF8.GetBytes("Grüße"), ContentType.Parse("text/plain"));
        m.Body = b.ToMessageBody();
        var bytes = TestMail.ToStream(m).ToArray();

        var parsed = _parser.Parse(new MemoryStream(bytes), MessageFormat.Eml);
        Assert.Equal(3, parsed.Attachments.Count);
        for (var i = 0; i < parsed.Attachments.Count; i++)
        {
            var data = await Extract(_parser, new MemoryStream(bytes), MessageFormat.Eml, i);
            var expected = parsed.Attachments[i].FileName switch
            {
                "rechnung März.pdf" => pdf,
                "notiz.txt" => Encoding.UTF8.GetBytes("Grüße"),
                _ => TinyPng(),
            };
            Assert.Equal(expected, data);
        }
    }

    [Fact]
    public async Task Eml_ExtractAttachment_NestedMessage_IsWrittenAsEml()
    {
        var inner = TestMail.Simple("Innere Mail", "innen");
        var outer = TestMail.Simple("Außen", "außen");
        var b = new BodyBuilder { TextBody = "außen" };
        b.Attachments.Add("innen.eml", TestMail.ToStream(inner).ToArray(), ContentType.Parse("message/rfc822"));
        outer.Body = b.ToMessageBody();
        var bytes = TestMail.ToStream(outer).ToArray();

        var data = await Extract(_parser, new MemoryStream(bytes), MessageFormat.Eml, 0);

        Assert.Contains("Innere Mail", Encoding.UTF8.GetString(data));
    }

    [Fact]
    public async Task Eml_ExtractAttachment_BadIndex_Throws()
    {
        var bytes = TestMail.ToStream(TestMail.Simple("x", "y")).ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Extract(_parser, new MemoryStream(bytes), MessageFormat.Eml, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Extract(_parser, new MemoryStream(bytes), MessageFormat.Eml, -1));
    }

    [Fact]
    public async Task Msg_ExtractAttachment_ReturnsBytes()
    {
        using var tmp = new TempDir();
        var content = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), "Msg mit Anhang", draft: false) { BodyText = "x" };
        email.Recipients.AddTo("anna@example.test", "Anna");
        email.Attachments.Add(new MemoryStream(content), "datei.bin");
        email.Attachments.Add(new MemoryStream(new byte[] { 1, 2, 3 }), "zwei.bin");
        var msgPath = tmp.File("a.msg");
        using (var fs = File.Create(msgPath)) email.Save(fs);
        var bytes = File.ReadAllBytes(msgPath);

        var parsed = _parser.Parse(new MemoryStream(bytes), MessageFormat.Msg);
        var i1 = parsed.Attachments.ToList().FindIndex(a => a.FileName == "datei.bin");
        var i2 = parsed.Attachments.ToList().FindIndex(a => a.FileName == "zwei.bin");

        Assert.Equal(content, await Extract(_parser, new MemoryStream(bytes), MessageFormat.Msg, i1));
        Assert.Equal(new byte[] { 1, 2, 3 }, await Extract(_parser, new MemoryStream(bytes), MessageFormat.Msg, i2));
    }

    internal static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
}
