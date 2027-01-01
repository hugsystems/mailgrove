using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

/// <summary>
/// What the archive and the mailbox hold for one account, from its source map (see <see cref="SourceMap.ReadCounts"/>).
/// <paramref name="Archived"/>: different emails of this account in the archive. <paramref name="InMailbox"/>: source items Mailgrove has read and
/// that are still there (items it deleted itself are not counted). <paramref name="Duplicates"/>: items beyond the first of the same email.
/// </summary>
public sealed record ArchiveCounts(long Archived, long InMailbox, long Duplicates)
{
    public static ArchiveCounts None { get; } = new(0, 0, 0);
    public bool IsEmpty => Archived == 0 && InMailbox == 0;
}

/// <summary>One source item and the archive hash of its content. <paramref name="IsProven"/>: see <see cref="SourceMapEntry"/>.</summary>
public sealed record SourceMapRecord(string Folder, string ItemId, string Sha256, DateTimeOffset? Date, bool IsProven = true);

/// <param name="IsProven">
/// The content of this very item was compared with what the archive holds under the hash. Up to 1.3.0 an item was also recorded under another email with the same Message-ID, second and
/// about the same size, without a look at the content. An entry that is not proven is no reason to skip an item, and never a reason to delete it.
/// </param>
public sealed record SourceMapEntry(string Sha256, DateTimeOffset? Date, bool IsProven = true);

/// <summary>Entries of an earlier version that must be read again (<see cref="SourceMap.Test"/>). <paramref name="Gone"/>: no longer in the mailbox. <paramref name="Unreadable"/>: given up.</summary>
public sealed record RecheckCounts(long Open, long Gone, long Unreadable);

/// <summary>
/// Durable local mapping source item -> archive hash, one SQLite file per account
/// (&lt;localData&gt;/sourcemap/&lt;key&gt;.db). Lets the delete pass decide from envelopes alone, without opening
/// (and for Outlook: SaveAs-exporting) every message again. Never loaded into memory as a whole.
/// <para>
/// The key is (folder, item id) because an IMAP id "uidvalidity:uid" is only unique within one folder; keying on
/// the id alone could map a message to another message's hash and delete it unarchived.
/// </para>
/// The map is a cache: if the file is damaged it is recreated, and missing entries only cause a re-archive
/// (the store absorbs duplicates) before anything is deleted.
/// </summary>
public sealed class SourceMap : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _get;
    private SqliteCommand? _find, _page, _old;
    private bool _shaIndex;
    // An entry is proven when "proof" names its hash. Version 1.3.0 does not know the column and does not touch it when it writes another hash.
    private const string Proven = "(proof IS NOT NULL AND proof = substr(sha, 1, 16))";

    public string FilePath { get; }
    /// <summary>The file did not exist, or it was damaged and is made again.</summary>
    public bool IsNew { get; }

    /// <param name="busySeconds">How long to wait while another program writes to the file.</param>
    public SourceMap(string localDataDir, string key, int busySeconds = 30)
    {
        Directory.CreateDirectory(Path.Combine(localDataDir, "sourcemap"));
        FilePath = PathFor(localDataDir, key);
        bool isNew;

        try
        {
            _connection = Open(FilePath, busySeconds, out isNew);
        }
        catch (SqliteException ex) when (DamagedDatabase.IsBroken(ex))
        {
            // Not a database / corrupt: it is only a cache, start over. A file that another program holds is neither: then this throws, and the next run opens it.
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(FilePath + suffix); } catch (IOException) { }
            _connection = Open(FilePath, busySeconds, out isNew);
        }
        IsNew = isNew;
        if (isNew) RecheckState = RecheckDone;   // nothing in it comes from an earlier version

        _get = GetCommand(_connection);
        using var meta = _connection.CreateCommand();
        meta.CommandText = "SELECT value FROM meta WHERE key = 'archiveId'";
        ArchiveId = meta.ExecuteScalar() as string;
    }

    private SourceMap(string filePath)
    {
        FilePath = filePath;
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = filePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            _connection.Open();
            _get = GetCommand(_connection, HasProof(_connection));
            _get.Prepare();
        }
        catch { _connection.Dispose(); throw; }
    }

    private static bool HasProof(SqliteConnection connection) => HasColumn(connection, "map", "proof");

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static SqliteCommand GetCommand(SqliteConnection connection, bool hasProof = true)
    {
        var get = connection.CreateCommand();
        get.CommandText = $"SELECT sha, date, {(hasProof ? Proven : "0")} FROM map WHERE folder = $f AND item_id = $i";
        get.Parameters.Add("$f", SqliteType.Text);
        get.Parameters.Add("$i", SqliteType.Text);
        return get;
    }

    private static readonly System.Text.RegularExpressions.Regex RangeSuffix = new(@"\.r(\d{8})?-(\d{8})?$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The key of an import that takes only a time range: a cursor and a source map of its own, next to those of the whole file.</summary>
    public static string RangeKey(string fileKey, DateOnly? from, DateOnly? to) =>
        from is null && to is null ? fileKey : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{fileKey}.r{from:yyyyMMdd}-{to:yyyyMMdd}");

    /// <summary>
    /// The source maps of the other imports of the same file (the whole file and other time ranges, see <see cref="RangeKey"/>), opened read-only.
    /// What they say about a mail is a hint: whether the archive really holds it must be asked. A map that cannot be opened is left out.
    /// </summary>
    public static IReadOnlyList<SourceMap> OpenOtherRanges(string localDataDir, string key, ILog log)
    {
        var maps = new List<SourceMap>();
        var own = PathFor(localDataDir, key);
        var file = Path.GetFileNameWithoutExtension(PathFor(localDataDir, RangeSuffix.Replace(key, "")));
        if (!Directory.Exists(Path.GetDirectoryName(own))) return maps;
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(own)!, "*.db").Order(StringComparer.OrdinalIgnoreCase))
        {
            if (path.Equals(own, StringComparison.OrdinalIgnoreCase)) continue;
            if (!RangeSuffix.Replace(Path.GetFileNameWithoutExtension(path), "").Equals(file, StringComparison.OrdinalIgnoreCase)) continue;
            try { maps.Add(new SourceMap(path)); }
            catch (SqliteException ex) { log.Warn($"Source map '{Path.GetFileName(path)}' of the same file not readable: {ex.Message}"); }
        }
        return maps;
    }

    /// <summary>The hashes of up to <paramref name="count"/> entries from this one on (folder, then item id): what the caller is likely to ask for next.</summary>
    public IReadOnlyList<string> PageFrom(string folder, string itemId, int count)
    {
        if (_page is null)
        {
            _page = _connection.CreateCommand();
            _page.CommandText = "SELECT sha FROM map WHERE (folder, item_id) >= ($f, $i) ORDER BY folder, item_id LIMIT $n";
            _page.Parameters.Add("$f", SqliteType.Text);
            _page.Parameters.Add("$i", SqliteType.Text);
            _page.Parameters.Add("$n", SqliteType.Integer);
        }
        _page.Parameters["$f"].Value = folder;
        _page.Parameters["$i"].Value = itemId;
        _page.Parameters["$n"].Value = count;
        var list = new List<string>();
        using var reader = _page.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    /// <summary>
    /// Id of the archive (format.json on the share) the entries were recorded for; null for a map written before FX1 or
    /// before the first flush. Entries of another archive must not be trusted: the mails are not in the current one.
    /// </summary>
    public string? ArchiveId { get; private set; }

    public Task SetArchiveIdAsync(string archiveId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ('archiveId', $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$v", archiveId);
        cmd.ExecuteNonQuery();
        ArchiveId = archiveId;
        return Task.CompletedTask;
    }

    /// <summary>
    /// The archive has lost mails that this map knows: the source is read again from the start, and what the map still knows is held by the archive
    /// and need not be opened. Stays set until one run has read the whole source.
    /// </summary>
    public bool Rereading
    {
        get
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM meta WHERE key = 'rereading'";
            return cmd.ExecuteScalar() is not null;
        }
        set
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = value ? "INSERT OR REPLACE INTO meta (key, value) VALUES ('rereading', '1')" : "DELETE FROM meta WHERE key = 'rereading'";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>All archive hashes of the map in portions (a hash can come more than once).</summary>
    public IEnumerable<IReadOnlyCollection<string>> ReadHashes(int portion = 5000)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT sha FROM map";
        using var reader = cmd.ExecuteReader();
        var list = new List<string>(portion);
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
            if (list.Count < portion) continue;
            yield return list;
            list = new List<string>(portion);
        }
        if (list.Count > 0) yield return list;
    }

    /// <summary>Forgets every item with one of these hashes, and binds the map to the archive that is there now (null: none yet, the first flush creates it).</summary>
    public Task ForgetAsync(IReadOnlyCollection<string> sha256, string? archiveId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "CREATE TEMP TABLE IF NOT EXISTS lost (sha TEXT NOT NULL PRIMARY KEY) WITHOUT ROWID; DELETE FROM lost;";
        cmd.ExecuteNonQuery();
        using (var add = _connection.CreateCommand())
        {
            add.Transaction = tx;
            add.CommandText = "INSERT OR IGNORE INTO lost (sha) VALUES ($s)";
            var s = add.Parameters.Add("$s", SqliteType.Text);
            foreach (var sha in sha256) { s.Value = sha; add.ExecuteNonQuery(); }
        }
        cmd.CommandText = """
            DELETE FROM map WHERE sha IN (SELECT sha FROM lost);
            DELETE FROM gone WHERE NOT EXISTS (SELECT 1 FROM map m WHERE m.folder = gone.folder AND m.item_id = gone.item_id);
            DELETE FROM recheck WHERE sha IN (SELECT sha FROM lost);
            DELETE FROM meta WHERE key = 'archiveId';
            """;
        cmd.ExecuteNonQuery();
        if (archiveId is not null)
        {
            cmd.CommandText = "INSERT INTO meta (key, value) VALUES ('archiveId', $v)";
            cmd.Parameters.AddWithValue("$v", archiveId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        ArchiveId = archiveId;
        return Task.CompletedTask;
    }

    /// <summary>Items Mailgrove deleted (or moved to the trash) itself: they no longer count as "in the mailbox". Their archive hash stays.</summary>
    public Task MarkGoneAsync(IReadOnlyList<(string Folder, string ItemId)> items, CancellationToken ct)
    {
        if (items.Count == 0) return Task.CompletedTask;
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO gone (folder, item_id) VALUES ($f, $i)";
        var f = cmd.Parameters.Add("$f", SqliteType.Text);
        var i = cmd.Parameters.Add("$i", SqliteType.Text);
        foreach (var (folder, id) in items)
        {
            ct.ThrowIfCancellationRequested();
            f.Value = folder; i.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.CompletedTask;
    }

    /// <summary>These are in the mailbox after all (they were left alone when the others were deleted).</summary>
    public void MarkPresent(IEnumerable<(string Folder, string ItemId)> items)
    {
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM gone WHERE folder = $f AND item_id = $i";
        var (f, i) = (cmd.Parameters.Add("$f", SqliteType.Text), cmd.Parameters.Add("$i", SqliteType.Text));
        foreach (var (folder, id) in items) { (f.Value, i.Value) = (folder, id); cmd.ExecuteNonQuery(); }
        tx.Commit();
    }

    /// <summary>The other items that are archived under this hash, by their id. <c>Deleted</c>: Mailgrove has deleted it itself.</summary>
    public IReadOnlyList<(string ItemId, bool Deleted)> OtherItemsOf(string sha256, string itemId)
    {
        using var cmd = _connection.CreateCommand();
        if (!_shaIndex)
        {
            // Only here and only now: most mailboxes never ask this, and the index makes every later write of the map slower.
            cmd.CommandText = "CREATE INDEX IF NOT EXISTS map_sha ON map (sha)";
            cmd.ExecuteNonQuery();
            _shaIndex = true;
        }
        cmd.CommandText = """
            SELECT m.item_id, MAX(EXISTS (SELECT 1 FROM gone g WHERE g.folder = m.folder AND g.item_id = m.item_id)) FROM map m WHERE m.sha = $s AND m.item_id <> $i GROUP BY m.item_id ORDER BY 2 DESC
            """;
        cmd.Parameters.AddWithValue("$s", sha256);
        cmd.Parameters.AddWithValue("$i", itemId);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, bool)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1) != 0));
        return list;
    }

    /// <summary>
    /// Reads the counts of one account without changing anything (read-only; null if the account has no source map yet). Safe while a run
    /// writes: the file is in WAL mode. Archived = distinct hashes; in the mailbox = items not deleted by Mailgrove; duplicates = those items
    /// minus the distinct hashes among them.
    /// </summary>
    public static ArchiveCounts? ReadCounts(string localDataDir, string key)
    {
        var path = PathFor(localDataDir, key);
        if (!File.Exists(path)) return null;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            long Scalar(string sql)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            var archived = Scalar("SELECT COUNT(DISTINCT sha) FROM map");
            // A map written before this table existed has no deletions recorded: everything counts.
            var hasGone = Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'gone'") > 0;
            const string live = " FROM map m WHERE NOT EXISTS (SELECT 1 FROM gone g WHERE g.folder = m.folder AND g.item_id = m.item_id)";
            var inMailbox = hasGone ? Scalar("SELECT COUNT(*)" + live) : Scalar("SELECT COUNT(*) FROM map");
            var distinctLive = hasGone ? Scalar("SELECT COUNT(DISTINCT m.sha)" + live) : archived;
            return new ArchiveCounts(archived, inMailbox, Math.Max(0, inMailbox - distinctLive));
        }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// After a deduplication: every item that is archived under a hidden copy is archived under the copy that stays (<paramref name="hashes"/>).
    /// All source maps of this archive, one pass over each. A map that belongs to another archive is left alone; one that cannot be opened throws.
    /// </summary>
    public static void Repoint(string localDataDir, IReadOnlyCollection<(string From, string To)> hashes, string? archiveId, CancellationToken ct) =>
        ForAll(localDataDir, archiveId, ct, (connection, tx) =>
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "CREATE TEMP TABLE moved (sha TEXT NOT NULL PRIMARY KEY, survivor TEXT NOT NULL) WITHOUT ROWID";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT OR REPLACE INTO moved (sha, survivor) VALUES ($f, $t)";
            var (f, t) = (cmd.Parameters.Add("$f", SqliteType.Text), cmd.Parameters.Add("$t", SqliteType.Text));
            foreach (var (from, to) in hashes) { f.Value = from; t.Value = to; cmd.ExecuteNonQuery(); }
            // Two emails with the same content: what was proven for one is proven for the other, and what was not stays so.
            cmd.CommandText = $"""
                UPDATE map SET proof = CASE WHEN {Proven} THEN (SELECT substr(survivor, 1, 16) FROM moved WHERE moved.sha = map.sha) END,
                    sha = (SELECT survivor FROM moved WHERE moved.sha = map.sha) WHERE sha IN (SELECT sha FROM moved);
                UPDATE recheck SET sha = (SELECT survivor FROM moved WHERE moved.sha = recheck.sha) WHERE sha IN (SELECT sha FROM moved);
                """;
            cmd.ExecuteNonQuery();
        });

    /// <summary>The way back for single items (a deduplication is undone): only entries that still name <c>From</c>.</summary>
    public static void RepointItems(string localDataDir, IReadOnlyCollection<(string Folder, string ItemId, string From, string To)> items, string? archiveId, CancellationToken ct) =>
        ForAll(localDataDir, archiveId, ct, (connection, tx) =>
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                UPDATE map SET proof = CASE WHEN {Proven} THEN substr($t, 1, 16) END, sha = $t WHERE folder = $o AND item_id = $i AND sha = $f;
                UPDATE recheck SET sha = $t WHERE folder = $o AND item_id = $i AND sha = $f;
                """;
            var (o, i) = (cmd.Parameters.Add("$o", SqliteType.Text), cmd.Parameters.Add("$i", SqliteType.Text));
            var (f, t) = (cmd.Parameters.Add("$f", SqliteType.Text), cmd.Parameters.Add("$t", SqliteType.Text));
            foreach (var item in items) { (o.Value, i.Value, f.Value, t.Value) = (item.Folder, item.ItemId, item.From, item.To); cmd.ExecuteNonQuery(); }
        });

    private static void ForAll(string localDataDir, string? archiveId, CancellationToken ct, Action<SqliteConnection, SqliteTransaction> change)
    {
        var dir = Path.Combine(localDataDir, "sourcemap");
        if (!Directory.Exists(dir)) return;
        foreach (var path in Directory.EnumerateFiles(dir, "*.db").Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            using var map = new SourceMap(localDataDir, Path.GetFileNameWithoutExtension(path));
            if (map.ArchiveId is { } own && archiveId is not null && !string.Equals(own, archiveId, StringComparison.Ordinal)) continue;
            using var tx = map._connection.BeginTransaction();
            change(map._connection, tx);
            tx.Commit();
        }
    }

    private static string PathFor(string localDataDir, string key) =>
        Path.Combine(localDataDir, "sourcemap", FileNameOf(key) + ".db");

    /// <summary>Forgets one item: it counts as unknown and is archived again by the next delete pass.</summary>
    public Task RemoveAsync(string folder, string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM map WHERE folder = $f AND item_id = $i; DELETE FROM gone WHERE folder = $f AND item_id = $i; DELETE FROM recheck WHERE folder = $f AND item_id = $i;";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        cmd.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    /// <param name="isNew">There was no source map in the file (asked in the database itself: a file that cannot be looked at is not a new one).</param>
    private static SqliteConnection Open(string path, int busySeconds, out bool isNew)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,   // release the file handle on Dispose
            DefaultTimeout = busySeconds,
        }.ToString());
        connection.Open();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'map'";
            isNew = Convert.ToInt64(cmd.ExecuteScalar()) == 0;
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS map (
                    folder  TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    sha     TEXT NOT NULL,
                    date    INTEGER,
                    proof   TEXT,
                    PRIMARY KEY (folder, item_id)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS recheck (
                    folder   TEXT NOT NULL,
                    item_id  TEXT NOT NULL,
                    sha      TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    state    TEXT NOT NULL,
                    seen     INTEGER NOT NULL DEFAULT -1,
                    PRIMARY KEY (folder, item_id)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS recheck_item ON recheck (item_id);
                CREATE TABLE IF NOT EXISTS gone (
                    folder  TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    PRIMARY KEY (folder, item_id)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT NOT NULL PRIMARY KEY,
                    value TEXT NOT NULL) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
            if (!HasProof(connection))
            {
                cmd.CommandText = "ALTER TABLE map ADD COLUMN proof TEXT";
                cmd.ExecuteNonQuery();
            }
            if (!HasColumn(connection, "recheck", "seen"))
            {
                cmd.CommandText = "ALTER TABLE recheck ADD COLUMN seen INTEGER NOT NULL DEFAULT -1";
                cmd.ExecuteNonQuery();
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task<SourceMapEntry?> TryGetAsync(string folder, string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _get.Parameters["$f"].Value = folder;
        _get.Parameters["$i"].Value = itemId;
        return Task.FromResult(ReadEntry(_get));
    }

    private static SourceMapEntry? ReadEntry(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        DateTimeOffset? date = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
        return new SourceMapEntry(reader.GetString(0), date, reader.GetInt64(2) != 0);
    }

    /// <summary>
    /// The entry of an item whose id is unique in the whole source, in whatever folder it was recorded (it may have been moved since). Steps from
    /// folder to folder through the primary key, so it does not read the entries of a folder.
    /// </summary>
    public Task<SourceMapEntry?> FindInAnyFolderAsync(string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_find is null)
        {
            _find = _connection.CreateCommand();
            _find.CommandText = $"""
                WITH RECURSIVE f(folder) AS (
                    SELECT MIN(folder) FROM map
                    UNION ALL
                    SELECT (SELECT MIN(folder) FROM map WHERE folder > f.folder) FROM f WHERE f.folder IS NOT NULL)
                SELECT m.sha, m.date, {Proven} FROM f CROSS JOIN map m ON m.folder = f.folder AND m.item_id = $i LIMIT 1
                """;
            _find.Parameters.Add("$i", SqliteType.Text);
        }
        _find.Parameters["$i"].Value = itemId;
        return Task.FromResult(ReadEntry(_find));
    }

    /// <summary>Inserts or replaces the records in one transaction.</summary>
    public Task SetBatchAsync(IReadOnlyList<SourceMapRecord> records, CancellationToken ct)
    {
        if (records.Count == 0) return Task.CompletedTask;
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO map (folder, item_id, sha, date, proof) VALUES ($f, $i, $s, $d, $p)
            ON CONFLICT (folder, item_id) DO UPDATE SET sha = excluded.sha, date = excluded.date, proof = excluded.proof;
            DELETE FROM gone WHERE folder = $f AND item_id = $i;
            DELETE FROM recheck WHERE folder = $f AND item_id = $i AND $p IS NOT NULL;
            """;
        var p = cmd.Parameters.Add("$p", SqliteType.Text);
        var f = cmd.Parameters.Add("$f", SqliteType.Text);
        var i = cmd.Parameters.Add("$i", SqliteType.Text);
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        var d = cmd.Parameters.Add("$d", SqliteType.Integer);
        foreach (var r in records)
        {
            ct.ThrowIfCancellationRequested();
            f.Value = r.Folder;
            i.Value = r.ItemId;
            s.Value = r.Sha256;
            d.Value = r.Date is { } date ? date.ToUnixTimeSeconds() : DBNull.Value;
            p.Value = r.IsProven ? r.Sha256[..Math.Min(16, r.Sha256.Length)] : DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ entries of an earlier version

    // The column "seen" of an open entry, for the current look at the whole mailbox (a pass, which can take several runs):
    //  0  the pass has not met it yet; at the end of a complete pass it is gone.   1  met, and written down before it is opened and before the cursor of the pass can be saved.
    // -2  the pass before was complete and has not met it, nor has this one yet: an Outlook item can be moved to a folder that a pass has read already, so one pass is not enough.
    //  2  met, could not be read, and the attempt is counted.                      -1  it became open while the pass was on its way: only the next pass says something about it.
    public const string RecheckRunning = "running", RecheckRetrying = "retrying", RecheckDone = "done";
    /// <summary>So often an item is read again, once per run, before it is left alone for some days. It stays in the mailbox.</summary>
    public const int MaxRecheckAttempts = 3;

    /// <summary>Where the one-time check of the entries of an earlier version stands: null = not begun.</summary>
    public string? RecheckState { get => ReadMeta("recheck"); set => WriteMeta("recheck", value); }
    /// <summary>Runs in a row in which that check did not get on.</summary>
    public int RecheckStuck { get => int.TryParse(ReadMeta("recheckStuck"), out var n) ? n : 0; set => WriteMeta("recheckStuck", value == 0 ? null : value.ToString()); }
    /// <summary>What could not be read is tried again from this time on.</summary>
    public DateTimeOffset? RecheckNextAt
    {
        get => long.TryParse(ReadMeta("recheckNextAt"), out var n) ? DateTimeOffset.FromUnixTimeSeconds(n) : null;
        set => WriteMeta("recheckNextAt", value?.ToUnixTimeSeconds().ToString());
    }
    /// <summary>The number of open entries that was reported last (for imports, which do not run by themselves).</summary>
    public long RecheckReported { get => long.TryParse(ReadMeta("recheckReported"), out var n) ? n : 0; set => WriteMeta("recheckReported", value == 0 ? null : value.ToString()); }

    /// <summary>
    /// Number of the pass. The cursor of the pass carries it: one of another pass (its file could not be deleted) must never be used, or the pass would begin at the end and find nothing.
    /// </summary>
    public long RecheckPass => long.TryParse(ReadMeta("recheckPass"), out var n) ? n : 0;
    /// <summary>A run of this pass has left something out, so that what it did not meet can still be there.</summary>
    public bool RecheckIncomplete { get => ReadMeta("recheckIncomplete") is not null; set => WriteMeta("recheckIncomplete", value ? "1" : null); }

    /// <summary>How often the one-time look at the whole mailbox did not succeed, in points. See <see cref="CaughtUp"/>.</summary>
    public int CatchUpTries { get => int.TryParse(ReadMeta("recheckCatchUp"), out var n) ? n : 0; set => WriteMeta("recheckCatchUp", value.ToString()); }
    /// <summary>The one-time look for emails that an earlier version has skipped without a trace is over. A map of an earlier version, or of a build before this one, does not say so.</summary>
    public bool CaughtUp { get => ReadMeta("recheckCatchUp") == RecheckDone; set => WriteMeta("recheckCatchUp", value ? RecheckDone : null); }

    private string? ReadMeta(string key)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private void WriteMeta(string key, string? value)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = value is null ? "DELETE FROM meta WHERE key = $k" : "INSERT OR REPLACE INTO meta (key, value) VALUES ($k, $v)";
        cmd.Parameters.AddWithValue("$k", key);
        if (value is not null) cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private const string Untested = $"FROM map WHERE NOT {Proven} AND NOT EXISTS (SELECT 1 FROM recheck r WHERE r.folder = map.folder AND r.item_id = map.item_id AND r.sha = map.sha)";

    /// <summary>There are entries that an earlier version wrote and that nobody has looked at yet.</summary>
    public bool HasUntested => Number("SELECT EXISTS (SELECT 1 " + Untested + ")") != 0;

    private long Number(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>
    /// Decides about the entries of an earlier version: proven when <paramref name="isProven"/> (folder, item id, hash) says so, otherwise the item must be read again. Also one that
    /// an earlier version has deleted in the mailbox: it can be in the trash.
    /// </summary>
    public void Test(Func<string, string, string, bool> isProven, CancellationToken ct)
    {
        // Only an older version makes entries without a proof, so one has run since, and it can have skipped emails again. Afterwards all of them are tested: this does not come back by itself.
        if (HasUntested) CaughtUp = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = new List<(string Folder, string Id, string Sha)>();
            using (var read = _connection.CreateCommand())
            {
                read.CommandText = "SELECT folder, item_id, sha " + Untested + " LIMIT 5000";
                using var r = read.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
            }
            if (rows.Count == 0) return;
            using var tx = _connection.BeginTransaction();
            using var prove = _connection.CreateCommand();
            using var open = _connection.CreateCommand();
            (prove.Transaction, open.Transaction) = (tx, tx);
            prove.CommandText = "UPDATE map SET proof = substr(sha, 1, 16) WHERE folder = $f AND item_id = $i";
            open.CommandText = """
                INSERT OR REPLACE INTO recheck (folder, item_id, sha, attempts, state) VALUES ($f, $i, $s, 0, 'open')
                """;
            open.Parameters.Add("$s", SqliteType.Text);
            foreach (var cmd in new[] { prove, open }) { cmd.Parameters.Add("$f", SqliteType.Text); cmd.Parameters.Add("$i", SqliteType.Text); }
            foreach (var (folder, id, sha) in rows)
            {
                var cmd = isProven(folder, id, sha) ? prove : open;
                (cmd.Parameters["$f"].Value, cmd.Parameters["$i"].Value) = (folder, id);
                if (cmd == open) open.Parameters["$s"].Value = sha;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public RecheckCounts Rechecks => new(Number("SELECT COUNT(*) FROM recheck WHERE state = 'open'"), Number("SELECT COUNT(*) FROM recheck WHERE state = 'gone'"),
        Number("SELECT COUNT(*) FROM recheck WHERE state = 'unreadable'"));

    /// <summary>Those of <see cref="Rechecks"/> that no entry of an earlier version names: they were met without one and could not be read.</summary>
    public RecheckCounts UnknownRechecks => new(Number("SELECT COUNT(*) FROM recheck WHERE state = 'open' AND sha = ''"), Number("SELECT COUNT(*) FROM recheck WHERE state = 'gone' AND sha = ''"),
        Number("SELECT COUNT(*) FROM recheck WHERE state = 'unreadable' AND sha = ''"));

    /// <summary>
    /// How many emails of an import (<paramref name="importId"/>, all of its files and time ranges) may be missing in the archive, because an earlier version did not compare them.
    /// Reads only; what the first run of this version has not looked at yet is not counted.
    /// </summary>
    public static long ReadOpenRechecks(string localDataDir, string importId)
    {
        long open = 0;
        var dir = Path.Combine(localDataDir, "sourcemap");
        if (!Directory.Exists(dir)) return 0;
        var prefix = Path.GetFileNameWithoutExtension(PathFor(localDataDir, importId)) + ".pst-";
        foreach (var path in Directory.EnumerateFiles(dir, "*.db").Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            try
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM recheck WHERE state = 'open' AND sha <> ''";
                open += Convert.ToInt64(cmd.ExecuteScalar());
            }
            catch (SqliteException) { /* a map of an earlier version has no such table */ }
        return open;
    }

    /// <summary>A new pass over the whole mailbox begins.</summary>
    public void BeginRecheckPass()
    {
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE recheck SET seen = 0 WHERE state = 'open'; DELETE FROM meta WHERE key = 'recheckIncomplete';" + NextPass;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private const string NextPass = "INSERT INTO meta (key, value) VALUES ('recheckPass', '1') ON CONFLICT (key) DO UPDATE SET value = CAST(CAST(value AS INTEGER) + 1 AS TEXT);";

    /// <summary>The pass has met this item and is about to open it. An item without an entry (in the trash) gets one, or nobody would know about it when it cannot be read.</summary>
    public void NoteRecheckMet(string folder, string itemId, string? sha)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO recheck (folder, item_id, sha, attempts, state, seen) VALUES ($f, $i, $s, 0, 'open', 1)
            ON CONFLICT (folder, item_id) DO UPDATE SET seen = 1 WHERE state = 'open' AND seen < 1;
            """;
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        cmd.Parameters.AddWithValue("$s", sha ?? "");
        cmd.ExecuteNonQuery();
    }

    /// <summary>An item without an entry was read, and the archive holds it already: nothing is left to do. It is noted, or every look at the mailbox would read it again.</summary>
    public void SettleWithoutEntry(string folder, string itemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE recheck SET state = 'known' WHERE folder = $f AND item_id = $i AND sha = ''";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Everything written so far survives a power failure. Normally the last writes may be missing after one (the file is only a cache); a cursor that is saved next must not be ahead of them.
    /// </summary>
    public void SaveForSure()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous = FULL; INSERT OR REPLACE INTO meta (key, value) VALUES ('recheckSaved', '1'); PRAGMA synchronous = NORMAL;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Something is given up for now, and <see cref="RecheckNextAt"/> says when it is tried again: in the same transaction, because without a date nobody would ever look at it again. A date that is there stays.
    /// </summary>
    private const string SetRetryDate =
        "INSERT OR IGNORE INTO meta (key, value) SELECT 'recheckNextAt', $next WHERE EXISTS (SELECT 1 FROM recheck WHERE state = 'unreadable');";

    /// <summary>The item could not be read again. At the limit it is given up until <paramref name="retryAt"/>: true.</summary>
    public bool NoteRecheckFailed(string folder, string itemId, string? sha, DateTimeOffset retryAt)
    {
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO recheck (folder, item_id, sha, attempts, state, seen) VALUES ($f, $i, $s, 1, 'open', 2)
            ON CONFLICT (folder, item_id) DO UPDATE SET attempts = attempts + 1, seen = 2, state = CASE WHEN attempts + 1 >= {MaxRecheckAttempts} THEN 'unreadable' ELSE state END;
            {SetRetryDate}
            SELECT state = 'unreadable' FROM recheck WHERE folder = $f AND item_id = $i;
            """;
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        cmd.Parameters.AddWithValue("$s", sha ?? "");
        cmd.Parameters.AddWithValue("$next", retryAt.ToUnixTimeSeconds().ToString());
        var givenUp = Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        tx.Commit();
        return givenUp;
    }

    /// <summary>Reading this item again was given up for now, or it was read and is known (<see cref="SettleWithoutEntry"/>).</summary>
    public bool IsGivenUp(string folder, string itemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM recheck WHERE folder = $f AND item_id = $i AND state IN ('unreadable', 'known')";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// The folder of an entry that nobody has compared, for an item whose id is unique in the whole source and that is in <paramref name="folder"/> now. Also a folder that is left out: the item is not
    /// there any more. <paramref name="givenUp"/>: reading it was given up for now.
    /// </summary>
    public string? OldFolderOf(string itemId, string folder, out bool givenUp)
    {
        if (_old is null)
        {
            _old = _connection.CreateCommand();
            _old.CommandText = "SELECT folder, state = 'unreadable' FROM recheck WHERE item_id = $i AND folder <> $f AND sha <> '' ORDER BY state = 'unreadable' DESC LIMIT 1";
            _old.Parameters.Add("$i", SqliteType.Text);
            _old.Parameters.Add("$f", SqliteType.Text);
        }
        (_old.Parameters["$i"].Value, _old.Parameters["$f"].Value) = (itemId, folder);
        using var r = _old.ExecuteReader();
        var found = r.Read();
        givenUp = found && r.GetInt64(1) != 0;
        return found ? r.GetString(0) : null;
    }

    /// <summary>
    /// For items that keep their id when they are moved, and whose content was read in the folder they are in now and is stored for good: what an earlier version has entered under other folders is
    /// settled. Those entries go, they are not marked as proven: when the item comes back there, it is an unknown one and is read.
    /// </summary>
    public void SettleMoved(IReadOnlyList<SourceMapRecord> read)
    {
        if (read.Count == 0) return;
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM map WHERE item_id = $i AND folder IN (SELECT folder FROM recheck WHERE item_id = $i AND folder <> $f AND sha <> '');
            DELETE FROM gone WHERE item_id = $i AND folder IN (SELECT folder FROM recheck WHERE item_id = $i AND folder <> $f AND sha <> '');
            DELETE FROM recheck WHERE item_id = $i AND folder <> $f AND sha <> '';
            """;
        var (f, i) = (cmd.Parameters.Add("$f", SqliteType.Text), cmd.Parameters.Add("$i", SqliteType.Text));
        foreach (var r in read)
        {
            (f.Value, i.Value) = (r.Folder, r.ItemId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// The end of a pass. What it did not meet is gone, but only when the pass was <paramref name="complete"/> (<paramref name="isLeftOut"/>: in a folder that is not read; it waits until it is).
    /// <paramref name="canMove"/>: an item keeps its id when it is moved, so two complete passes in a row must have missed it.
    /// Everything else that is still open has used up one attempt, whatever the reason was, so there is a last pass for every entry. Returns how many are open for the next one.
    /// </summary>
    /// <param name="retryAt">When something is given up now: when it is tried again.</param>
    public long FinishRechecks(Func<string, bool> isLeftOut, bool complete, bool canMove, DateTimeOffset retryAt)
    {
        SetFolders("open", isLeftOut, "leftOut");
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = (!complete ? "" : canMove
            ? "UPDATE recheck SET state = 'gone' WHERE state = 'open' AND seen = -2; UPDATE recheck SET seen = -3 WHERE state = 'open' AND seen = 0;"
            : "UPDATE recheck SET state = 'gone' WHERE state = 'open' AND seen IN (0, -2);") + $"""
            UPDATE recheck SET attempts = attempts + 1, state = CASE WHEN attempts + 1 >= {MaxRecheckAttempts} THEN 'unreadable' ELSE state END WHERE state = 'open' AND seen IN (0, 1, -2);
            UPDATE recheck SET seen = CASE seen WHEN -3 THEN -2 ELSE 0 END WHERE state = 'open';
            DELETE FROM meta WHERE key = 'recheckIncomplete';
            """ + SetRetryDate + NextPass;
        cmd.Parameters.AddWithValue("$next", retryAt.ToUnixTimeSeconds().ToString());
        cmd.ExecuteNonQuery();
        tx.Commit();
        return Number("SELECT COUNT(*) FROM recheck WHERE state = 'open'");
    }

    /// <summary>There are entries to check in folders that are left out now.</summary>
    public bool HasLeftOut => Number("SELECT EXISTS (SELECT 1 FROM recheck WHERE state = 'leftOut')") != 0;

    /// <summary>Nothing is open but what the last pass, a complete one, did not meet: one more look decides about it.</summary>
    public bool OnlyMissedOnce => Number("SELECT COUNT(*) > 0 AND MIN(seen = -2) FROM recheck WHERE state = 'open'") != 0;

    /// <summary>This item is on the list of what must be read again.</summary>
    public bool IsOpen(string folder, string itemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM recheck WHERE folder = $f AND item_id = $i AND state = 'open'";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>What was given up is open again, for one more attempt.</summary>
    public void ReopenUnreadable()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"UPDATE recheck SET state = 'open', attempts = {MaxRecheckAttempts - 1}, seen = -1 WHERE state = 'unreadable'";
        cmd.ExecuteNonQuery();
    }

    /// <summary>At the start of a run: entries in folders that are not read now wait, and those of folders that are read again are open. A pass on its way says nothing about either.</summary>
    public void SortRechecks(Func<string, bool> isLeftOut)
    {
        SetFolders("open", isLeftOut, "leftOut");
        SetFolders("leftOut", f => !isLeftOut(f), "open");
    }

    private void SetFolders(string from, Func<string, bool> which, string to)
    {
        var folders = new List<string>();
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = "SELECT DISTINCT folder FROM recheck WHERE state = $s";
            read.Parameters.AddWithValue("$s", from);
            using var r = read.ExecuteReader();
            while (r.Read()) folders.Add(r.GetString(0));
        }
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE recheck SET state = $t, seen = -1 WHERE state = $s AND folder = $f";
        cmd.Parameters.AddWithValue("$s", from);
        cmd.Parameters.AddWithValue("$t", to);
        var folder = cmd.Parameters.Add("$f", SqliteType.Text);
        foreach (var f in folders.Where(which)) { folder.Value = f; cmd.ExecuteNonQuery(); }
    }

    /// <summary>The source maps of all imports of PST files: file key and the account or import they belong to (both as they are in the file name).</summary>
    public static IReadOnlyList<(string Key, string Account)> Imports(string localDataDir)
    {
        var dir = Path.Combine(localDataDir, "sourcemap");
        return !Directory.Exists(dir) ? [] : Directory.EnumerateFiles(dir, "*.db").Select(f => Path.GetFileNameWithoutExtension(f)!).Select(k => (Key: k, Account: AccountOf(k)))
            .Where(x => x.Key != x.Account).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly System.Text.RegularExpressions.Regex ImportSuffix = new(@"\.pst-[0-9a-f]{8}(-outlook)?(\.r(\d{8})?-(\d{8})?)?$", System.Text.RegularExpressions.RegexOptions.Compiled);
    internal static string AccountOf(string key) => ImportSuffix.Replace(key, "");
    /// <summary>A name as it is used in a file name.</summary>
    internal static string FileNameOf(string key) => string.Concat(key.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public void Dispose()
    {
        _get.Dispose();
        _find?.Dispose();
        _page?.Dispose();
        _old?.Dispose();
        _connection.Dispose();
    }
}
