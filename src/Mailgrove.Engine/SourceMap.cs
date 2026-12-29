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

/// <summary>One source item and the archive hash of its content.</summary>
public sealed record SourceMapRecord(string Folder, string ItemId, string Sha256, DateTimeOffset? Date);

public sealed record SourceMapEntry(string Sha256, DateTimeOffset? Date);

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
    private SqliteCommand? _find;

    public string FilePath { get; }

    public SourceMap(string localDataDir, string key)
    {
        Directory.CreateDirectory(Path.Combine(localDataDir, "sourcemap"));
        FilePath = PathFor(localDataDir, key);

        try
        {
            _connection = Open(FilePath);
        }
        catch (SqliteException)
        {
            // Not a database / corrupt: it is only a cache, start over.
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(FilePath + suffix); } catch (IOException) { }
            _connection = Open(FilePath);
        }

        _get = _connection.CreateCommand();
        _get.CommandText = "SELECT sha, date FROM map WHERE folder = $f AND item_id = $i";
        _get.Parameters.Add("$f", SqliteType.Text);
        _get.Parameters.Add("$i", SqliteType.Text);

        using var meta = _connection.CreateCommand();
        meta.CommandText = "SELECT value FROM meta WHERE key = 'archiveId'";
        ArchiveId = meta.ExecuteScalar() as string;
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

    /// <summary>Removes all entries and the archive binding.</summary>
    public Task ClearAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM map; DELETE FROM gone; DELETE FROM meta;";
        cmd.ExecuteNonQuery();
        tx.Commit();
        ArchiveId = null;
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

    private static string PathFor(string localDataDir, string key) =>
        Path.Combine(localDataDir, "sourcemap", string.Concat(key.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".db");

    /// <summary>Forgets one item: it counts as unknown and is archived again by the next delete pass.</summary>
    public Task RemoveAsync(string folder, string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM map WHERE folder = $f AND item_id = $i; DELETE FROM gone WHERE folder = $f AND item_id = $i;";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$i", itemId);
        cmd.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,   // release the file handle on Dispose
        }.ToString());
        connection.Open();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS map (
                    folder  TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    sha     TEXT NOT NULL,
                    date    INTEGER,
                    PRIMARY KEY (folder, item_id)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS gone (
                    folder  TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    PRIMARY KEY (folder, item_id)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT NOT NULL PRIMARY KEY,
                    value TEXT NOT NULL) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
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
        return new SourceMapEntry(reader.GetString(0), date);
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
            _find.CommandText = """
                WITH RECURSIVE f(folder) AS (
                    SELECT MIN(folder) FROM map
                    UNION ALL
                    SELECT (SELECT MIN(folder) FROM map WHERE folder > f.folder) FROM f WHERE f.folder IS NOT NULL)
                SELECT m.sha, m.date FROM f CROSS JOIN map m ON m.folder = f.folder AND m.item_id = $i LIMIT 1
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
            INSERT INTO map (folder, item_id, sha, date) VALUES ($f, $i, $s, $d)
            ON CONFLICT (folder, item_id) DO UPDATE SET sha = excluded.sha, date = excluded.date;
            DELETE FROM gone WHERE folder = $f AND item_id = $i;
            """;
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
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _get.Dispose();
        _find?.Dispose();
        _connection.Dispose();
    }
}
