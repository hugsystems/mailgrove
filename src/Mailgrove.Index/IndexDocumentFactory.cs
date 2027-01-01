using Mailgrove.Contracts;

namespace Mailgrove.Index;

/// <summary>Builds an <see cref="IndexDocument"/> from a parsed message (attachment names and text go into the FTS "attachments" column).</summary>
public static class IndexDocumentFactory
{
    public static IndexDocument Create(ArchivedMessage message, ParsedMessage parsed, string attachmentText = "")
    {
        var names = string.Join('\n', parsed.Attachments.Where(a => !string.IsNullOrWhiteSpace(a.FileName)).Select(a => a.FileName));
        return new IndexDocument(message, parsed.TextBody, Combine(names, attachmentText)) { DeliveredTo = parsed.DeliveredTo };
    }

    /// <summary>File names first, then the extracted text (one column, so a hit in either finds the message).</summary>
    public static string Combine(string names, string attachmentText) =>
        string.IsNullOrEmpty(attachmentText) ? names : names.Length == 0 ? attachmentText : names + "\n" + attachmentText;
}
