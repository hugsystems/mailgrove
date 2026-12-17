namespace Mailgrove.Contracts;

/// <summary>
/// Text found in the attachments of one message. <see cref="Problems"/>: files that were skipped (broken, too large, timeout);
/// the caller logs them, they are never an error for the message.
/// </summary>
public sealed record AttachmentTextResult(string Text, IReadOnlyList<string> Problems)
{
    public static AttachmentTextResult Empty { get; } = new("", []);
}

/// <summary>
/// Optional for <see cref="IMessageParser"/> (implemented by MessageParser): extracts searchable text from attachments
/// (TXT, CSV, HTML, PDF, DOCX/XLSX/PPTX). Limits: 20 MB per attachment, 2 MB of text per message, a time limit per file.
/// The text goes into <see cref="IndexDocument.AttachmentNamesAndText"/> after the file names.
/// </summary>
public interface IAttachmentTextSource
{
    Task<AttachmentTextResult> ExtractAttachmentTextAsync(Stream raw, MessageFormat format, CancellationToken ct);
}

/// <summary>
/// Optional for <see cref="ISearchIndex"/> (implemented by SqliteSearchIndex): what the index contains. An index built before
/// attachment text existed reports false; "rebuild-index" (IndexRebuilder) builds it again with attachment text, no re-archiving.
/// </summary>
public interface IIndexFeatures
{
    Task<bool> HasAttachmentTextAsync(CancellationToken ct);
}
