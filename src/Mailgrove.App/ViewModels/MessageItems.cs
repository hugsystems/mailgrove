using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>Row in the hit list.</summary>
public sealed class MessageListItem
{
    /// <param name="terms">Search words to highlight in the subject (client side).</param>
    /// <param name="accountName">Display name of the account; shown with the folder when searching across all accounts.</param>
    /// <param name="showLocation">True when the list spans several accounts/folders.</param>
    public MessageListItem(SearchHit hit, IReadOnlyList<string>? terms = null, string? accountName = null, bool showLocation = false)
    {
        Hit = hit;
        var e = hit.Message.Envelope;
        Sender = Formatting.SenderName(e.From);
        Subject = string.IsNullOrWhiteSpace(e.Subject) ? L10n.Get("Common.NoSubject") : e.Subject;
        SubjectMarkup = TextHighlighter.Mark(Subject, terms ?? []);
        DateText = Formatting.ListDate(e.Date);
        HasAttachment = e.HasAttachments;
        Snippet = SnippetFormatter.Shape(hit.Snippet);
        ShowLocation = showLocation;
        LocationText = string.IsNullOrEmpty(e.FolderPath)
            ? (accountName ?? e.AccountId)
            : $"{accountName ?? e.AccountId} · {e.FolderPath}";
    }

    /// <summary>Accessible name of the list row (screen reader, UI Automation).</summary>
    public override string ToString() => $"{Sender}, {Subject}, {DateText}";

    public SearchHit Hit { get; }
    public ArchivedMessage Message => Hit.Message;
    public string Sha256 => Hit.Message.Sha256;
    public string Sender { get; }
    public string Subject { get; }
    /// <summary>Subject with <see cref="SnippetMarkers"/> around search words, for HighlightedText.</summary>
    public string SubjectMarkup { get; }
    /// <summary>"Account · Folder/Subfolder", shown small under the snippet when searching across all accounts.</summary>
    public string LocationText { get; }
    public bool ShowLocation { get; }
    public string DateText { get; }
    public bool HasAttachment { get; }
    /// <summary>Shortened snippet (normalized whitespace, word boundaries, "…") with <see cref="SnippetMarkers"/> around hits.</summary>
    public string Snippet { get; }
}

public sealed class AttachmentItem
{
    /// <param name="index">Index in <see cref="ParsedMessage.Attachments"/> (needed by <see cref="IMessageParser.ExtractAttachmentAsync"/>).</param>
    public AttachmentItem(ParsedAttachment a, int index) { Attachment = a; Index = index; }
    public ParsedAttachment Attachment { get; }
    public int Index { get; }
    public string FileName => Attachment.FileName;
    public string Display => $"{Attachment.FileName} ({Formatting.FileSize(Attachment.Size)})";
}
