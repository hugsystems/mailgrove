using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace Mailgrove.Engine.Tests;

/// <summary>An invented .msg file as classic Outlook writes it, with flag and categories. Every export has other bytes.</summary>
/// <param name="Correlator">The id that the transport can leave in an email.</param>
/// <param name="Flag">0 none, 1 complete, 2 flagged.</param>
/// <param name="Cleared">It had a flag that was taken away: what Outlook leaves behind then (measured).</param>
/// <param name="DueInDays">The due date, counted from the day it was sent. Null: a flag without one.</param>
/// <param name="Delivery">0: nothing of it. Otherwise which delivery of the email this is: ids, names of accounts and ways to write a value, which differ from one to the other.</param>
/// <param name="DeliveryHeaders">The headers of the delivery, as they are.</param>
/// <param name="ReplyTo">The address for replies, only with a <paramref name="Delivery"/>.</param>
internal sealed record MarkedMsg(string Key, string Text = "Text", int Flag = 0, string FlagText = "Follow up", string[]? Categories = null, bool MessageId = true, byte[]? Correlator = null,
    bool Cleared = false, int? DueInDays = 14, int Delivery = 0, string ReplyTo = "anna@example.com", string? DeliveryHeaders = null)
{
    public static readonly DateTime Sent = new(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Tasks = new("00062003-0000-0000-c000-000000000046"), Common = new("00062008-0000-0000-c000-000000000046"),
        InternetHeaders = new("00020386-0000-0000-c000-000000000046"), Sharing = new("00062014-0000-0000-c000-000000000046");
    private static int _exports;

    public byte[] Bytes(int export = 0)
    {
        if (export == 0) export = Interlocked.Increment(ref _exports);
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.com", "Max"), "Subject " + Key, draft: false) { BodyText = Text, SentOn = Sent };
        if (MessageId) email.InternetMessageId = $"<{Key}@example.com>";
        email.Recipients.AddTo("anna@example.com", "Anna");
        using var plain = new MemoryStream();
        email.Save(plain);
        using var edit = new MemoryStream();
        edit.Write(plain.ToArray());
        edit.Position = 0;
        using (var root = RootStorage.Open(edit, StorageModeFlags.LeaveOpen))
        {
            Set(root, 0x30070040, 1000 + export);
            Set(root, 0x30080040, 2000 + export);
            var named = new List<(uint Lid, int Set, string? Name)>();
            uint Id(uint lid, int set, string? name = null) { named.Add((lid, set, name)); return 0x80000000u + ((uint)(named.Count - 1) << 16); }
            if (Flag != 0)
            {
                Set(root, 0x0063000B, 1); Set(root, 0x0C17000B, 1); Set(root, 0x0E2B0003, 1); Set(root, 0x10900003, Flag); Set(root, 0x10950003, 6);
                if (DueInDays is { } days)
                {
                    Set(root, Id(0x8105, 3) | 0x0040, Sent.Date.AddDays(days).ToFileTimeUtc());
                    Set(root, Id(0x8517, 4) | 0x0040, Sent.Date.AddDays(days).AddHours(-1).ToFileTimeUtc());
                }
                Set(root, Id(0x85A0, 4) | 0x0040, Sent.AddDays(1).ToFileTimeUtc());
                Stream(root, Id(0x85A1, 4) | 0x001F, Encoding.Unicode.GetBytes("5555555"));
                Stream(root, Id(0x8530, 4) | 0x001F, Encoding.Unicode.GetBytes(FlagText));
                if (Flag == 1) { Set(root, 0x10910040, Sent.AddDays(3).ToFileTimeUtc()); Set(root, Id(0x811C, 3) | 0x000B, 1); }
            }
            else if (Cleared)
            {
                Set(root, 0x0063000B, 0); Set(root, 0x0C17000B, 0); Set(root, 0x0E2B0003, 0);
                Set(root, Id(0x8101, 3) | 0x0003, 0); Set(root, Id(0x8102, 3) | 0x0005, 0); Set(root, Id(0x811C, 3) | 0x000B, 0); Set(root, Id(0x8503, 4) | 0x000B, 0);
                Stream(root, Id(0x8530, 4) | 0x001F, []);
                Stream(root, Id(0x85A1, 4) | 0x001F, []);
                Set(root, Id(0x85A0, 4) | 0x0040, new DateTime(4501, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc());   // "none" in Outlook
            }
            if (Categories is { Length: > 0 } categories)
            {
                var tag = Id(0, 2, "Keywords") | 0x101F;
                Stream(root, tag, new byte[categories.Length * 4]);
                for (var i = 0; i < categories.Length; i++) Write(root, $"__substg1.0_{tag:X8}-{i:X8}", Encoding.Unicode.GetBytes(categories[i] + "\0"));
            }
            if (Correlator is not null) Stream(root, Id(0, 4, "InTransitMessageCorrelator") | 0x0102, Correlator);
            if (DeliveryHeaders is not null) Stream(root, 0x007D001F, Encoding.Unicode.GetBytes("Received: from a by b\r\n" + DeliveryHeaders + "\r\n"));
            if (Delivery != 0)
            {
                Stream(root, Id(0, 4, "InTransitMessageCorrelator") | 0x0102, [.. BitConverter.GetBytes(Delivery), 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
                if (Delivery % 3 != 0) Stream(root, Id(0x8F01, 6) | 0x0102, Encoding.Unicode.GetBytes("Account " + Delivery));
                Stream(root, 0x0E28001F, Encoding.Unicode.GetBytes("Account " + Delivery));
                Stream(root, 0x0E29001F, Encoding.Unicode.GetBytes("Account " + Delivery));
                Set(root, Id(0x8510, 4) | 0x0003, Delivery);
                Stream(root, Id(0, 5, "content-type") | 0x001F, Encoding.Unicode.GetBytes(Delivery % 2 == 0 ? $"Text/Plain;\r\n\tcharset=\"UTF-8\"; boundary=b{Delivery}" : "text/plain; charset=utf-8"));
                var entry = Encoding.ASCII.GetBytes("entry:" + ReplyTo);
                byte[] fill = [.. Enumerable.Repeat((byte)Delivery, (4 - entry.Length % 4) % 4)];
                Stream(root, 0x004F0102, [.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(4 + entry.Length + fill.Length), .. BitConverter.GetBytes(entry.Length), .. entry, .. fill]);
            }
            if (named.Count > 0) Names(root, named);
            root.Flush();
        }
        return edit.ToArray();
    }

    private static void Names(RootStorage root, List<(uint Lid, int Set, string? Name)> named)
    {
        if (root.ContainsEntry("__nameid_version1.0")) root.Delete("__nameid_version1.0");
        var storage = root.CreateStorage("__nameid_version1.0");
        var (entries, strings) = (new List<byte>(), new List<byte>());
        for (var i = 0; i < named.Count; i++)
        {
            var entry = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(entry, named[i].Name is null ? named[i].Lid : (uint)strings.Count);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), (ushort)(named[i].Set << 1 | (named[i].Name is null ? 0 : 1)));
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(6), (ushort)i);
            entries.AddRange(entry);
            if (named[i].Name is { } name) { strings.AddRange(BitConverter.GetBytes(name.Length * 2)); strings.AddRange(Encoding.Unicode.GetBytes(name)); }
        }
        Write(storage, "__substg1.0_00020102", [.. Tasks.ToByteArray(), .. Common.ToByteArray(), .. InternetHeaders.ToByteArray(), .. Sharing.ToByteArray()]);
        Write(storage, "__substg1.0_00030102", [.. entries]);
        Write(storage, "__substg1.0_00040102", [.. strings]);
    }

    private static void Set(Storage s, uint tag, long value)
    {
        const string list = "__properties_version1.0";
        byte[] l;
        using (var read = s.OpenStream(list)) { l = new byte[read.Length]; read.ReadExactly(l); }
        var at = 32;
        while (at < l.Length && BinaryPrimitives.ReadUInt32LittleEndian(l.AsSpan(at)) != tag) at += 16;
        if (at == l.Length)
        {
            Array.Resize(ref l, at + 16);
            BinaryPrimitives.WriteUInt32LittleEndian(l.AsSpan(at), tag);
            BinaryPrimitives.WriteUInt32LittleEndian(l.AsSpan(at + 4), 6);
        }
        BinaryPrimitives.WriteInt64LittleEndian(l.AsSpan(at + 8), value);
        s.Delete(list);
        Write(s, list, l);
    }

    private static void Stream(Storage s, uint tag, byte[] value) { Set(s, tag, value.Length); Write(s, $"__substg1.0_{tag:X8}", value); }

    private static void Write(Storage s, string name, byte[] bytes)
    {
        using var write = s.CreateStream(name);
        write.Write(bytes);
        write.Flush();
    }
}
