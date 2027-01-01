using System.Buffers.Binary;
using System.Text;
using Mailgrove.Contracts;
using OpenMcdf;

namespace Mailgrove.Index.Tests;

/// <summary>
/// Flag and categories in a .msg file, with the properties that were measured in classic Outlook. They are not part of the fingerprint but come out as marks, and nothing that a sender can have written
/// is lost or taken for something of the user.
/// </summary>
public partial class MsgPrintTests
{
    private static readonly Guid Strings = new("00020329-0000-0000-c000-000000000046"), Tasks = new("00062003-0000-0000-c000-000000000046"), Common = new("00062008-0000-0000-c000-000000000046"),
        InternetHeaders = new("00020386-0000-0000-c000-000000000046"), Sharing = new("00062014-0000-0000-c000-000000000046");

    /// <param name="Name">A tag like 0x1090, or a name in one of the sets.</param>
    private sealed record Prop(object Name, int Type, object Value, Guid Set = default);

    private static readonly DateTime Due = new(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>What Outlook writes when the user flags an email for follow-up with a due date.</summary>
    private static List<Prop> Flagged(string text = "Follow up") =>
    [
        new(0x0063, 0x000B, true), new(0x0C17, 0x000B, true), new(0x0E2B, 0x0003, 1), new(0x1090, 0x0003, 2), new(0x1095, 0x0003, 6),
        new(0x8101, 0x0003, 0, Tasks), new(0x8102, 0x0005, 0.0, Tasks), new(0x8104, 0x0040, Due.AddDays(-1), Tasks), new(0x8105, 0x0040, Due, Tasks), new(0x811C, 0x000B, false, Tasks),
        new(0x8516, 0x0040, Due.AddDays(-1).AddHours(-1), Common), new(0x8517, 0x0040, Due.AddHours(-1), Common), new(0x8530, 0x001F, text, Common), new(0x85A0, 0x0040, Due.AddDays(-9), Common),
        new(0x85A1, 0x001F, "5555555", Common), new(0x85A4, 0x001F, "Offer", Common),
    ];

    private static List<Prop> Completed()
    {
        var done = Flagged().Where(p => p.Name is not (0x0E2B or 0x1090 or 0x8101 or 0x8102 or 0x811C)).ToList();
        done.AddRange([new(0x0E2B, 0x0003, 1), new(0x1090, 0x0003, 1), new(0x1091, 0x0040, Due.AddHours(9)), new(0x8101, 0x0003, 2, Tasks), new(0x8102, 0x0005, 1.0, Tasks), new(0x811C, 0x000B, true, Tasks),
            new(0x810F, 0x0040, Due, Tasks), new(0x8503, 0x000B, false, Common)]);
        return done;
    }

    /// <summary>The date that stands for "none" in Outlook.</summary>
    private static readonly DateTime NoDate = new(4501, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>What classic Outlook leaves behind when flag and categories are taken away (measured: flagged, completed, then ClearTaskFlag and no category).</summary>
    private static List<Prop> Cleared() =>
    [
        new(0x0063, 0x000B, false), new(0x0C17, 0x000B, false), new(0x0E2B, 0x0003, 0), new(0x8101, 0x0003, 0, Tasks), new(0x8102, 0x0005, 0.0, Tasks), new(0x811C, 0x000B, false, Tasks),
        new(0x8503, 0x000B, false, Common), new(0x8530, 0x001F, "", Common), new(0x85A0, 0x0040, NoDate, Common), new(0x85A1, 0x001F, "", Common),
    ];

    private static List<Prop> Categories(params string[] names) => [new("Keywords", 0x101F, names, Strings)];

    /// <summary>The message with these properties. The numbers of the named ones differ from file to file, so they start at <paramref name="first"/>.</summary>
    private static byte[] With(byte[] message, IReadOnlyList<Prop> props, int first = 0) => Edit(message, root =>
    {
        if (root.ContainsEntry("__nameid_version1.0")) root.Delete("__nameid_version1.0");
        var names = root.CreateStorage("__nameid_version1.0");
        var (entries, strings) = (new List<byte>(), new List<byte>());
        var guids = new[] { Tasks, Common, InternetHeaders, Sharing };
        var next = first;
        foreach (var p in props)
        {
            uint id = p.Name is int tag && p.Set == default ? (uint)tag : (uint)(0x8000 + next);
            if (id >= 0x8000)
            {
                var entry = new byte[8];
                var set = p.Set == Strings ? 2 : 3 + Array.IndexOf(guids, p.Set);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, p.Name is string ? (uint)strings.Count : (uint)(int)p.Name);
                BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), (ushort)(set << 1 | (p.Name is string ? 1 : 0)));
                BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(6), (ushort)next++);
                entries.AddRange(entry);
                if (p.Name is string s) { strings.AddRange(BitConverter.GetBytes(s.Length * 2)); strings.AddRange(Encoding.Unicode.GetBytes(s)); }
            }
            var full = id << 16 | (uint)p.Type;
            switch (p.Value)
            {
                case bool b: SetFixed(root, 32, full, b ? 1 : 0); break;
                case int i: SetFixed(root, 32, full, i); break;
                case double d: SetFixed(root, 32, full, BitConverter.DoubleToInt64Bits(d)); break;
                case DateTime t: SetFixed(root, 32, full, t.ToFileTimeUtc()); break;
                case string s: SetValue(root, 32, full, System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()).ToArray()); break;   // also half a surrogate pair
                case byte[] b: SetValue(root, 32, full, b); break;
                case string[] many:
                    SetValue(root, 32, full, new byte[many.Length * 4]);
                    for (var i = 0; i < many.Length; i++) Put(root, $"__substg1.0_{full:X8}-{i:X8}", Encoding.Unicode.GetBytes(many[i] + "\0"));
                    break;
            }
        }
        Put(names, "__substg1.0_00020102", guids.SelectMany(g => g.ToByteArray()).ToArray());
        Put(names, "__substg1.0_00030102", [.. entries]);
        Put(names, "__substg1.0_00040102", [.. strings]);
    });

    private MailMarks Marks(IReadOnlyList<Prop> props) => Print(With(Message(), props)).Marks!;

    private void SameEmail(IReadOnlyList<Prop> a, IReadOnlyList<Prop> b, bool messageId = true)
    {
        var (x, y) = (Print(With(Message(messageId), a)), Print(With(Message(messageId), b, first: 7)));
        Assert.True(x.IsValid && y.IsValid, x.Problem ?? y.Problem);
        Assert.Empty(x.DifferencesTo(y));
        Assert.True(x.IsSameAs(y));
    }

    private void OtherEmail(IReadOnlyList<Prop> a, IReadOnlyList<Prop> b) => Assert.False(Print(With(Message(), a)).IsSameAs(Print(With(Message(), b))));

    [Fact]
    public void A_flagged_email_is_the_same_email_and_the_marks_say_everything()
    {
        SameEmail([], Flagged());
        var m = Marks(Flagged());
        Assert.Equal((MailMarks.Flagged, "Follow up", "2027-01-14", "2027-01-15", null, true), (m.Flag, m.Text, m.Start, m.Due, m.CompletedAt, m.ReplyRequested));
        Assert.Equal(MailMarks.None.Key, Marks([]).Key);
    }

    [Fact]
    public void A_completed_email_is_the_same_email()
    {
        SameEmail([], Completed());
        SameEmail(Flagged(), Completed());
        var m = Marks(Completed());
        Assert.Equal((MailMarks.Complete, new DateTimeOffset(Due.AddHours(9))), (m.Flag, m.CompletedAt));
    }

    [Fact]
    public void Categories_come_out_as_they_are_written()
    {
        SameEmail([], Categories("Customer", "Größe 1"));
        SameEmail(Flagged(), [.. Flagged(), .. Categories("Customer")]);
        Assert.Equal(["Customer", "Größe 1"], Marks(Categories("Customer", "Größe 1")).Categories);
        Assert.True(Marks(Categories("a", "b")).IsSameAs(Marks(Categories("b", "a"))));
        Assert.False(Marks(Categories("a", "b")).IsSameAs(Marks(Categories("a|b"))));
    }

    /// <summary>What Outlook leaves behind when a flag is taken away says nothing.</summary>
    [Fact]
    public void Properties_that_are_set_to_nothing_are_like_none()
    {
        List<Prop> cleared = [new(0x0063, 0x000B, false), new(0x0C17, 0x000B, false), new(0x0E2B, 0x0003, 0), new(0x1090, 0x0003, 0), new(0x8530, 0x001F, "", Common), new(0x8101, 0x0003, 0, Tasks)];
        SameEmail([], cleared);
        Assert.True(Marks(cleared).IsEmpty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_email_whose_flag_was_taken_away_is_still_the_same_email(bool messageId)
    {
        Assert.Equal("0040DDA35745B30C", Convert.ToHexString(BitConverter.GetBytes(NoDate.ToFileTimeUtc())));   // as it was measured
        foreach (var before in new List<Prop>[] { [], Flagged(), Completed(), [.. Completed(), .. Categories("Customer")] }) SameEmail(before, Cleared(), messageId);
        Assert.True(Marks(Cleared()).IsEmpty);
    }

    /// <summary>The place in the to-do list says nothing, whatever it is and whether there is a flag or not.</summary>
    [Fact]
    public void The_order_in_the_to_do_list_never_counts()
    {
        List<Prop> order = [new(0x85A0, 0x0040, Due, Common), new(0x85A1, 0x001F, "5555555", Common)];
        SameEmail([], order);
        SameEmail([], [order[0]]);
        SameEmail([], [order[1]]);
        Assert.True(Marks(order).IsEmpty);
    }

    /// <summary>The two still prove that the user has made a to-do of the email, each by itself.</summary>
    [Theory]
    [InlineData(0x85A0)]
    [InlineData(0x85A1)]
    public void The_order_in_the_to_do_list_still_tells_a_flag_of_the_user_from_one_of_the_sender(int order)
    {
        List<Prop> flag = [new(0x1090, 0x0003, 2), new(0x8530, 0x001F, "Follow up", Common)];
        Assert.Equal(MailMarks.NoFlag, Marks(flag).Flag);
        OtherEmail([], flag);
        flag.Add(order == 0x85A0 ? new(order, 0x0040, NoDate, Common) : new(order, 0x001F, "5", Common));
        Assert.Equal(MailMarks.Flagged, Marks(flag).Flag);
        SameEmail([], flag);
    }

    /// <summary>What stands next to the rests of a flag still counts: what the sender has set, and everything that makes another email.</summary>
    [Fact]
    public void Next_to_the_rests_of_a_flag_everything_else_still_counts()
    {
        foreach (Prop odd in new Prop[]
                 {
                     new(0x0C17, 0x000B, true), new(0x0063, 0x000B, true), new(0x0E2B, 0x0003, 9), new(0x8530, 0x001F, "Please answer by Friday", Common), new(0x8503, 0x000B, true, Common),
                     new(0x8105, 0x0040, Due, Tasks), new(0x85A4, 0x001F, "Call first", Common),
                 })
        {
            List<Prop> rests = [.. Cleared().Where(p => !(p.Name.Equals(odd.Name) && p.Set == odd.Set)), odd];
            OtherEmail([], rests);
            OtherEmail(Cleared(), rests);
            Assert.Equal(MailMarks.NoFlag, Marks(rests).Flag);
        }
        foreach (var other in new Action<RootStorage>[]
                 {
                     root => Flip(root, $"__substg1.0_{Text:X8}"), root => Flip(root, "__substg1.0_0037001F"), root => Flip(root.OpenStorage("__recip_version1.0_#00000000"), "__substg1.0_3003001F"),
                     root => Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_37010102"),
                 })
            foreach (var messageId in new[] { true, false }) Different(Message(messageId), With(Edit(Message(messageId), other), Cleared()));
    }

    /// <summary>In a task or a meeting nothing of it is left out.</summary>
    [Fact]
    public void In_another_kind_of_item_the_order_in_the_to_do_list_counts()
    {
        byte[] Item(IReadOnlyList<Prop> props) => With(Edit(Message(), root => SetValue(root, 32, 0x001A001F, Encoding.Unicode.GetBytes("IPM.TaskRequest"))), props);
        Different(Item([]), Item([new(0x85A0, 0x0040, Due, Common)]));
    }

    public static TheoryData<string> SenderCases() => ["reply requested", "flag of the sender", "flag for recipients", "text of the sender"];

    /// <summary>The sender has asked for a reply, or has flagged the email for its recipients: Outlook of the recipient has made no to-do of it. That is content, and never a mark.</summary>
    [Theory]
    [MemberData(nameof(SenderCases))]
    public void What_the_sender_has_set_keeps_emails_apart(string what)
    {
        List<Prop> sent = what switch
        {
            "reply requested" => [new(0x0C17, 0x000B, true)],
            "flag of the sender" => [new(0x1090, 0x0003, 2), new(0x8530, 0x001F, "Please answer by Friday", Common), new(0x0C17, 0x000B, true)],
            "text of the sender" => [new(0x8530, 0x001F, "Please answer by Friday", Common)],
            _ => [.. Flagged("Please answer by Friday").Where(p => p.Name is not 0x0E2B), new(0x0E2B, 0x0003, 9)],
        };
        OtherEmail([], sent);
        Assert.Equal(MailMarks.NoFlag, Marks(sent).Flag);
        // The user flags it too. Nobody can say which of the values is whose, so both copies stay.
        if (what != "flag for recipients") OtherEmail(sent, Flagged());
    }

    /// <summary>An email that came over the internet says in its headers that the sender has flagged it, also when the user has flagged it since.</summary>
    [Fact]
    public void The_flag_of_the_sender_in_the_headers_counts()
    {
        byte[] From(string header) => With(Edit(Message(), root => SetValue(root, 32, 0x007D001F, Encoding.Unicode.GetBytes("Received: from a by b\r\n" + header))), Flagged());
        Different(From(""), From("X-Message-Flag: Please answer\r\n"));
        Different(From("X-Message-Flag: Please answer\r\n"), From("X-Message-Flag: Please call\r\n"));
        Different(From(""), From("Reply-By: Fri, 15 Jan 2027 16:00:00 +0000\r\n"));
    }

    /// <summary>Whatever of a flag is not understood completely stays in the fingerprint: then there are two copies, but nothing is lost.</summary>
    [Theory]
    [InlineData("colour")]
    [InlineData("title")]
    [InlineData("half done")]
    [InlineData("in progress")]
    [InlineData("other day")]
    [InlineData("reminder")]
    [InlineData("broken text")]
    [InlineData("other status")]
    [InlineData("text as bytes")]
    public void What_a_note_cannot_hold_keeps_them_apart(string what)
    {
        Prop odd = what switch
        {
            "colour" => new(0x1095, 0x0003, 3), "title" => new(0x85A4, 0x001F, "Call first", Common), "half done" => new(0x8102, 0x0005, 0.5, Tasks), "in progress" => new(0x8101, 0x0003, 1, Tasks),
            "other day" => new(0x8517, 0x0040, Due.AddDays(5), Common), "reminder" => new(0x8503, 0x000B, true, Common), "broken text" => new(0x8530, 0x001F, "a\uD800", Common),
            "other status" => new(0x1090, 0x0003, 7), _ => new(0x8530, 0x0102, "bytes", Common),
        };
        List<Prop> With(Prop p) => [.. Flagged().Where(q => !(q.Name.Equals(p.Name) && q.Set == p.Set)), p];
        OtherEmail([], With(odd));
        OtherEmail(Flagged(), With(odd));
    }

    private const string Correlator = "InTransitMessageCorrelator";

    /// <summary>An id of the transport: another one, or none, in the email or in one that is attached to it, makes no other email.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_correlator_of_the_transport_does_not_count(bool messageId)
    {
        var plain = Message(messageId);
        byte[] Own(byte[] mail, byte value) => With(mail, [new Prop(Correlator, 0x0102, new byte[] { value, 2, 3 }, Common)]);
        byte[] Attached(byte value) => Edit(Own(plain, 1), root => SetValue(root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D"), 24, 0x80000102, [value, 2, 3]));
        foreach (var (a, b) in new[] { (Own(plain, 1), Own(plain, 9)), (plain, Own(plain, 1)), (Own(plain, 1), Attached(1)), (Attached(1), Attached(9)) })
        {
            Assert.True(Print(a).IsValid && Print(b).IsValid);
            Assert.Empty(Print(a).DifferencesTo(Print(b)));
            Assert.True(Print(a).IsSameAs(Print(b)));
        }
        foreach (var other in new Action<RootStorage>[]
                 {
                     root => Flip(root, $"__substg1.0_{Text:X8}"), root => Flip(root, "__substg1.0_0037001F"), root => Flip(root.OpenStorage("__recip_version1.0_#00000000"), "__substg1.0_3003001F"),
                     root => Flip(root.OpenStorage("__attach_version1.0_#00000000"), "__substg1.0_37010102"),
                 })
            Different(Own(plain, 1), Own(Edit(plain, other), 1));
    }

    /// <summary>Only this one property: the same name in another set, and another name in the same set, still count.</summary>
    [Fact]
    public void Nothing_that_only_looks_like_the_correlator_is_ignored()
    {
        foreach (var (name, set) in new[] { (Correlator, Tasks), (Correlator, Strings), (Correlator + "2", Common), ("MessageCorrelator", Common) })
        {
            byte[] Value(byte v) => With(Message(), [new Prop(name, 0x0102, new byte[] { v }, set)]);
            Different(Value(1), Value(2));
            Different(Value(1), Message());
        }
    }

    /// <summary>In a meeting or a task these properties are the thing itself.</summary>
    [Theory]
    [InlineData("IPM.Schedule.Meeting.Request")]
    [InlineData("IPM.TaskRequest")]
    [InlineData("IPM.NoteX")]
    public void In_another_kind_of_item_only_categories_are_marks(string kind)
    {
        byte[] Item(IReadOnlyList<Prop> props) => With(Edit(Message(), root => SetValue(root, 32, 0x001A001F, Encoding.Unicode.GetBytes(kind))), props);
        Different(Item([]), Item(Flagged()));
        Assert.Equal(MailMarks.NoFlag, Print(Item(Flagged())).Marks!.Flag);
        Assert.True(Print(Item([])).IsSameAs(Print(Item(Categories("a")))));
    }

    /// <summary>A flag in an attached email is what the sender has attached.</summary>
    [Fact]
    public void In_an_attached_email_a_flag_is_content()
    {
        var plain = Message();
        var flagged = Edit(plain, root => SetFixed(root.OpenStorage("__attach_version1.0_#00000001").OpenStorage("__substg1.0_3701000D"), 24, 0x10900003, 2));
        Different(plain, flagged);
    }

    [Fact]
    public async Task The_index_keeps_the_last_note_of_every_place()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sha = new string('a', 64);
            MessageEnvelope At(string account, string folder) => new() { AccountId = account, FolderPath = folder, Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Msg };
            using (var index = new SqliteSearchIndex(Path.Combine(dir, "index.db")))
            {
                var red = new MailMarks { Categories = ["red"], SeenAt = DateTimeOffset.UnixEpoch };
                await index.SetMarksAsync(sha, "a", "Inbox", red, default);                             // not there yet: nothing happens
                await index.AddAsync([new IndexDocument(new ArchivedMessage(sha, 1, At("a", "Inbox"), ""), "", "")], default);
                Assert.Equal([new PlacedMarks("a", "Inbox", null)], await index.GetMarksAsync(sha, default));
                await index.AddLocationAsync(sha, At("b", "Old"), default);
                await index.SetMarksAsync(sha, "a", "Inbox", red, default);
                await index.SetMarksAsync(sha, "a", "Inbox", red with { Flag = MailMarks.Flagged }, default);
            }
            using (var index = new SqliteSearchIndex(Path.Combine(dir, "index.db")))
            {
                var places = await index.GetMarksAsync(sha, default);
                Assert.Equal(["a/Inbox/flagged/red", "b/Old//"], places.Select(p => $"{p.AccountId}/{p.FolderPath}/{p.Marks?.Flag}/{string.Join(',', p.Marks?.Categories ?? [])}"));
                await index.RemoveAsync(sha, default);
                await index.AddAsync([new IndexDocument(new ArchivedMessage(sha, 1, At("a", "Inbox"), ""), "", "")], default);
                Assert.Null(Assert.Single(await index.GetMarksAsync(sha, default)).Marks);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The last look at an account counts. An unmarked copy in another account takes nothing away.</summary>
    [Fact]
    public void What_is_shown()
    {
        MailMarks At(int hour, params string[] categories) => new() { Categories = categories, SeenAt = DateTimeOffset.UnixEpoch.AddHours(hour) };
        string Shown(MailMarks? inFile, params PlacedMarks[] places) => string.Join(',', MailMarks.Shown(inFile, places).Categories);
        Assert.Equal("file", Shown(At(0, "file")));
        Assert.Equal("file", Shown(At(0, "file"), new PlacedMarks("a", "1", null)));
        Assert.Equal("", Shown(At(0, "file"), new PlacedMarks("a", "1", At(1))));
        Assert.Equal("new", Shown(null, new PlacedMarks("a", "1", At(1, "old")), new PlacedMarks("a", "2", At(2, "new"))));
        Assert.Equal("", Shown(null, new PlacedMarks("a", "1", At(1, "old")), new PlacedMarks("a", "2", At(2))));
        Assert.Equal("old", Shown(null, new PlacedMarks("a", "1", At(1, "old")), new PlacedMarks("b", "2", At(2))));
        Assert.Equal("file", Shown(At(0, "file"), new PlacedMarks("a", "1", At(1)), new PlacedMarks("b", "2", null)));
    }
}
