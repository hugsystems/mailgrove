using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

/// <summary>
/// Secondary dedup for every source (RC1). The archive identity is the hash of the raw bytes. IMAP .eml bytes are stable, so the hash
/// catches a mail that is read again after the cursors were lost. An Outlook .msg export is not byte-stable (the same item exported
/// twice differs), so a re-read would store a second copy. This table maps a stable fingerprint of the message to the hash that is already
/// in the archive:
/// <list type="bullet">
/// <item><b>With Message-ID:</b> account + Message-ID + date + size class.</item>
/// <item><b>Without Message-ID:</b> account + normalized header hash (From, To, Date, Subject).</item>
/// </list>
/// Both keys are recorded for every archived message, only one is looked up. A hit is accepted by the runner only if the hash is still in
/// the search index (a tombstoned or lost message is stored again). Local state in &lt;localData&gt;/dedup.db: a cache, filled by every
/// run and, after a restore, from the journal. A damaged file is recreated.
/// </summary>
public sealed class SecondaryDedup : IDisposable
{
    private const int PendingLimit = 500;

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _get;
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private bool? _hasKeys;

    public string FilePath { get; }

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "dedup.db");

    public SecondaryDedup(string localDataDir)
    {
        Directory.CreateDirectory(localDataDir);
        FilePath = PathFor(localDataDir);
        try
        {
            _connection = Open(FilePath);
        }
        catch (SqliteException)
        {
            DeleteFiles(FilePath);   // not a database / corrupt: it is only a cache
            _connection = Open(FilePath);
        }
        _get = _connection.CreateCommand();
        _get.CommandText = "SELECT sha FROM keys WHERE key = $k";
        _get.Parameters.Add("$k", SqliteType.Blob);
    }

    private static void DeleteFiles(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Removes the file (after a restore that replaces the local state).</summary>
    public static void Delete(string localDataDir) => DeleteFiles(PathFor(localDataDir));

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        connection.Open();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS keys (
                    key BLOB NOT NULL PRIMARY KEY,
                    sha TEXT NOT NULL) WITHOUT ROWID;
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

    /// <summary>The table holds at least one key. Without keys there is nothing to find and the runner skips the lookup.</summary>
    public bool HasKeys
    {
        get
        {
            if (_pending.Count > 0) return true;
            if (_hasKeys is true) return true;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM keys LIMIT 1";
            _hasKeys = cmd.ExecuteScalar() is not null;
            return _hasKeys.Value;
        }
    }

    public long Count
    {
        get
        {
            Commit();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM keys";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    // ---- keys

    /// <summary>Size class: the binary logarithm, rounded. The lookup also tries the neighbouring classes (a size near a class border).</summary>
    public static int SizeClass(long size) => size <= 1 ? 0 : (int)Math.Round(Math.Log2(size));

    private static string BareId(string id) => id.Trim().Trim('<', '>').Trim().ToLowerInvariant();

    private static string Collapse(string? text) =>
        string.Join(' ', (text ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text))[..16];

    private static string MidText(MessageEnvelope e, long seconds, int sizeClass) =>
        $"m|{e.AccountId}|{BareId(e.MessageIdHeader!)}|{seconds}|{sizeClass}";

    /// <summary>The header key, or null when From and Subject are both empty (too weak to tell mails apart).</summary>
    private static byte[]? HeaderKey(MessageEnvelope e, long seconds)
    {
        var from = Collapse(e.From);
        var subject = Collapse(e.Subject);
        if (from.Length == 0 && subject.Length == 0) return null;
        var to = string.Join(',', (e.To ?? []).Select(Collapse).Where(t => t.Length > 0).OrderBy(t => t, StringComparer.Ordinal));
        return Hash($"h|{e.AccountId}|{from}|{to}|{seconds}|{subject}");
    }

    public static IReadOnlyList<byte[]> KeysToRecord(MessageEnvelope e, long size)
    {
        var keys = new List<byte[]>(2);
        if (e.Date is not { } date) return keys;
        var seconds = date.ToUnixTimeSeconds();
        if (!string.IsNullOrWhiteSpace(e.MessageIdHeader)) keys.Add(Hash(MidText(e, seconds, SizeClass(size))));
        if (HeaderKey(e, seconds) is { } h) keys.Add(h);
        return keys;
    }

    /// <summary>
    /// The archive hash a message is already stored under, judged by Message-ID + date + size class + account, or null. Does not check
    /// the index. A message without Message-ID never matches here: a header-only fingerprint is too weak to merge two messages
    /// (see <see cref="FindWeak"/>).
    /// </summary>
    public string? Find(MessageEnvelope e, long size)
    {
        if (e.Date is not { } date || string.IsNullOrWhiteSpace(e.MessageIdHeader)) return null;
        var seconds = date.ToUnixTimeSeconds();
        var cls = SizeClass(size);
        foreach (var c in new[] { cls, cls - 1, cls + 1 })   // exact class first, then the neighbours
            if (c >= 0 && Lookup(Hash(MidText(e, seconds, c))) is { } sha) return sha;
        return null;
    }

    /// <summary>
    /// A candidate for a message without Message-ID: the hash of an archived message with the same normalized headers (From, To, Date,
    /// Subject), or null. This is a hint for the report only. Two different messages can share these headers, so the caller must keep both.
    /// </summary>
    public string? FindWeak(MessageEnvelope e, long size)
    {
        if (e.Date is not { } date || !string.IsNullOrWhiteSpace(e.MessageIdHeader)) return null;
        return HeaderKey(e, date.ToUnixTimeSeconds()) is { } key ? Lookup(key) : null;
    }

    private string? Lookup(byte[] key)
    {
        if (_pending.TryGetValue(Convert.ToHexString(key), out var pending)) return pending;
        _get.Parameters["$k"].Value = key;
        return _get.ExecuteScalar() as string;
    }

    /// <summary>Remembers the fingerprints of a message that is archived under <paramref name="sha"/>. The first hash recorded for a key wins.</summary>
    public void Record(MessageEnvelope e, long size, string sha)
    {
        foreach (var key in KeysToRecord(e, size)) _pending.TryAdd(Convert.ToHexString(key), sha);
        if (_pending.Count >= PendingLimit) Commit();
    }

    public void Commit()
    {
        if (_pending.Count == 0) return;
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO keys (key, sha) VALUES ($k, $s)";
        var k = cmd.Parameters.Add("$k", SqliteType.Blob);
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var (hex, sha) in _pending)
        {
            k.Value = Convert.FromHexString(hex);
            s.Value = sha;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        _pending.Clear();
        _hasKeys = true;
    }

    public void Dispose()
    {
        try { Commit(); }
        finally
        {
            _get.Dispose();
            _connection.Dispose();
        }
    }
}
