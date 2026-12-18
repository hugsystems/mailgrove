using System.Runtime.CompilerServices;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using SearchQuery = MailKit.Search.SearchQuery;

namespace Mailgrove.Sources.Imap;

/// <summary>
/// IMAP source (MailKit). Cursor = JSON { folder: { uidValidity, lastUid } }.
/// Only UIDs greater than lastUid are fetched, in batches. A changed UIDVALIDITY re-reads the folder
/// completely (de-duplication is done by the store).
///
/// Streaming contract: the stream returned by <see cref="SourceMessage.OpenContent"/> must be opened
/// before the consumer advances the enumerator (the IMAP folder stays selected only until then).
/// </summary>
public sealed class ImapMailSource : IMailSource, IDeletableSource
{
    private readonly AccountSettings _account;
    private readonly ICredentialStore _credentials;
    private readonly object _stateLock = new();
    private Dictionary<string, ImapFolderCursor> _state = new(StringComparer.Ordinal);

    public ImapMailSource(AccountSettings account, ICredentialStore credentials)
    {
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    }

    /// <summary>Number of UIDs fetched per FETCH round trip.</summary>
    public int BatchSize { get; init; } = 200;

    /// <summary>Test hook: accept any server certificate (never enabled by the app).</summary>
    internal bool AcceptAnyCertificate { get; init; }

    public SourceKind Kind => SourceKind.Imap;

    public SourceCursor CurrentCursor
    {
        get
        {
            lock (_stateLock)
                return new SourceCursor(_account.Id, ImapCursorSerializer.Serialize(_state));
        }
    }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(
        SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_stateLock)
            _state = ImapCursorSerializer.Parse(cursor?.State);

        using var client = await ConnectAsync(ct).ConfigureAwait(false);
        var folders = await ListFoldersAsync(client, filter, ct).ConfigureAwait(false);

        // Two folders can share one display path ("A/B" below "A" with separator '.', and a folder literally named "A/B"),
        // so the cursor is kept per original folder name. Cursors written before FX1 used the display path: adopted once
        // when that path is unambiguous.
        var pathCounts = folders.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        foreach (var (path, folder, inTrash) in folders)
        {
            ct.ThrowIfCancellationRequested();
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var cursorKey = folder.FullName;
            try
            {
                var lastUid = 0u;
                lock (_stateLock)
                {
                    if (!_state.TryGetValue(cursorKey, out var known) && cursorKey != path && pathCounts[path] == 1
                        && _state.Remove(path, out var legacy))
                        known = legacy;
                    if (known is not null && known.UidValidity == folder.UidValidity)
                        lastUid = known.LastUid;
                    // UIDVALIDITY changed (or new folder): start from 0, remember the new validity right away.
                    _state[cursorKey] = new ImapFolderCursor(folder.UidValidity, lastUid);
                }

                var (matching, firstSkipped) = await SelectUidsAsync(folder, lastUid, filter, ct).ConfigureAwait(false);

                for (var offset = 0; offset < matching.Count; offset += BatchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = matching.Skip(offset).Take(BatchSize).ToList();
                    var summaries = await folder.FetchAsync(
                        batch,
                        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate |
                        MessageSummaryItems.Size | MessageSummaryItems.BodyStructure,
                        ct).ConfigureAwait(false);

                    foreach (var summary in summaries.OrderBy(s => s.UniqueId.Id))
                    {
                        var uid = summary.UniqueId;
                        yield return new SourceMessage(
                            BuildEnvelope(path, folder.FullName, folder.UidValidity, summary),
                            token => OpenRawAsync(folder, uid, token), inTrash);

                        // The consumer asked for the next item: the previous one is handled.
                        // The cursor must not jump over a message skipped by the OlderThan filter.
                        if (uid.Id < firstSkipped)
                            AdvanceCursor(cursorKey, folder.UidValidity, uid.Id);
                    }
                }
            }
            finally
            {
                if (folder.IsOpen)
                    await folder.CloseAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct)
    {
        if (items.Count == 0)
            return;

        // The envelope carries the original folder name (SourceFolderId) and "uidvalidity:uid": no per-instance memory
        // and no translation of the display path. Validate everything first so that a bad entry deletes nothing.
        var byFolder = new Dictionary<string, List<(uint Validity, uint Uid, MessageEnvelope Envelope)>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.Source != SourceKind.Imap || string.IsNullOrEmpty(item.FolderPath) || string.IsNullOrEmpty(item.SourceFolderId))
                throw new InvalidOperationException(
                    $"IMAP item '{item.SourceItemId}' has no IMAP folder; nothing was deleted.");
            var parts = item.SourceItemId.Split(':');
            if (parts.Length != 2 || !uint.TryParse(parts[0], out var validity) || !uint.TryParse(parts[1], out var uid))
                throw new FormatException($"Invalid IMAP item id '{item.SourceItemId}'.");
            if (!byFolder.TryGetValue(item.SourceFolderId, out var list))
                byFolder[item.SourceFolderId] = list = new List<(uint, uint, MessageEnvelope)>();
            list.Add((validity, uid, item));
        }

        using var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (permanent && !client.Capabilities.Contains(ImapCapability.UidPlus))
            throw new NotSupportedException(
                "Server lacks UIDPLUS; a safe expunge of only the given UIDs is impossible. Nothing was deleted.");

        var trash = await FindTrashAsync(client, ct).ConfigureAwait(false);
        if (!permanent && trash is null)
            throw new InvalidOperationException("No Trash folder on the server; nothing was deleted.");
        var sep = client.PersonalNamespaces[0].DirectorySeparator;
        // Whatever sits in the trash (or below it) is never touched: not moved, not flagged, not expunged. The delete pass does not
        // offer such items; this is the second lock in case a caller does.
        bool InTrash(string folderName) =>
            IsTrashFolder(folderName.Replace(sep, '/'), FolderAttributes.None)
            || (trash is not null && (string.Equals(folderName, trash.FullName, StringComparison.Ordinal)
                                      || folderName.StartsWith(trash.FullName + sep, StringComparison.Ordinal)));

        // Pass 1 (read-only): check that every UID still is the message we archived. UIDVALIDITY is not unique across
        // folders on some servers (it can be derived from the creation time), so validity + UID alone proves nothing.
        // Any mismatch aborts before anything is deleted.
        foreach (var (name, entries) in byFolder.Where(kv => !InTrash(kv.Key)))
        {
            var folder = await client.GetFolderAsync(name, ct).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            try
            {
                var current = entries.Where(i => i.Validity == folder.UidValidity).ToList();
                if (current.Count == 0)
                    continue;
                var summaries = await folder.FetchAsync(
                    current.Select(i => new UniqueId(i.Uid)).ToList(),
                    MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Size,
                    ct).ConfigureAwait(false);
                var byUid = summaries.ToDictionary(s => s.UniqueId.Id);
                foreach (var (_, uid, envelope) in current)
                {
                    // Gone already (moved or deleted by the user): nothing to delete, nothing to compare.
                    if (!byUid.TryGetValue(uid, out var summary))
                        continue;
                    if (!MatchesArchivedMessage(envelope, summary))
                        throw new InvalidOperationException(
                            $"IMAP UID {uid} in '{name}' is not the message that was archived (Message-ID/size/date differ); nothing was deleted.");
                }
            }
            finally
            {
                if (folder.IsOpen)
                    await folder.CloseAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
        }

        foreach (var (name, entries) in byFolder.Where(kv => !InTrash(kv.Key)))
        {
            var folder = await client.GetFolderAsync(name, ct).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
            try
            {
                // Never act on UIDs of another UIDVALIDITY epoch.
                var uids = entries.Where(i => i.Validity == folder.UidValidity).Select(i => new UniqueId(i.Uid)).ToList();
                if (uids.Count == 0)
                    continue;
                if (permanent)
                {
                    await folder.AddFlagsAsync(uids, MessageFlags.Deleted, true, ct).ConfigureAwait(false);
                    await folder.ExpungeAsync(uids, ct).ConfigureAwait(false);
                }
                else if (!string.Equals(folder.FullName, trash!.FullName, StringComparison.Ordinal))
                {
                    await folder.MoveToAsync(uids, trash, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (folder.IsOpen)
                    await folder.CloseAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>
    /// The message on the server is the archived one if the Message-ID matches; without a Message-ID in the envelope, if size and
    /// date (INTERNALDATE or Date header, as at enumeration) match. Nothing to compare = no match (never delete blind).
    /// </summary>
    internal static bool MatchesArchivedMessage(MessageEnvelope envelope, IMessageSummary summary)
    {
        if (!string.IsNullOrEmpty(envelope.MessageIdHeader))
            return summary.Envelope?.MessageId is { Length: > 0 } mid
                   && string.Equals($"<{mid}>", envelope.MessageIdHeader, StringComparison.Ordinal);
        if (envelope.Size is not { } size || envelope.Date is not { } date)
            return false;
        return summary.Size == size && (summary.Envelope?.Date ?? summary.InternalDate) == date;
    }

    private static readonly string[] TrashNames =
        ["Trash", "Deleted Items", "Deleted Messages", "Gelöschte Elemente", "Gelöschte Objekte", "Papierkorb"];   // L10N-DATA: folder names of German-language servers

    /// <summary>SPECIAL-USE \Trash if the server has it, otherwise a folder with a well-known name.</summary>
    private static async Task<IMailFolder?> FindTrashAsync(ImapClient client, CancellationToken ct)
    {
        try
        {
            if (client.GetFolder(SpecialFolder.Trash) is { } special)
                return special;
        }
        catch (NotSupportedException) { /* no SPECIAL-USE / XLIST */ }

        var ns = client.PersonalNamespaces[0];
        var top = await client.GetFoldersAsync(ns, false, ct).ConfigureAwait(false);
        return top.FirstOrDefault(f => TrashNames.Contains(f.Name, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The trash folder (SPECIAL-USE \Trash or a well-known top-level name, also below INBOX): never enumerated.</summary>
    internal static bool IsTrashFolder(string path, FolderAttributes attributes)
    {
        if (attributes.HasFlag(FolderAttributes.Trash))
            return true;
        var segments = path.Split('/');
        var name = segments.Length switch
        {
            1 => segments[0],
            2 when segments[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase) => segments[1],
            _ => null,
        };
        return name is not null && TrashNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private void AdvanceCursor(string path, uint validity, uint uid)
    {
        lock (_stateLock)
            _state[path] = new ImapFolderCursor(validity, uid);
    }

    /// <summary>
    /// Returns the ascending UIDs to fetch (> lastUid, matching the OlderThan filter) and the lowest UID that was
    /// skipped by the filter (uint.MaxValue if none). The cursor may only advance below that UID.
    /// </summary>
    private static async Task<(List<UniqueId> Matching, uint FirstSkipped)> SelectUidsAsync(
        IMailFolder folder, uint lastUid, SourceFilter filter, CancellationToken ct)
    {
        // "n:*" always includes the highest UID even when it is < n, so filter again below.
        var range = SearchQuery.Uids(new UniqueIdRange(new UniqueId(lastUid + 1), UniqueId.MaxValue));
        var all = (await folder.SearchAsync(range, ct).ConfigureAwait(false))
            .Where(u => u.Id > lastUid).OrderBy(u => u.Id).ToList();

        if (filter.OlderThan is null || all.Count == 0)
            return (all, uint.MaxValue);

        // SEARCH BEFORE compares the date part of INTERNALDATE; conservative (never newer than the threshold).
        var before = SearchQuery.DeliveredBefore(filter.OlderThan.Value.UtcDateTime.Date);
        var matchingSet = new HashSet<uint>(
            (await folder.SearchAsync(range.And(before), ct).ConfigureAwait(false)).Where(u => u.Id > lastUid).Select(u => u.Id));
        var matching = all.Where(u => matchingSet.Contains(u.Id)).ToList();
        var firstSkipped = all.Where(u => !matchingSet.Contains(u.Id)).Select(u => u.Id).DefaultIfEmpty(uint.MaxValue).Min();
        return (matching, firstSkipped);
    }

    private MessageEnvelope BuildEnvelope(string path, string fullName, uint validity, IMessageSummary summary)
    {
        var env = summary.Envelope;
        return new MessageEnvelope
        {
            AccountId = _account.Id,
            FolderPath = path,
            SourceFolderId = fullName,
            Source = SourceKind.Imap,
            SourceItemId = $"{validity}:{summary.UniqueId.Id}",
            Format = MessageFormat.Eml,
            Date = env?.Date ?? summary.InternalDate,
            Subject = env?.Subject ?? "",
            From = env?.From?.Mailboxes.Select(FormatMailbox).FirstOrDefault() ?? "",
            To = env?.To?.Mailboxes.Select(FormatMailbox).ToList() ?? [],
            Cc = env?.Cc?.Mailboxes.Select(FormatMailbox).ToList() ?? [],
            MessageIdHeader = env?.MessageId is { Length: > 0 } mid ? $"<{mid}>" : null,
            HasAttachments = summary.Attachments?.Any() ?? false,
            Size = summary.Size,
        };
    }

    /// <summary>"Name &lt;address&gt;" without MIME quoting, or just the address.</summary>
    private static string FormatMailbox(MimeKit.MailboxAddress m) =>
        string.IsNullOrWhiteSpace(m.Name) ? m.Address : $"{m.Name} <{m.Address}>";

    private async Task<Stream> OpenRawAsync(IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        if (!folder.IsOpen)
            throw new InvalidOperationException(
                "The IMAP folder is no longer open: OpenContent must be consumed before the enumerator advances.");
        return await folder.GetStreamAsync(uid, ct).ConfigureAwait(false);
    }

    private async Task<ImapClient> ConnectAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_account.ImapHost))
            throw new InvalidOperationException($"Account '{_account.Id}' has no IMAP host.");
        if (string.IsNullOrWhiteSpace(_account.CredentialTarget))
            throw new InvalidOperationException($"Account '{_account.Id}' has no credential target.");
        var cred = _credentials.Read(_account.CredentialTarget)
            ?? throw new InvalidOperationException(
                $"No credentials stored under target '{_account.CredentialTarget}'.");

        var client = new ImapClient { Timeout = 60_000 };
        try
        {
            if (AcceptAnyCertificate)
                client.ServerCertificateValidationCallback = (_, _, _, _) => true;

            var options = !_account.ImapSsl ? SecureSocketOptions.None
                : _account.ImapPort == 993 ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;
            await client.ConnectAsync(_account.ImapHost, _account.ImapPort, options, ct).ConfigureAwait(false);
            client.AuthenticationMechanisms.Remove("XOAUTH2");
            await client.AuthenticateAsync(cred.User, cred.Secret, ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            // Plain text instead of library text (which is English and names the user): the message ends up in the run status.
            if (Describe(ex) is { } plain) throw new ImapSourceException(plain, ex);
            throw;
        }
    }

    /// <summary>The user-facing text for a rejected sign-in or an unreachable server; null for everything else.</summary>
    internal static string? Describe(Exception ex) => ex switch
    {
        MailKit.Security.AuthenticationException => Loc.Get("Run.ImapAuthFailed"),
        System.Net.Sockets.SocketException => Loc.Get("Run.ImapUnreachable"),
        IOException { InnerException: System.Net.Sockets.SocketException } => Loc.Get("Run.ImapUnreachable"),
        _ => null,
    };

    private async Task<List<(string Path, IMailFolder Folder, bool InTrash)>> ListFoldersAsync(
        ImapClient client, SourceFilter filter, CancellationToken ct)
    {
        var result = new List<(string, IMailFolder, bool)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ns = client.PersonalNamespaces[0];
        var sep = ns.DirectorySeparator;

        async Task Walk(IEnumerable<IMailFolder> level, bool insideTrash)
        {
            foreach (var f in level)
            {
                ct.ThrowIfCancellationRequested();
                var path = f.FullName.Replace(sep, '/');
                // The trash is read only when asked for (account option "Include trash"; the delete pass never asks). A message that a delete
                // pass moved there is the same bytes again: the store counts it as a duplicate and keeps one copy. Otherwise it is skipped
                // with its subfolders.
                var inTrash = insideTrash || IsTrashFolder(path, f.Attributes);
                if (IsExcluded(path, filter.ExcludedFolders) || (!filter.IncludeTrash && inTrash))
                    continue;
                if (seen.Add(f.FullName) && !f.Attributes.HasFlag(FolderAttributes.NoSelect))
                    result.Add((path, f, inTrash));
                if (!f.Attributes.HasFlag(FolderAttributes.NoInferiors))
                    await Walk(await f.GetSubfoldersAsync(false, ct).ConfigureAwait(false), inTrash).ConfigureAwait(false);
            }
        }

        await Walk(await client.GetFoldersAsync(ns, false, ct).ConfigureAwait(false), false).ConfigureAwait(false);
        return result;
    }

    internal static bool IsExcluded(string path, IReadOnlyList<string> excluded) =>
        excluded.Any(e =>
            path.Equals(e, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(e.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
}
