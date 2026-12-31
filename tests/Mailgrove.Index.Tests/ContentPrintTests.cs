using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>The fingerprint behind the deduplication: same content, same print, whatever the export did to the bytes. .msg files are made with MsgKit.</summary>
public class ContentPrintTests
{
    private readonly MessageParser _parser = new();

    private static byte[] Msg(string text = "Hello", string? html = null, string to = "anna@example.test", string? bcc = null, byte[]? attachment = null, string name = "a.bin",
        string subject = "Offer", int second = 0, string id = "<m1@example.test>", DateTime? received = null)
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), subject, draft: false)
        {
            BodyText = text, SentOn = new DateTime(2026, 3, 12, 10, 0, second, DateTimeKind.Utc), InternetMessageId = id, ReceivedOn = received,
        };
        if (html is not null) email.BodyHtml = html;
        email.Recipients.AddTo(to, "Anna");
        if (bcc is not null) email.Recipients.AddBcc(bcc, "B");
        if (attachment is not null) email.Attachments.Add(new MemoryStream(attachment), name);
        using var ms = new MemoryStream();
        email.Save(ms);
        return ms.ToArray();
    }

    private ContentPrint Print(byte[] raw, MessageFormat format = MessageFormat.Msg) => _parser.Print(new MemoryStream(raw), format);

    [Fact]
    public void Two_exports_of_one_item_have_the_same_print()
    {
        var first = Msg(html: "<p>Hello</p>", attachment: [1, 2, 3], received: new DateTime(2026, 3, 12, 10, 0, 5, DateTimeKind.Utc));
        Thread.Sleep(20);                                                        // MsgKit writes the time of creation into the file, like Outlook
        var second = Msg(html: "<p>Hello</p>", attachment: [1, 2, 3], received: new DateTime(2026, 3, 12, 10, 3, 9, DateTimeKind.Utc));
        Assert.NotEqual(first, second);
        Assert.True(Print(first).IsValid, Print(first).Problem);
        Assert.Empty(Print(first).DifferencesTo(Print(second)));
        Assert.True(Print(first).IsSameAs(Print(second)));
    }

    public static TheoryData<string> Changes => ["text", "html", "recipient", "bcc", "attachment", "attachments", "subject", "date", "messageId"];

    [Theory]
    [MemberData(nameof(Changes))]
    public void Every_difference_a_reader_can_see_changes_the_print(string what)
    {
        var original = Print(Msg(html: "<p>Hello</p>", attachment: [1, 2, 3]));
        var (raw, part) = what switch
        {
            "text" => (Msg("Hello!", "<p>Hello</p>", attachment: [1, 2, 3]), "text"),
            "html" => (Msg(html: "<p>Hello <b>x</b></p>", attachment: [1, 2, 3]), "text"),
            "recipient" => (Msg(html: "<p>Hello</p>", to: "bert@example.test", attachment: [1, 2, 3]), "recipients"),
            "bcc" => (Msg(html: "<p>Hello</p>", bcc: "bert@example.test", attachment: [1, 2, 3]), "recipients"),
            "attachment" => (Msg(html: "<p>Hello</p>", attachment: [1, 2, 4]), "attachments"),
            "attachments" => (Msg(html: "<p>Hello</p>"), "attachments"),
            "subject" => (Msg(html: "<p>Hello</p>", subject: "Offer 2", attachment: [1, 2, 3]), "subject"),
            "date" => (Msg(html: "<p>Hello</p>", second: 1, attachment: [1, 2, 3]), "date"),
            _ => (Msg(html: "<p>Hello</p>", id: "<m2@example.test>", attachment: [1, 2, 3]), "messageId"),
        };
        var changed = Print(raw);
        Assert.NotEqual(original.Hash, changed.Hash);
        Assert.Contains(part, original.DifferencesTo(changed));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("not a msg")]
    [InlineData("empty")]
    public void What_cannot_be_read_completely_has_no_print(string what)
    {
        var raw = Msg(attachment: Enumerable.Range(0, 60_000).Select(i => (byte)(i * 7)).ToArray());
        Assert.Equal("damaged", Print(what switch { "damaged" => raw[..(raw.Length / 3)], "not a msg" => Encoding.ASCII.GetBytes("MSG:1#2"), _ => [] }).Problem);
    }

    private static byte[] Eml(string boundary = "b1", string encoding = "7bit", string body = "Hello  \r\nworld", string headers = "", string from = "From: Max <max@example.test>\r\n") => Encoding.UTF8.GetBytes(
        headers + from + "To: Anna <anna@example.test>, Bert <bert@example.test>\r\nSubject: Offer\r\nDate: Thu, 12 Mar 2026 10:00:00 +0000\r\nMessage-ID: <m1@example.test>\r\nMIME-Version: 1.0\r\n" +
        $"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n\r\n--{boundary}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: {encoding}\r\n\r\n{body}\r\n--{boundary}--\r\n");

    /// <summary>Servers wrap, re-encode and add their route. A changed order of the recipients or a signature footer is another matter for the reader, not for the sender.</summary>
    [Fact]
    public void Route_boundary_encoding_and_blank_line_ends_do_not_count()
    {
        var a = Print(Eml(headers: "Received: from a.example.net by b.example.net; Thu, 12 Mar 2026 10:00:01 +0000\r\n"), MessageFormat.Eml);
        var b = Print(Eml("other", "base64", Convert.ToBase64String(Encoding.UTF8.GetBytes("Hello\r\nworld\r\n\r\n")),
            "Received: from c.example.net by d.example.net; Thu, 12 Mar 2026 10:00:09 +0000\r\nX-Spam-Score: 1\r\n"), MessageFormat.Eml);
        Assert.True(a.IsSameAs(b));
        Assert.Equal(["delivery"], a.DifferencesTo(Print(Eml(), MessageFormat.Eml)));
    }

    /// <summary>Bytes that the declared charset does not know become the same replacement character: the difference must not vanish with them.</summary>
    [Fact]
    public void Characters_that_cannot_be_decoded_still_count()
    {
        byte[] With(byte b) { var raw = Eml(body: "Price ? EUR"); raw[Array.LastIndexOf(raw, (byte)'?')] = b; return raw; }
        Assert.NotEqual(Print(With(0xFE), MessageFormat.Eml).Hash, Print(With(0xFF), MessageFormat.Eml).Hash);
    }

    [Fact]
    public void Another_format_or_a_missing_sender_is_never_the_same()
    {
        Assert.NotEqual(Print(Msg("Hello  \r\nworld")).Hash, Print(Eml(), MessageFormat.Eml).Hash);
        Assert.Equal("noSender", Print(Eml(from: ""), MessageFormat.Eml).Problem);
    }
}
