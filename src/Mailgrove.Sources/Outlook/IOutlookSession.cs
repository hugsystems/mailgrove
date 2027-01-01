using Mailgrove.Contracts;

namespace Mailgrove.Sources.Outlook;

/// <param name="Type">Kind of the store; deleting is only allowed for <see cref="OutlookStoreType.Pst"/> (default for fakes).</param>
internal sealed record OutlookStoreInfo(string StoreId, string DisplayName, string? FilePath, OutlookStoreType Type = OutlookStoreType.Pst);

/// <param name="IsDeletedItems">The store's "Deleted Items" folder or one of its subfolders: never enumerated.</param>
internal sealed record OutlookFolderInfo(string FolderId, string Path, bool IsDeletedItems = false);

internal sealed record OutlookItemInfo(
    string EntryId,
    string Subject,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    DateTimeOffset Received,
    bool HasAttachments,
    long Size,
    string? MessageId,
    bool IsDraft = false);

/// <summary>Forward-only, ascending by ReceivedTime.</summary>
internal interface IOutlookItemCursor : IDisposable
{
    OutlookItemInfo? Next();

    /// <summary>Items that could not be read (odd item, missing properties) and were skipped so far. The rest goes on.</summary>
    int Skipped => 0;

    /// <summary>Items of a class that is not archived (class name → count), e.g. an appointment in a mail folder. Named in a notice.</summary>
    IReadOnlyDictionary<string, int> LeftOutClasses => EmptyClasses.Value;

    /// <summary>Why items were skipped ("ExceptionType: message" → count), for the run log. No mail content.</summary>
    IReadOnlyDictionary<string, int> SkipReasons => EmptyClasses.Value;

    /// <summary>
    /// The skipped items whose EntryID could be read, in the order they were skipped. The list only grows. The source remembers those of the
    /// dated pass in the cursor and reads them again by id in later runs. A skipped item without a readable EntryID is only counted.
    /// </summary>
    IReadOnlyList<OutlookSkippedItem> SkippedItems => [];

    /// <summary>
    /// EntryIDs of the items the dated pass found without a usable receive date, in order; the list only grows. Most of them have none at all and
    /// are found by the undated pass. One with an unusable date (year 1601) is not, because the property is there.
    /// </summary>
    IReadOnlyList<string> WithoutDate => [];
}

/// <summary>An item that could not be read, with the id to retry it and the reason ("ExceptionType: message", no mail content).</summary>
internal sealed record OutlookSkippedItem(string EntryId, string Reason);

internal static class OutlookSkipReasons
{
    /// <summary>"ExceptionType: message" (for a COM error "ExceptionType 0xHRESULT: message"), cut to 160 characters, no mail content.</summary>
    public static string Of(Exception ex)
    {
        var message = (ex.Message ?? "").ReplaceLineEndings(" ").Trim();
        if (message.Length > 160) message = message[..160] + "…";
        return ex is System.Runtime.InteropServices.COMException com ? $"{ex.GetType().Name} 0x{com.HResult:X8}: {message}" : $"{ex.GetType().Name}: {message}";
    }
}

/// <summary>An item read again by its EntryID, with the folder it is in now (null: could not be read).</summary>
/// <param name="FolderId">EntryID of the folder.</param>
/// <param name="FolderPath">Path of the folder like <see cref="OutlookFolderInfo.Path"/>.</param>
/// <param name="Undated">The item has no receive date; <see cref="OutlookItemInfo.Received"/> is the fallback date of the undated pass.</param>
internal sealed record OutlookRetriedItem(OutlookItemInfo Item, string? FolderId, string? FolderPath, bool Undated = false);

/// <summary>The store answers, but there is no item with this EntryID any more: it was deleted, or moved and got a new id.</summary>
internal sealed class OutlookItemNotFoundException(Exception inner) : Exception(inner.Message, inner);

/// <summary>An item that really has no receive date (not: the date could not be read). The dated pass does not read it; the undated pass archives it.</summary>
internal sealed class OutlookItemWithoutDateException(string message) : FormatException(message);

internal static class EmptyClasses
{
    public static readonly IReadOnlyDictionary<string, int> Value = new Dictionary<string, int>();
}

/// <summary>
/// Thin seam over the Outlook object model so the source logic is testable with a fake.
/// Implementations must be safe to call from any thread (the COM one marshals onto its own STA thread).
/// </summary>
internal interface IOutlookSession : IDisposable
{
    /// <summary>
    /// Find a store by <c>Store.StoreID</c> (preferred), file path, or display name (only when unambiguous and neither id nor path
    /// is given). Throws if not found, unless
    /// <paramref name="mountIfMissing"/> is set and a file path is given: then the file is attached to the profile
    /// (AddStoreEx) and detached again when the session is disposed.
    /// </summary>
    OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null);

    /// <summary>Mail folders of the store, recursive, '/' separated paths relative to the store root.</summary>
    IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store);

    /// <summary>
    /// Folders the last <see cref="GetMailFolders"/> could not read (search folder, broken PST folder, no permission) and skipped with
    /// their subtree. The rest of the store was read.
    /// </summary>
    IReadOnlyList<string> UnreadableFolders => [];

    /// <summary>Items with receivedFrom &lt;= ReceivedTime &lt; receivedBefore (either bound optional), ascending.</summary>
    IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore);

    /// <summary>
    /// Items of the folder without a receive date (no PR_MESSAGE_DELIVERY_TIME; Outlook stores "no date" as year 4501): they are
    /// invisible to a Restrict on [ReceivedTime], so they are read in their own pass. <see cref="OutlookItemInfo.Received"/> is the
    /// fallback date (SentOn, then CreationTime); <see cref="OutlookItemInfo.IsDraft"/> marks unsent mails (drafts).
    /// </summary>
    IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder);

    /// <summary>
    /// Reads one item again by EntryID (retry of an item the cursor skipped). Throws when it still cannot be read (same exception types as
    /// the cursor skips on) and <see cref="OutlookItemNotFoundException"/> when it provably does not exist any more. Null: the item is not a
    /// mail class that is archived, so there is nothing to retry.
    /// </summary>
    OutlookRetriedItem? GetItemById(OutlookStoreInfo store, string entryId) => throw new NotSupportedException();

    /// <summary>Export the item as Unicode .msg to <paramref name="targetPath"/> (olMSGUnicode = 9). Returns what the item looked like right before.</summary>
    OutlookStamp ExportMsg(OutlookStoreInfo store, string entryId, string targetPath);

    /// <summary>
    /// Delete: default moves to "Deleted Items"; permanent additionally deletes it from there. Every item is checked against its
    /// <see cref="OutlookDeleteTarget"/> first (see <see cref="OutlookDeleteCheck"/>); one mismatch aborts before anything is deleted.
    /// An item that was changed since it was read (<see cref="OutlookDeleteTarget.Stamp"/>, looked at once more right before it is deleted) is left alone and the others go on. Returns the ids of those.
    /// </summary>
    IReadOnlyList<string> Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent);
}

/// <summary>An item to delete plus what the archive knows about it, so the session can check it is still the same email.</summary>
/// <param name="Stamp">What the item looked like when it was read.</param>
internal sealed record OutlookDeleteTarget(string EntryId, DateTimeOffset? Received, string? Subject, string? MessageId, OutlookStamp? Stamp = null);

/// <summary>
/// Tells whether an item is still what was read. <paramref name="Modified"/>: when it was saved last (UTC); Outlook sets it with every change, also of a flag or a category. Null: it could not be read.
/// <paramref name="State"/>: size, subject, flag, categories and folder, in case a store does not keep that time. No content goes anywhere: the stamp stays in memory.
/// </summary>
internal sealed record OutlookStamp(DateTime? Modified, string State, DateTime ReadAt)
{
    /// <summary>The time of a change can be cut to the second. An item that was saved right before it was read could be saved again without another time.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    /// <summary>Provably unchanged since this stamp was taken.</summary>
    public bool IsStill(OutlookStamp now) => Modified is { } m && m == now.Modified && State == now.State && (ReadAt - m).Duration() > Settled;
}

/// <summary>EntryIDs can be reused or point at a changed item; the content check is the last guard before an item is removed.</summary>
internal static class OutlookDeleteCheck
{
    /// <summary>
    /// The item is the archived one if the received time matches (to the second) and the Message-ID matches, or, when the archive has
    /// no Message-ID, the subject matches. Nothing to compare = no match (never delete blind).
    /// </summary>
    public static bool Matches(OutlookDeleteTarget expected, DateTimeOffset received, string? subject, string? messageId)
    {
        if (expected.Received is not { } date || Truncate(date) != Truncate(received)) return false;
        if (!string.IsNullOrWhiteSpace(expected.MessageId))
            return string.Equals(expected.MessageId.Trim(), messageId?.Trim(), StringComparison.Ordinal);
        return expected.Subject is not null && string.Equals(expected.Subject, subject ?? "", StringComparison.Ordinal);
    }

    private static long Truncate(DateTimeOffset t) => t.UtcTicks / TimeSpan.TicksPerSecond;
}

/// <summary>Account as Outlook reports it (<c>Namespace.Accounts</c>), without server data.</summary>
internal sealed record OutlookAccountRaw(string EmailAddress, string DisplayName, string UserName, OutlookAccountType Type, string? DeliveryStoreId);

/// <summary>Read-only view on the Outlook profile (stores, accounts). Implemented by the COM session; faked in tests.</summary>
internal interface IOutlookProfile : IDisposable
{
    string? ProfileName { get; }
    IReadOnlyList<OutlookAccountRaw> ListAccounts();
    IReadOnlyList<OutlookStoreDescriptor> ListStoreDescriptors();
}
