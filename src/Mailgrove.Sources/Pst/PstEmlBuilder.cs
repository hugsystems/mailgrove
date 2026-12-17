using System.Security.Cryptography;
using System.Text;
using MimeKit;
using XstReader;

namespace Mailgrove.Sources.Pst;

/// <summary>
/// Rebuilds an RFC 822 message from a message read by XstReader (which can neither export .msg nor MIME).
/// Original transport headers (Received, Message-ID, ...) are kept verbatim; the MIME structure
/// (body, inline images, attachments, embedded messages) is regenerated.
/// The output is deterministic (fixed boundaries, CRLF, 7bit-safe encoding) so that re-exporting the same
/// message yields identical bytes and the store can de-duplicate by hash.
/// </summary>
internal static class PstEmlBuilder
{
    private const ushort PidTransportHeaders = 0x007D;
    private const int MaxEmbeddingDepth = 8;

    /// <summary>Buffers at most this many bytes of an attachment in memory, larger ones go to a temp file.</summary>
    private const long MemoryLimit = 8L * 1024 * 1024;

    public static Stream Export(XstMessage message, string seed)
    {
        var temps = new List<IDisposable>();
        try
        {
            var mime = Build(message, seed, 0, temps);
            var options = FormatOptions.Default.Clone();
            options.NewLineFormat = NewLineFormat.Dos;
            mime.Prepare(EncodingConstraint.SevenBit);

            var output = new FileStream(Path.Combine(Path.GetTempPath(), "mailgrove-pst-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            try
            {
                mime.WriteTo(options, output);
                output.Position = 0;
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }
        finally
        {
            foreach (var t in temps) t.Dispose();
        }
    }

    internal static MimeMessage Build(XstMessage message, string seed, int depth, List<IDisposable> temps)
    {
        var mime = new MimeMessage();
        // The constructor pre-fills Date (now), Message-Id (random) and empty From/Subject: all would make the
        // output non-deterministic or wrong.
        mime.Headers.Clear();
        CopyTransportHeaders(message, mime);
        FillMissingHeaders(message, mime);

        MimeEntity body = BuildBody(message);
        var attachments = depth >= MaxEmbeddingDepth ? [] : message.Attachments.ToList();

        var inline = new List<MimeEntity>();
        var regular = new List<MimeEntity>();
        var n = 0;
        foreach (var att in attachments)
        {
            var entity = BuildAttachment(att, $"{seed}/a{n++}", depth, temps);
            if (entity is null) continue;
            (entity.ContentDisposition?.Disposition == ContentDisposition.Inline && !string.IsNullOrEmpty(entity.ContentId)
                ? inline : regular).Add(entity);
        }

        if (inline.Count > 0)
        {
            var related = new Multipart("related") { Boundary = Boundary(seed, "rel") };
            related.Add(body);
            foreach (var i in inline) related.Add(i);
            body = related;
        }

        if (regular.Count > 0)
        {
            var mixed = new Multipart("mixed") { Boundary = Boundary(seed, "mix") };
            mixed.Add(body);
            foreach (var r in regular) mixed.Add(r);
            body = mixed;
        }

        mime.Body = body;
        return mime;
    }

    private static void CopyTransportHeaders(XstMessage message, MimeMessage mime)
    {
        var raw = message.Properties?.Get(PidTransportHeaders)?.Value as string;
        if (string.IsNullOrWhiteSpace(raw)) return;

        HeaderList parsed;
        try
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(raw.TrimEnd() + "\r\n\r\n"));
            parsed = HeaderList.Load(ms);
        }
        catch (FormatException)
        {
            return;
        }

        foreach (var h in parsed)
        {
            // Structure headers are regenerated from the rebuilt body.
            if (h.Id is HeaderId.ContentType or HeaderId.ContentTransferEncoding or HeaderId.MimeVersion
                or HeaderId.ContentDisposition or HeaderId.ContentId or HeaderId.ContentLength or HeaderId.ContentMd5
                or HeaderId.ContentDescription or HeaderId.ContentLanguage or HeaderId.ContentLocation)
                continue;
            if (h.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                continue;
            mime.Headers.Add(new Header(Encoding.UTF8, h.Field, h.Value));
        }
    }

    private static void FillMissingHeaders(XstMessage m, MimeMessage mime)
    {
        if (!mime.Headers.Contains(HeaderId.Date) && PstMessageInfo.GetDate(m) is { } date)
            mime.Date = date;
        if (!mime.Headers.Contains(HeaderId.Subject) && !string.IsNullOrEmpty(m.Subject))
            mime.Subject = m.Subject;
        if (!mime.Headers.Contains(HeaderId.MessageId) && !string.IsNullOrWhiteSpace(m.InternetMessageId))
            mime.Headers.Add(HeaderId.MessageId, m.InternetMessageId.Trim());
        if (!mime.Headers.Contains(HeaderId.From) && PstMessageInfo.GetFrom(m) is { Length: > 0 } from)
            mime.From.Add(ParseAddress(from));
        if (!mime.Headers.Contains(HeaderId.To))
            foreach (var a in PstMessageInfo.GetRecipients(m, "To")) mime.To.Add(ParseAddress(a));
        if (!mime.Headers.Contains(HeaderId.Cc))
            foreach (var a in PstMessageInfo.GetRecipients(m, "Cc")) mime.Cc.Add(ParseAddress(a));
    }

    private static InternetAddress ParseAddress(string text) =>
        MailboxAddress.TryParse(text, out var addr) ? addr : new MailboxAddress(text, "unknown@invalid");

    private static MimeEntity BuildBody(XstMessage message)
    {
        var body = message.Body;
        var text = body?.Text ?? "";
        var subtype = body?.Format switch
        {
            XstMessageBodyFormat.Html => "html",
            XstMessageBodyFormat.Rtf => "rtf",
            _ => "plain",
        };
        var part = new TextPart(subtype);
        part.SetText(Encoding.UTF8, text);
        return part;
    }

    private static MimeEntity? BuildAttachment(XstAttachment att, string seed, int depth, List<IDisposable> temps)
    {
        var fileName = att.LongFileName ?? att.FileName ?? att.DisplayName ?? "attachment";
        var cid = att.ContentId?.Trim().Trim('<', '>');

        if (att.Type == XstAttachmentType.Email && att.AttachedEmailMessage is { } inner)
        {
            var part = new MessagePart("rfc822") { Message = Build(inner, seed, depth + 1, temps) };
            part.ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = fileName };
            return part;
        }

        Stream data;
        if (att.Size > MemoryLimit)
        {
            var file = new FileStream(Path.Combine(Path.GetTempPath(), "mailgrove-att-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            temps.Add(file);
            att.SaveToStream(file);
            file.Position = 0;
            data = file;
        }
        else
        {
            var ms = new MemoryStream();
            att.SaveToStream(ms);
            ms.Position = 0;
            data = ms;
        }

        var contentType = ContentType.Parse(MimeTypes.GetMimeType(fileName));
        var attachment = new MimePart(contentType)
        {
            Content = new MimeContent(data),
            ContentTransferEncoding = ContentEncoding.Base64,
            FileName = fileName,
        };
        var inline = att.IsInlineAttachment && !string.IsNullOrEmpty(cid);
        attachment.ContentDisposition = new ContentDisposition(inline ? ContentDisposition.Inline : ContentDisposition.Attachment)
        {
            FileName = fileName,
        };
        if (!string.IsNullOrEmpty(cid))
            attachment.ContentId = cid;
        return attachment;
    }

    private static string Boundary(string seed, string role)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed + "|" + role));
        // Unchanged on purpose (product rename): the boundary is part of the generated .eml bytes, which feed the SHA-256 key.
        return "=_mailtresor_" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }
}
