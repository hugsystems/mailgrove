using System.Net;
using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Engine.InMemory;

/// <summary>
/// Minimal header/body splitter standing in for the real MimeKit/MsgReader parser until it is wired.
/// Reads at most 1 MB of text; not a MIME parser.
/// </summary>
public sealed class PlainTextMessageParser : IMessageParser
{
    private const int MaxChars = 1_000_000;

    public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null)
    {
        var text = format == MessageFormat.Eml ? ReadText(raw) : "";
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = split >= 0 ? text[..split] : text;
        var body = split >= 0 ? text[(split + 4)..] : "";

        string Header(string name) => headers.Split("\r\n")
            .Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            .Select(l => l[(name.Length + 1)..].Trim()).FirstOrDefault() ?? "";

        var envelope = knownEnvelope ?? new MessageEnvelope
        {
            AccountId = "",
            FolderPath = "",
            Source = SourceKind.Imap,
            SourceItemId = "",
            Format = format,
            Subject = Header("Subject"),
            From = Header("From"),
        };
        return new ParsedMessage { Envelope = envelope, TextBody = body };
    }

    public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) =>
        new("<pre>" + WebUtility.HtmlEncode(ReadText(raw)) + "</pre>", 0);

    public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct) =>
        throw new NotSupportedException("The placeholder parser does not know attachments.");

    private static string ReadText(Stream raw)
    {
        using var reader = new StreamReader(raw, Encoding.UTF8, true, 4096, leaveOpen: true);
        var buffer = new char[MaxChars];
        var n = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, n);
    }
}
