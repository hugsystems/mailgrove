using Mailgrove.Localization;
using System.Text;
using Mailgrove.Contracts;
using MimeKit;
using MsgReader.Outlook;

namespace Mailgrove.Index;

/// <summary>.eml via MimeKit, .msg via MsgReader. Tolerant: broken input yields an (almost) empty message, never an exception.</summary>
public sealed class MessageParser : IMessageParser, IAttachmentTextSource, IMessageComparer
{
    /// <summary>Inline images larger than this are not embedded in the rendered HTML.</summary>
    private const int MaxInlineImageBytes = 15 * 1024 * 1024;

    static MessageParser()
    {
        // Legacy code pages (windows-1252, iso-8859-x, ...) for MSG files and odd EML charsets.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed record Core(ParsedMessage Message, Dictionary<string, InlineImage> Inline);
    private sealed record InlineImage(string ContentType, byte[] Data);

    public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null)
        => ParseCore(raw, format, knownEnvelope, collectInline: false).Message;

    public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false)
    {
        var core = ParseCore(raw, format, null, collectInline: true);
        var inline = core.Inline.ToDictionary(k => k.Key, v => (v.Value.ContentType, v.Value.Data), StringComparer.OrdinalIgnoreCase);
        return SafeHtmlRenderer.Render(core.Message.HtmlBody, core.Message.TextBody, inline, allowRemoteContent);
    }

    public ContentPrint Print(Stream raw, MessageFormat format)
    {
        if (raw.CanSeek) return ContentPrinter.Print(raw, format);
        using var buffered = new MemoryStream();
        raw.CopyTo(buffered);
        buffered.Position = 0;
        return ContentPrinter.Print(buffered, format);
    }

    // ------------------------------------------------------------------ core

    private static Core ParseCore(Stream raw, MessageFormat format, MessageEnvelope? known, bool collectInline)
    {
        try
        {
            var core = format == MessageFormat.Eml ? ParseEml(raw, collectInline) : ParseMsg(raw, collectInline);
            return core with { Message = core.Message with { Envelope = Merge(core.Message.Envelope, known, format) } };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unreadable file: keep the archive usable, show what we know.
            var env = Merge(new MessageEnvelope { AccountId = "", FolderPath = "", Source = SourceKind.Imap, SourceItemId = "", Format = format }, known, format);
            return new Core(new ParsedMessage { Envelope = env, TextBody = "" }, new());
        }
    }

    /// <summary>Source-provided fields (account, folder, item id, source) always win; parsed fields fill gaps.</summary>
    private static MessageEnvelope Merge(MessageEnvelope parsed, MessageEnvelope? known, MessageFormat format)
    {
        if (known == null) return parsed with { Format = format };
        return known with
        {
            Format = format,
            Date = known.Date ?? parsed.Date,
            Subject = string.IsNullOrEmpty(known.Subject) ? parsed.Subject : known.Subject,
            From = string.IsNullOrEmpty(known.From) ? parsed.From : known.From,
            To = known.To.Count == 0 ? parsed.To : known.To,
            Cc = known.Cc.Count == 0 ? parsed.Cc : known.Cc,
            MessageIdHeader = known.MessageIdHeader ?? parsed.MessageIdHeader,
            HasAttachments = known.HasAttachments || parsed.HasAttachments,
            Size = known.Size,
        };
    }

    // ------------------------------------------------------------------ EML

    private static Core ParseEml(Stream raw, bool collectInline)
    {
        var msg = MimeMessage.Load(ParserOptions.Default, raw);

        string? text = null, html = null;
        try { text = msg.TextBody; } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Mailgrove: the text body could not be read (broken body structure): " + ex.GetType().Name); }
        try { html = msg.HtmlBody; } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Mailgrove: the HTML body could not be read (broken body structure): " + ex.GetType().Name); }
        if (string.IsNullOrWhiteSpace(html)) html = null;

        var attachments = new List<ParsedAttachment>();
        var inline = new Dictionary<string, InlineImage>(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var entity in AttachmentEntities(msg))
        {
            n++;
            if (entity is MessagePart mp)
            {
                var name = (mp.ContentType.Name ?? mp.ContentDisposition?.FileName ?? SafeName(mp.Message?.Subject, Loc.Get("Parser.DefaultName"))) ;
                if (!name.Contains('.')) name += ".eml";
                attachments.Add(new ParsedAttachment(name, "message/rfc822", 0, null, false));
                continue;
            }
            var part = (MimePart)entity;

            var cid = NormalizeCid(part.ContentId);
            var isAttachmentDisposition = part.ContentDisposition?.Disposition?.Equals("attachment", StringComparison.OrdinalIgnoreCase) == true;
            var isInline = cid != null && !isAttachmentDisposition;
            var fileName = part.FileName ?? part.ContentType.Name ?? $"attachment-{n}";
            long size = 0;
            if (part.Content?.Stream is { CanSeek: true } s)
            {
                size = part.ContentTransferEncoding == ContentEncoding.Base64 ? s.Length * 3 / 4 : s.Length;
            }
            attachments.Add(new ParsedAttachment(fileName, part.ContentType.MimeType, size, cid, isInline));

            if (collectInline && cid != null && part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var ms = new MemoryStream();
                    part.Content!.DecodeTo(ms);
                    if (ms.Length <= MaxInlineImageBytes) inline[cid] = new InlineImage(part.ContentType.MimeType, ms.ToArray());
                }
                catch { /* skip undecodable image */ }
            }
        }

        if (string.IsNullOrWhiteSpace(text))
            text = html != null ? HtmlText.Extract(html) : "";

        var env = new MessageEnvelope
        {
            AccountId = "",
            FolderPath = "",
            Source = SourceKind.Imap,
            SourceItemId = "",
            Format = MessageFormat.Eml,
            Date = msg.Date == DateTimeOffset.MinValue ? null : msg.Date,
            Subject = msg.Subject ?? "",
            From = string.Join("; ", msg.From.Mailboxes.Select(Format)),
            To = msg.To.Mailboxes.Select(Format).ToList(),
            Cc = msg.Cc.Mailboxes.Select(Format).ToList(),
            MessageIdHeader = msg.MessageId,
            HasAttachments = attachments.Any(a => !a.IsInline),
        };
        return new Core(new ParsedMessage { Envelope = env, TextBody = text ?? "", HtmlBody = html, Attachments = attachments, DeliveredTo = ContentPrinter.DeliveredTo(msg) }, inline);
    }

    /// <summary>
    /// The parts that become <see cref="ParsedMessage.Attachments"/> entries, in order (the list index is the attachment index).
    /// msg.Attachments omits related (inline, Content-ID) parts, so those are added explicitly.
    /// </summary>
    private static List<MimeEntity> AttachmentEntities(MimeMessage msg)
    {
        var attachmentSet = msg.Attachments.ToHashSet();
        return msg.BodyParts
            .Where(p => attachmentSet.Contains(p)
                        || (p is MimePart { ContentId: not null } mp0 && !mp0.ContentType.IsMimeType("text", "*")))
            .Where(p => p is MessagePart or MimePart)
            .ToList();
    }

    /// <summary>
    /// Searchable text of the attachments (see <see cref="AttachmentTextExtractor"/>). Never throws for broken attachments:
    /// they end up in <see cref="AttachmentTextResult.Problems"/>. Nested messages (.eml/.msg attachments) are not opened.
    /// </summary>
    public async Task<AttachmentTextResult> ExtractAttachmentTextAsync(Stream raw, MessageFormat format, CancellationToken ct)
    {
        var problems = new List<string>();
        var sb = new StringBuilder();
        try
        {
            if (format == MessageFormat.Eml)
            {
                var msg = await MimeMessage.LoadAsync(ParserOptions.Default, raw, ct).ConfigureAwait(false);
                foreach (var entity in AttachmentEntities(msg))
                {
                    if (sb.Length >= AttachmentTextExtractor.MaxTextCharsPerMessage) break;
                    if (entity is not MimePart part) continue;
                    var name = part.FileName ?? part.ContentType.Name ?? "";
                    var mime = part.ContentType.MimeType;
                    if (!AttachmentTextExtractor.IsSupported(name, mime)) continue;
                    if (part.Content is null) continue;
                    byte[] data;
                    try
                    {
                        using var ms = new MemoryStream();
                        await part.Content.DecodeToAsync(ms, ct).ConfigureAwait(false);
                        data = ms.ToArray();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        problems.Add($"{name}: not decodable ({ex.GetType().Name})");
                        continue;
                    }
                    await AddAsync(name, mime, data, sb, problems, ct).ConfigureAwait(false);
                }
            }
            else
            {
                Stream input = raw;
                MemoryStream? buffered = null;
                if (!raw.CanSeek)
                {
                    buffered = new MemoryStream();
                    await raw.CopyToAsync(buffered, ct).ConfigureAwait(false);
                    buffered.Position = 0;
                    input = buffered;
                }
                try
                {
                    using var msg = new Storage.Message(new NonClosingStream(input));
                    var n = 0;
                    foreach (var obj in msg.Attachments)
                    {
                        n++;
                        if (sb.Length >= AttachmentTextExtractor.MaxTextCharsPerMessage) break;
                        if (obj is not Storage.Attachment a) continue;
                        var name = string.IsNullOrWhiteSpace(a.FileName) ? $"attachment-{n}" : a.FileName;
                        var mime = MimeFor(name, a.MimeType);
                        if (!AttachmentTextExtractor.IsSupported(name, mime)) continue;
                        byte[]? data;
                        try { data = a.Data; }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            problems.Add($"{name}: not readable ({ex.GetType().Name})");
                            continue;
                        }
                        if (data is null) continue;
                        await AddAsync(name, mime, data, sb, problems, ct).ConfigureAwait(false);
                    }
                }
                finally { buffered?.Dispose(); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"Message not readable ({ex.GetType().Name})");
        }
        return new AttachmentTextResult(sb.ToString(), problems);
    }

    private static async Task AddAsync(string name, string? mime, byte[] data, StringBuilder sb, List<string> problems, CancellationToken ct)
    {
        try
        {
            var text = await AttachmentTextExtractor.ExtractWithTimeoutAsync(
                name, mime, data, AttachmentTextExtractor.MaxTextCharsPerMessage - sb.Length, AttachmentTextExtractor.DefaultTimeout, ct).ConfigureAwait(false);
            if (text.Length == 0) return;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            problems.Add($"{name}: skipped ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public async Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attachmentIndex);
        if (format == MessageFormat.Eml)
        {
            var msg = await MimeMessage.LoadAsync(ParserOptions.Default, raw, ct).ConfigureAwait(false);
            var entities = AttachmentEntities(msg);
            if (attachmentIndex >= entities.Count)
                throw new ArgumentOutOfRangeException(nameof(attachmentIndex), $"The message has only {entities.Count} attachments.");
            switch (entities[attachmentIndex])
            {
                case MessagePart mp:
                    await (mp.Message ?? throw new InvalidDataException("The attachment does not contain a valid message.")).WriteToAsync(destination, ct).ConfigureAwait(false);
                    break;
                case MimePart part:
                    if (part.Content is null) throw new InvalidDataException("The attachment has no content.");
                    await part.Content.DecodeToAsync(destination, ct).ConfigureAwait(false);
                    break;
            }
            return;
        }

        Stream input = raw;
        MemoryStream? buffered = null;
        if (!raw.CanSeek)
        {
            buffered = new MemoryStream();
            await raw.CopyToAsync(buffered, ct).ConfigureAwait(false);
            buffered.Position = 0;
            input = buffered;
        }
        try
        {
            using var msg = new Storage.Message(new NonClosingStream(input));
            var all = msg.Attachments.ToList();
            if (attachmentIndex >= all.Count)
                throw new ArgumentOutOfRangeException(nameof(attachmentIndex), $"The message has only {all.Count} attachments.");
            switch (all[attachmentIndex])
            {
                case Storage.Attachment a:
                    var data = a.Data ?? throw new InvalidDataException("The attachment has no content.");
                    await destination.WriteAsync(data, ct).ConfigureAwait(false);
                    break;
                case Storage.Message nested:
                    using (var ms = new MemoryStream())
                    {
                        nested.Save(ms);
                        ms.Position = 0;
                        await ms.CopyToAsync(destination, ct).ConfigureAwait(false);
                    }
                    break;
            }
        }
        finally { buffered?.Dispose(); }
    }

    private static string Format(MailboxAddress a)
        => string.IsNullOrWhiteSpace(a.Name) ? a.Address : $"{a.Name} <{a.Address}>";

    private static string? NormalizeCid(string? cid)
    {
        if (string.IsNullOrWhiteSpace(cid)) return null;
        return cid.Trim().Trim('<', '>');
    }

    private static string SafeName(string? s, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 80 ? s[..80] : s;
    }

    // ------------------------------------------------------------------ MSG

    private static Core ParseMsg(Stream raw, bool collectInline)
    {
        // The compound-file reader needs a seekable stream. MSG files are mail-sized; buffering one is acceptable.
        Stream input = raw;
        MemoryStream? buffered = null;
        if (!raw.CanSeek) { buffered = new MemoryStream(); raw.CopyTo(buffered); buffered.Position = 0; input = buffered; }
        try
        {
            using var msg = new Storage.Message(new NonClosingStream(input));

            var attachments = new List<ParsedAttachment>();
            var inline = new Dictionary<string, InlineImage>(StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var obj in msg.Attachments)
            {
                n++;
                if (obj is Storage.Attachment a)
                {
                    var cid = NormalizeCid(a.ContentId);
                    var isInline = cid != null && a.IsInline;
                    var name = string.IsNullOrWhiteSpace(a.FileName) ? $"attachment-{n}" : a.FileName;
                    var data = a.Data;
                    attachments.Add(new ParsedAttachment(name, MimeFor(name, a.MimeType), data?.LongLength ?? 0, cid, isInline));
                    if (collectInline && cid != null && data is { Length: > 0 and <= MaxInlineImageBytes })
                    {
                        var mime = MimeFor(name, a.MimeType);
                        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) inline[cid] = new InlineImage(mime, data);
                    }
                }
                else if (obj is Storage.Message nested)
                {
                    var name = SafeName(nested.Subject, Loc.Get("Parser.DefaultName")) + ".msg";
                    attachments.Add(new ParsedAttachment(name, "application/vnd.ms-outlook", 0, null, false));
                }
            }

            string? html = msg.BodyHtml;
            if (string.IsNullOrWhiteSpace(html)) html = null;
            var text = msg.BodyText;
            if (string.IsNullOrWhiteSpace(text)) text = html != null ? HtmlText.Extract(html) : "";

            var from = msg.Sender;
            var fromText = from == null ? "" :
                string.IsNullOrWhiteSpace(from.DisplayName) || from.DisplayName == from.Email ? from.Email ?? "" : $"{from.DisplayName} <{from.Email}>";

            var env = new MessageEnvelope
            {
                AccountId = "",
                FolderPath = "",
                Source = SourceKind.OutlookStore,
                SourceItemId = "",
                Format = MessageFormat.Msg,
                Date = ToOffset(msg.SentOn ?? msg.ReceivedOn),
                Subject = msg.Subject ?? "",
                From = fromText,
                To = Recipients(msg, RecipientType.To),
                Cc = Recipients(msg, RecipientType.Cc),
                MessageIdHeader = msg.Headers?.MessageId,
                HasAttachments = attachments.Any(x => !x.IsInline),
            };
            return new Core(new ParsedMessage
            {
                Envelope = env, TextBody = text ?? "", HtmlBody = html, Attachments = attachments, DeliveredTo = DeliveryHeaders.Read(MsgPrinter.HeaderLines(msg.TransportMessageHeaders)),
            }, inline);
        }
        finally { buffered?.Dispose(); }
    }

    private static List<string> Recipients(Storage.Message msg, RecipientType type)
        => msg.Recipients.Where(r => r.Type == type)
            .Select(r => string.IsNullOrWhiteSpace(r.DisplayName) || r.DisplayName == r.Email ? r.Email ?? "" : $"{r.DisplayName} <{r.Email}>")
            .Where(s => s.Length > 0).ToList();

    private static DateTimeOffset? ToOffset(DateTimeOffset? dt)
        => dt is { } d && d.Year >= 1980 ? d : null;

    private static string MimeFor(string fileName, string? declared)
    {
        if (!string.IsNullOrWhiteSpace(declared)) return declared;
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            _ => "application/octet-stream",
        };
    }
}

/// <summary>
/// MsgReader closes the stream it is given when the message is disposed. The caller still needs it (the same raw message is read
/// again for attachment text, or by the archive), so the reader gets a view that ignores Dispose.
/// </summary>
internal sealed class NonClosingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { /* the caller owns the stream */ }
}
