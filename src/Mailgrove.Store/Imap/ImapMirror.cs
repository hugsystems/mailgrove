using Mailgrove.Localization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace Mailgrove.Store;

/// <summary>
/// A problem with an IMAP target that has a plain-language text (login, certificate, unreachable, configuration).
/// <see cref="Transient"/>: a new attempt may help (connection lost, server unreachable); false for login, certificate and configuration.
/// </summary>
public sealed class ImapTargetException(string message, Exception? inner = null, bool transient = false) : IOException(message, inner)
{
    public bool Transient { get; } = transient;
}

internal sealed record ImapProbeResult(bool Reachable, string? Error);

internal sealed record ImapState(bool Reachable, string? Error, int Mapped, int MappedMessages, int Expected, int ExpectedMessages,
    int Missing, int MissingMessages, long MissingBytes);

internal sealed record ImapDeliverResult(int Delivered, long Bytes, IReadOnlyList<string> Failed, string? Error, bool Cancelled);

internal sealed record ImapVerifyResult(bool Reachable, int Folders, int Mails, int Messages, IReadOnlyList<string> Problems);

/// <summary>
/// One IMAP server as a storage target (A3). The mails are appended <b>unchanged</b> (raw bytes, original date as INTERNALDATE, flag
/// \Seen) to <c>&lt;base&gt;/&lt;account name&gt;/&lt;original folder&gt;</c>, with one extra header line <c>X-Mailgrove-Sha256</c> on the copy.
/// A message counts as delivered only after it was read back from the server and its hash (without our header) matched; only then it
/// is written to the local map (<see cref="ImapMap"/>). Nothing is ever deleted from the server except a copy this mirror itself wrote and
/// could not verify. Nothing is read from it for opening or indexing.
/// </summary>
internal sealed class ImapMirror
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private const int MaxConsecutiveFailures = 10;
    private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(7);
    private const double SampleFraction = 0.02;

    private readonly ImapStoreOptions _options;
    private readonly Func<string, string> _accountName;
    private readonly bool _readOnly;

    public ImapMirror(StoreTarget target, string localDataDir, Func<string, string>? accountName, bool readOnly)
    {
        Target = target;
        _options = target.Imap ?? throw new ArgumentException("Not an IMAP storage target.", nameof(target));
        _accountName = accountName ?? (id => id);
        _readOnly = readOnly;
        TargetKey = ComputeKey(_options);
        Map = new ImapMap(Path.Combine(localDataDir, "imap", Slug(target.Id) + "-" + TargetKey));
    }

    public StoreTarget Target { get; }
    public string TargetKey { get; }
    internal ImapMap Map { get; }

    private static string ComputeKey(ImapStoreOptions o)
    {
        var text = $"{o.Host.Trim().ToLowerInvariant()}|{o.Port}|{o.User?.Trim().ToLowerInvariant()}|{o.BaseFolder.Trim()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    private static string Slug(string id)
    {
        var sb = new StringBuilder();
        foreach (var c in id) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.Length == 0 ? "imap" : sb.ToString();
    }

    /// <summary>The logical folder key of a delivery (see <see cref="ImapFolderNames"/>).</summary>
    internal IReadOnlyList<string> SegmentsOf(ImapDelivery d) =>
        ImapFolderNames.Segments(_options.BaseFolder, _accountName(d.AccountId), d.FolderPath);

    internal string FolderKeyOf(ImapDelivery d) => ImapFolderNames.LogicalPath(SegmentsOf(d));

    internal string KeyOf(ImapDelivery d) => ImapMap.MakeKey(d.Sha256, FolderKeyOf(d));

    // ------------------------------------------------------------------------------------------ connection

    private sealed class Session(ImapClient client, string user, string secret) : IAsyncDisposable
    {
        public ImapClient Client { get; } = client;
        public char Separator { get; set; } = '/';
        // Kept only for the lifetime of this session, for the separate connection that appends the exact bytes (see RawImapAppender).
        private readonly string _user = user, _secret = secret;
        private RawImapAppender? _appender;

        public async Task<RawImapAppender> AppenderAsync(ImapStoreOptions options, CancellationToken ct)
        {
            if (_appender is not null) return _appender;
            try
            {
                _appender = await RawImapAppender.ConnectAsync(options, _user, _secret, ct).ConfigureAwait(false);
            }
            catch (ImapRefusedException ex)
            {
                throw new ImapTargetException(ex.Message, ex);
            }
            catch (System.Security.Authentication.AuthenticationException ex)
            {
                throw new ImapTargetException(Loc.Format("Imap.TlsFailed", options.Host, options.Port), ex);
            }
            return _appender;
        }
        private readonly Dictionary<string, IMailFolder> _folders = new(StringComparer.Ordinal);
        public IMailFolder? Open { get; private set; }

        public bool TryCached(string key, out IMailFolder folder) => _folders.TryGetValue(key, out folder!);
        public void Cache(string key, IMailFolder folder) => _folders[key] = folder;

        public async Task<IMailFolder> SelectAsync(IMailFolder folder, FolderAccess access, CancellationToken ct)
        {
            if (Open is not null && !ReferenceEquals(Open, folder) && Open.IsOpen)
                await Open.CloseAsync(false, ct).ConfigureAwait(false);
            if (!folder.IsOpen || (access == FolderAccess.ReadWrite && folder.Access != FolderAccess.ReadWrite))
                await folder.OpenAsync(access, ct).ConfigureAwait(false);
            Open = folder;
            return folder;
        }

        public async ValueTask DisposeAsync()
        {
            if (_appender is not null) await _appender.DisposeAsync().ConfigureAwait(false);
            try
            {
                if (Client.IsConnected) await Client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or ProtocolException or InvalidOperationException) { }
            Client.Dispose();
        }
    }

    private async Task<Session> ConnectAsync(CancellationToken ct)
    {
        var cred = _options.Credentials()
                   ?? throw new ImapTargetException(Loc.Get("Imap.CredentialsMissing"));
        var user = string.IsNullOrWhiteSpace(_options.User) ? cred.User : _options.User!;
        var client = new ImapClient { Timeout = 60_000 };
        try
        {
            if (_options.AcceptAnyCertificate) client.ServerCertificateValidationCallback = (_, _, _, _) => true;
            var security = !_options.Ssl ? SecureSocketOptions.None
                : _options.Port == 993 ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await client.ConnectAsync(_options.Host, _options.Port, security, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ImapTargetException(Loc.Format("Imap.NoAnswerWithin", _options.Host, _options.Port, ConnectTimeout.TotalSeconds.ToString("0")));
            }
            client.AuthenticationMechanisms.Remove("XOAUTH2");
            await client.AuthenticateAsync(user, cred.Secret, ct).ConfigureAwait(false);
            var session = new Session(client, user, cred.Secret);
            if (client.PersonalNamespaces.Count == 0) throw new ImapTargetException(Loc.Get("Imap.NoNamespace"));
            session.Separator = client.PersonalNamespaces[0].DirectorySeparator;
            return session;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw Translate(ex);
        }
    }

    /// <summary>Plain-language error for the connection and login problems people actually hit; everything else is passed on.</summary>
    private Exception Translate(Exception ex) => ex switch
    {
        ImapTargetException => ex,
        OperationCanceledException => ex,
        AuthenticationException => new ImapTargetException(
            Loc.Format("Imap.LoginFailed", _options.Host), ex),
        SslHandshakeException => new ImapTargetException(
            Loc.Format("Imap.TlsFailedOrPort", _options.Host, _options.Port), ex),
        SocketException s => new ImapTargetException(Loc.Format("Imap.Unreachable", _options.Host, _options.Port, s.Message), ex, transient: true),
        ServiceNotConnectedException or ServiceNotAuthenticatedException => new ImapTargetException(
            Loc.Format("Imap.Disconnected", _options.Host), ex, transient: true),
        _ => ex,
    };

    /// <summary>A connection-level failure that a new connection may cure (the server said nothing wrong about the mail itself).</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        ImapTargetException t => t.Transient,
        OperationCanceledException => false,
        _ => ex is IOException or SocketException or TimeoutException or ImapProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException,
    };

    public async Task<ImapProbeResult> ProbeAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await using var session = await ConnectAsync(linked.Token).ConfigureAwait(false);
            return new ImapProbeResult(true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new ImapProbeResult(false, Loc.Format("Imap.NoAnswer", _options.Host, _options.Port)); }
        catch (Exception ex) when (ex is IOException or ProtocolException or SocketException or TimeoutException or InvalidOperationException)
        {
            return new ImapProbeResult(false, ex.Message);
        }
    }

    // ------------------------------------------------------------------------------------------ folders

    /// <summary>The folder for these logical segments; created (and subscribed) on the way when <paramref name="create"/>, otherwise null if it is missing.</summary>
    private async Task<IMailFolder?> FolderAsync(Session s, IReadOnlyList<string> segments, bool create, CancellationToken ct)
    {
        IMailFolder current = s.Client.GetFolder(s.Client.PersonalNamespaces[0]);
        var path = "";
        foreach (var segment in segments)
        {
            path = path.Length == 0 ? segment : path + "/" + segment;
            if (s.TryCached(path, out var cached)) { current = cached; continue; }
            var name = ImapFolderNames.ForServer(segment, s.Separator);
            var found = await FindChildAsync(current, name, ct).ConfigureAwait(false);
            if (found is null)
            {
                if (!create) return null;
                IMailFolder? createdFolder;
                try
                {
                    createdFolder = await current.CreateAsync(name, true, ct).ConfigureAwait(false);
                }
                catch (ImapCommandException)
                {
                    // Created meanwhile (or differs only in case): look again before giving up.
                    createdFolder = await FindChildAsync(current, name, ct).ConfigureAwait(false);
                }
                found = createdFolder ?? throw new ImapTargetException(Loc.Format("Imap.FolderNotCreated", name));
                try { await found.SubscribeAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is ImapCommandException or NotSupportedException) { /* the folder exists; only the webmail list may not show it */ }
            }
            s.Cache(path, found);
            current = found;
        }
        return current;
    }

    private static async Task<IMailFolder?> FindChildAsync(IMailFolder parent, string name, CancellationToken ct)
    {
        var children = await parent.GetSubfoldersAsync(false, ct).ConfigureAwait(false);
        return children.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------ state

    /// <summary>What the target holds and lacks compared with <paramref name="expected"/> (the journal's locations). Connects once to see whether it is reachable.</summary>
    public async Task<ImapState> GetStateAsync(IReadOnlyList<ImapDelivery> expected, CancellationToken ct, TimeSpan probeTimeout)
    {
        var probe = await ProbeAsync(probeTimeout, ct).ConfigureAwait(false);
        var missing = expected.Where(d => !Map.Contains(KeyOf(d))).ToList();
        return new ImapState(probe.Reachable, probe.Error, Map.Count, Map.DistinctMessages, expected.Count,
            expected.Select(d => d.Sha256).Distinct(StringComparer.Ordinal).Count(), missing.Count,
            missing.Select(d => d.Sha256).Distinct(StringComparer.Ordinal).Count(), missing.Sum(d => d.Size ?? 0));
    }

    public IReadOnlyList<ImapDelivery> MissingOf(IReadOnlyList<ImapDelivery> expected) =>
        expected.Where(d => !Map.Contains(KeyOf(d))).ToList();

    /// <summary>Confirmed by an earlier read-back (local map). Whether it is still on the server is <see cref="ConfirmOnServerAsync"/>.</summary>
    public bool IsDelivered(string sha256) => Map.HasMessage(sha256);

    // ------------------------------------------------------------------------------------------ deliver

    /// <param name="readOriginal">The original bytes of the message (from the pack store).</param>
    /// <param name="retryDelays">Waits between the attempts after a connection error (a new connection each time).</param>
    /// <param name="report">Called after every delivered mail: the delivery, delivered so far, bytes sent so far.</param>
    /// <param name="perItemDelay">Pause after each mail (test aid for a reproducible cancel).</param>
    public async Task<ImapDeliverResult> DeliverAsync(IReadOnlyList<ImapDelivery> missing, Func<ImapDelivery, CancellationToken, Task<byte[]>> readOriginal,
        IReadOnlyList<TimeSpan> retryDelays, Action<ImapDelivery, int, long>? report, TimeSpan perItemDelay, CancellationToken ct)
    {
        if (_readOnly) throw new InvalidOperationException("This view of the storage locations is read-only.");
        // Callers may pass deliveries that are already confirmed; those are not sent again and must not count as delivered.
        missing = MissingOf(missing);
        if (missing.Count == 0) return new ImapDeliverResult(0, 0, [], null, false);

        var failed = new List<string>();
        int delivered = 0, consecutive = 0;
        long bytes = 0;
        string? error = null;
        var cancelled = false;
        Session? session = null;
        try
        {
            // One folder after the other (fewer SELECTs), inside a folder oldest first.
            foreach (var d in missing.OrderBy(FolderKeyOf, StringComparer.Ordinal).ThenBy(x => x.Date ?? DateTimeOffset.MinValue))
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                var attempt = 0;
                var forceSearch = false;
                while (true)
                {
                    try
                    {
                        session ??= await ConnectAsync(ct).ConfigureAwait(false);
                        var written = await DeliverOneAsync(session, d, readOriginal, forceSearch, ct).ConfigureAwait(false);
                        delivered++;
                        bytes += written;
                        consecutive = 0;
                        report?.Invoke(d, delivered, bytes);
                        if (perItemDelay > TimeSpan.Zero) await Task.Delay(perItemDelay, ct).ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; break; }
                    catch (Exception ex) when (IsTransient(ex))
                    {
                        // Connection lost: the append may or may not have happened. Look for our header before writing again.
                        forceSearch = true;
                        if (session is not null) { await session.DisposeAsync().ConfigureAwait(false); session = null; }
                        if (attempt >= retryDelays.Count)
                        {
                            error = Translate(ex).Message;
                            goto done;
                        }
                        try { await Task.Delay(retryDelays[attempt++], ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { cancelled = true; goto done; }
                    }
                    catch (ImapTargetException ex)
                    {
                        // Login, certificate, unreachable, missing credentials: the whole target is out of play.
                        error = ex.Message;
                        goto done;
                    }
                    catch (Exception ex) when (ex is ImapCommandException or ImapRefusedException or InvalidDataException or ArgumentException or FormatException)
                    {
                        // The server refused this one mail (too big, quota, bad name) or the read-back did not match: next mail.
                        failed.Add($"{FolderKeyOf(d)}: {Describe(d)}: {ex.Message}");
                        consecutive++;
                        if (consecutive >= MaxConsecutiveFailures)
                        {
                            error = Loc.Format("Imap.StoppedAfterFailures", MaxConsecutiveFailures, ex.Message);
                            goto done;
                        }
                        break;
                    }
                }
                if (cancelled) break;
            }
        }
        finally
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        }
        done:
        return new ImapDeliverResult(delivered, bytes, failed, error, cancelled);
    }

    private static string Describe(ImapDelivery d) => string.IsNullOrWhiteSpace(d.Subject) ? d.Sha256[..12] : $"„{d.Subject}“ ({d.Sha256[..12]})";

    /// <summary>Writes one delivery and reads it back. Returns the bytes sent. Throws when the copy on the server is not what was sent.</summary>
    private async Task<long> DeliverOneAsync(Session s, ImapDelivery d, Func<ImapDelivery, CancellationToken, Task<byte[]>> readOriginal, bool forceSearch, CancellationToken ct)
    {
        var segments = SegmentsOf(d);
        var folderKey = ImapFolderNames.LogicalPath(segments);
        var key = ImapMap.MakeKey(d.Sha256, folderKey);
        if (Map.Contains(key)) return 0;

        var original = await readOriginal(d, ct).ConfigureAwait(false);
        byte[] payload;
        string? conversion = null;
        if (d.IsMsg)
        {
            var c = MsgToMime.Convert(original, d.Sha256);
            payload = c.Mime;
            conversion = c.Method;
        }
        else
        {
            payload = original;
            if (ImapRaw.Sha256Hex(original) != d.Sha256)
                throw new InvalidDataException(Loc.Get("Imap.ArchiveHashMismatch"));
        }
        var sentHash = ImapRaw.Sha256Hex(payload);
        var normalizedHash = ImapRaw.Sha256Hex(ImapRaw.NormalizeLineBreaks(payload));

        var created = await FolderAsync(s, segments, create: true, ct).ConfigureAwait(false)
                      ?? throw new ImapTargetException(Loc.Get("Imap.TargetFolderNotCreated"));
        var folder = await s.SelectAsync(created, FolderAccess.ReadWrite, ct).ConfigureAwait(false);
        var validity = folder.UidValidity;

        // Is it there already (local state lost, or an earlier run was cut off after the append)? Only worth a search when the
        // folder holds more than the map knows about, or after a connection error.
        if (forceSearch || folder.Count > Map.CountInFolder(folderKey))
        {
            var existing = await FindByHeaderAsync(folder, d.Sha256, ct).ConfigureAwait(false);
            foreach (var uid in existing)
            {
                var check = await ReadBackAsync(folder, uid, d.Sha256, sentHash, normalizedHash, ct).ConfigureAwait(false);
                if (check.Ok)
                {
                    Map.Add(EntryFor(d.Sha256, folderKey, validity, uid, sentHash, conversion, check));
                    return 0;
                }
            }
        }

        // The exact bytes, with our header line in front, flag \Seen, INTERNALDATE = the mail's date (separate raw connection, see RawImapAppender).
        var bytes = ImapRaw.WithHashHeader(payload, d.Sha256);
        var appender = await s.AppenderAsync(_options, ct).ConfigureAwait(false);
        var appended = await appender.AppendAsync(folder.FullName, seen: true, d.Date, bytes, ct).ConfigureAwait(false);
        await s.Client.NoOpAsync(ct).ConfigureAwait(false);   // the selected folder learns about the new message
        UniqueId? newUid = appended is { } a && a.Validity == folder.UidValidity ? new UniqueId(a.Uid) : null;
        if (newUid is null)
        {
            // No UIDPLUS (or the folder was recreated): find what was just written by its header (the highest UID wins).
            var found = await FindByHeaderAsync(folder, d.Sha256, ct).ConfigureAwait(false);
            newUid = found.Count > 0 ? found.Max() : null;
        }
        if (newUid is not { } written)
            throw new InvalidDataException(Loc.Get("Imap.NotFoundAfterWrite"));

        var back = await ReadBackAsync(folder, written, d.Sha256, sentHash, normalizedHash, ct).ConfigureAwait(false);
        if (!back.Ok)
        {
            // What we just wrote is not what we sent: remove our own bad copy again (never anything else) and report it.
            await TryDeleteOwnAsync(folder, written, ct).ConfigureAwait(false);
            throw new InvalidDataException(Loc.Format("Imap.ReadBackFailed", back.Problem));
        }
        Map.Add(EntryFor(d.Sha256, folderKey, validity, written, sentHash, conversion, back));
        return bytes.LongLength;
    }

    /// <summary>
    /// The map entry of a verified message. If the server stored the lines differently (CRLF only), the hash of the normalized content is
    /// kept and flagged, so later checks compare the same way.
    /// </summary>
    private static ImapMap.Entry EntryFor(string sha, string folderKey, uint validity, UniqueId uid, string sentHash, string? conversion, ReadBack check)
    {
        var sent = check.Normalized ? check.NormalizedHash : sentHash;
        return new ImapMap.Entry(sha, folderKey, validity, uid.Id, sent == sha ? null : sent, conversion, check.Normalized ? true : null, DateTimeOffset.UtcNow);
    }

    private static async Task<IList<UniqueId>> FindByHeaderAsync(IMailFolder folder, string sha256, CancellationToken ct) =>
        await folder.SearchAsync(SearchQuery.HeaderContains(ImapRaw.HashHeader, sha256), ct).ConfigureAwait(false);

    internal sealed record ReadBack(bool Ok, string? Problem, bool Normalized = false, string? NormalizedHash = null);
    private static async Task<byte[]> DownloadAsync(IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        using var stream = await folder.GetStreamAsync(uid, ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>Fetches the message and checks: our header names this hash, and the bytes behind it hash to what was sent.</summary>
    private static async Task<ReadBack> ReadBackAsync(IMailFolder folder, UniqueId uid, string sha256, string expectedContentHash,
        string expectedNormalizedHash, CancellationToken ct) =>
        CheckContent(await DownloadAsync(folder, uid, ct).ConfigureAwait(false), sha256, expectedContentHash, expectedNormalizedHash);

    internal static ReadBack CheckContent(byte[] data, string sha256, string expectedContentHash, string expectedNormalizedHash)
    {
        if (!ImapRaw.TryReadHashHeader(data, out var headerHash, out var offset))
            return new ReadBack(false, Loc.Get("Imap.HeaderMissing"));
        if (!string.Equals(headerHash, sha256, StringComparison.Ordinal))
            return new ReadBack(false, Loc.Get("Imap.HeaderOtherHash"));
        var content = data.AsSpan(offset);
        if (ImapRaw.Sha256Hex(content) == expectedContentHash) return new ReadBack(true, null);
        // A server may store lines with CRLF only; the content is then equal apart from the line breaks. Accepted, but recorded.
        var normalized = ImapRaw.Sha256Hex(ImapRaw.NormalizeLineBreaks(content));
        if (normalized == expectedNormalizedHash) return new ReadBack(true, null, true, normalized);
        return new ReadBack(false, Loc.Get("Imap.ContentDiffers"));
    }

    /// <summary>The same check for a message that was verified earlier (<see cref="ImapMap.Entry"/> knows what the server must hold).</summary>
    internal static string? CheckStored(ImapMap.Entry entry, byte[] data)
    {
        if (!ImapRaw.TryReadHashHeader(data, out var headerHash, out var offset)) return Loc.Get("Imap.HeaderMissing");
        if (!string.Equals(headerHash, entry.Sha, StringComparison.Ordinal)) return Loc.Get("Imap.HeaderOtherHash");
        var content = data.AsSpan(offset);
        var actual = entry.LineBreaksNormalized == true ? ImapRaw.Sha256Hex(ImapRaw.NormalizeLineBreaks(content)) : ImapRaw.Sha256Hex(content);
        return actual == entry.ExpectedContentHash ? null : Loc.Get("Imap.ContentChanged");
    }

    private static async Task TryDeleteOwnAsync(IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        try
        {
            await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct).ConfigureAwait(false);
            await folder.ExpungeAsync([uid], ct).ConfigureAwait(false);   // UIDPLUS: only this UID
        }
        catch (Exception ex) when (ex is ImapCommandException or NotSupportedException or IOException or ProtocolException)
        {
            // The bad copy stays flagged \Deleted (or untouched); verify reports it.
        }
    }

    // ------------------------------------------------------------------------------------------ check what is on the server

    /// <summary>
    /// Checks the mapped messages of one folder against the server: the folder exists with the same UIDVALIDITY, every UID is there and
    /// carries our header with the right hash; for entries where <paramref name="downloadContent"/> says so the content is hashed too.
    /// One result per entry; a problem text means "not confirmed".
    /// </summary>
    private async Task<List<(ImapMap.Entry Entry, string? Problem)>> CheckFolderAsync(Session s, string folderKey, IReadOnlyList<ImapMap.Entry> entries,
        Func<ImapMap.Entry, bool> downloadContent, CancellationToken ct)
    {
        var results = new List<(ImapMap.Entry, string?)>();
        var folder = await FolderAsync(s, folderKey.Split('/'), create: false, ct).ConfigureAwait(false);
        if (folder is null)
        {
            results.AddRange(entries.Select(e => (e, (string?)Loc.Get("Imap.FolderMissing"))));
            return results;
        }
        folder = await s.SelectAsync(folder, FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        var current = new List<ImapMap.Entry>();
        foreach (var e in entries)
        {
            if (e.Validity != folder.UidValidity)
                results.Add((e, Loc.Get("Imap.FolderRecreated")));
            else current.Add(e);
        }

        const int batch = 400;
        for (var i = 0; i < current.Count; i += batch)
        {
            ct.ThrowIfCancellationRequested();
            var part = current.Skip(i).Take(batch).ToList();
            var summaries = await folder.FetchAsync(part.Select(e => new UniqueId(e.Uid)).ToList(),
                new FetchRequest(MessageSummaryItems.UniqueId) { Headers = new HeaderSet([ImapRaw.HashHeader]) }, ct).ConfigureAwait(false);
            var byUid = summaries.Where(x => x.UniqueId.IsValid).ToDictionary(x => x.UniqueId.Id);
            foreach (var e in part)
            {
                if (!byUid.TryGetValue(e.Uid, out var summary)) { results.Add((e, Loc.Get("Imap.MessageGone"))); continue; }
                var header = summary.Headers?[ImapRaw.HashHeader]?.Trim().ToLowerInvariant();
                if (header != e.Sha) { results.Add((e, Loc.Get("Imap.OtherMessageAtUid"))); continue; }
                if (!downloadContent(e)) { results.Add((e, null)); continue; }
                var data = await DownloadAsync(folder, new UniqueId(e.Uid), ct).ConfigureAwait(false);
                results.Add((e, CheckStored(e, data)));
            }
        }
        return results;
    }

    /// <summary>
    /// For the delete decision: of these messages, those that are still on the server right now (same folder, UIDVALIDITY, UID and our header
    /// with the hash; no download). A server that cannot be reached confirms nothing. Mappings that are proven gone are forgotten, so the next
    /// delivery writes the message again.
    /// </summary>
    public async Task<IReadOnlySet<string>> ConfirmOnServerAsync(IReadOnlyList<string> sha256, CancellationToken ct)
    {
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        var entries = sha256.Distinct(StringComparer.Ordinal).SelectMany(Map.EntriesOf).ToList();
        if (entries.Count == 0) return confirmed;
        Session session;
        try { session = await ConnectAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ProtocolException or SocketException or TimeoutException) { return confirmed; }
        await using var _ = session;
        foreach (var group in entries.GroupBy(e => e.Folder, StringComparer.Ordinal))
        {
            try
            {
                foreach (var (entry, problem) in await CheckFolderAsync(session, group.Key, group.ToList(), _ => false, ct).ConfigureAwait(false))
                {
                    if (problem is null) confirmed.Add(entry.Sha);
                    else if (!_readOnly) Map.Forget(entry.Key);
                }
            }
            catch (Exception ex) when (ex is IOException or ProtocolException or ImapCommandException or TimeoutException) { /* this folder stays unconfirmed */ }
        }
        return confirmed;
    }

    // ------------------------------------------------------------------------------------------ verify

    /// <summary>
    /// "verify": every mapped message is checked for presence and header on the server; the content is hashed for <paramref name="deep"/> all
    /// of them, otherwise for the messages written in the last 7 days plus a 2 % random sample. Problems are reported with the folder;
    /// the mapping of a message that is gone or wrong is dropped (unless read-only), so the next sync writes it again.
    /// </summary>
    public async Task<ImapVerifyResult> VerifyAsync(bool deep, IReadOnlyList<ImapDelivery> expected, CancellationToken ct)
    {
        var problems = new List<string>();
        Session session;
        try { session = await ConnectAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ProtocolException or SocketException or TimeoutException)
        {
            return new ImapVerifyResult(false, 0, 0, 0, [ex.Message]);
        }
        await using var _ = session;

        var now = DateTimeOffset.UtcNow;
        bool Download(ImapMap.Entry e) => deep || (e.At is { } at && now - at < RecentWindow) || Random.Shared.NextDouble() < SampleFraction;

        var checkedMails = 0;
        var folders = 0;
        foreach (var group in Map.Snapshot().GroupBy(e => e.Folder, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            folders++;
            var results = await CheckFolderAsync(session, group.Key, group.ToList(), Download, ct).ConfigureAwait(false);
            foreach (var (entry, problem) in results)
            {
                checkedMails++;
                if (problem is null) continue;
                problems.Add(Loc.Format("Imap.VerifyProblem", group.Key, entry.Sha[..12], entry.Uid, problem) +
                             (_readOnly ? "" : " " + Loc.Get("Imap.VerifyRetry")));
                if (!_readOnly) Map.Forget(entry.Key);
            }
        }

        var missing = MissingOf(expected);
        if (missing.Count > 0)
            problems.Add(Loc.Plural("Imap.MissingMails", missing.Count));
        return new ImapVerifyResult(true, folders, checkedMails, Map.DistinctMessages, problems);
    }
}
