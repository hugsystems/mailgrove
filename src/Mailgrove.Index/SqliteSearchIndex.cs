using System.Diagnostics;
using System.Text;
using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Index;

/// <summary>
/// SQLite + FTS5 search index (PLAN 3.3). WAL, batch inserts in one transaction per AddAsync call.
/// One connection per operation (pooled); writes are serialized, reads run concurrently.
/// Row ids encode the sort order: id = (date in seconds &lt;&lt; 28) | (sequence &lt;&lt; 1) | hasAttachment. FTS5 can walk
/// its rowid order backwards without sorting, so "newest first" with LIMIT stays fast for very common words,
/// and date ranges / the attachment flag become cheap rowid conditions that need no join.
/// Notes: a message has one "primary" location (the first one added, kept in <c>messages</c>) plus any number of
/// rows in <c>locations</c>. Hits report the primary envelope; account/folder filters match any location.
/// </summary>
public sealed class SqliteSearchIndex : ISearchIndex, IAccountGrouping, IIndexFeatures, IIndexRecovery, IDuplicateLookup, IMarksIndex
{
    private const int SchemaVersion = 1;
    /// <summary>Upper bound on indexed body characters per message (keeps the index small for mail with huge text parts).</summary>
    private const int MaxBodyChars = 1_000_000;

    private const int SeqBits = 27;           // up to ~134 million messages
    private const int IdSeqShift = 1;
    private const int IdDateShift = 28;       // 1 flag bit + 27 sequence bits
    private const long MaxDateSeconds = (1L << 34) - 2; // year ~2514, id stays below 2^62

    private const string BmWeights = "8.0, 3.0, 2.0, 1.0, 2.0"; // subject, from, to, body, attachments

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public SqliteSearchIndex(string dbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();

        try
        {
            Initialize();
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            // The index is only a cache of the archive: keep the damaged file for inspection, start empty, and let the next run
            // rebuild it from the journal (see IIndexRecovery).
            MoveCorruptAside(dbPath);
            Initialize();
            RecoveredFromCorruption = true;
        }
    }

    private void Initialize()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL");
        CreateSchema(c);
        MarkAttachmentTextIfEmpty(c);
    }

    /// <summary>SQLITE_CORRUPT (11) or SQLITE_NOTADB (26): the file is damaged or not a database at all.</summary>
    private static bool IsCorruption(SqliteException ex) => ex.SqliteErrorCode is 11 or 26;

    /// <inheritdoc />
    public bool RecoveredFromCorruption { get; private set; }

    /// <inheritdoc />
    public string? CorruptCopyPath { get; private set; }

    /// <inheritdoc />
    public void AcknowledgeRecovery() => RecoveredFromCorruption = false;

    private void MoveCorruptAside(string dbPath)
    {
        var target = $"{dbPath}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        for (var n = 2; File.Exists(target); n++) target = $"{dbPath}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{n}";
        // The failed open can leave a pooled handle on the file: release it (all pools, the file is damaged anyway) and retry briefly.
        for (var attempt = 0; ; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try { File.Move(dbPath, target); break; }
            catch (IOException) when (attempt < 10) { GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(50 * (attempt + 1)); }
        }
        CorruptCopyPath = target;
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); }   // belong to the damaged file
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>meta key: the index was built with attachment text (older indexes lack it and need "rebuild-index").</summary>
    private const string AttachmentTextKey = "att_text";

    /// <summary>A fresh (empty) database is current; a database with messages but without the marker predates attachment text.</summary>
    private static void MarkAttachmentTextIfEmpty(SqliteConnection c)
    {
        using var has = c.CreateCommand();
        has.CommandText = "SELECT 1 FROM meta WHERE key = $k";
        has.Parameters.AddWithValue("$k", AttachmentTextKey);
        if (has.ExecuteScalar() != null) return;
        using var any = c.CreateCommand();
        any.CommandText = "SELECT 1 FROM messages LIMIT 1";
        if (any.ExecuteScalar() == null)
            Exec(c, $"INSERT OR IGNORE INTO meta(key, value) VALUES ('{AttachmentTextKey}', 1)");
    }

    /// <inheritdoc />
    public Task<bool> HasAttachmentTextAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        return Task.Run(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM meta WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", AttachmentTextKey);
            return cmd.ExecuteScalar() != null;
        }, ct);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        try
        {
            c.Open();
            Exec(c, "PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536; PRAGMA busy_timeout=30000;");
            return c;
        }
        catch
        {
            c.Dispose();   // a damaged file fails on the first statement; the handle must not stay open (the file is moved aside next)
            throw;
        }
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void CreateSchema(SqliteConnection c)
    {
        Exec(c, $"""
            CREATE TABLE IF NOT EXISTS messages (
                id INTEGER PRIMARY KEY,
                sha256 TEXT NOT NULL UNIQUE,
                account_id TEXT NOT NULL,
                folder_path TEXT NOT NULL,
                source INTEGER NOT NULL,
                source_item_id TEXT NOT NULL,
                format INTEGER NOT NULL,
                date INTEGER,
                subject TEXT NOT NULL,
                from_addr TEXT NOT NULL,
                to_addr TEXT NOT NULL,
                cc_addr TEXT NOT NULL,
                message_id TEXT,
                has_att INTEGER NOT NULL,
                size INTEGER NOT NULL,
                pack_id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value INTEGER NOT NULL) WITHOUT ROWID;
            INSERT OR IGNORE INTO meta(key, value) VALUES ('seq', 0);
            CREATE TABLE IF NOT EXISTS locations (
                msg_id INTEGER NOT NULL,
                account_id TEXT NOT NULL,
                folder_path TEXT NOT NULL,
                source INTEGER NOT NULL,
                source_item_id TEXT NOT NULL,
                PRIMARY KEY (msg_id, account_id, folder_path)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS marks (
                msg_id INTEGER NOT NULL,
                account_id TEXT NOT NULL,
                folder_path TEXT NOT NULL,
                marks TEXT NOT NULL,
                PRIMARY KEY (msg_id, account_id, folder_path)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS deliveries (
                msg_id INTEGER NOT NULL,
                account_id TEXT NOT NULL,
                folder_path TEXT NOT NULL,
                address TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (msg_id, account_id, folder_path, address)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_locations_folder ON locations(account_id, folder_path);
            CREATE INDEX IF NOT EXISTS ix_locations_folder_nc ON locations(account_id, folder_path COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS account_groups (
                account_id TEXT NOT NULL,
                group_id TEXT NOT NULL,
                group_name TEXT NOT NULL,
                PRIMARY KEY (account_id, group_id)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_account_groups_group ON account_groups(group_id);
            CREATE INDEX IF NOT EXISTS ix_messages_message_id ON messages(message_id);
            CREATE VIRTUAL TABLE IF NOT EXISTS fts USING fts5(
                subject, from_addr, to_addr, body, attachments,
                tokenize = 'unicode61 remove_diacritics 2',
                prefix = '2 3'
            );
            PRAGMA user_version = {SchemaVersion};
            """);
    }

    // ------------------------------------------------------------------ writes

    public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var insMsg = c.CreateCommand();
                insMsg.Transaction = tx;
                insMsg.CommandText = """
                    INSERT INTO messages
                      (id, sha256, account_id, folder_path, source, source_item_id, format, date, subject, from_addr, to_addr, cc_addr, message_id, has_att, size, pack_id)
                    VALUES ($id,$sha,$acc,$folder,$src,$item,$fmt,$date,$subj,$from,$to,$cc,$mid,$att,$size,$pack)
                    """;
                var pId = insMsg.Parameters.Add("$id", SqliteType.Integer);
                var pSha = insMsg.Parameters.Add("$sha", SqliteType.Text);
                var pAcc = insMsg.Parameters.Add("$acc", SqliteType.Text);
                var pFolder = insMsg.Parameters.Add("$folder", SqliteType.Text);
                var pSrc = insMsg.Parameters.Add("$src", SqliteType.Integer);
                var pItem = insMsg.Parameters.Add("$item", SqliteType.Text);
                var pFmt = insMsg.Parameters.Add("$fmt", SqliteType.Integer);
                var pDate = insMsg.Parameters.Add("$date", SqliteType.Integer);
                var pSubj = insMsg.Parameters.Add("$subj", SqliteType.Text);
                var pFrom = insMsg.Parameters.Add("$from", SqliteType.Text);
                var pTo = insMsg.Parameters.Add("$to", SqliteType.Text);
                var pCc = insMsg.Parameters.Add("$cc", SqliteType.Text);
                var pMid = insMsg.Parameters.Add("$mid", SqliteType.Text);
                var pAtt = insMsg.Parameters.Add("$att", SqliteType.Integer);
                var pSize = insMsg.Parameters.Add("$size", SqliteType.Integer);
                var pPack = insMsg.Parameters.Add("$pack", SqliteType.Text);

                using var insFts = c.CreateCommand();
                insFts.Transaction = tx;
                insFts.CommandText = "INSERT INTO fts(rowid, subject, from_addr, to_addr, body, attachments) VALUES ($id,$s,$f,$t,$b,$a)";
                var fId = insFts.Parameters.Add("$id", SqliteType.Integer);
                var fS = insFts.Parameters.Add("$s", SqliteType.Text);
                var fF = insFts.Parameters.Add("$f", SqliteType.Text);
                var fT = insFts.Parameters.Add("$t", SqliteType.Text);
                var fB = insFts.Parameters.Add("$b", SqliteType.Text);
                var fA = insFts.Parameters.Add("$a", SqliteType.Text);

                using var insLoc = c.CreateCommand();
                insLoc.Transaction = tx;
                insLoc.CommandText = """
                    INSERT OR IGNORE INTO locations(msg_id, account_id, folder_path, source, source_item_id)
                    VALUES ((SELECT id FROM messages WHERE sha256 = $sha), $acc, $folder, $src, $item)
                    """;
                var lSha = insLoc.Parameters.Add("$sha", SqliteType.Text);
                var lAcc = insLoc.Parameters.Add("$acc", SqliteType.Text);
                var lFolder = insLoc.Parameters.Add("$folder", SqliteType.Text);
                var lSrc = insLoc.Parameters.Add("$src", SqliteType.Integer);
                var lItem = insLoc.Parameters.Add("$item", SqliteType.Text);

                // Upsert: an already indexed hash keeps its row id (and so its locations) and gets new header/body data.
                using var findMsg = c.CreateCommand();
                findMsg.Transaction = tx;
                findMsg.CommandText = "SELECT id, pack_id FROM messages WHERE sha256 = $sha";
                var qSha = findMsg.Parameters.Add("$sha", SqliteType.Text);

                using var updMsg = c.CreateCommand();
                updMsg.Transaction = tx;
                updMsg.CommandText = """
                    UPDATE messages SET format=$fmt, subject=$subj, from_addr=$from, to_addr=$to, cc_addr=$cc,
                      message_id=$mid, has_att=$att, size=$size, pack_id=$pack WHERE id=$id
                    """;
                var uId = updMsg.Parameters.Add("$id", SqliteType.Integer);
                var uFmt = updMsg.Parameters.Add("$fmt", SqliteType.Integer);
                var uSubj = updMsg.Parameters.Add("$subj", SqliteType.Text);
                var uFrom = updMsg.Parameters.Add("$from", SqliteType.Text);
                var uTo = updMsg.Parameters.Add("$to", SqliteType.Text);
                var uCc = updMsg.Parameters.Add("$cc", SqliteType.Text);
                var uMid = updMsg.Parameters.Add("$mid", SqliteType.Text);
                var uAtt = updMsg.Parameters.Add("$att", SqliteType.Integer);
                var uSize = updMsg.Parameters.Add("$size", SqliteType.Integer);
                var uPack = updMsg.Parameters.Add("$pack", SqliteType.Text);

                using var delFts = c.CreateCommand();
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM fts WHERE rowid = $id";
                var dId = delFts.Parameters.Add("$id", SqliteType.Integer);

                long seq;
                using (var getSeq = c.CreateCommand())
                {
                    getSeq.Transaction = tx;
                    getSeq.CommandText = "SELECT value FROM meta WHERE key = 'seq'";
                    seq = (long)getSeq.ExecuteScalar()!;
                }

                int counter = 0;
                foreach (var doc in docs)
                {
                    if ((++counter & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                    var e = doc.Message.Envelope;
                    var to = Join(e.To);
                    var cc = Join(e.Cc);
                    var body = doc.BodyText ?? "";
                    if (body.Length > MaxBodyChars) body = body[..MaxBodyChars];

                    qSha.Value = doc.Message.Sha256;
                    long? existingId = null;
                    var existingPack = "";
                    using (var found = findMsg.ExecuteReader())
                        if (found.Read()) { existingId = found.GetInt64(0); existingPack = found.GetString(1); }

                    long id;
                    if (existingId is { } oldId)
                    {
                        id = oldId;
                        uId.Value = id;
                        uFmt.Value = (int)e.Format;
                        uSubj.Value = e.Subject ?? "";
                        uFrom.Value = e.From ?? "";
                        uTo.Value = to;
                        uCc.Value = cc;
                        uMid.Value = (object?)e.MessageIdHeader ?? DBNull.Value;
                        uAtt.Value = e.HasAttachments ? 1 : 0;
                        uSize.Value = doc.Message.Size;
                        uPack.Value = string.IsNullOrEmpty(doc.Message.PackId) ? existingPack : doc.Message.PackId;
                        updMsg.ExecuteNonQuery();
                        dId.Value = id;
                        delFts.ExecuteNonQuery();
                    }
                    else
                    {
                        if (seq + 1 >= (1L << SeqBits)) throw new InvalidOperationException("Index sequence space exhausted.");
                        id = MakeId(e.Date, seq + 1, e.HasAttachments);
                        seq++;
                        pId.Value = id;
                        pSha.Value = doc.Message.Sha256;
                        pAcc.Value = e.AccountId;
                        pFolder.Value = e.FolderPath;
                        pSrc.Value = (int)e.Source;
                        pItem.Value = e.SourceItemId;
                        pFmt.Value = (int)e.Format;
                        pDate.Value = e.Date is { } d ? d.ToUnixTimeSeconds() : DBNull.Value;
                        pSubj.Value = e.Subject ?? "";
                        pFrom.Value = e.From ?? "";
                        pTo.Value = to;
                        pCc.Value = cc;
                        pMid.Value = (object?)e.MessageIdHeader ?? DBNull.Value;
                        pAtt.Value = e.HasAttachments ? 1 : 0;
                        pSize.Value = doc.Message.Size;
                        pPack.Value = doc.Message.PackId;
                        insMsg.ExecuteNonQuery();
                    }

                    fId.Value = id;
                    fS.Value = e.Subject ?? "";
                    fF.Value = e.From ?? "";
                    AddDeliveries(c, tx, id, e);
                    // The addresses it was delivered to are found like recipients: those in its file, and those that were noted for copies of it.
                    fT.Value = WithAddresses(cc.Length == 0 ? to : to + "\n" + cc, doc.DeliveredTo.Concat(existingId is null && e.DeliveredTo is null ? [] : DeliveriesOf(c, tx, id)));
                    fB.Value = body;
                    fA.Value = doc.AttachmentNamesAndText ?? "";
                    insFts.ExecuteNonQuery();

                    lSha.Value = doc.Message.Sha256;
                    lAcc.Value = e.AccountId;
                    lFolder.Value = e.FolderPath;
                    lSrc.Value = (int)e.Source;
                    lItem.Value = e.SourceItemId;
                    insLoc.ExecuteNonQuery();
                }
                using (var setSeq = c.CreateCommand())
                {
                    setSeq.Transaction = tx;
                    setSeq.CommandText = "UPDATE meta SET value = $v WHERE key = 'seq'";
                    setSeq.Parameters.AddWithValue("$v", seq);
                    setSeq.ExecuteNonQuery();
                }
                tx.Commit();
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    private static long DateSeconds(DateTimeOffset? date)
        => date is { } d ? Math.Clamp(d.ToUnixTimeSeconds(), 0, MaxDateSeconds) : 0;

    private static long MakeId(DateTimeOffset? date, long seq, bool hasAttachments)
        => (DateSeconds(date) << IdDateShift) | (seq << IdSeqShift) | (hasAttachments ? 1L : 0L);

    public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR IGNORE INTO locations(msg_id, account_id, folder_path, source, source_item_id)
                    SELECT id, $acc, $folder, $src, $item FROM messages WHERE sha256 = $sha
                    """;
                cmd.Parameters.AddWithValue("$sha", sha256);
                cmd.Parameters.AddWithValue("$acc", envelope.AccountId);
                cmd.Parameters.AddWithValue("$folder", envelope.FolderPath);
                cmd.Parameters.AddWithValue("$src", (int)envelope.Source);
                cmd.Parameters.AddWithValue("$item", envelope.SourceItemId);
                cmd.ExecuteNonQuery();
                if (envelope.DeliveredTo is not null)
                {
                    using var find = c.CreateCommand();
                    find.Transaction = tx;
                    find.CommandText = "SELECT id FROM messages WHERE sha256 = $sha";
                    find.Parameters.AddWithValue("$sha", sha256);
                    if (find.ExecuteScalar() is long id)
                    {
                        AddDeliveries(c, tx, id, envelope);
                        find.CommandText = "SELECT to_addr FROM fts WHERE rowid = $id";
                        find.Parameters.AddWithValue("$id", id);
                        if (find.ExecuteScalar() is string text && WithAddresses(text, envelope.DeliveredTo) is var more && more != text)
                            Run(c, tx, "UPDATE fts SET to_addr = $to WHERE rowid = $id", ("$to", more), ("$id", id));
                    }
                }
                tx.Commit();
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    /// <summary>The addresses that were noted for a place. They add up: a further line about the place takes none away.</summary>
    private static void AddDeliveries(SqliteConnection c, SqliteTransaction tx, long id, MessageEnvelope e)
    {
        foreach (var address in e.DeliveredTo ?? [])
            Run(c, tx, "INSERT OR IGNORE INTO deliveries(msg_id, account_id, folder_path, address) VALUES ($id, $acc, $folder, $address)", ("$id", id), ("$acc", e.AccountId), ("$folder", e.FolderPath), ("$address", address));
    }

    private static List<string> DeliveriesOf(SqliteConnection c, SqliteTransaction tx, long id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT DISTINCT address FROM deliveries WHERE msg_id = $id ORDER BY 1";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>The text of the recipients with these addresses, one per line behind it. One that it names already as a whole is found as it is.</summary>
    private static string WithAddresses(string text, IEnumerable<string> addresses)
    {
        foreach (var address in addresses)
            if (!Names(text, address)) text = text.Length == 0 ? address : text + "\n" + address;
        return text;

        static bool Names(string text, string address)
        {
            for (var at = 0; (at = text.IndexOf(address, at, StringComparison.OrdinalIgnoreCase)) >= 0; at++)
                if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (at + address.Length == text.Length || !char.IsLetterOrDigit(text[at + address.Length]))) return true;
            return false;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetDeliveredToAsync(string sha256, string accountId, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT address FROM deliveries WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha) AND account_id = $acc ORDER BY 1";
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.Parameters.AddWithValue("$acc", accountId);
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }, ct);
    }

    public Task RemoveAsync(string sha256, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                Run(c, tx, "DELETE FROM fts WHERE rowid = (SELECT id FROM messages WHERE sha256 = $sha)", ("$sha", sha256));
                Run(c, tx, "DELETE FROM locations WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha)", ("$sha", sha256));
                Run(c, tx, "DELETE FROM deliveries WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha)", ("$sha", sha256));
                Run(c, tx, "DELETE FROM marks WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha)", ("$sha", sha256));
                Run(c, tx, "DELETE FROM messages WHERE sha256 = $sha", ("$sha", sha256));
                tx.Commit();
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    public Task ClearAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                Exec(c, "DROP TABLE IF EXISTS fts; DROP TABLE IF EXISTS locations; DROP TABLE IF EXISTS marks; DROP TABLE IF EXISTS deliveries; DROP TABLE IF EXISTS messages; DROP TABLE IF EXISTS meta;");
                CreateSchema(c);
                Exec(c, $"INSERT OR IGNORE INTO meta(key, value) VALUES ('{AttachmentTextKey}', 1)");   // rebuilt with attachment text
                Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)");
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    // ------------------------------------------------------------------ reads

    public Task<bool> ContainsAsync(string sha256, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM messages WHERE sha256 = $sha LIMIT 1";
            cmd.Parameters.AddWithValue("$sha", sha256);
            return cmd.ExecuteScalar() != null;
        }, ct);
    }

    /// <summary>Some senders give every message the same id; more candidates than this are not worth comparing.</summary>
    private const int MaxSimilar = 200;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FindSimilarAsync(string? messageId, DateTimeOffset? date, string subject, long size, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            // Sources write the id with or without the angle brackets.
            var bare = (messageId ?? "").Trim().Trim('<', '>').Trim();
            if (bare.Length == 0 && date is null) return [];
            using var c = Open();
            using var cmd = c.CreateCommand();
            if (bare.Length > 0)
            {
                cmd.CommandText = "SELECT sha256 FROM messages WHERE message_id IN ($bare, '<' || $bare || '>')";
                cmd.Parameters.AddWithValue("$bare", bare);
            }
            else
            {
                // The row id begins with the date, so one second is a short range of the table itself.
                var second = DateSeconds(date);
                cmd.CommandText = "SELECT sha256 FROM messages WHERE id >= $lo AND id < $hi AND date = $date AND subject = $subject AND COALESCE(message_id, '') = ''";
                cmd.Parameters.AddWithValue("$lo", second << IdDateShift);
                cmd.Parameters.AddWithValue("$hi", (second + 1) << IdDateShift);
                cmd.Parameters.AddWithValue("$date", date!.Value.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$subject", subject);
            }
            cmd.CommandText += " ORDER BY size <> $size, id LIMIT " + MaxSimilar;
            cmd.Parameters.AddWithValue("$size", size);
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }, ct);
    }

    /// <inheritdoc />
    public Task<string?> GetItemIdAsync(string sha256, string accountId, string folderPath, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT source_item_id FROM locations WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha) AND account_id = $acc AND folder_path = $folder";
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$folder", folderPath);
            return cmd.ExecuteScalar() as string;
        }, ct);
    }

    /// <inheritdoc />
    public Task<bool> IsLocatedInAsync(string sha256, string accountId, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM locations WHERE msg_id = (SELECT id FROM messages WHERE sha256 = $sha) AND account_id = $acc LIMIT 1";
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.Parameters.AddWithValue("$acc", accountId);
            return cmd.ExecuteScalar() != null;
        }, ct);
    }

    /// <inheritdoc />
    public Task SetMarksAsync(string sha256, string accountId, string folderPath, MailMarks marks, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                Run(c, tx, "INSERT OR REPLACE INTO marks(msg_id, account_id, folder_path, marks) SELECT id, $acc, $folder, $marks FROM messages WHERE sha256 = $sha",
                    ("$sha", sha256), ("$acc", accountId), ("$folder", folderPath), ("$marks", marks.ToJson()));
                tx.Commit();
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PlacedMarks>> GetMarksAsync(string sha256, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<PlacedMarks>>(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT l.account_id, l.folder_path, k.marks FROM messages m JOIN locations l ON l.msg_id = m.id
                LEFT JOIN marks k ON k.msg_id = l.msg_id AND k.account_id = l.account_id AND k.folder_path = l.folder_path WHERE m.sha256 = $sha ORDER BY 1, 2
                """;
            cmd.Parameters.AddWithValue("$sha", sha256);
            using var r = cmd.ExecuteReader();
            var list = new List<PlacedMarks>();
            while (r.Read()) list.Add(new PlacedMarks(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : MailMarks.FromJson(r.GetString(2))));
            return list;
        }, ct);
    }

    public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = MessageColumns + " FROM messages m WHERE m.sha256 = $sha";
            cmd.Parameters.AddWithValue("$sha", sha256);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadMessage(r) : null;
        }, ct);
    }

    public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(() => Search(query, ct), ct);
    }

    private SearchResult Search(SearchQuery q, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var parsed = SearchQueryBuilder.Parse(q.Text);
        // A date that is none must not widen the search to everything.
        if (parsed.InvalidDate) return new SearchResult([], 0, sw.Elapsed);
        var hasAtt = q.HasAttachments ?? parsed.HasAttachment;
        var match = parsed.Match;
        bool useFts = match != null;
        // after:/before: (ISO day, both inclusive, local time) narrow the date range of the query object.
        var qFrom = q.From; var qTo = q.To;
        if (parsed.After is { } afterDay) { var d = SearchOperators.DayStart(afterDay); if (qFrom is null || d > qFrom) qFrom = d; }
        if (parsed.Before is { } beforeDay) { var d = SearchOperators.DayEnd(beforeDay); if (qTo is null || d < qTo) qTo = d; }

        // WHERE clause (shared by count and page query). Parameters are bound, never concatenated.
        // The row id (see class comment) carries date and attachment flag, so those filters need no join.
        bool hasLoc = !string.IsNullOrEmpty(q.AccountId) || !string.IsNullOrEmpty(q.FolderPath) || !string.IsNullOrEmpty(q.AccountGroupId) || parsed.Folder is not null;
        // Folder browsing without text: drive from the locations index instead of scanning all messages.
        bool locSource = !useFts && hasLoc;
        var idCol = useFts ? "fts.rowid" : locSource ? "l.msg_id" : "m.id";
        var where = new List<string>();
        var ps = new List<(string, object)>();
        if (useFts) { where.Add("fts MATCH $match"); ps.Add(("$match", match!)); }
        if (hasAtt is { } ha) where.Add($"({idCol} & 1) = {(ha ? 1 : 0)}");
        if (qFrom != null || qTo != null)
        {
            // lower bound 1 second: excludes messages without a date (stored as 0)
            var lo = qFrom is { } f0 ? Math.Max(1, DateSeconds(f0)) : 1;
            where.Add($"{idCol} >= $lo");
            ps.Add(("$lo", lo << IdDateShift));
            if (qTo is { } t0)
            {
                var hiSec = Math.Min(DateSeconds(t0), MaxDateSeconds - 1);
                where.Add($"{idCol} <= $hi");
                ps.Add(("$hi", ((hiSec + 1) << IdDateShift) - 1));
            }
        }
        if (hasLoc)
        {
            var locConds = new List<string>();
            if (!string.IsNullOrEmpty(q.AccountId)) { locConds.Add("l.account_id = $acc"); ps.Add(("$acc", q.AccountId!)); }
            if (!string.IsNullOrEmpty(q.AccountGroupId))
            {
                // Group = the accounts mapped to it, or the account itself when it has no mapping (group id = account id).
                locConds.Add("(l.account_id IN (SELECT account_id FROM account_groups WHERE group_id = $grp) " +
                             "OR (l.account_id = $grp AND NOT EXISTS (SELECT 1 FROM account_groups g WHERE g.account_id = l.account_id)))");
                ps.Add(("$grp", q.AccountGroupId!));
            }
            if (!string.IsNullOrEmpty(q.FolderPath))
            {
                var f = q.FolderPath!.TrimEnd('/');
                // Folders of a group are united case-insensitively; for a single account the match stays exact.
                var nocase = string.IsNullOrEmpty(q.AccountGroupId) ? "" : " COLLATE NOCASE";
                locConds.Add($"(l.folder_path = $folder{nocase} OR l.folder_path LIKE $folderLike ESCAPE '\\')");
                ps.Add(("$folder", f));
                ps.Add(("$folderLike", EscapeLike(f) + "/%"));
            }
            if (parsed.Folder is { } opFolder)
            {
                // folder: matches the folder, its subfolders and a folder of that name anywhere in the tree, ignoring case.
                locConds.Add("(l.folder_path = $ofolder COLLATE NOCASE OR l.folder_path LIKE $ofl1 ESCAPE '\\' OR l.folder_path LIKE $ofl2 ESCAPE '\\' OR l.folder_path LIKE $ofl3 ESCAPE '\\')");
                ps.Add(("$ofolder", opFolder));
                ps.Add(("$ofl1", EscapeLike(opFolder) + "/%"));
                ps.Add(("$ofl2", "%/" + EscapeLike(opFolder)));
                ps.Add(("$ofl3", "%/" + EscapeLike(opFolder) + "/%"));
            }
            if (locSource) where.AddRange(locConds);
            else where.Add($"EXISTS (SELECT 1 FROM locations l WHERE l.msg_id = {idCol} AND {string.Join(" AND ", locConds)})");
        }
        if (q.CollapseDuplicates)
        {
            // Keep the message with the lowest id of each (Message-ID, date) pair inside one group (address). Display only.
            // Same group = the same account, or one group row that both accounts have (an account can be in several groups).
            const string sameGroup = "(la.account_id = lb.account_id OR EXISTS (SELECT 1 FROM account_groups ga JOIN account_groups gb ON gb.group_id = ga.group_id " +
                                     "WHERE ga.account_id = la.account_id AND gb.account_id = lb.account_id))";
            // Looking at one address: only the sources of that address can make a mail a duplicate (the same mail in another address stays).
            string Member(string alias) => $"({alias}.account_id IN (SELECT account_id FROM account_groups WHERE group_id = $dgrp) " +
                                           $"OR ({alias}.account_id = $dgrp AND NOT EXISTS (SELECT 1 FROM account_groups g WHERE g.account_id = {alias}.account_id)))";
            var inScope = string.IsNullOrEmpty(q.AccountGroupId) ? "" : $" AND {Member("la")} AND {Member("lb")}";
            if (!string.IsNullOrEmpty(q.AccountGroupId)) ps.Add(("$dgrp", q.AccountGroupId!));
            where.Add($"NOT EXISTS (SELECT 1 FROM messages me JOIN messages d ON d.message_id = me.message_id AND d.date = me.date AND d.id < me.id " +
                      $"WHERE me.id = {idCol} AND me.message_id IS NOT NULL AND me.message_id <> '' " +
                      $"AND EXISTS (SELECT 1 FROM locations la JOIN locations lb ON lb.msg_id = d.id WHERE la.msg_id = me.id AND {sameGroup}{inScope}))");
        }
        var whereSql = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        var source = useFts ? "fts" : locSource ? "locations l" : "messages m";
        var distinct = locSource ? "DISTINCT " : "";

        using var c = Open();
        ct.ThrowIfCancellationRequested();

        long total;
        using (var cnt = c.CreateCommand())
        {
            cnt.CommandText = $"SELECT COUNT({distinct}{idCol}) FROM {source}{whereSql}";
            Bind(cnt, ps);
            total = (long)cnt.ExecuteScalar()!;
        }

        ct.ThrowIfCancellationRequested();
        var sort = q.Sort == SearchSort.Relevance && !useFts ? SearchSort.DateDesc : q.Sort;
        var orderBy = sort switch
        {
            SearchSort.DateAsc => $"{idCol} ASC",
            SearchSort.Relevance => $"bm25(fts, {BmWeights}) ASC, {idCol} DESC",
            _ => $"{idCol} DESC",
        };

        // Page query. With FTS the snippet()/bm25() calls sit in the same statement: SQLite evaluates them only for
        // the rows it actually returns (LIMIT), whereas re-running MATCH per page row would be much slower.
        var ids = new List<long>();
        var snippets = new Dictionary<long, (string Snippet, double Rank)>();
        using (var page = c.CreateCommand())
        {
            var extra = useFts
                ? $", snippet(fts, -1, '{SnippetMarkers.Start}', '{SnippetMarkers.End}', '…', 14), bm25(fts, {BmWeights})"
                : "";
            page.CommandText = $"SELECT {distinct}{idCol}{extra} FROM {source}{whereSql} ORDER BY {orderBy} LIMIT $take OFFSET $skip";
            Bind(page, ps);
            page.Parameters.AddWithValue("$take", Math.Clamp(q.Take, 0, 10_000));
            page.Parameters.AddWithValue("$skip", Math.Max(0, q.Skip));
            using var r = page.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt64(0);
                ids.Add(id);
                if (useFts) snippets[id] = (r.GetString(1), -r.GetDouble(2));
            }
        }
        if (ids.Count == 0) return new SearchResult([], total, sw.Elapsed);

        var idList = string.Join(',', ids); // integers we read ourselves: safe to inline
        var details = new Dictionary<long, ArchivedMessage>(ids.Count);
        using (var dcmd = c.CreateCommand())
        {
            dcmd.CommandText = $"{MessageColumns} FROM messages m WHERE m.id IN ({idList})";
            using var r = dcmd.ExecuteReader();
            while (r.Read()) details[r.GetInt64(r.FieldCount - 1)] = ReadMessage(r);
        }

        var hits = new List<SearchHit>(ids.Count);
        foreach (var id in ids)
        {
            if (!details.TryGetValue(id, out var msg)) continue;
            snippets.TryGetValue(id, out var s);
            hits.Add(new SearchHit(msg, s.Snippet ?? "", s.Rank));
        }
        return new SearchResult(hits, total, sw.Elapsed);
    }

    public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<FolderNode>>(() =>
        {
            var rows = new List<(string Account, string Folder, long Count)>();
            var accountTotals = new Dictionary<string, long>(StringComparer.Ordinal);
            using var c = Open();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT account_id, folder_path, COUNT(*) FROM locations GROUP BY account_id, folder_path";
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT account_id, COUNT(DISTINCT msg_id) FROM locations GROUP BY account_id";
                using var r = cmd.ExecuteReader();
                while (r.Read()) accountTotals[r.GetString(0)] = r.GetInt64(1);
            }

            // Folders with subfolders: distinct mails of the whole subtree (a range scan on the folder index, no LIKE).
            using var sub = c.CreateCommand();
            sub.CommandText = """
                SELECT COUNT(DISTINCT msg_id) FROM locations
                WHERE account_id = $acc AND (folder_path = $p OR (folder_path >= $lo AND folder_path < $hi))
                """;
            var pAcc = sub.Parameters.Add("$acc", SqliteType.Text);
            var pPath = sub.Parameters.Add("$p", SqliteType.Text);
            var pLo = sub.Parameters.Add("$lo", SqliteType.Text);
            var pHi = sub.Parameters.Add("$hi", SqliteType.Text);
            long Subtree(string account, string path)
            {
                ct.ThrowIfCancellationRequested();
                pAcc.Value = account;
                pPath.Value = path;
                pLo.Value = path + "/";      // '/' + 1 = '0': every path below "path/" sorts in [path/, path0)
                pHi.Value = path + "0";
                return (long)sub.ExecuteScalar()!;
            }
            return BuildTree(rows, accountTotals, Subtree);
        }, ct);
    }

    /// <summary>
    /// One root node per account (FolderPath = ""). One counting rule everywhere: MessageCount = distinct messages in that folder
    /// including its subfolders (account root: distinct messages of the account); a message in two folders counts once per node.
    /// </summary>
    internal static IReadOnlyList<FolderNode> BuildTree(List<(string Account, string Folder, long Count)> rows,
        IReadOnlyDictionary<string, long> accountTotals, Func<string, string, long> subtreeCount)
    {
        var result = new List<FolderNode>();
        foreach (var acc in rows.GroupBy(r => r.Account).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            var children = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal) { [""] = new(StringComparer.OrdinalIgnoreCase) };
            long total = accountTotals.GetValueOrDefault(acc.Key);
            foreach (var (_, folder, count) in acc)
            {
                var path = folder.Trim('/');
                if (path.Length == 0) continue;
                counts[path] = counts.GetValueOrDefault(path) + count;
                var parent = "";
                foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    var cur = parent.Length == 0 ? seg : parent + "/" + seg;
                    if (!children.TryGetValue(parent, out var set)) children[parent] = set = new(StringComparer.OrdinalIgnoreCase);
                    set.Add(cur);
                    parent = cur;
                }
            }

            FolderNode Make(string path)
            {
                var hasKids = children.TryGetValue(path, out var kids);
                // A leaf folder's own row count is already distinct (one row per message and folder).
                var count = hasKids ? subtreeCount(acc.Key, path) : counts.GetValueOrDefault(path);
                return new FolderNode(acc.Key, acc.Key, path, count, hasKids ? kids!.Select(Make).ToList() : []);
            }

            var top = children[""].Select(Make).ToList();
            result.Add(new FolderNode(acc.Key, acc.Key, "", total, top));
        }
        return result;
    }

    // ------------------------------------------------------------------ account groups

    public Task SetAccountGroupsAsync(IReadOnlyList<AccountGroupMapping> mappings, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                // U6: an account can be in several groups (an import with two addresses is in both address groups). Indexes made before U6 have
                // "account_id" alone as the key, so the table is made new each time; it only holds what the settings say (derived data).
                Run(c, tx, "DROP TABLE IF EXISTS account_groups");
                Run(c, tx, "CREATE TABLE account_groups (account_id TEXT NOT NULL, group_id TEXT NOT NULL, group_name TEXT NOT NULL, PRIMARY KEY (account_id, group_id)) WITHOUT ROWID");
                Run(c, tx, "CREATE INDEX ix_account_groups_group ON account_groups(group_id)");
                foreach (var m in mappings)
                {
                    // An account in its own group needs no row (group id = account id); keeps the table small and the tree unchanged.
                    if (string.Equals(m.GroupId, m.AccountId, StringComparison.Ordinal) && string.Equals(m.GroupName, m.AccountId, StringComparison.Ordinal))
                        continue;
                    Run(c, tx, "INSERT OR REPLACE INTO account_groups(account_id, group_id, group_name) VALUES ($a,$g,$n)",
                        ("$a", m.AccountId), ("$g", m.GroupId), ("$n", m.GroupName));
                }
                tx.Commit();
            }
            finally { _writeLock.Release(); }
        }, ct);
    }

    public Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(CancellationToken ct) => GetGroupedFolderTreeAsync(false, ct);

    public Task<IReadOnlyList<FolderNode>> GetGroupedFolderTreeAsync(bool collapseDuplicates, CancellationToken ct) =>
        BuildGroupedTreeAsync(collapseDuplicates, includeFolders: true, ct);

    /// <summary>Only the roots (name, count, member accounts) of the groups: the address view builds the folders per source itself.</summary>
    public async Task<IReadOnlyList<FolderNode>> GetGroupTotalsAsync(bool collapseDuplicates, CancellationToken ct) =>
        await BuildGroupedTreeAsync(collapseDuplicates, includeFolders: false, ct).ConfigureAwait(false);

    private Task<IReadOnlyList<FolderNode>> BuildGroupedTreeAsync(bool collapseDuplicates, bool includeFolders, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<FolderNode>>(() =>
        {
            using var c = Open();

            // account -> its groups (id, name); accounts without a row are their own group. An account may be in several groups (U6).
            var groupOf = new Dictionary<string, List<(string Id, string Name)>>(StringComparer.Ordinal);
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT account_id, group_id, group_name FROM account_groups";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!groupOf.TryGetValue(r.GetString(0), out var list)) groupOf[r.GetString(0)] = list = [];
                    list.Add((r.GetString(1), r.GetString(2)));
                }
            }
            var accounts = new List<string>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT account_id FROM locations ORDER BY account_id";
                using var r = cmd.ExecuteReader();
                while (r.Read()) accounts.Add(r.GetString(0));
            }
            IReadOnlyList<(string Id, string Name)> GroupsFor(string account) => groupOf.TryGetValue(account, out var g) ? g : [(account, account)];

            var members = new Dictionary<string, (string Name, List<string> Accounts)>(StringComparer.Ordinal);
            foreach (var account in accounts)
                foreach (var (gid, gname) in GroupsFor(account))
                {
                    if (!members.TryGetValue(gid, out var m)) members[gid] = m = (gname, []);
                    m.Accounts.Add(account);
                }

            // distinct messages per (account, folder); merged to (group, folder, case-insensitive) in memory:
            // the same message in two member accounts counts once, so the merge happens in SQL per folder name below.
            var rows = new List<(string Group, string Folder, long Count)>();
            var canonical = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);   // group -> lower path -> display path
            var seenFolders = new List<(string Group, string Folder)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT account_id, folder_path FROM locations GROUP BY account_id, folder_path ORDER BY account_id, folder_path";
                using var r = cmd.ExecuteReader();
                if (includeFolders)
                    while (r.Read())
                        foreach (var (gid, _) in GroupsFor(r.GetString(0))) seenFolders.Add((gid, r.GetString(1)));
            }
            foreach (var (group, folder) in seenFolders)
            {
                if (!canonical.TryGetValue(group, out var map)) canonical[group] = map = new(StringComparer.Ordinal);
                var path = Canonicalize(folder.Trim('/'), map);
                if (path.Length == 0) continue;
                rows.Add((group, path, 0));
            }

            var uniqueRows = rows.Select(r => (r.Group, r.Folder)).Distinct().ToList();
            using var count = c.CreateCommand();
            var pAcc = new List<SqliteParameter>();
            long Distinct(string group, string path, bool subtree)
            {
                ct.ThrowIfCancellationRequested();
                count.Parameters.Clear();
                var accs = members[group].Accounts;
                var inList = string.Join(',', accs.Select((_, i) => "$a" + i));
                for (var i = 0; i < accs.Count; i++) count.Parameters.AddWithValue("$a" + i, accs[i]);
                string cond;
                if (path.Length == 0) cond = "1=1";
                else if (subtree)
                {
                    cond = "(l.folder_path = $p COLLATE NOCASE OR (l.folder_path >= $lo COLLATE NOCASE AND l.folder_path < $hi COLLATE NOCASE))";
                    count.Parameters.AddWithValue("$p", path);
                    count.Parameters.AddWithValue("$lo", path + "/");
                    count.Parameters.AddWithValue("$hi", path + "0");
                }
                else
                {
                    cond = "l.folder_path = $p COLLATE NOCASE";
                    count.Parameters.AddWithValue("$p", path);
                }
                // Collapsing: a message with a Message-ID and a date counts once per (Message-ID, date) inside the group's accounts.
                var key = collapseDuplicates
                    ? "CASE WHEN m.message_id IS NULL OR m.message_id = '' OR m.date IS NULL THEN 'i' || l.msg_id ELSE 'm' || m.message_id || '|' || m.date END"
                    : "l.msg_id";
                var join = collapseDuplicates ? " JOIN messages m ON m.id = l.msg_id" : "";
                count.CommandText = $"SELECT COUNT(DISTINCT {key}) FROM locations l{join} WHERE l.account_id IN ({inList}) AND {cond}";
                return (long)count.ExecuteScalar()!;
            }

            var result = new List<FolderNode>();
            foreach (var g in members.OrderBy(m => m.Value.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Key, StringComparer.Ordinal))
            {
                var folders = uniqueRows.Where(r => r.Group == g.Key).Select(r => r.Folder).ToList();
                var children = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal) { [""] = new(StringComparer.OrdinalIgnoreCase) };
                foreach (var path in folders)
                {
                    var parent = "";
                    foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var cur = parent.Length == 0 ? seg : parent + "/" + seg;
                        if (!children.TryGetValue(parent, out var set)) children[parent] = set = new(StringComparer.OrdinalIgnoreCase);
                        set.Add(cur);
                        parent = cur;
                    }
                }
                FolderNode Make(string path)
                {
                    var hasKids = children.TryGetValue(path, out var kids);
                    return new FolderNode(g.Key, g.Value.Name, path, Distinct(g.Key, path, hasKids), hasKids ? kids!.Select(Make).ToList() : []);
                }
                var top = includeFolders ? children[""].Select(Make).ToList() : [];
                result.Add(new FolderNode(g.Key, g.Value.Name, "", Distinct(g.Key, "", false), top, g.Value.Accounts));
            }
            return result;
        }, ct);
    }

    /// <summary>Path with the casing of the first spelling seen per (case-insensitive) prefix, so "inbox" and "Inbox" become one folder.</summary>
    private static string Canonicalize(string path, Dictionary<string, string> map)
    {
        var parent = "";
        var parentCanon = "";
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = (parent.Length == 0 ? seg : parent + "/" + seg).ToLowerInvariant();
            if (!map.TryGetValue(key, out var canon))
            {
                canon = parentCanon.Length == 0 ? seg : parentCanon + "/" + seg;
                map[key] = canon;
            }
            parent = key;
            parentCanon = canon;
        }
        return parentCanon;
    }

    // ------------------------------------------------------------------ helpers

    private const string MessageColumns =
        "SELECT m.sha256, m.size, m.pack_id, m.account_id, m.folder_path, m.source, m.source_item_id, m.format, m.date, " +
        "m.subject, m.from_addr, m.to_addr, m.cc_addr, m.message_id, m.has_att, m.id";

    private static ArchivedMessage ReadMessage(SqliteDataReader r)
    {
        var env = new MessageEnvelope
        {
            AccountId = r.GetString(3),
            FolderPath = r.GetString(4),
            Source = (SourceKind)r.GetInt32(5),
            SourceItemId = r.GetString(6),
            Format = (MessageFormat)r.GetInt32(7),
            Date = r.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)),
            Subject = r.GetString(9),
            From = r.GetString(10),
            To = Split(r.GetString(11)),
            Cc = Split(r.GetString(12)),
            MessageIdHeader = r.IsDBNull(13) ? null : r.GetString(13),
            HasAttachments = r.GetInt32(14) != 0,
            Size = r.GetInt64(1),
        };
        return new ArchivedMessage(r.GetString(0), r.GetInt64(1), env, r.GetString(2));
    }

    private static string Join(IReadOnlyList<string>? items) => items == null || items.Count == 0 ? "" : string.Join('\n', items);
    private static string[] Split(string s) => s.Length == 0 ? [] : s.Split('\n');

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static void Bind(SqliteCommand cmd, List<(string, object)> ps)
    {
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
    }

    private static void Run(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            using var c = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(c);
        }
        catch { /* best effort */ }
        _writeLock.Dispose();
    }
}
