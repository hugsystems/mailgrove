namespace Mailgrove.Contracts;

/// <summary>
/// Archive on the SMB share (packs + journal). Implemented in Mailgrove.Store.
/// Put() stages locally; FlushAsync() seals packs and copies them atomically to the share.
/// </summary>
public interface IArchiveStore : IAsyncDisposable
{
    /// <summary>Stages the message (hash = identity). A known hash is not stored twice (WasDuplicate = true, a location is journaled).</summary>
    Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct);
    /// <summary>Seal open packs, copy to share (tmp + rename), read back and verify hashes, append journal.</summary>
    Task FlushAsync(CancellationToken ct);
    /// <summary>True only if the message is sealed AND verified on the share (safe to delete at source).</summary>
    Task<bool> IsDurableAsync(string sha256, CancellationToken ct);
    /// <summary>
    /// Must be called before every delete batch. Re-checks against the share itself (not the local cache): share reachable,
    /// format.json archive id equals the cached one, the pack file exists with the length recorded at upload, the journal file
    /// that announced the pack exists. Returns only the hashes confirmed right now; everything else must not be deleted.
    /// Hashes whose pack or journal is gone while the share is reachable are dropped from the store's cache
    /// (<see cref="IsDurableAsync"/> becomes false, the next Put stores them again).
    /// </summary>
    Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct);
    /// <summary>
    /// Which of these messages the archive does not hold: named by the journal of no location and not staged. Answered from what the store has read
    /// of the journals, without access to a location per message. A message counts as missing only when every journal file that is there was read to
    /// its end in this run. Null: nobody can say (a location is unreachable, or a journal file is locked, cut off or damaged). An outage is not an
    /// empty archive, so the caller must not forget or archive anything again then.
    /// </summary>
    Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(null);
    /// <summary>Id of the archive on the share (format.json), or null if the share is unreachable or holds no archive yet.</summary>
    Task<string?> GetArchiveIdAsync(CancellationToken ct);
    Task<Stream> OpenAsync(string sha256, CancellationToken ct);
    /// <summary>
    /// Records a further place of a message the archive holds under other bytes (journal event Located, written with the next flush), with a note about the marks in this place (null: none). Without a
    /// default: a store that wraps another one and does not pass the marks on would lose them, and nobody would notice.
    /// </summary>
    Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct);
    /// <summary>The same without a note.</summary>
    Task LocateAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => LocateAsync(sha256, envelope, null, ct);
    Task TombstoneAsync(string sha256, string reason, CancellationToken ct);
    IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct);
    Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct);
}

/// <summary>Parses raw .eml (MimeKit) / .msg (MsgReader). Implemented in Mailgrove.Index.</summary>
public interface IMessageParser
{
    ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null);
    /// <summary>HTML safe for WebView2: scripts stripped, remote content blocked, cid: images inlined as data URIs.</summary>
    /// <remarks><see cref="RenderedHtml.BlockedRemoteCount"/> counts remote resources that were removed (0 when allowRemoteContent is true).</remarks>
    RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false);
    /// <summary>
    /// Writes the decoded content of one attachment to <paramref name="destination"/>.
    /// <paramref name="attachmentIndex"/> is the index into <see cref="ParsedMessage.Attachments"/> of the same message.
    /// </summary>
    Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct);
}

/// <summary>Local SQLite FTS5 index (%LOCALAPPDATA%\Mailgrove\index.db). Implemented in Mailgrove.Index.</summary>
public interface ISearchIndex : IDisposable
{
    /// <summary>
    /// Upsert: a document whose hash is already indexed replaces the stored document (header data, body, attachment
    /// names); the locations already recorded for that hash are kept. Passing the same documents again (after an
    /// aborted run) is therefore safe.
    /// </summary>
    Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct);
    /// <summary>
    /// Adds a further location (account/folder) of an already indexed message. Idempotent for the same
    /// (hash, account, folder); a no-op (no exception) when the hash is not in the index.
    /// </summary>
    Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct);
    Task RemoveAsync(string sha256, CancellationToken ct);
    Task<bool> ContainsAsync(string sha256, CancellationToken ct);
    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct);
    Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct);
    Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct);
    Task ClearAsync(CancellationToken ct);
}

/// <summary>
/// A source of messages. Cursor semantics: <see cref="CurrentCursor"/> covers everything the consumer has
/// acknowledged by calling MoveNextAsync again; the item most recently yielded only counts after the following
/// MoveNextAsync or at the end of the enumeration. For IMAP the content of a message (<see cref="SourceMessage.OpenContent"/>)
/// must be opened before the next MoveNextAsync (the folder is no longer open afterwards). Sources must not
/// enumerate the trash folder (Deleted Items), otherwise messages moved there by a delete pass would be archived again.
/// </summary>
public interface IMailSource
{
    SourceKind Kind { get; }
    /// <summary>Enumerate messages after the cursor. Implementations must stream (never load a 50 GB PST into memory).</summary>
    IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, CancellationToken ct);
    /// <summary>Cursor reflecting everything yielded so far; engine persists it after a successful flush.</summary>
    SourceCursor CurrentCursor { get; }
}

/// <summary>
/// Optional for sources: things the source skipped on purpose during the last enumeration (e.g. Outlook items without a
/// valid date). The engine appends them to the run result as notices (not as failures).
/// </summary>
public interface ISourceNotes
{
    IReadOnlyList<string> Notes { get; }
}

/// <summary>
/// Optional for sources that can come to the end of an enumeration without having seen everything (a folder that cannot be opened, an item that cannot be looked at). A source without it says that
/// it saw everything when the enumeration ends without an error.
/// </summary>
public interface ISourceCoverage
{
    /// <summary>The last enumeration, as far as it came, has left out nothing it was asked for. False: something that was not handed out can still be there.</summary>
    bool SawEverything { get; }
}

/// <summary>Sources that can remove messages after they are durably archived (Outlook store, optionally IMAP).</summary>
public interface IDeletableSource
{
    /// <summary>
    /// Deletes exactly these messages (the envelopes as enumerated: folder + item id identify a message, e.g. an IMAP UID
    /// is only unique per folder). permanent = false moves to the trash folder, true removes them for good.
    /// </summary>
    Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct);
}

/// <summary>
/// Optional for <see cref="IDeletableSource"/>: a source whose items can change after they were read (Outlook). It deletes only what was read through it before, and only while the item is
/// still as it was then.
/// </summary>
public interface IChangingSource
{
    /// <summary>Throws what <see cref="IDeletableSource.DeleteAsync"/> would throw for every item, when nothing can be deleted here at all. Asked before many items are read for nothing.</summary>
    Task EnsureDeletableAsync(CancellationToken ct);
    /// <summary>One item as it is now, to read it once more after the enumeration is over. Null: it is no longer in this folder.</summary>
    Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct);
    /// <summary>Is there an item with this id, in whatever folder? False only when the source says so; null: it cannot say.</summary>
    Task<bool?> ExistsAsync(string sourceItemId, CancellationToken ct);
    /// <summary>The items that the last call of <see cref="IDeletableSource.DeleteAsync"/> has left alone: changed since they were read, or not provably unchanged.</summary>
    IReadOnlySet<string> LeftAlone { get; }
}

/// <summary>Opens an archived message in the installed mail client (classic Outlook) for reply/forward.</summary>
public interface IOutlookLauncher
{
    Task OpenAsync(string sha256, CancellationToken ct);
    bool IsClassicOutlookAvailable { get; }
}

/// <summary>Reads secrets from Windows Credential Manager. Target names only in config, never passwords.</summary>
public interface ICredentialStore
{
    (string User, string Secret)? Read(string target);
    void Write(string target, string user, string secret);
    void Delete(string target);
}
