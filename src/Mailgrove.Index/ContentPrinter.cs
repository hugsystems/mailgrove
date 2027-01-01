using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using MimeKit;

namespace Mailgrove.Index;

/// <summary>
/// The content fingerprint behind <see cref="IMessageComparer"/>. It covers everything a reader of the message sees (text and HTML, every attachment
/// by name and hash, sender, all recipients including Bcc, subject, date sent) and what tells versions of one message apart (Message-ID, references, mailing
/// list, delivered or not) and what the sender or the user has set (<see cref="Fields"/>). For .msg every other property counts as well (<see cref="MsgPrinter"/>). It leaves
/// out what differs between two exports or deliveries of the same message: the route (Received, spam headers), the time of receipt, MIME boundaries and encodings, and Outlook's own ids and
/// change times. What cannot be decoded without loss counts with its bytes (<see cref="StrictText"/>), because a replacement character would hide a difference.
/// Stricter than the reader needs is fine: a difference only means that both copies stay.
/// </summary>
internal static class ContentPrinter
{
    /// <summary>The message cannot be read completely, so nothing can be said about it. <paramref name="problem"/>: a word for the report.</summary>
    internal sealed class UnreadableException(string problem) : Exception
    {
        public string Problem { get; } = problem;
    }

    public static ContentPrint Print(Stream raw, MessageFormat format)
    {
        try
        {
            if (format == MessageFormat.Msg) return MsgPrinter.Print(raw);
            var message = MimeMessage.Load(ParserOptions.Default, raw);
            if (message.From.Count == 0 && message.Sender is null) return ContentPrint.Unreadable("noSender");
            if (message.Date == DateTimeOffset.MinValue) return ContentPrint.Unreadable("noDate");
            var parts = new Parts();
            Describe(message, parts);
            parts.DeliveredTo = DeliveredTo(message);
            return parts.ToPrint(format);
        }
        catch (UnreadableException ex) { return ContentPrint.Unreadable(ex.Problem); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return ContentPrint.Unreadable("damaged"); }
    }

    internal sealed class Parts
    {
        public readonly StringBuilder MessageId = new(), Date = new(), Sender = new(), Recipients = new(), Subject = new(), Text = new(), Delivery = new(), Fields = new(), Structure = new();
        public readonly List<string> Attachments = [];
        /// <summary>Everything else a .msg file holds: name of the property and hash of its value.</summary>
        public readonly SortedDictionary<string, string> Properties = new(StringComparer.Ordinal);
        /// <summary>What the user has marked the message with (.msg only). Not part of the hash.</summary>
        public MailMarks? Marks;
        /// <summary>Where it was delivered to, by its headers. Not part of the hash.</summary>
        public IReadOnlyList<string> DeliveredTo = [];
        /// <summary>Something is there that cannot be read, so the message is never taken for another one. The rest is described all the same (<see cref="ContentPrint.IsUnchangedFrom"/>).</summary>
        public string? Problem;

        /// <summary>A header the sender or the user has set. The usual value says the same as no header, and some servers add it.</summary>
        public void AddField(string name, string value)
        {
            value = Collapse(value);
            if (value.Length == 0 || IsUsual(name, value)) return;
            Append(Fields, name.ToLowerInvariant());
            Append(Fields, value);
        }

        private static bool IsUsual(string name, string value) => name.ToLowerInvariant() switch
        {
            "importance" or "priority" or "x-msmail-priority" or "sensitivity" => value.Equals("normal", StringComparison.OrdinalIgnoreCase),
            "x-priority" => value[0] == '3',
            _ => false,
        };

        public ContentPrint ToPrint(MessageFormat format)
        {
            var attachments = new StringBuilder();
            foreach (var a in Attachments.Order(StringComparer.Ordinal)) Append(attachments, a);
            attachments.Append(Structure);
            var properties = new StringBuilder();
            foreach (var (name, hash) in Properties) { Append(properties, name); Append(properties, hash); }
            var hashes = new[] { MessageId, Date, Sender, Recipients, Subject, Text, attachments, Delivery, Fields, properties }.Select(p => Hash(p.ToString())).ToList();
            return new ContentPrint(Hash($"{ContentPrint.Version}|{format}|{string.Join('|', hashes)}"), string.Concat(hashes.Select(h => h[..ContentPrint.PartLength])))
            {
                Properties = Properties.ToDictionary(x => x.Key, x => x.Value[..ContentPrint.PartLength], StringComparer.Ordinal),
                Marks = Marks, DeliveredTo = DeliveredTo, Problem = Problem,
            };
        }

        /// <summary>One value for the parent message (an attached message).</summary>
        public string ToNested(MessageFormat format) => "message|" + ToPrint(format).Hash;
    }

    /// <summary>With its length in front, so that two values can never be read as other two.</summary>
    internal static void Append(StringBuilder sb, string? value) => sb.Append(value?.Length ?? -1).Append(':').Append(value).Append('\n');

    /// <summary>Of the characters as they are: in UTF-8, every half of a surrogate pair would become the same replacement character.</summary>
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()))).ToLowerInvariant();

    /// <summary>Line ends, blanks at the end of a line and empty lines at the end say nothing; servers and exports change them.</summary>
    internal static string Clean(string text)
    {
        var clean = string.Join('\n', text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd(' ', '\t', '\0'))).TrimEnd('\n');
        try { return clean.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return clean; }                              // half a surrogate pair
    }

    /// <summary>A header can be folded anywhere between two words.</summary>
    internal static string Collapse(string? text) => string.Join(' ', (text ?? "").Split([' ', '\t', '\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries));

    internal static string BareId(string? id) => (id ?? "").Trim().Trim('<', '>').Trim();

    // ------------------------------------------------------------------ EML

    /// <summary>
    /// What the sender or the user has set besides the text: somebody sent the message on (Resent-*), how urgent and how private it is, words and comments, the wish for
    /// a receipt. A header that is not here is ignored, and docs/FORMAT.md says so (section 10.1).
    /// </summary>
    private static readonly string[] Fields =
    [
        "Resent-From", "Resent-Sender", "Resent-Reply-To", "Resent-Cc", "Resent-Bcc", "Resent-Date", "Resent-Message-ID",
        "Importance", "X-Priority", "Priority", "X-MSMail-Priority", "Sensitivity", "Keywords", "X-Keywords", "X-Label", "Comments", "Organization",
        "Disposition-Notification-To", "Return-Receipt-To", "X-Confirm-Reading-To",
    ];

    internal static IReadOnlyList<string> DeliveredTo(MimeMessage m) => DeliveryHeaders.Read(m.Headers.Select(h => (h.Field, StrictText.IsLossless(h) ? h.Value : StrictText.Raw(h))));

    internal static bool IsResentField(string name) => name.StartsWith("Resent-", StringComparison.OrdinalIgnoreCase);

    private static void Describe(MimeMessage m, Parts p)
    {
        IEnumerable<Header> All(string name) => m.Headers.Where(h => h.Field.Equals(name, StringComparison.OrdinalIgnoreCase));
        foreach (var h in All("Message-ID")) Append(p.MessageId, BareId(Collapse(h.Value)));
        Append(p.Date, m.Date == DateTimeOffset.MinValue ? null : m.Date.ToUnixTimeSeconds().ToString());
        foreach (var h in m.Date == DateTimeOffset.MinValue ? All("Date") : All("Date").Skip(1)) Append(p.Date, StrictText.Raw(h));
        foreach (var name in new[] { "From", "Sender", "Reply-To" }) Addresses(p.Sender, name, All(name));
        foreach (var name in new[] { "To", "Cc", "Bcc", "Resent-To" }) Addresses(p.Recipients, name, All(name));
        foreach (var h in All("Subject"))
        {
            Append(p.Subject, h.Value);
            if (!StrictText.IsLossless(h)) Append(p.Subject, StrictText.Raw(h));
        }
        Append(p.Delivery, m.Headers.Contains(HeaderId.Received) ? "delivered" : "sent");
        foreach (var name in new[] { "List-Id", "In-Reply-To", "References" })
        {
            Append(p.Delivery, name);
            foreach (var h in All(name)) Append(p.Delivery, Collapse(StrictText.IsLossless(h) ? h.Value : StrictText.Raw(h)));
        }
        foreach (var name in Fields)
            foreach (var h in All(name)) p.AddField(name, StrictText.IsLossless(h) ? h.Value : StrictText.Raw(h));
        if (m.Body is not null) Walk(m.Body, p);
    }

    private static void Walk(MimeEntity entity, Parts p)
    {
        // Text around the parts, which only a reader that does not know multipart shows.
        void Outside(string where, string? text)
        {
            if (Clean(text ?? "") is not { Length: > 0 } clean) return;
            Append(p.Text, where);
            Append(p.Text, clean);
        }
        switch (entity)
        {
            case Multipart multipart:
                // Without a part, all of its text is in front of a boundary that never came: no reader shows it as what it is.
                if (multipart.Count == 0) throw new UnreadableException("damaged");
                Append(p.Structure, multipart.ContentType.MimeType.ToLowerInvariant() + " " + multipart.Count);
                if (Doubtful(multipart) is { Length: > 0 } doubtful) Append(p.Structure, doubtful);
                Outside("before", multipart.Preamble);
                foreach (var child in multipart) Walk(child, p);
                Outside("after", multipart.Epilogue);
                break;
            case MessagePart nested:
                var inner = new Parts();
                Describe(nested.Message ?? throw new UnreadableException("damaged"), inner);
                p.Attachments.Add(Head(nested) + inner.ToNested(MessageFormat.Eml));
                break;
            case TextPart { IsAttachment: false, Content: not null } text:
                Append(p.Text, Head(text));
                if (StrictText.Decode(Bytes(text), text.ContentType.Charset) is { } decoded)
                {
                    Append(p.Text, "text");
                    Append(p.Text, Clean(decoded));
                }
                else
                {
                    Append(p.Text, "bytes " + text.ContentType.Charset?.ToLowerInvariant());
                    Append(p.Text, HashOf(text));
                }
                if (!StrictText.IsWellEncoded(text)) Append(p.Text, StrictText.RawHash(text));
                break;
            case MimePart part:
                p.Attachments.Add(Head(part) + HashOf(part) + (StrictText.IsWellEncoded(part) ? "" : " " + StrictText.RawHash(part)));
                break;
            default:
                throw new UnreadableException("damaged");
        }
    }

    /// <summary>How a part is shown: type with its parameters, name, inline or attached, the ids that HTML refers to. Boundary and charset are only packaging.</summary>
    private static string Head(MimeEntity e)
    {
        var sb = new StringBuilder();
        Append(sb, e.ContentType.MimeType.ToLowerInvariant());
        foreach (var x in e.ContentType.Parameters.Where(x => !x.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase) && !x.Name.Equals("charset", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            Append(sb, x.Name.ToLowerInvariant());
            Append(sb, x.Value);
        }
        Append(sb, e.ContentDisposition?.Disposition?.ToLowerInvariant());
        Append(sb, (e as MimePart)?.FileName ?? e.ContentDisposition?.FileName);
        Append(sb, BareId(e.ContentId));
        Append(sb, e.ContentLocation?.OriginalString);
        foreach (var h in e.Headers.Where(h => h.Id is HeaderId.ContentDescription)) Append(sb, h.Value);
        sb.Append(Doubtful(e));
        return sb.ToString();
    }

    /// <summary>
    /// The headers of a part that say more than the parser gives back, as they are written: one that is there twice, a parameter that is there twice, text that is no parameter, characters that
    /// cannot be decoded. The parser takes one of the values and drops the rest, and another program takes another one.
    /// </summary>
    private static string Doubtful(MimeEntity e)
    {
        var sb = new StringBuilder();
        foreach (var same in e.Headers.Where(h => h.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)).GroupBy(h => h.Field.ToLowerInvariant()).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var twice = same.Count() > 1;
            foreach (var h in same)
                if (twice || !StrictText.IsLossless(h) || h.Id is HeaderId.ContentType or HeaderId.ContentDisposition && !StrictText.IsPlainParameterList(h))
                    Append(sb, same.Key + " " + (e.ContentType.Boundary is { Length: > 0 } boundary ? StrictText.Raw(h).Replace(boundary, "") : StrictText.Raw(h)));
        }
        return sb.ToString();
    }

    private static byte[] Bytes(MimePart part)
    {
        if (part.Content is null) throw new UnreadableException("damaged");
        using var ms = new MemoryStream();
        part.Content.DecodeTo(ms);
        return ms.ToArray();
    }

    private static string HashOf(MimePart part)
    {
        if (part.Content is null) throw new UnreadableException("damaged");
        using var sha = SHA256.Create();
        using (var hashing = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write)) part.Content.DecodeTo(hashing);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static readonly ParserOptions StrictAddresses = new() { AddressParserComplianceMode = RfcComplianceMode.Strict, AllowUnquotedCommasInAddresses = false };

    /// <summary>The order says nothing. A header that is not a clean list of addresses counts as it is written as well: the parser drops what it cannot use.</summary>
    private static void Addresses(StringBuilder sb, string kind, IEnumerable<Header> headers)
    {
        var addresses = new List<string>();
        var raw = new List<string>();
        foreach (var h in headers)
        {
            if (InternetAddressList.TryParse(ParserOptions.Default, h.RawValue, out var list)) addresses.AddRange(list.Select(Address));
            if (Collapse(StrictText.Raw(h)).Length > 0 && (!StrictText.IsLossless(h) || !InternetAddressList.TryParse(StrictAddresses, h.RawValue, out _))) raw.Add(Collapse(StrictText.Raw(h)));
        }
        Append(sb, kind);
        foreach (var a in addresses.Order(StringComparer.Ordinal)) { Append(sb, "address"); Append(sb, a); }
        foreach (var r in raw) { Append(sb, "raw"); Append(sb, r); }
    }

    private static string Address(InternetAddress a)
    {
        var sb = new StringBuilder();
        Append(sb, Collapse(a.Name));
        switch (a)
        {
            case MailboxAddress m: Append(sb, m.Address.Trim().ToLowerInvariant()); break;
            case GroupAddress g: foreach (var member in g.Members.Select(Address).Order(StringComparer.Ordinal)) Append(sb, member); break;
            default: Append(sb, a.ToString()); break;
        }
        return sb.ToString();
    }
}
