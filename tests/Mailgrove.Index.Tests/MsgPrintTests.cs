using System.Buffers.Binary;
using System.Text;
using Mailgrove.Contracts;
using OpenMcdf;

namespace Mailgrove.Index.Tests;

/// <summary>
/// The .msg fingerprint at the level of the MAPI values: what two exports of one item write differently does not count, one changed byte of the content
/// does, and what nobody has thought of keeps copies apart and is named.
/// </summary>
public partial class MsgPrintTests
{
    private const uint Created = 0x30070040, Modified = 0x30080040, Html = 0x10130102, Rtf = 0x10090102, Text = 0x1000001F;
    private readonly MessageParser _parser = new();

    private ContentPrint Print(byte[] raw) => _parser.Print(new MemoryStream(raw), MessageFormat.Msg);

    /// <summary>A message with text, HTML, RTF, two recipients, an attachment and an attached message.</summary>
    private static byte[] Message(bool messageId = true)
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max"), "Offer", draft: false) { BodyText = "Hello", SentOn = new DateTime(2026, 3, 12, 10, 0, 0, DateTimeKind.Utc) };
        if (messageId) email.InternetMessageId = "<m1@example.test>";
        email.Recipients.AddTo("anna@example.test", "Anna");
        email.Recipients.AddCc("bert@example.test", "Bert");
        email.Attachments.Add(new MemoryStream([1, 2, 3, 4]), "a.bin");
        email.Attachments.Add(new MemoryStream([9]), "nested.msg");
        using var ms = new MemoryStream();
        email.Save(ms);
        var inner = ms.ToArray();
        return Edit(inner, root =>
        {
            SetValue(root, 32, Html, Encoding.UTF8.GetBytes("<p>Hello</p>"));
            SetValue(root, 32, Rtf, [0x20, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8]);
            SetFixed(root, 32, Created, 1000);
            SetFixed(root, 32, Modified, 2000);
            Embed(root, "__attach_version1.0_#00000001", inner);
            foreach (var a in new[] { "__attach_version1.0_#00000000", "__attach_version1.0_#00000001" })
            {
                SetFixed(root.OpenStorage(a), 8, Created, 3000);
                SetFixed(root.OpenStorage(a), 8, Modified, 4000);
            }
            var nested = root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D");
            SetFixed(nested, 24, Created, 5000);
            SetFixed(nested, 24, Modified, 6000);
        });
    }

    // ------------------------------------------------------------------ editing a compound file

    private static byte[] Edit(byte[] raw, Action<RootStorage> change)
    {
        using var ms = new MemoryStream();
        ms.Write(raw);
        ms.Position = 0;
        using (var root = RootStorage.Open(ms, StorageModeFlags.LeaveOpen)) { change(root); root.Flush(); }
        return ms.ToArray();
    }

    private static byte[] Get(Storage s, string name) { using var st = s.OpenStream(name); var b = new byte[st.Length]; st.ReadExactly(b); return b; }

    private static void Put(Storage s, string name, byte[] bytes)
    {
        if (s.ContainsEntry(name)) s.Delete(name);
        using var st = s.CreateStream(name);
        st.Write(bytes);
        st.Flush();
    }

    private const string List = "__properties_version1.0";

    /// <summary>The 16 bytes of one property (made if it is not there): tag, flags, value or size, reserved.</summary>
    private static void Entry(Storage s, int header, uint tag, Action<byte[], int> change)
    {
        var list = Get(s, List);
        var at = header;
        while (at < list.Length && BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at)) != tag) at += 16;
        if (at >= list.Length)
        {
            Array.Resize(ref list, list.Length + 16);
            BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(at), tag);
            BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(at + 4), 6);
        }
        change(list, at);
        Put(s, List, list);
    }

    private static void SetFixed(Storage s, int header, uint tag, long value) => Entry(s, header, tag, (l, at) => BinaryPrimitives.WriteInt64LittleEndian(l.AsSpan(at + 8), value));

    private static void SetValue(Storage s, int header, uint tag, byte[] value)
    {
        Entry(s, header, tag, (l, at) => BinaryPrimitives.WriteInt32LittleEndian(l.AsSpan(at + 8), value.Length));
        Put(s, $"__substg1.0_{tag:X8}", value);
    }

    /// <summary>Turns an attachment into an attached message: its content becomes a storage, whose property list has a shorter head.</summary>
    private static void Embed(Storage root, string attachment, byte[] message)
    {
        var a = root.OpenStorage(attachment);
        var list = Get(a, List);
        for (var at = 8; at < list.Length; at += 16)
        {
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at));
            if (tag == 0x37010102) BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(at), 0x3701000D);
            if (tag == 0x37050003) BinaryPrimitives.WriteInt32LittleEndian(list.AsSpan(at + 8), 5);
        }
        Put(a, List, list);
        a.Delete("__substg1.0_37010102");
        var inner = a.CreateStorage("__substg1.0_3701000D");
        using var source = RootStorage.Open(new MemoryStream(message));
        source.CopyTo(inner);
        var head = Get(inner, List);
        Put(inner, List, [.. head[..24], .. head[32..]]);
    }

    private static void Flip(Storage s, string name) { var b = Get(s, name); b[^1] ^= 1; if (b.Length > 1 && name.EndsWith("001F", StringComparison.Ordinal)) { b[^1] ^= 1; b[^2] ^= 1; } Put(s, name, b); }

    // ------------------------------------------------------------------ what does not count

    /// <summary>Every export writes its own times, in the message, its attachments and the attached message, and leaves other bytes in the reserved fields.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exports_that_differ_only_in_their_times_and_reserved_bytes_are_the_same(bool messageId)
    {
        var first = Message(messageId);
        var second = Edit(first, root =>
        {
            void Again(Storage s, int header)
            {
                SetFixed(s, header, Created, 7777);
                SetFixed(s, header, Modified, 8888);
                Reserved(s, header);
            }
            Again(root, 32);
            foreach (var e in root.EnumerateEntries().Where(e => e.Type == EntryType.Storage && e.Name.StartsWith("__attach")).ToList()) Again(root.OpenStorage(e.Name), 8);
            foreach (var e in root.EnumerateEntries().Where(e => e.Type == EntryType.Storage && e.Name.StartsWith("__recip")).ToList()) Reserved(root.OpenStorage(e.Name), 8);
            Again(root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D"), 24);
        });
        Assert.NotEqual(first, second);
        Assert.True(Print(first).IsValid, Print(first).Problem);
        Assert.Empty(Print(first).DifferencesTo(Print(second)));
        Assert.True(Print(first).IsSameAs(Print(second)));
    }

    /// <summary>Other bytes in the four reserved bytes of every value that has a stream, and behind every small one.</summary>
    private static void Reserved(Storage s, int header)
    {
        var list = Get(s, List);
        for (var at = header; at < list.Length; at += 16)
        {
            var type = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(at));
            var used = type switch { 0x0002 or 0x000B => 2, 0x0005 or 0x0006 or 0x0007 or 0x0014 or 0x0040 => 8, _ => 4 };
            for (var i = at + 8 + used; i < at + 16; i++) list[i] ^= 0xA5;
        }
        Put(s, List, list);
    }

    /// <summary>What Outlook notes when the user has answered or forwarded an email: the icon, the last action and its time; and whether blocked pictures are shown. In the message and in one that is attached to it.</summary>
    [Theory]
    [InlineData(0x10800003u, 0x105)]
    [InlineData(0x10810003u, 102)]
    [InlineData(0x10820040u, 134_000_000_000_000_000)]
    [InlineData(0x10960003u, 12345)]
    public void What_the_user_did_with_it_does_not_count(uint tag, long value)
    {
        var first = Message();
        foreach (var attached in new[] { false, true })
        {
            byte[] With(long v) => Edit(first, root => SetFixed(attached ? root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D") : root, attached ? 24 : 32, tag, v));
            Assert.Empty(Print(first).DifferencesTo(Print(With(value))));
            Assert.True(Print(first).IsSameAs(Print(With(value))));
            Assert.True(Print(With(value + 1)).IsSameAs(Print(With(value))));
        }
    }

    // ------------------------------------------------------------------ what counts

    public static TheoryData<string, string> Changes => new()
    {
        { "text", "text" }, { "html", "text" }, { "rtf", "text" }, { "attachment", "attachments" }, { "attachment name", "attachments" }, { "attached message", "attachments" },
        { "recipient address", "recipients" }, { "recipient name", "recipients" }, { "recipient kind", "recipients" }, { "subject", "subject" }, { "sent", "date" }, { "sender", "sender" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void One_changed_byte_keeps_them_apart(string what, string part)
    {
        foreach (var messageId in new[] { true, false })
        {
            var first = Message(messageId);
            var second = Edit(first, root =>
            {
                Storage Recipient() => root.OpenStorage("__recip_version1.0_#00000000");
                switch (what)
                {
                    case "text": Flip(root, $"__substg1.0_{Text:X8}"); break;
                    case "html": Flip(root, $"__substg1.0_{Html:X8}"); break;
                    case "rtf": Flip(root, $"__substg1.0_{Rtf:X8}"); break;
                    case "attachment": Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_37010102"); break;
                    case "attachment name": Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_3707001F"); break;
                    case "attached message": Flip(root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D"), $"__substg1.0_{Text:X8}"); break;
                    case "recipient address": Flip(Recipient(), "__substg1.0_3003001F"); break;
                    case "recipient name": Flip(Recipient(), "__substg1.0_3001001F"); break;
                    case "recipient kind": SetFixed(Recipient(), 8, 0x0C150003, 3); break;   // Bcc
                    case "subject": Flip(root, "__substg1.0_0037001F"); break;
                    case "sent": SetFixed(root, 32, 0x00390040, 134_000_000_000_000_000); break;
                    case "sender": Flip(root, "__substg1.0_0C1F001F"); break;
                }
            });
            Assert.False(Print(first).IsSameAs(Print(second)));
            Assert.Contains(part, Print(first).DifferencesTo(Print(second)));
        }
    }

    /// <summary>A property nobody has thought of is not ignored. The report gets its name, and the value never leaves the message.</summary>
    [Fact]
    public void An_unknown_property_keeps_them_apart_and_is_named()
    {
        var first = Message();
        var plain = Edit(first, root => SetValue(root, 32, 0x7ABC001F, Encoding.Unicode.GetBytes("secret 1")));
        var changed = Edit(first, root => SetValue(root, 32, 0x7ABC001F, Encoding.Unicode.GetBytes("secret 2")));
        Assert.False(Print(plain).IsSameAs(Print(changed)));
        Assert.Equal(["property 0x7ABC type 001F"], Print(plain).DifferencesTo(Print(changed)));
        Assert.Equal(["property 0x7ABC type 001F"], Print(first).DifferencesTo(Print(changed)));
    }

    /// <summary>
    /// Named properties have another number in every file; the name is what counts. The version of Outlook that saved the copy is known to say nothing, a
    /// binary value of the same set is not.
    /// </summary>
    [Fact]
    public void Named_properties_are_compared_by_name_and_decided_one_by_one()
    {
        var common = new Guid("00062008-0000-0000-c000-000000000046");
        byte[] With(string value, params uint[] lids) => Edit(Message(), root =>
        {
            var names = root.ContainsEntry("__nameid_version1.0") ? root.OpenStorage("__nameid_version1.0") : root.CreateStorage("__nameid_version1.0");
            Put(names, "__substg1.0_00020102", common.ToByteArray());
            var entries = new byte[lids.Length * 8];
            for (var i = 0; i < lids.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(i * 8), lids[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan(i * 8 + 4), 3 << 1);
                BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan(i * 8 + 6), (ushort)i);
            }
            Put(names, "__substg1.0_00030102", entries);
            Put(names, "__substg1.0_00040102", []);
            for (var i = 0; i < lids.Length; i++) SetValue(root, 32, 0x80000102u + ((uint)i << 16), Encoding.ASCII.GetBytes(value + lids[i]));
        });
        Assert.True(Print(With("a", 0x8520, 0x8530)).IsSameAs(Print(With("a", 0x8530, 0x8520))));
        Assert.True(Print(With("a", 0x8554)).IsSameAs(Print(With("b", 0x8554))));
        Assert.Equal(["property {00062008-0000-0000-c000-000000000046}/0x8520 type 0102"], Print(With("a", 0x8520)).DifferencesTo(Print(With("b", 0x8520))));
    }

    [Fact]
    public void An_attachment_that_is_only_a_link_cannot_be_compared()
    {
        var raw = Edit(Message(), root =>
        {
            var a = root.OpenStorage("__attach_version1.0_#00000000");
            var list = Get(a, List);
            Put(a, List, [.. list[..8], .. Enumerable.Range(0, (list.Length - 8) / 16).Select(i => list[(8 + i * 16)..(24 + i * 16)]).Where(e => BinaryPrimitives.ReadUInt32LittleEndian(e) != 0x37010102).SelectMany(e => e)]);
            a.Delete("__substg1.0_37010102");
        });
        Assert.Equal("attachmentWithoutContent", Print(raw).Problem);
        // It is never taken for another email, but the same item, read again, can be recognised.
        Assert.False(Print(raw).IsSameAs(Print(raw)));
        Assert.True(Print(raw).IsUnchangedFrom(Print(Edit(raw, root => SetFixed(root, 32, Modified, 9999)))));
        Assert.False(Print(raw).IsUnchangedFrom(Print(Edit(raw, root => Flip(root, $"__substg1.0_{Text:X8}")))));
        Assert.False(Print(raw).IsUnchangedFrom(Print(Message())));
    }

    /// <summary>A value whose stream is gone is damage, not an empty value.</summary>
    [Fact]
    public void A_missing_stream_is_damage() => Assert.Equal("damaged", Print(Edit(Message(), root => root.Delete($"__substg1.0_{Html:X8}"))).Problem);

    // ------------------------------------------------------------------ what a sloppy reader would lose

    private void Different(byte[] a, byte[] b)
    {
        Assert.NotEqual(a, b);
        Assert.False(Print(a).IsSameAs(Print(b)));
    }

    /// <summary>Two entries with one id: a reader takes one of them, and nobody knows which one.</summary>
    [Fact]
    public void The_same_property_twice_is_damage()
    {
        byte[] Twice(string first) => Edit(Message(), root =>
        {
            var list = Get(root, List);
            var at = 32;
            while (BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at)) != Text) at += 16;
            var bytes = Encoding.Latin1.GetBytes(first);
            var entry = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x1000001E);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(4), 6);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(8), (uint)bytes.Length + 1);
            Put(root, List, [.. list[..at], .. entry, .. list[at..]]);
            Put(root, "__substg1.0_1000001E", bytes);
        });
        Assert.Equal("damaged", Print(Twice("one text")).Problem);
        Different(Twice("one text"), Twice("another text"));
    }

    /// <summary>A sender, subject or recipient that is stored as something else than text does not vanish.</summary>
    [Fact]
    public void A_value_without_a_text_form_counts_with_its_hash()
    {
        foreach (var tag in new uint[] { 0x0C1A0102, 0x00370102, 0x10350102, 0x001A0102 })
        {
            byte[] With(byte v) => Edit(Message(), root =>
            {
                Remove(root, 32, tag & 0xFFFF0000 | 0x001F);
                SetValue(root, 32, tag, [v]);
            });
            Different(With(1), With(2));
            Assert.True(Print(With(1)).IsSameAs(Print(With(1))));
        }
    }

    [Fact]
    public void A_long_text_is_compared_to_its_end()
    {
        byte[] Long(char last) => Edit(Message(), root => SetValue(root, 32, Text, Encoding.Unicode.GetBytes(new string('a', 600_000) + last)));
        Different(Long('x'), Long('y'));
        Assert.True(Print(Long('x')).IsSameAs(Print(Long('x'))), Print(Long('x')).Problem);
    }

    /// <summary>Half a surrogate pair is no character, and every one of them would become the same replacement character.</summary>
    [Theory]
    [InlineData(0x10000000u)]
    [InlineData(0x00370000u)]
    [InlineData(0x0C1A0000u)]
    public void Half_a_surrogate_pair_counts(uint id)
    {
        byte[] Lone(ushort c) => Edit(Message(), root => SetValue(root, 32, id | 0x001F, [.. Encoding.Unicode.GetBytes("a"), .. BitConverter.GetBytes(c)]));
        Different(Lone(0xD800), Lone(0xD801));
        Assert.True(Print(Lone(0xD800)).IsSameAs(Print(Lone(0xD800))), Print(Lone(0xD800)).Problem);
    }

    [Fact]
    public void The_fields_of_a_recipient_and_of_an_attachment_cannot_run_into_each_other()
    {
        byte[] Recipient(string name, string type) => Edit(Message(), root =>
        {
            var r = root.OpenStorage("__recip_version1.0_#00000000");
            SetValue(r, 8, 0x3001001F, Encoding.Unicode.GetBytes(name));
            SetValue(r, 8, 0x3002001F, Encoding.Unicode.GetBytes(type));
        });
        Different(Recipient("A|B", "C"), Recipient("A", "B|C"));
        byte[] Attachment(string shortName, string longName) => Edit(Message(), root =>
        {
            var a = root.OpenStorage("__attach_version1.0_#00000000");
            SetValue(a, 8, 0x3704001F, Encoding.Unicode.GetBytes(shortName));
            SetValue(a, 8, 0x3707001F, Encoding.Unicode.GetBytes(longName));
        });
        Different(Attachment("a|b", "c"), Attachment("a", "b|c"));
    }

    /// <summary>Every stream has an entry in the property list. One without says something that no reader shows, so nobody knows what it is.</summary>
    [Fact]
    public void A_stream_that_no_property_names_counts()
    {
        byte[] Root(string text) => Edit(Message(), root => Put(root, "__substg1.0_6789001F", Encoding.Unicode.GetBytes(text)));
        byte[] Attachment(string text) => Edit(Message(), root => Put(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_6789001F", Encoding.Unicode.GetBytes(text)));
        Different(Root("a"), Root("b"));
        Different(Root("a"), Message());
        Different(Attachment("a"), Attachment("b"));
        // What does not count when it is listed does not count without its entry either.
        byte[] Ignored(string text) => Edit(Message(), root => Put(root, "__substg1.0_3FFA001F", Encoding.Unicode.GetBytes(text)));
        Assert.True(Print(Ignored("a")).IsSameAs(Print(Ignored("b"))));
    }

    [Fact]
    public void Who_resent_a_message_counts()
    {
        byte[] From(string who) => Edit(Message(), root => SetValue(root, 32, 0x007D001F, Encoding.Unicode.GetBytes($"Received: from a by b\r\nResent-From: {who}\r\nX-Spam: 1\r\n")));
        Different(From("eva@example.test"), From("bert@example.test"));
    }

    private static void Remove(Storage s, int header, uint tag)
    {
        var list = Get(s, List);
        Put(s, List, [.. list[..header], .. Enumerable.Range(0, (list.Length - header) / 16).Select(i => list[(header + i * 16)..(header + 16 + i * 16)]).Where(e => BinaryPrimitives.ReadUInt32LittleEndian(e) != tag).SelectMany(e => e)]);
        if (s.ContainsEntry($"__substg1.0_{tag:X8}")) s.Delete($"__substg1.0_{tag:X8}");
    }
}
