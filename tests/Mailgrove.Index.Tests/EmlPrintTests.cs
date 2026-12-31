using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>
/// The .eml fingerprint: two emails that differ in anything a reader can see, or in anything the sender or the user has set, never have the same one.
/// What cannot be decoded without loss counts with its bytes.
/// </summary>
public class EmlPrintTests
{
    private readonly MessageParser _parser = new();

    private const string Plain = "Content-Type: text/plain; charset=utf-8\r\n", Mixed = "Content-Type: multipart/mixed; boundary=b\r\n";

    /// <summary>Every character is one byte.</summary>
    private static byte[] Eml(string headers, string body, string subject = "Offer", string to = "Anna <anna@example.test>", string id = "<m@example.test>") => Encoding.Latin1.GetBytes(
        "Received: from mx.example.test by mail.example.test; Fri, 01 Mar 2024 10:00:00 +0000\r\nFrom: Max <max@example.test>\r\nTo: " + to + "\r\nSubject: " + subject +
        "\r\nDate: Fri, 01 Mar 2024 10:00:00 +0000\r\nMessage-ID: " + id + "\r\nMIME-Version: 1.0\r\n" + headers + "\r\n" + body);

    private static string Part(string head, string text) => $"--b\r\n{head}\r\n{text}\r\n";

    private ContentPrint Print(byte[] raw) => _parser.Print(new MemoryStream(raw), MessageFormat.Eml);

    private void Different(byte[] a, byte[] b)
    {
        Assert.NotEqual(a, b);
        Assert.False(Print(a).IsSameAs(Print(b)));
    }

    private void Same(byte[] a, byte[] b)
    {
        Assert.True(Print(a).IsValid, Print(a).Problem);
        Assert.Empty(Print(a).DifferencesTo(Print(b)));
        Assert.True(Print(a).IsSameAs(Print(b)));
    }

    public static TheoryData<string> Charsets => ["us-ascii", "utf-8", "windows-1252", "iso-8859-1", "iso-8859-7", "gb2312", "gb18030", "shift_jis", "iso-2022-jp", "big5", "euc-jp", "euc-kr", "utf-7", "utf-16", "x-unknown"];

    /// <summary>Some decoders replace a wrong byte with "?" or a dot in the middle, not with U+FFFD. The difference must not vanish with it.</summary>
    [Theory]
    [MemberData(nameof(Charsets))]
    public void Bytes_that_the_charset_does_not_know_still_count(string charset)
    {
        var head = $"Content-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: 8bit\r\n";
        foreach (var (a, b) in new[] { ("ab \u0081\u00FF cd", "ab \u008D\u00FE cd"), ("ab \u00FF cd", "ab \u00FE cd"), ("ab \u0080", "ab \u00A0"), ("ab \u00FF", "ab ?") })
        {
            Different(Eml(head, a), Eml(head, b));
            Different(Eml(Mixed, Part(head, a) + "--b--\r\n"), Eml(Mixed, Part(head, b) + "--b--\r\n"));
            Same(Eml(head, a), Eml(head, a));
        }
    }

    /// <summary>The same character on the screen, but other bytes: the text does not lead back to them, so nobody knows what else was lost.</summary>
    [Theory]
    [InlineData("shift_jis", "\u0087\u0090", "\u0081\u00E0")]
    [InlineData("iso-2022-jp", "ab", "ab\u001B(B")]
    public void Text_that_does_not_lead_back_to_its_bytes_counts_with_them(string charset, string a, string b)
    {
        var head = $"Content-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: 8bit\r\n";
        Different(Eml(head, a), Eml(head, b));
    }

    /// <summary>Random bytes in random charsets: other bytes with the same print only when the text really is the same.</summary>
    [Fact]
    public void Random_bytes_in_random_charsets_never_look_the_same()
    {
        var random = new Random(4711);
        var charsets = ((IEnumerable<object[]>)Charsets).Select(c => (string)c[0]).ToArray();
        for (var i = 0; i < 4000; i++)
        {
            var head = $"Content-Type: text/plain; charset={charsets[random.Next(charsets.Length)]}\r\nContent-Transfer-Encoding: 8bit\r\n";
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 12)).Select(_ => (char)(random.Next(3) == 0 ? random.Next(0x21, 0x7F) : random.Next(0x80, 0x100))));
            var at = random.Next(text.Length);
            var other = text[..at] + (char)(text[at] == 0xFF ? 0x80 : text[at] + 1) + text[(at + 1)..];
            Assert.False(Print(Eml(head, "a" + text + "z")).IsSameAs(Print(Eml(head, "a" + other + "z"))), $"{i}: {head.Trim()} {Convert.ToHexString(Encoding.Latin1.GetBytes(text))} {Convert.ToHexString(Encoding.Latin1.GetBytes(other))}");
        }
    }

    [Theory]
    [InlineData("=?us-ascii?Q?Price_=FE?=", "=?us-ascii?Q?Price_=FF?=")]
    [InlineData("=?shift_jis?B?gf8=?=", "=?shift_jis?B?gf4=?=")]
    [InlineData("=?x-unknown?Q?=FE?=", "=?x-unknown?Q?=FF?=")]
    [InlineData("Price \u00FE", "Price \u00FF")]
    public void A_subject_and_a_name_that_cannot_be_decoded_still_count(string a, string b)
    {
        Different(Eml(Plain, "x", subject: a), Eml(Plain, "x", subject: b));
        Different(Eml(Plain, "x", to: a + " <anna@example.test>"), Eml(Plain, "x", to: b + " <anna@example.test>"));
        Same(Eml(Plain, "x", subject: a, to: a + " <anna@example.test>"), Eml(Plain, "x", subject: a, to: a + " <anna@example.test>"));
    }

    [Theory]
    [InlineData("Anna <anna@example.test>, ???", "Anna <anna@example.test>, !!!")]
    [InlineData("undisclosed", "somebody else")]
    public void Recipients_that_are_no_addresses_still_count(string a, string b) => Different(Eml(Plain, "x", to: a), Eml(Plain, "x", to: b));

    [Fact]
    public void Text_in_front_of_the_first_part_and_after_the_last_one_counts()
    {
        var part = Part(Plain, "x");
        Different(Eml(Mixed, "one\r\n" + part + "--b--\r\n"), Eml(Mixed, "two\r\n" + part + "--b--\r\n"));
        Different(Eml(Mixed, part + "--b--\r\none\r\n"), Eml(Mixed, part + "--b--\r\ntwo\r\n"));
        Different(Eml(Mixed, part + "--b--\r\none\r\n"), Eml(Mixed, "one\r\n" + part + "--b--\r\n"));
        Different(Eml(Mixed, part + "--b--\r\none\r\n"), Eml(Mixed, part + "--b--\r\n"));
        Different(Eml(Mixed, "\u00FE\r\n" + part + "--b--\r\n"), Eml(Mixed, "\u00FF\r\n" + part + "--b--\r\n"));
        Same(Eml(Mixed, part + "--b--\r\n"), Eml(Mixed, part + "--b--\r\n\r\n"));
    }

    [Theory]
    [InlineData("Content-Type: multipart/mixed\r\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=zz\r\n")]
    public void A_multipart_without_parts_cannot_be_compared(string head)
    {
        Assert.Equal("damaged", Print(Eml(head, "one\r\n")).Problem);
        Different(Eml(head, "one\r\n"), Eml(head, "two\r\n"));
        Different(Eml(head, "one\r\n"), Eml(head, "one\r\n\r\n"));              // not even with itself: nothing is known about it
    }

    [Fact]
    public void What_shows_a_part_in_another_way_counts()
    {
        const string end = "--b--\r\n";
        Different(Eml(Mixed, Part(Plain + "Content-Disposition: inline; filename=a.txt\r\n", "x") + end), Eml(Mixed, Part(Plain + "Content-Disposition: inline; filename=b.txt\r\n", "x") + end));
        Different(Eml("Content-Type: multipart/alternative; boundary=b\r\n", Part(Plain, "x") + Part(Plain, "y") + end), Eml(Mixed, Part(Plain, "x") + Part(Plain, "y") + end));
        string Link(string url) => Part($"Content-Type: message/external-body; access-type=URL; URL=\"http://{url}.example.test\"\r\n", "Content-Type: text/plain\r\n");
        Different(Eml(Mixed, Link("a") + end), Eml(Mixed, Link("b") + end));
    }

    /// <summary>The decoder drops what it does not know. Then the encoded text counts.</summary>
    [Fact]
    public void Content_that_is_wrongly_encoded_still_counts()
    {
        byte[] File(string encoding, string text) => Eml(Mixed, Part($"Content-Type: application/pdf; name=a.pdf\r\nContent-Transfer-Encoding: {encoding}\r\n", text) + "--b--\r\n");
        Different(File("base64", "AAAA!!"), File("base64", "AAAA??"));
        Different(File("base64", "AAA=\r\none"), File("base64", "AAA=\r\ntwo"));
        Different(File("x-uuencode", "one\r\nbegin 644 a\r\n#0V%T\r\n`\r\nend"), File("x-uuencode", "two\r\nbegin 644 a\r\n#0V%T\r\n`\r\nend"));
        Same(File("base64", "AAAABBBB"), File("base64", "AAAA\r\nBBBB\r\n"));
    }

    /// <summary>A header that is there twice, a parameter that is there twice, or text behind the parameters: readers take one or the other, so all of it counts.</summary>
    [Theory]
    [InlineData("Content-Type: text/plain; charset=utf-8\r\nContent-Type: text/html; charset=utf-8\r\n", "Content-Type: text/plain; charset=utf-8\r\nContent-Type: text/plain; charset=utf-8\r\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8\r\nContent-Type: text/html; charset=utf-8\r\n", Plain)]
    [InlineData("Content-Type: text/plain; charset=utf-8; charset=iso-8859-1\r\n", "Content-Type: text/plain; charset=utf-8; charset=iso-8859-7\r\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8; charset=iso-8859-1\r\n", Plain)]
    [InlineData("Content-Type: text/plain; charset=utf-8; format=flowed; format=fixed\r\n", "Content-Type: text/plain; charset=utf-8; format=flowed\r\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8 one\r\n", "Content-Type: text/plain; charset=utf-8 two\r\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8; one\r\n", "Content-Type: text/plain; charset=utf-8; two\r\n")]
    [InlineData("Content-Type: text/plain (one); charset=utf-8\r\n", "Content-Type: text/plain (two); charset=utf-8\r\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\nContent-Transfer-Encoding: base64\r\n", "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n")]
    public void A_header_that_says_two_things_counts_completely(string a, string b)
    {
        Different(Eml(a, "QUJD"), Eml(b, "QUJD"));
        const string end = "--b--\r\n";
        Different(Eml(Mixed, Part(a, "QUJD") + end), Eml(Mixed, Part(b, "QUJD") + end));
        Same(Eml(a, "QUJD"), Eml(a, "QUJD"));
    }

    [Fact]
    public void A_multipart_whose_header_is_there_twice_counts_completely()
    {
        string Body() => Part(Plain, "x") + Part("Content-Type: text/html; charset=utf-8\r\n", "y") + "--b--\r\n";
        Different(Eml(Mixed + "Content-Type: multipart/alternative; boundary=b\r\n", Body()), Eml(Mixed, Body()));
        Different(Eml("Content-Type: multipart/mixed; boundary=b; boundary=c\r\n", Body()), Eml(Mixed, Body()));
    }

    /// <summary>The usual ways to write the same header are the same email.</summary>
    [Theory]
    [InlineData("Content-Type: text/plain; charset=\"utf-8\"\r\n")]
    [InlineData("Content-Type: text/plain;\r\n\tcharset=utf-8;\r\n")]
    [InlineData("Content-Type: TEXT/plain; Charset=UTF-8\r\n")]
    public void A_header_that_is_only_written_differently_is_the_same(string head) => Same(Eml(head, "x"), Eml(Plain, "x"));

    /// <summary>What the sender or the user has set. Without the header it is another email as well.</summary>
    [Theory]
    [InlineData("Resent-From", "Eva <eva@example.test>", "Bert <bert@example.test>")]
    [InlineData("Resent-Sender", "Eva <eva@example.test>", "Bert <bert@example.test>")]
    [InlineData("Resent-Cc", "Eva <eva@example.test>", "Bert <bert@example.test>")]
    [InlineData("Resent-Bcc", "Eva <eva@example.test>", "Bert <bert@example.test>")]
    [InlineData("Resent-Date", "Sat, 02 Mar 2024 10:00:00 +0000", "Sun, 03 Mar 2024 10:00:00 +0000")]
    [InlineData("Resent-Message-ID", "<r1@example.test>", "<r2@example.test>")]
    [InlineData("Importance", "high", "low")]
    [InlineData("X-Priority", "1", "5")]
    [InlineData("Priority", "urgent", "non-urgent")]
    [InlineData("Sensitivity", "Private", "Company-Confidential")]
    [InlineData("Keywords", "Invoice", "Offer")]
    [InlineData("X-Keywords", "Invoice", "Offer")]
    [InlineData("Comments", "one", "two")]
    [InlineData("Organization", "Example Ltd", "Example Inc")]
    [InlineData("Disposition-Notification-To", "eva@example.test", "bert@example.test")]
    [InlineData("Return-Receipt-To", "eva@example.test", "bert@example.test")]
    [InlineData("References", "<a@example.test> broken one", "<a@example.test> broken two")]
    [InlineData("In-Reply-To", "one", "two")]
    public void What_the_sender_or_the_user_has_set_counts(string header, string a, string b)
    {
        Different(Eml(header + ": " + a + "\r\n" + Plain, "x"), Eml(header + ": " + b + "\r\n" + Plain, "x"));
        Different(Eml(header + ": " + a + "\r\n" + Plain, "x"), Eml(Plain, "x"));
        Same(Eml(header + ": " + a + "\r\n" + Plain, "x"), Eml(header.ToUpperInvariant() + ":  " + a.Replace(" ", "\r\n ") + "\r\n" + Plain, "x"));
    }

    /// <summary>The usual value says the same as no header; some servers add it.</summary>
    [Theory]
    [InlineData("Importance: Normal")]
    [InlineData("X-Priority: 3 (Normal)")]
    [InlineData("Priority: normal")]
    [InlineData("X-MSMail-Priority: Normal")]
    [InlineData("Sensitivity: Normal")]
    [InlineData("X-Keywords: ")]
    public void The_usual_value_is_like_no_header(string header) => Same(Eml(header + "\r\n" + Plain, "x"), Eml(Plain, "x"));

    /// <summary>The route and what a server notes on the way say nothing about the email.</summary>
    [Theory]
    [InlineData("X-Spam-Score: 1")]
    [InlineData("Authentication-Results: mx.example.test; spf=pass")]
    [InlineData("Return-Path: <max@example.test>")]
    [InlineData("Delivered-To: anna@example.test")]
    [InlineData("DKIM-Signature: v=1; a=rsa-sha256; d=example.test")]
    public void What_a_server_adds_does_not_count(string header) => Same(Eml(header + "\r\n" + Plain, "x"), Eml(Plain, "x"));

    [Fact]
    public void Another_message_id_that_is_not_well_formed_counts() => Different(Eml(Plain, "x", id: "broken one"), Eml(Plain, "x", id: "broken two"));
}
