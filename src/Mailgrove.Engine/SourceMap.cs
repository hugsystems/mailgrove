using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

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

    public string FilePath { get; }

    public SourceMap(string localDataDir, string key)
    {
        var dir = Path.Combine(localDataDir, "sourcemap");
        Directory.CreateDirectory(dir);
        var safe = string.Concat(key.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        FilePath = Path.Combine(dir, safe + ".db");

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
        cmd.CommandText = "DELETE FROM map; DELETE FROM meta;";
        cmd.ExecuteNonQuery();
        tx.Commit();
        ArchiveId = null;
        return Task.CompletedTask;
    }

    /// <summary>Forgets one item: it counts as unknown and is archived again by the next delete pass.</summary>
    public Task RemoveAsync(string folder, string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM map WHERE folder = $f AND item_id = $i";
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
        using var reader = _get.ExecuteReader();
        if (!reader.Read()) return Task.FromResult<SourceMapEntry?>(null);
        DateTimeOffset? date = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
        return Task.FromResult<SourceMapEntry?>(new SourceMapEntry(reader.GetString(0), date));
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
            ON CONFLICT (folder, item_id) DO UPDATE SET sha = excluded.sha, date = excluded.date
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
        _connection.Dispose();
    }
}
