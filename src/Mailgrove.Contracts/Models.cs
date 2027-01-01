namespace Mailgrove.Contracts;

/// <summary>Original on-disk format of an archived message. Stored byte-for-byte, never converted.</summary>
public enum MessageFormat { Eml, Msg }

/// <summary>Where a message came from.</summary>
public enum SourceKind { Imap, OutlookStore, PstFile }

/// <summary>Header-level metadata, known before/without full-text parsing.</summary>
public sealed record MessageEnvelope
{
    public required string AccountId { get; init; }
    public required string FolderPath { get; init; }        // e.g. "Posteingang/Rechnungen", '/' separated
    public required SourceKind Source { get; init; }
    public required string SourceItemId { get; init; }      // IMAP "uidvalidity:uid", Outlook EntryID, PST node id
    /// <summary>
    /// Source-native name of the folder, needed to address it again when deleting (IMAP: the folder's FullName exactly as the
    /// server reports it). <see cref="FolderPath"/> is only a display path ('/'-joined) and is not reversible: a folder name may
    /// contain '/' or the server's hierarchy separator. Null for sources that do not need it.
    /// </summary>
    public string? SourceFolderId { get; init; }
    public required MessageFormat Format { get; init; }
    public DateTimeOffset? Date { get; init; }
    public string Subject { get; init; } = "";
    public string From { get; init; } = "";
    public IReadOnlyList<string> To { get; init; } = [];
    public IReadOnlyList<string> Cc { get; init; } = [];
    public string? MessageIdHeader { get; init; }
    public bool HasAttachments { get; init; }
    public long? Size { get; init; }
    /// <summary>
    /// Only in a located event: the addresses this copy was delivered to (X-Original-To, Delivered-To, X-Envelope-To) that the archived file does not name. The copy itself is not stored, so they stand
    /// nowhere else. Null: none. Software before 1.3.2 ignores the field.
    /// </summary>
    public IReadOnlyList<string>? DeliveredTo { get; init; }
}

/// <summary>
/// A message the archive holds. Identity = SHA-256 of the raw bytes (lower-case hex).
/// <paramref name="PackId"/> is informational and may be empty (message was still in staging when it was indexed).
/// </summary>
public sealed record ArchivedMessage(string Sha256, long Size, MessageEnvelope Envelope, string PackId);

/// <summary>
/// Result of <see cref="IArchiveStore.PutAsync"/>. <see cref="PackId"/> is the pack the message lives in on the share;
/// it is empty while the message is still in local staging (not yet flushed). Consumers must treat an empty
/// <see cref="ArchivedMessage.PackId"/> as "unknown": the pack is always resolved by the store itself
/// (<see cref="IArchiveStore.OpenAsync"/> uses its hash lookup), so nothing depends on the value being filled in.
/// </summary>
public sealed record StorePutResult(string Sha256, long Size, bool WasDuplicate, string PackId = "");

/// <summary>Append-only journal on the share. Rebuilding the index replays these.</summary>
public enum JournalEventType { Added, Located, Tombstoned }

public sealed record JournalEvent
{
    public required JournalEventType Type { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required string Sha256 { get; init; }
    public MessageEnvelope? Envelope { get; init; }         // Added / Located (message seen in another folder/account)
    public string? PackId { get; init; }
    public string? Reason { get; init; }                    // Tombstoned: why (user delete, retention)
    /// <summary>GoBD mode: SHA-256 (hex) of the previous journal line. Absent in archives written without GoBD mode; readers ignore it.</summary>
    public string? Prev { get; init; }
    /// <summary>Located: what the user has marked the email with in this place (<see cref="MailMarks"/>). Software before 1.3.2 ignores the field.</summary>
    public MailMarks? Marks { get; init; }
}

public sealed record VerifyReport(int PacksChecked, int MessagesChecked, IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>Parsed view of a message for indexing and display.</summary>
public sealed record ParsedMessage
{
    public required MessageEnvelope Envelope { get; init; }
    public string TextBody { get; init; } = "";
    public string? HtmlBody { get; init; }
    public IReadOnlyList<ParsedAttachment> Attachments { get; init; } = [];
    /// <summary>The addresses that the headers say it was delivered to (X-Original-To, Delivered-To, X-Envelope-To). Often an alias or a list that To does not name.</summary>
    public IReadOnlyList<string> DeliveredTo { get; init; } = [];
}

public sealed record ParsedAttachment(string FileName, string ContentType, long Size, string? ContentId, bool IsInline);

public sealed record IndexDocument(ArchivedMessage Message, string BodyText, string AttachmentNamesAndText)
{
    /// <summary>See <see cref="ParsedMessage.DeliveredTo"/>. Found like a recipient.</summary>
    public IReadOnlyList<string> DeliveredTo { get; init; } = [];
}

public enum SearchSort { DateDesc, DateAsc, Relevance }

public sealed record SearchQuery
{
    public string Text { get; init; } = "";                 // free text; supports "phrase", from:x, to:x, subject:x, has:attachment
    public string? AccountId { get; init; }
    /// <summary>Search all accounts of a group (see <see cref="IAccountGrouping"/>). Combinable with <see cref="FolderPath"/> (case-insensitive).</summary>
    public string? AccountGroupId { get; init; }
    public string? FolderPath { get; init; }                // prefix match
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public bool? HasAttachments { get; init; }
    /// <summary>
    /// Address view: list the same mail once when two messages share Message-ID and date and belong to the same group (address).
    /// Display only; the archive is unchanged. Needs <see cref="IAccountGrouping"/> mappings to know the groups.
    /// </summary>
    public bool CollapseDuplicates { get; init; }
    public SearchSort Sort { get; init; } = SearchSort.DateDesc;
    public int Skip { get; init; }
    public int Take { get; init; } = 200;
}

public sealed record SearchHit(ArchivedMessage Message, string Snippet, double Rank);
public sealed record SearchResult(IReadOnlyList<SearchHit> Hits, long TotalCount, TimeSpan Elapsed);

/// <remarks><paramref name="MemberAccountIds"/>: only on the root nodes of <see cref="IAccountGrouping.GetGroupedFolderTreeAsync"/> (accounts of the group); otherwise null.</remarks>
public sealed record FolderNode(string AccountId, string AccountName, string FolderPath, long MessageCount, IReadOnlyList<FolderNode> Children,
    IReadOnlyList<string>? MemberAccountIds = null);

/// <summary>
/// One message produced by a source. OpenContent yields the raw .eml/.msg bytes. <paramref name="FromTrash"/>: the message sits in the trash
/// folder (or below it; only read when <see cref="SourceFilter.IncludeTrash"/> asked for it). The engine archives such a message only if the
/// archive does not hold it yet, from any folder. <paramref name="IsRetry"/>: the source could not read this item in an earlier run and keeps it
/// on a list of its own. It may have been archived before that, so the engine asks its source map before it opens the content (the item id of
/// such a message is unique in the whole source, not only in its folder). Not opening the content tells the source "is archived": the item
/// leaves the list. An export that fails (<see cref="SourceExportException"/>) is counted by the list, not by the engine.
/// </summary>
public sealed record SourceMessage(MessageEnvelope Envelope, Func<CancellationToken, Task<Stream>> OpenContent, bool FromTrash = false, bool IsRetry = false);

/// <summary>Opaque per-account progress marker persisted by the engine (e.g. JSON of IMAP UIDs per folder).</summary>
public sealed record SourceCursor(string AccountId, string State)
{
    /// <summary>Set by the engine for an import that runs in parts: the mails that were done at this place, so that the next part goes on counting there.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? Processed { get; init; }
}

public sealed record SourceFilter
{
    /// <summary>Only messages received before this instant (retention: "older than N days"). Null = all.</summary>
    public DateTimeOffset? OlderThan { get; init; }
    public IReadOnlyList<string> ExcludedFolders { get; init; } = [];
    /// <summary>
    /// Also read the trash folder (IMAP \Trash, Outlook "Deleted Items"): mail the user deleted before the next run is archived too. Only the
    /// archive pass sets this; the delete pass never does, so nothing in the trash is ever a candidate for deleting or moving.
    /// Default false (the safe value for every caller that does not know about it).
    /// </summary>
    public bool IncludeTrash { get; init; }
}

public sealed record RunProgress(string AccountId, string Phase, long Processed, long? Total, string? CurrentItem);

/// <summary><paramref name="WouldDelete"/>: messages a dry run (probe) would have deleted from the source; 0 for real runs.</summary>
/// <remarks>
/// <paramref name="Kind"/> is "run" (archive run), "import-pst", "dedup", "dedup-undo" or "sync" (storage fill-up, S2). For "sync" <paramref name="Added"/> is the
/// number of messages copied to <paramref name="Target"/> (storage id), <paramref name="Packs"/> and <paramref name="Bytes"/> what was copied.
/// "dedup" and "dedup-undo" archive nothing: <paramref name="Duplicates"/> is the number of emails that were hidden, or shown again.
/// </remarks>
public sealed record RunSummary(DateTimeOffset Started, DateTimeOffset Finished, long Added, long Duplicates, long Deleted, IReadOnlyList<string> Errors, long WouldDelete = 0,
    string Kind = "run", long Packs = 0, long Bytes = 0, string? Target = null);

/// <summary>Safe HTML for WebView2 plus the number of remote resources (images, CSS urls) that were blocked.</summary>
public sealed record RenderedHtml(string Html, int BlockedRemoteCount);

/// <summary>
/// Markers around matched words in <see cref="SearchHit.Snippet"/> (and any other text the UI highlights).
/// Private-use characters, so they cannot collide with mail text. The snippet is plain text (not HTML):
/// the UI splits on these characters and highlights the parts between them.
/// </summary>
public static class SnippetMarkers
{
    public const char Start = '\uE000';
    public const char End = '\uE001';
}
