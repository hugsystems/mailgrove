using Mailgrove.Localization;
using MimeKit;
using MimeKit.Utils;
using MsgReader.Outlook;

namespace Mailgrove.Store;

/// <summary>How an Outlook .msg became a MIME mail for the IMAP copy.</summary>
/// <param name="Mime">The MIME message (without the hash header, which is added when sending).</param>
/// <param name="Method"><see cref="MsgToMime.MethodConverted"/> or <see cref="MsgToMime.MethodWrapped"/>.</param>
public sealed record MsgConversion(byte[] Mime, string Method);

/// <summary>
/// Outlook .msg → MIME for IMAP (A3). IMAP servers store RFC 5322 mail, not .msg.
/// <list type="number">
/// <item><b>Converted</b> (normal case): MsgReader reads sender, recipients, subject, date, Message-ID, text/HTML body, attachments
/// (inline images keep their Content-ID, attached mails become <c>message/rfc822</c>) and MimeKit writes a regular mail. The original
/// .msg is <b>not</b> attached: the IMAP copy is a readable view, the lossless original stays in the pack archive.</item>
/// <item><b>Wrapped</b> (fallback, when MsgReader cannot read the file or finds nothing in it): a mail with a short note and the original
/// .msg as attachment (<c>application/vnd.ms-outlook</c>), so nothing is lost on the IMAP side either.</item>
/// </list>
/// Both carry <c>X-Mailgrove-Original-Format: msg</c> and <c>X-Mailgrove-Conversion</c>. The Mailgrove hash always refers to the original
/// .msg; the verification of the IMAP copy compares the hash of the converted bytes that were sent (kept in the local state).
/// The conversion is deterministic for the same input and library version.
/// </summary>
public static class MsgToMime
{
    public const string MethodConverted = "msgreader";
    public const string MethodWrapped = "wrapper";
    private const int MaxNesting = 3;

    public static MsgConversion Convert(byte[] msgBytes, string sha256)
    {
        try
        {
            var message = Build(msgBytes, sha256, depth: 0);
            if (message is not null)
            {
                message.Headers.Add("X-Mailgrove-Original-Format", "msg");
                message.Headers.Add("X-Mailgrove-Conversion", MethodConverted);
                return new MsgConversion(Serialize(message), MethodConverted);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Falls through to the wrapper: any reader problem (broken compound file, unusual properties) must not stop the archive.
        }
        return new MsgConversion(Serialize(Wrap(msgBytes, sha256)), MethodWrapped);
    }

    private static MimeMessage? Build(byte[] msgBytes, string sha256, int depth)
    {
        using var input = new MemoryStream(msgBytes, writable: false);
        using var msg = new Storage.Message(input);
        return BuildFrom(msg, sha256, depth);
    }

    private static MimeMessage? BuildFrom(Storage.Message msg, string sha256, int depth)
    {
        var html = Safe(() => msg.BodyHtml);
        var text = Safe(() => msg.BodyText);
        if (string.IsNullOrWhiteSpace(html)) html = null;
        if (string.IsNullOrWhiteSpace(text)) text = null;

        var builder = new BodyBuilder { TextBody = text ?? (html is null ? "" : null), HtmlBody = html };
        var attachmentCount = 0;
        var n = 0;
        foreach (var obj in msg.Attachments)
        {
            n++;
            switch (obj)
            {
                case Storage.Attachment a when a.Data is { Length: > 0 } data:
                {
                    var name = string.IsNullOrWhiteSpace(a.FileName) ? $"attachment-{n}" : a.FileName;
                    var contentType = ContentType.TryParse(a.MimeType ?? "", out var parsed) ? parsed : new ContentType("application", "octet-stream");
                    var cid = a.ContentId?.Trim().Trim('<', '>');
                    if (a.IsInline && !string.IsNullOrEmpty(cid) && html is not null)
                    {
                        var res = builder.LinkedResources.Add(name, data, contentType);
                        res.ContentId = cid;
                    }
                    else
                    {
                        builder.Attachments.Add(name, data, contentType);
                        attachmentCount++;
                    }
                    break;
                }
                case Storage.Message nested when depth < MaxNesting:
                {
                    var inner = BuildFrom(nested, sha256, depth + 1);
                    if (inner is null) break;
                    var part = new MessagePart("rfc822", inner)
                    {
                        ContentDisposition = new ContentDisposition(ContentDisposition.Attachment)
                        {
                            FileName = SafeFileName(nested.Subject, $"nachricht-{n}") + ".eml",
                        },
                    };
                    builder.Attachments.Add(part);
                    attachmentCount++;
                    break;
                }
            }
        }

        // Nothing readable at all: let the caller fall back to the wrapper instead of producing an empty mail.
        var subject = Safe(() => msg.Subject);
        if (text is null && html is null && attachmentCount == 0 && string.IsNullOrWhiteSpace(subject) && msg.Recipients.Count == 0 && msg.Sender is null)
            return null;

        var mime = new MimeMessage();
        mime.Subject = subject ?? "";
        var sent = Safe(() => msg.SentOn) ?? Safe(() => msg.ReceivedOn);
        // A fixed date when the .msg has none (MimeMessage would use "now" and the bytes would differ from run to run).
        mime.Date = sent is { } d && d.Year >= 1980 ? d : UnknownDate;

        if (msg.Sender is { } sender && Mailbox(sender.DisplayName, sender.Email) is { } from) mime.From.Add(from);
        foreach (var r in msg.Recipients)
        {
            if (Mailbox(r.DisplayName, r.Email) is not { } box) continue;
            switch (r.Type)
            {
                case RecipientType.To: mime.To.Add(box); break;
                case RecipientType.Cc: mime.Cc.Add(box); break;
                // Bcc is not part of a delivered mail, and an archived sent mail keeps its Bcc in the .msg in the pack.
            }
        }

        var id = Safe(() => msg.Headers?.MessageId)?.Trim().Trim('<', '>');
        mime.MessageId = string.IsNullOrWhiteSpace(id) ? SyntheticMessageId(sha256, depth) : id;
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    private static MimeMessage Wrap(byte[] msgBytes, string sha256)
    {
        string? subject = null;
        DateTimeOffset? date = null;
        try
        {
            using var input = new MemoryStream(msgBytes, writable: false);
            using var msg = new Storage.Message(input);
            subject = Safe(() => msg.Subject);
            date = Safe(() => msg.SentOn) ?? Safe(() => msg.ReceivedOn);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* unreadable: the wrapper says so */ }

        var mime = new MimeMessage();
        mime.Subject = string.IsNullOrWhiteSpace(subject) ? Loc.Get("Imap.WrappedSubject") : subject;
        mime.Date = date is { } d && d.Year >= 1980 ? d : UnknownDate;
        mime.From.Add(new MailboxAddress("Mailgrove", "archive@mailgrove.invalid"));
        mime.MessageId = SyntheticMessageId(sha256, 0);
        mime.Headers.Add("X-Mailgrove-Original-Format", "msg");
        mime.Headers.Add("X-Mailgrove-Conversion", MethodWrapped);

        var builder = new BodyBuilder
        {
            TextBody = Loc.Format("Imap.WrappedBody", sha256),
        };
        builder.Attachments.Add(sha256 + ".msg", msgBytes, new ContentType("application", "vnd.ms-outlook"));
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    private static readonly DateTimeOffset UnknownDate = new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// MimeKit draws multipart boundaries at random. The same .msg must always give the same bytes: after the local state was lost, the copy
    /// already on the server is recognized by comparing the hash of what would be sent now. Boundaries are derived from the message hash.
    /// </summary>
    private static void FixBoundaries(MimeEntity entity, string seed, ref int counter)
    {
        if (entity is Multipart multipart)
        {
            multipart.Boundary = "=_mailgrove_" + seed + "_" + (++counter);
            foreach (var child in multipart) FixBoundaries(child, seed, ref counter);
        }
        else if (entity is MessagePart { Message.Body: { } inner })
        {
            FixBoundaries(inner, seed, ref counter);
        }
    }

    private static byte[] Serialize(MimeMessage message)
    {
        if (message.Body is { } body)
        {
            var counter = 0;
            var seed = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message.MessageId ?? message.Subject ?? ""));
            FixBoundaries(body, System.Convert.ToHexString(seed)[..16].ToLowerInvariant(), ref counter);
        }
        using var ms = new MemoryStream();
        // CRLF line ends, no re-wrapping surprises: the bytes are sent as they are.
        message.WriteTo(FormatOptions.Default.Clone().With(o => o.NewLineFormat = NewLineFormat.Dos), ms);
        return ms.ToArray();
    }

    private static FormatOptions With(this FormatOptions options, Action<FormatOptions> change)
    {
        change(options);
        return options;
    }

    private static string SyntheticMessageId(string sha256, int depth) => $"{sha256[..Math.Min(32, sha256.Length)]}{(depth > 0 ? "-" + depth : "")}@mailgrove.invalid";

    private static MailboxAddress? Mailbox(string? displayName, string? email)
    {
        var name = string.IsNullOrWhiteSpace(displayName) || displayName == email ? "" : displayName.Trim();
        var address = email?.Trim() ?? "";
        // Exchange-internal addresses ("/O=...") are no SMTP addresses; keep the name, give the address a harmless placeholder.
        if (address.Length == 0 || !address.Contains('@') || address.Any(char.IsWhiteSpace) || address.StartsWith('/'))
        {
            if (name.Length == 0 && address.Length == 0) return null;
            address = "unknown@mailgrove.invalid";
            if (name.Length == 0) name = email?.Trim() ?? "";
        }
        try { return new MailboxAddress(name, address); }
        catch (ParseException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static string SafeFileName(string? s, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 80 ? s[..80] : s;
    }

    private static T? Safe<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return default; }
    }
}
