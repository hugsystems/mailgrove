using System.Buffers.Binary;
using System.Text;
using Mailgrove.Contracts;
using OpenMcdf;

namespace Mailgrove.Index.Tests;

/// <summary>
/// Two files of one email that reached a mailbox twice, or two mailboxes: what differs in them without saying anything about the email. And how little of it is left out: the rest of such a value
/// still counts, and a value that is not built as it should be counts as it is.
/// </summary>
public partial class MsgPrintTests
{
    /// <summary>A plain .msg file with these headers of the delivery, as the parser reads it.</summary>
    internal static ParsedMessage ParsedWithHeaders(string? headers)
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), "Offer", draft: false) { BodyText = "Hello", SentOn = new DateTime(2026, 3, 12, 10, 0, 0, DateTimeKind.Utc) };
        using var file = new MemoryStream();
        email.Save(file);
        var raw = headers is null ? file.ToArray() : Edit(file.ToArray(), root => SetValue(root, 32, 0x007D001F, Encoding.Unicode.GetBytes(headers)));
        var parsed = new MessageParser().Parse(new MemoryStream(raw), MessageFormat.Msg);
        Assert.Equal("Offer", parsed.Envelope.Subject);
        return parsed;
    }

    private const string CorrelatorName = "InTransitMessageCorrelator", ContentType = "content-type";

    private static Prop Header(string value, int type = 0x001F) => new(ContentType, type, type == 0x001F ? value : Encoding.Latin1.GetBytes(value), InternetHeaders);

    /// <summary>A list of reply addresses as it is stored: number, size, and each entry with its length and with bytes that fill it up to a multiple of four.</summary>
    private static byte[] ReplyEntries(byte fill, params string[] addresses)
    {
        var all = new List<byte>();
        foreach (var a in addresses)
        {
            var entry = Encoding.ASCII.GetBytes("entry:" + a);
            all.AddRange(BitConverter.GetBytes(entry.Length));
            all.AddRange(entry);
            while (all.Count % 4 != 0) all.Add(fill);
        }
        return [.. BitConverter.GetBytes(addresses.Length), .. BitConverter.GetBytes(all.Count), .. all];
    }

    private static Prop Reply(byte[] value) => new(0x004F, 0x0102, value);

    private static byte[] Put32(byte[] value, int at, int number) { var b = value.ToArray(); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), number); return b; }

    /// <summary>Everything that can differ between two files of one email, in one of two forms.</summary>
    private static List<Prop> Delivery(bool second) =>
    [
        new(CorrelatorName, 0x0102, Guid.Parse(second ? "11111111-2222-4333-8444-555555555555" : "66666666-7777-4888-9999-aaaaaaaaaaaa").ToByteArray(), Common),
        new(0x8F01, 0x0102, Encoding.Unicode.GetBytes(second ? "Account two" : "Account one"), Sharing),
        new(0x0E28, 0x001F, second ? "two" : "one"), new(0x0E29, 0x001F, second ? "two" : "one"), new(0x8510, 0x0003, second ? 2 : 1, Common),
        Header(second ? "Multipart/Mixed;\r\n\tcharset=\"UTF-8\";\r\n\tBoundary=\"b2\"" : "multipart/mixed; charset=utf-8; boundary=b1"),
        Reply(ReplyEntries(second ? (byte)0xA5 : (byte)0, "anna@example.test", "bert@example.test.")),
    ];

    public static TheoryData<string> NoContent() => ["correlator", "account", "send account", "next send account", "side effects"];

    private static Prop NoContentValue(string what, int value) => what switch
    {
        "correlator" => new(CorrelatorName, 0x0102, new byte[] { (byte)value, 2, 3 }, Common),
        "account" => new(0x8F01, 0x0102, Encoding.Unicode.GetBytes("Account " + value), Sharing),
        "send account" => new(0x0E28, 0x001F, "Account " + value),
        "next send account" => new(0x0E29, 0x001F, "Account " + value),
        _ => new(0x8510, 0x0003, value, Common),
    };

    /// <summary>Another value, or none, in the email or in one that is attached to it.</summary>
    [Theory]
    [MemberData(nameof(NoContent))]
    public void What_belongs_to_the_account_or_to_the_copy_does_not_count(string what)
    {
        foreach (var messageId in new[] { true, false })
        {
            SameEmail([NoContentValue(what, 1)], [NoContentValue(what, 9)], messageId);
            SameEmail([], [NoContentValue(what, 1)], messageId);

            // The names are those of the whole file, so the one in the attached email gets its name from there.
            byte[] Attached(int value)
            {
                var prop = NoContentValue(what, value);
                var tag = (prop.Set == default ? (uint)(int)prop.Name : 0x8000) << 16 | (uint)prop.Type;
                return Edit(With(Message(messageId), [NoContentValue(what, 1)]), root =>
                {
                    var inner = root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D");
                    if (prop.Value is int number) SetFixed(inner, 24, tag, number);
                    else SetValue(inner, 24, tag, prop.Value as byte[] ?? Encoding.Unicode.GetBytes((string)prop.Value));
                });
            }
            Assert.Empty(Print(Attached(1)).DifferencesTo(Print(Attached(9))));
            Assert.True(Print(Attached(1)).IsSameAs(Print(Attached(9))));
            Assert.True(Print(With(Message(messageId), [NoContentValue(what, 1)])).IsSameAs(Print(Attached(1))));
        }
    }

    /// <summary>Only exactly these: the same number or name in another set, and the numbers next to them, still count.</summary>
    [Fact]
    public void What_only_looks_like_it_still_counts()
    {
        foreach (var make in new Func<int, Prop>[]
                 {
                     v => new(0x8F01, 0x0102, new[] { (byte)v }, Common), v => new(0x8F02, 0x0102, new[] { (byte)v }, Sharing), v => new(0x8F00, 0x0102, new[] { (byte)v }, Sharing),
                     v => new(0x8510, 0x0003, v, Tasks), v => new(0x8511, 0x0003, v, Common), v => new(0x0E2A, 0x000B, v == 1), v => new("x-mailer", 0x001F, "Program " + v, InternetHeaders),
                     v => new(0x680D, 0x0003, v), v => new(0x680E, 0x0003, v), v => new(0x0071, 0x0102, new[] { (byte)v }), v => new(0x7D01, 0x0040, Due.AddDays(v)), v => new(0x0080, 0x001F, "a" + v),
                     v => new(0x0081, 0x001F, "a" + v), v => new(0x1092, 0x0003, v), v => new(0x0050, 0x001F, "Anna " + v),
                 })
        {
            OtherEmail([make(1)], [make(2)]);
            OtherEmail([], [make(2)]);
        }
    }

    // ------------------------------------------------------------------ content-type

    [Theory]
    [InlineData("text/plain; charset=utf-8", "text/plain; charset=UTF-8")]
    [InlineData("text/plain; charset=utf-8", "Text/PLAIN; Charset=utf-8")]
    [InlineData("text/plain; charset=utf-8", "text/plain; charset=\"Utf-8\"")]
    [InlineData("text/plain; charset=utf-8", "text/plain;charset=utf-8")]
    [InlineData("text/plain; charset=utf-8", "  text/plain ;\r\n\t charset = utf-8 \r\n")]
    [InlineData("multipart/mixed; boundary=\"a;b=c\"", "multipart/mixed; boundary=xyz")]
    [InlineData("multipart/mixed; boundary=\"a\\\"b\"", "multipart/mixed")]
    [InlineData("multipart/related; type=\"text/html\"; boundary=a", "multipart/related; BOUNDARY=b; TYPE=\"text/html\"")]
    public void The_same_content_type_written_in_another_way_is_the_same(string a, string b)
    {
        foreach (var messageId in new[] { true, false }) SameEmail([Header(a)], [Header(b)], messageId);
        SameEmail([Header(a, 0x001E)], [Header(b, 0x001E)]);
    }

    [Theory]
    [InlineData("text/plain; charset=utf-8", "text/html; charset=utf-8")]
    [InlineData("text/plain; charset=utf-8", "text/plain; charset=iso-8859-1")]
    [InlineData("text/plain; charset=utf-8", "text/plain")]
    [InlineData("text/plain; format=flowed", "text/plain; format=fixed")]
    [InlineData("text/plain; format=flowed", "text/plain")]
    [InlineData("text/plain; format=flowed", "text/plain; format=Flowed")]
    [InlineData("text/plain; name=\"a b\"", "text/plain; name=\"a  b\"")]
    [InlineData("text/plain; a=b; c=d", "text/plain; a=\"b; c=d\"")]
    [InlineData("text/plain; x-boundary=a", "text/plain; x-boundary=b")]
    [InlineData("text/plain; boundary*=a", "text/plain; boundary*=b")]
    [InlineData("text/plain; charset*=a", "text/plain; charset*=A")]
    // Not built as it should be: it counts as it is written.
    [InlineData("text/plain; charset", "text/plain; CHARSET")]
    [InlineData("text/plain; charset=utf-8; charset=ascii", "text/plain; charset=UTF-8; charset=ascii")]
    [InlineData("text/plain; boundary=a; boundary=b", "text/plain; boundary=a; boundary=c")]
    [InlineData("text/plain; charset=\"utf-8", "text/plain; charset=\"UTF-8")]
    [InlineData("text/plain; charset=utf-8 x", "text/plain; charset=UTF-8 x")]
    [InlineData("text/plain; charset=utf-8;", "text/plain; charset=UTF-8;")]
    [InlineData("text/plain (note); charset=utf-8", "text/plain (note); charset=UTF-8")]
    [InlineData("text; charset=utf-8", "text; charset=UTF-8")]
    [InlineData("text/plain/x; charset=utf-8", "text/plain/x; charset=UTF-8")]
    [InlineData("text/plain; charset=\"utf\\-8\"", "text/plain; charset=\"UTF\\-8\"")]
    [InlineData("text/plain; boundary=\u00e4", "text/plain; boundary=\u00f6")]
    [InlineData("text/plain; boundary=\"\u0001\"", "text/plain; boundary=\"\u0002\"")]
    [InlineData("", "text/plain")]
    public void Another_content_type_still_counts(string a, string b)
    {
        foreach (var messageId in new[] { true, false }) Different(With(Message(messageId), [Header(a)]), With(Message(messageId), [Header(b)]));
    }

    [Fact]
    public void A_content_type_that_is_only_in_one_of_them_still_counts()
    {
        OtherEmail([], [Header("text/plain; charset=utf-8")]);
        OtherEmail([new(ContentType, 0x001F, "text/plain; charset=utf-8", Common)], [new(ContentType, 0x001F, "text/plain; charset=UTF-8", Common)]);   // not a header
        foreach (var (a, b) in new[] { ("a\uD800", "a\uD801") }) OtherEmail([Header("text/plain; boundary=\"" + a + "\"")], [Header("text/plain; boundary=\"" + b + "\"")]);
    }

    /// <summary>A value that says word by word what the comparison makes of another one is still another value.</summary>
    [Fact]
    public void A_value_that_looks_like_one_taken_apart_still_counts()
    {
        foreach (var start in new[] { "compared as\n", "", "1", "1\n" })
            OtherEmail([Header("text/plain; charset=utf-8")], [Header(start + "10:text/plain\n7:charset\n5:utf-8\n")]);
        var list = ReplyEntries(0, "anna@example.test");
        var said = "1:1\n46:" + Convert.ToHexString(Encoding.ASCII.GetBytes("entry:anna@example.test")) + "\n";
        foreach (var start in new[] { "compared as\n", "", "1", "1\n" }) OtherEmail([Reply(list)], [Reply(Encoding.Unicode.GetBytes(start + said))]);
    }

    // ------------------------------------------------------------------ reply addresses

    /// <summary>The bytes behind an entry that only fill it up are whatever was in the memory. Behind the last one they can be missing.</summary>
    [Fact]
    public void Bytes_that_only_fill_up_a_list_of_reply_addresses_do_not_count()
    {
        foreach (var addresses in new[] { new[] { "anna@example.test" }, ["anna@example.test.", "bo@example.test"], ["anna@example.test..", "bert@example.test", "c@example.test"] })
        {
            var (a, b) = (ReplyEntries(0, addresses), ReplyEntries(0xA5, addresses));
            Assert.NotEqual(a, b);
            foreach (var messageId in new[] { true, false }) SameEmail([Reply(a)], [Reply(b)], messageId);
        }
        var full = ReplyEntries(0, "anna@example.test");                                        // 23 bytes and one that fills up
        SameEmail([Reply(full)], [Reply(Put32(full[..^1], 4, full.Length - 9))]);
        SameEmail([Reply(full)], [Reply(Put32(full, 4, full.Length - 9))]);
    }

    [Fact]
    public void Another_list_of_reply_addresses_still_counts()
    {
        var one = ReplyEntries(0, "anna@example.test");
        foreach (var other in new[] { ReplyEntries(0, "anna@example.tesu"), ReplyEntries(0, "anna@example.test", "bert@example.test"), ReplyEntries(0), ReplyEntries(0, "anna@example.tes") })
            foreach (var messageId in new[] { true, false }) Different(With(Message(messageId), [Reply(one)]), With(Message(messageId), [Reply(other)]));
        OtherEmail([], [Reply(one)]);
        OtherEmail([Reply(ReplyEntries(0, "a@example.test", "b@example.test"))], [Reply(ReplyEntries(0, "b@example.test", "a@example.test"))]);
    }

    /// <summary>A list that is not built as it should be counts byte by byte, also where it would be filling.</summary>
    [Fact]
    public void A_damaged_list_of_reply_addresses_counts_as_it_is()
    {
        byte[] Good(byte fill) => ReplyEntries(fill, "anna@example.test", "bert@example.test");
        var damages = new Dictionary<string, Func<byte[], byte[]>>
        {
            ["more entries"] = b => Put32(b, 0, 3), ["fewer entries"] = b => Put32(b, 0, 1), ["negative number"] = b => Put32(b, 0, -1), ["huge number"] = b => Put32(b, 0, int.MaxValue),
            ["another size"] = b => Put32(b, 4, b.Length), ["smaller size"] = b => Put32(b, 4, b.Length - 12), ["entry too long"] = b => Put32(b, 8, 4000), ["entry of the largest length"] = b => Put32(b, 8, int.MaxValue),
            ["negative length"] = b => Put32(b, 8, -4), ["empty entry"] = b => Put32(b, 8, 0), ["more behind it"] = b => Put32([.. b, 1, 2, 3, 4], 4, b.Length - 4), ["more behind it, not in the size"] = b => [.. b, 1],
            ["cut off"] = b => b[..^6], ["only the head"] = b => b[..6],
        };
        Assert.True(Print(With(Message(), [Reply(Good(0))])).IsSameAs(Print(With(Message(), [Reply(Good(7))]))));
        foreach (var (name, damage) in damages)
        {
            var (a, b) = (damage(Good(0)), damage(Good(7)));
            Assert.False(Print(With(Message(), [Reply(a)])).IsSameAs(Print(With(Message(), [Reply(Good(0))]))), name);
            if (!a.AsSpan().SequenceEqual(b)) Assert.False(Print(With(Message(), [Reply(a)])).IsSameAs(Print(With(Message(), [Reply(b)]))), name);
        }
    }

    // ------------------------------------------------------------------ all of it together

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_all_of_it_together_it_is_the_same_email_and_every_content_still_counts(bool messageId)
    {
        SameEmail(Delivery(second: false), Delivery(second: true), messageId);
        foreach (var other in new Action<RootStorage>[]
                 {
                     root => Flip(root, $"__substg1.0_{Text:X8}"), root => Flip(root, $"__substg1.0_{Html:X8}"), root => Flip(root, "__substg1.0_0037001F"), root => Flip(root, "__substg1.0_0C1F001F"),
                     root => Flip(root.OpenStorage("__recip_version1.0_#00000000"), "__substg1.0_3003001F"), root => Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_37010102"),
                     root => Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_3707001F"),
                     root => Flip(root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D"), $"__substg1.0_{Text:X8}"),
                 })
            Different(With(Message(messageId), Delivery(second: false)), With(Edit(Message(messageId), other), Delivery(second: true)));
    }

    /// <summary>In an attached email the two values are compared in the same way.</summary>
    [Fact]
    public void In_an_attached_email_the_same_rules_hold()
    {
        byte[] Attached(string contentType, byte[] reply) => Edit(With(Message(), [Header("text/plain")]), root =>
        {
            var inner = root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D");
            SetValue(inner, 24, 0x8000001F, Encoding.Unicode.GetBytes(contentType));
            SetValue(inner, 24, 0x004F0102, reply);
        });
        var first = Attached("text/plain; charset=utf-8", ReplyEntries(0, "anna@example.test"));
        Assert.True(Print(first).IsSameAs(Print(Attached("TEXT/plain;charset=\"UTF-8\"", ReplyEntries(9, "anna@example.test")))));
        Different(first, Attached("text/html; charset=utf-8", ReplyEntries(0, "anna@example.test")));
        Different(first, Attached("text/plain; charset=utf-8", ReplyEntries(0, "eva@example.test")));
    }
}
