using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using OpenMcdf;

namespace Mailgrove.Index;

/// <summary>
/// The .msg side of <see cref="ContentPrinter"/>. Reads the MAPI values themselves ([MS-OXMSG]), never the container or the raw property entries: those
/// hold reserved bytes and an order that differ between two exports of one item. Every value counts except the ones listed in <see cref="Ignored"/> and
/// <see cref="IgnoredNames"/>, each for a stated reason. A property that nobody has thought of therefore keeps two copies apart, and its name (never its
/// value) says why (<see cref="ContentPrint.Properties"/>).
/// </summary>
internal static partial class MsgPrinter
{
    private const int RootHeader = 32, NestedHeader = 24, PartHeader = 8;
    private const int Text = 0x1000, Html = 0x1013, Rtf = 0x1009, Subject = 0x0037, MessageId = 0x1035, SentAt = 0x0039, DeliveredAt = 0x0E06, Flags = 0x0E07,
        Headers = 0x007D, ReceivedByName = 0x0040, MessageClass = 0x001A, AttachData = 0x3701, AttachMethod = 0x3705;

    /// <summary>Sender and the person on whose behalf it was sent: name, address type, address, SMTP address.</summary>
    private static readonly int[] SenderIds = [0x0C1A, 0x0C1E, 0x0C1F, 0x5D01, 0x0042, 0x0064, 0x0065, 0x5D02];
    /// <summary>Kind (To, Cc, Bcc), name, address type, address, SMTP address.</summary>
    private static readonly int[] RecipientIds = [0x0C15, 0x3001, 0x3002, 0x3003, 0x39FE];
    private static readonly int[] AttachmentIds = [0x3704, 0x3707, 0x3712, AttachMethod];

    private static readonly HashSet<int> Ignored =
    [
        // When this copy was made or saved last: every export writes its own time.
        0x3007, 0x3008,
        // Ids of the copy, its store, its folder and its version there; row and attachment numbers; what the store computes (size, access rights).
        0x0FFF, 0x0FF9, 0x0FF6, 0x0FFB, 0x0FFA, 0x0E09, 0x65E0, 0x65E1, 0x65E2, 0x65E3, 0x300B, 0x0FF8, 0x0FFE, 0x340D, 0x0FF4, 0x0FF7, 0x0E08, 0x0E20, 0x0E21, 0x0E23, 0x0E27, 0x0E0A, 0x3000,
        // What the user did with it: icon (read, answered, forwarded), last action and its time. Outlook writes them into the item without touching what was sent or received, and an email that is
        // answered and filed is still the same email. In an attached message they are as little a content. Flags and categories are taken out by TakeMarks.
        0x1080, 0x1081, 0x1082,
        // Whether blocked pictures are shown in this copy (block status). It stays when the item is moved or exported.
        0x1096,
        // Who saved the copy last.
        0x3FFA, 0x3FFB, 0x3FF9,
        // How it reached this mailbox: time of receipt, who received it, route. Whether it was delivered at all, and the mailing list, do count (Delivery).
        DeliveredAt, Headers, 0x003F, ReceivedByName, 0x0051, 0x0075, 0x0076, 0x5D07, 0x0043, 0x0044, 0x0052, 0x0077, 0x0078, 0x5D08,
        // Address book ids and search keys of people whose names and addresses are compared.
        0x0C19, 0x0C1D, 0x0041, 0x003B, 0x5FF7,
        // The account of this profile that an answer is sent with. The sender of the email itself is compared (SenderIds).
        0x0E28, 0x0E29,
    ];

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // PSETID_Common: Outlook version that saved the copy last (number and text), and the account of the profile that fetched it.
        "{00062008-0000-0000-c000-000000000046}/0x8552", "{00062008-0000-0000-c000-000000000046}/0x8554",
        "{00062008-0000-0000-c000-000000000046}/0x8580", "{00062008-0000-0000-c000-000000000046}/0x8581",
        // A random id that is another one in every file, also of the same email. Nothing a reader or the sender sees. Only this name in this set.
        "{00062008-0000-0000-c000-000000000046}/InTransitMessageCorrelator",
        // Differs between two copies of one email with the same content. What it is for is not documented; it looks like the account or the server that the copy came from.
        "{00062014-0000-0000-c000-000000000046}/0x8F01",
        // How the windows of Outlook behave when the item is opened, moved or deleted (side effects).
        "{00062008-0000-0000-c000-000000000046}/0x8510",
        // All of them in an attached message too: it was in a mailbox itself before it was attached, and it is shown there as little as in the email around it.
    };

    public static ContentPrint Print(Stream raw)
    {
        using var root = RootStorage.Open(raw, StorageModeFlags.LeaveOpen);
        var message = Describe(root, RootHeader, NamedProperties.Read(root), attached: false);
        if (!message.HasSender) message.Parts.Problem = "noSender";
        else if (!message.HasDate) message.Parts.Problem = "noDate";
        return message.Parts.ToPrint(MessageFormat.Msg);
    }

    // ------------------------------------------------------------------ message, recipients, attachments

    private static (ContentPrinter.Parts Parts, bool HasSender, bool HasDate) Describe(Storage storage, int header, NamedProperties names, bool attached)
    {
        var p = new ContentPrinter.Parts();
        var (values, unlisted) = Values(storage, header, names);
        Normalize(values);
        string? Take(int id) => values.Remove(id, out var v) ? Key(v) : null;
        string? TakeHash(int id) => values.Remove(id, out var v) ? v.Hash : null;

        ContentPrinter.Append(p.MessageId, values.Remove(MessageId, out var messageId) ? messageId.AsText() is { } idText ? ContentPrinter.BareId(idText) : Key(messageId) : "");
        var received = values.GetValueOrDefault(DeliveredAt)?.Hash;
        var sent = TakeHash(SentAt);
        ContentPrinter.Append(p.Date, sent ?? received);
        var sender = SenderIds.Select(id => values.Remove(id, out var v) ? v : null).ToList();
        foreach (var s in sender) ContentPrinter.Append(p.Sender, s is null ? null : Key(s, trim: true));
        var subject = values.GetValueOrDefault(Subject)?.AsText();
        ContentPrinter.Append(p.Subject, Take(Subject));

        // Received by somebody, or written here and sent. The read mark and the like are not content.
        var headers = values.GetValueOrDefault(Headers)?.AsText();
        var delivered = headers?.Contains("Received:", StringComparison.OrdinalIgnoreCase) == true || !string.IsNullOrWhiteSpace(values.GetValueOrDefault(ReceivedByName)?.AsText());
        ContentPrinter.Append(p.Delivery, delivered ? "delivered" : "sent");
        const int unsentOrFromMe = 0x08 | 0x20;
        ContentPrinter.Append(p.Delivery, values.Remove(Flags, out var flags) && flags.Small is { Length: 4 } f ? (BinaryPrimitives.ReadInt32LittleEndian(f) & unsentOrFromMe).ToString() : null);
        foreach (var (name, value) in HeaderLines(headers).Where(h => h.Name.Equals("List-Id", StringComparison.OrdinalIgnoreCase))) ContentPrinter.Append(p.Delivery, value);
        foreach (var (name, value) in HeaderLines(headers).Where(h => ContentPrinter.IsResentField(h.Name))) p.AddField(name, value);   // everything else the sender set is a property
        // The flag of the sender. In the properties it looks like one of the user, so here is the only proof of it.
        foreach (var (name, value) in HeaderLines(headers).Where(h => h.Name.Equals("X-Message-Flag", StringComparison.OrdinalIgnoreCase) || h.Name.Equals("Reply-By", StringComparison.OrdinalIgnoreCase))) p.AddField(name, value);
        // An attached message is content of the one it is in: nobody marks it there, and there is no place to note it.
        if (!attached) p.Marks = TakeMarks(values, values.GetValueOrDefault(MessageClass)?.AsText(), subject);
        if (!attached) p.DeliveredTo = DeliveryHeaders.Read(HeaderLines(headers));
        ContentPrinter.Append(p.Delivery, Take(MessageClass));

        // Only looked at; they say nothing about the content.
        foreach (var id in new[] { DeliveredAt, Headers, ReceivedByName }) values.Remove(id);

        // The three forms of the body as they are stored: text without trailing blanks, HTML and compressed RTF byte by byte.
        // A text over 1 MB is not kept in memory: then its hash counts.
        ContentPrinter.Append(p.Text, values.Remove(Text, out var text) ? text is { IsUnicode: true } && text.AsText() is { } body ? "text " + ContentPrinter.Clean(body) : "hash " + text.Hash : null);
        ContentPrinter.Append(p.Text, TakeHash(Html));
        ContentPrinter.Append(p.Text, TakeHash(Rtf));

        var recipients = new List<string>();
        var others = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Other(string prefix, IEnumerable<Value> rest)
        {
            foreach (var v in rest)
            {
                if (!others.TryGetValue(prefix + v.Name, out var list)) others[prefix + v.Name] = list = [];
                list.Add(v.Hash);
            }
        }
        foreach (var entry in storage.EnumerateEntries().Where(e => e.Type == EntryType.Storage))
        {
            if (entry.Name.StartsWith("__recip_version1.0_#", StringComparison.OrdinalIgnoreCase))
            {
                var (r, more) = Values(storage.OpenStorage(entry.Name), PartHeader, names);
                recipients.Add(Fields(r, RecipientIds, trim: true));
                Other("recipient ", r.Values.Concat(more));
            }
            else if (entry.Name.StartsWith("__attach_version1.0_#", StringComparison.OrdinalIgnoreCase))
            {
                var part = storage.OpenStorage(entry.Name);
                var (a, more) = Values(part, PartHeader, names);
                var content = Content(part, a, names, p);
                p.Attachments.Add(Fields(a, AttachmentIds, trim: false) + content);
                Other("attachment ", a.Values.Concat(more));
            }
        }
        foreach (var r in recipients.Order(StringComparer.Ordinal)) ContentPrinter.Append(p.Recipients, r);
        Other("", values.Values.Concat(unlisted));
        foreach (var (name, hashes) in others) p.Properties[name] = hashes.Count == 1 ? hashes[0] : ContentPrinter.Hash(string.Join('|', hashes.Order(StringComparer.Ordinal)));
        return (p, sender.Any(s => s is not null && (s.AsText() is not { } name || !string.IsNullOrWhiteSpace(name))), sent is not null || received is not null);
    }

    private static string Content(Storage attachment, Dictionary<int, Value> values, NamedProperties names, ContentPrinter.Parts parent)
    {
        values.Remove(AttachData, out var data);
        if (data is { Type: not 0x000D }) return data.Hash;
        if (!attachment.TryOpenStorage("__substg1.0_3701000D", out var inner) || inner is null)
        {
            parent.Problem ??= "attachmentWithoutContent";                      // only a link, for example
            return "nothing";
        }
        if (inner.ContainsEntry("__properties_version1.0"))
        {
            // An attached message, by the same rule. It may lack a sender or a date (a draft).
            var message = Describe(inner, NestedHeader, names, attached: true).Parts;
            parent.Problem ??= message.Problem;
            return "message|" + message.ToPrint(MessageFormat.Msg).Hash;
        }
        return "object|" + Everything(inner);                                    // an OLE object: all its streams
    }

    private static string Everything(Storage storage)
    {
        var sb = new StringBuilder();
        foreach (var e in storage.EnumerateEntries().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            ContentPrinter.Append(sb, e.Name);
            ContentPrinter.Append(sb, e.Type == EntryType.Storage ? Everything(storage.OpenStorage(e.Name)) : HashOf(storage.OpenStream(e.Name)));
        }
        return ContentPrinter.Hash(sb.ToString());
    }

    /// <summary>The headers of the delivery, unfolded.</summary>
    internal static IEnumerable<(string Name, string Value)> HeaderLines(string? headers) =>
        (headers ?? "").Replace("\r\n", "\n").Replace("\n ", " ").Replace("\n\t", " ").Split('\n').Select(l => (Line: l, At: l.IndexOf(':'))).Where(l => l.At > 0)
            .Select(l => (l.Line[..l.At].Trim(), ContentPrinter.Collapse(l.Line[(l.At + 1)..])));

    // ------------------------------------------------------------------ values

    /// <param name="Small">The bytes of a value up to 1 MB; larger ones are only hashed.</param>
    private sealed record Value(int Id, int Type, string Name, string Hash, byte[]? Small)
    {
        /// <summary>The single texts of a value with several, as long as none of them is too long to keep.</summary>
        public IReadOnlyList<string>? Texts { get; init; }

        public bool IsUnicode => Type == 0x001F;

        public string? AsText() => Type switch
        {
            // Character by character: a decoder would put the same replacement in place of every half surrogate pair.
            0x001F when Small is not null && Small.Length % 2 == 0 => new string(MemoryMarshal.Cast<byte, char>(Small)).TrimEnd('\0'),
            // Another code page than the message says would only be a difference that is not there; latin1 keeps every byte apart.
            0x001E when Small is not null => Encoding.Latin1.GetString(Small).TrimEnd('\0'),
            _ => null,
        };
    }

    /// <summary>The value for the fingerprint. One without a text form (binary, or too long to keep) counts with its hash and never looks like a text.</summary>
    private static string Key(Value v, bool trim = false) => v.AsText() is { } text ? "text " + (trim ? text.Trim() : text) : "hash " + v.Hash;

    /// <summary>Takes these values out of the list and puts them one after the other, each with its length.</summary>
    private static string Fields(Dictionary<int, Value> values, int[] ids, bool trim)
    {
        var sb = new StringBuilder();
        foreach (var id in ids) ContentPrinter.Append(sb, values.Remove(id, out var v) ? Key(v, trim) : null);
        return sb.ToString();
    }

    private const int SmallLimit = 1 << 20;

    /// <summary>
    /// All values of one property list that count, by id. Named ones have the id of this file, and a name that is the same in every file. The same id twice is damage: readers
    /// take one or the other. <c>Unlisted</c>: streams and storages without an entry in the list ([MS-OXMSG] knows none), so that they do not vanish.
    /// </summary>
    private static (Dictionary<int, Value> Values, List<Value> Unlisted) Values(Storage storage, int header, NamedProperties names)
    {
        if (!storage.TryOpenStream("__properties_version1.0", out var stream) || stream is null) throw new ContentPrinter.UnreadableException("damaged");
        var list = ReadAll(stream);
        if (list.Length < header || (list.Length - header) % 16 != 0) throw new ContentPrinter.UnreadableException("damaged");
        var values = new Dictionary<int, Value>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "__properties_version1.0" };
        for (var at = header; at < list.Length; at += 16)
        {
            int type = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(at)), id = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(at + 2));
            // Kept although they are ignored below: Describe looks at them (delivered or not, date without a sent time).
            var needed = id is DeliveredAt or Headers or ReceivedByName;
            listed.Add($"__substg1.0_{id:X4}{type:X4}");
            if (Ignored.Contains(id) && !needed) continue;
            var name = (id >= 0x8000 ? names.NameOf(id) : $"0x{id:X4}") + $" type {type:X4}";
            if (id >= 0x8000 && IgnoredNames.Contains(name[..name.LastIndexOf(" type", StringComparison.Ordinal)])) continue;
            // Bytes 8 to 15 hold a small value, or for a stream its size and four reserved bytes. Only as many as the type has count.
            var width = type switch { 0x0002 or 0x000B => 2, 0x0003 or 0x0004 or 0x000A => 4, 0x0005 or 0x0006 or 0x0007 or 0x0014 or 0x0040 => 8, _ => 0 };
            var value = width > 0 ? Make(id, type, name, list.AsSpan(at + 8, width).ToArray()) : FromStream(storage, id, type, name, BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at + 8)), listed);
            if (!values.TryAdd(id, value)) throw new ContentPrinter.UnreadableException("damaged");
        }

        var unlisted = new List<Value>();
        foreach (var e in storage.EnumerateEntries().Where(e => !listed.Contains(e.Name) && !Structure.Any(s => e.Name.StartsWith(s, StringComparison.OrdinalIgnoreCase))))
        {
            var name = e.Name;
            if (name.StartsWith("__substg1.0_", StringComparison.OrdinalIgnoreCase) && name.Length >= 20 && int.TryParse(name.AsSpan(12, 4), System.Globalization.NumberStyles.HexNumber, null, out var id))
            {
                if (Ignored.Contains(id)) continue;
                if (id == AttachData && e.Type == EntryType.Storage) continue;      // see Content
                if (id >= 0x8000)
                {
                    if (IgnoredNames.Contains(names.NameOf(id))) continue;
                    name = names.NameOf(id) + " " + name[16..];
                }
            }
            unlisted.Add(new Value(0, 0, "unlisted " + name, e.Type == EntryType.Storage ? Everything(storage.OpenStorage(e.Name)) : HashOf(storage.OpenStream(e.Name)), null));
        }
        return (values, unlisted);
    }

    /// <summary>Storages of a message that are read elsewhere.</summary>
    private static readonly string[] Structure = ["__recip_version1.0_#", "__attach_version1.0_#", "__nameid_version1.0"];

    private static Value Make(int id, int type, string name, byte[] bytes) => new(id, type, name, Hex(SHA256.HashData(bytes)), bytes);

    private static Value FromStream(Storage storage, int id, int type, string name, uint size, HashSet<string> listed)
    {
        var tag = $"__substg1.0_{id:X4}{type:X4}";
        // An object: a storage of its own. The content of an attachment is read in Content.
        if (type == 0x000D) return new Value(id, type, name, id != AttachData && storage.TryOpenStorage(tag, out var inner) && inner is not null ? Everything(inner) : "", null);
        if ((type & 0x1000) != 0 && (type & 0x0FFF) is 0x001E or 0x001F or 0x0102)
        {
            // Several values: one stream each, and one with the sizes, which has reserved bytes too.
            var sb = new StringBuilder();
            var texts = (type & 0x0FFF) == 0x001F ? new List<string>() : null;
            for (var i = 0; storage.TryOpenStream($"{tag}-{i:X8}", out var one) && one is not null; i++)
            {
                listed.Add($"{tag}-{i:X8}");
                if (one.Length > SmallLimit) { texts = null; ContentPrinter.Append(sb, HashOf(one)); continue; }
                var single = Make(id, 0x001F, name, ReadAll(one));
                if (single.AsText() is { } text) texts?.Add(text); else texts = null;
                ContentPrinter.Append(sb, single.Hash);
            }
            if (sb.Length == 0 && size > 0) throw new ContentPrinter.UnreadableException("damaged");
            return new Value(id, type, name, ContentPrinter.Hash(sb.ToString()), null) { Texts = texts };
        }
        if (!storage.TryOpenStream(tag, out var stream) || stream is null)
        {
            // An empty text has the size of its end mark.
            if (size > (type == 0x001F ? 2u : type == 0x001E ? 1u : 0u)) throw new ContentPrinter.UnreadableException("damaged");
            return Make(id, type, name, []);
        }
        if (stream.Length > SmallLimit) return new Value(id, type, name, HashOf(stream), null);
        return Make(id, type, name, ReadAll(stream));
    }

    private static byte[] ReadAll(CfbStream stream)
    {
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string HashOf(Stream stream)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        if (stream.Position != stream.Length) throw new ContentPrinter.UnreadableException("damaged");
        return Hex(hash);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    // ------------------------------------------------------------------ named properties

    /// <summary>The ids from 0x8000 on are given out per file; <c>__nameid_version1.0</c> says what they are.</summary>
    private sealed class NamedProperties
    {
        private readonly Dictionary<int, string> _names = [];

        public string NameOf(int id) => _names.GetValueOrDefault(id) ?? $"unnamed 0x{id:X4}";

        public static NamedProperties Read(Storage root)
        {
            var result = new NamedProperties();
            if (!root.TryOpenStorage("__nameid_version1.0", out var storage) || storage is null) return result;
            byte[] Stream(string tag) => storage.TryOpenStream("__substg1.0_" + tag, out var s) && s is not null ? ReadAll(s) : [];
            var (guids, entries, strings) = (Stream("00020102"), Stream("00030102"), Stream("00040102"));
            for (var at = 0; at + 8 <= entries.Length; at += 8)
            {
                var value = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(at));
                var kind = BinaryPrimitives.ReadUInt16LittleEndian(entries.AsSpan(at + 4));
                var index = BinaryPrimitives.ReadUInt16LittleEndian(entries.AsSpan(at + 6));
                var set = (kind >> 1) switch
                {
                    1 => "{00020328-0000-0000-c000-000000000046}",
                    2 => "{00020329-0000-0000-c000-000000000046}",
                    var n when n >= 3 && (n - 3) * 16 + 16 <= guids.Length => new Guid(guids.AsSpan((n - 3) * 16, 16)).ToString("B"),
                    var n => $"{{? {n}}}",
                };
                var name = $"0x{value:X4}";
                if ((kind & 1) != 0)
                {
                    if (value + 4 > strings.Length) continue;
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(strings.AsSpan((int)value));
                    if (value + 4 + (long)length > strings.Length) continue;
                    name = Encoding.Unicode.GetString(strings, (int)value + 4, (int)length);
                }
                result._names[0x8000 + index] = set + "/" + name;
            }
            return result;
        }
    }
}
