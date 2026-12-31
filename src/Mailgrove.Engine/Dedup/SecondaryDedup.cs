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
/// The keys belong to one archive (<see cref="ArchiveId"/>): after a replaced archive the old ones do not hide a mail, and they are right again
/// when the old archive comes back. Keys without an archive (older versions, a restore) are looked up as well.
/// These keys name the account and stay valid for it. Copies from other accounts are found by the Message-ID in the search index, and where the
/// parser can compare contents, no candidate counts without that comparison (<see cref="RunDedup"/>).
/// The table <c>hidden</c> says which copy stands for a duplicate that was hidden (<see cref="ArchiveDeduplicator"/>).
/// Both keys are recorded for every archived message, only one is looked up. A hit is accepted by the runner only if the hash is still in
/// the search index (a tombstoned or lost message is stored again). Local state in &lt;localData&gt;/dedup.db: a cache, filled by every
/// run and, after a restore, from the journal. A damaged file is put aside (<see cref="DamagedCopy"/>); what is hidden then comes from the journal again (<see cref="KnowsHidden"/>).
/// </summary>
public sealed class SecondaryDedup : IDisposable
{
    private const int PendingLimit = 500;

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _get;
    private readonly Dictionary<string, (string Sha, bool Replace)> _pending = new(StringComparer.Ordinal);   // key text without the archive
    private bool? _hasKeys;

    public string FilePath { get; }

    /// <summary>The archive the recorded hashes are in; null = not known (yet).</summary>
    public string? ArchiveId { get; set; }

    /// <summary>For a run: the first flush creates the archive, so what is recorded before is written once <see cref="ArchiveId"/> is known (or at the end).</summary>
    public bool WaitsForArchiveId { get; init; }

    private byte[] KeyOf(string text) => Hash(ArchiveId is null ? text : $"a|{ArchiveId}|{text}");

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "dedup.db");

    public SecondaryDedup(string localDataDir)
    {
        Directory.CreateDirectory(localDataDir);
        FilePath = PathFor(localDataDir);
        try
        {
            _connection = Open(FilePath);
        }
        catch (SqliteException ex) when (DamagedDatabase.Is(ex))
        {
            DamagedCopy = DamagedDatabase.PutAside(FilePath);
            if (DamagedCopy is null) throw;
            _connection = Open(FilePath);
        }
        _get = _connection.CreateCommand();
        _get.CommandText = "SELECT sha FROM keys WHERE key = $k";
        _get.Parameters.Add("$k", SqliteType.Blob);
    }

    /// <summary>The name under which a damaged file was kept, or null.</summary>
    public string? DamagedCopy { get; }

    /// <summary>
    /// The table of hidden duplicates is complete. A new file does not know them: without them a hidden duplicate would be shown again when it is read again, and a copy that stands for
    /// others would not be recognised before deleting.
    /// </summary>
    public bool KnowsHidden
    {
        get
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM meta WHERE key = 'hidden'";
            return cmd.ExecuteScalar() is not null;
        }
    }

    /// <summary>Replaces the table of hidden duplicates by what the journal says.</summary>
    public void ReplaceHidden(IEnumerable<(string Sha, string? Survivor)> duplicates)
    {
        ClearHidden();
        SetHidden(duplicates);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ('hidden', '1')";
        cmd.ExecuteNonQuery();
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
            // Two entries per email, so this takes a moment only. Damage that shows up in the middle of a run would come too late.
            cmd.CommandText = "PRAGMA quick_check(1)";
            if (cmd.ExecuteScalar() as string != "ok") throw new SqliteException("damaged", 11);
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS keys (
                    key BLOB NOT NULL PRIMARY KEY,
                    sha TEXT NOT NULL) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS hidden (
                    sha TEXT NOT NULL PRIMARY KEY,
                    survivor TEXT NOT NULL) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_hidden_survivor ON hidden(survivor);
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
            Commit(evenWithoutArchive: true);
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
    private static string? HeaderText(MessageEnvelope e, long seconds)
    {
        var from = Collapse(e.From);
        var subject = Collapse(e.Subject);
        if (from.Length == 0 && subject.Length == 0) return null;
        var to = string.Join(',', (e.To ?? []).Select(Collapse).Where(t => t.Length > 0).OrderBy(t => t, StringComparer.Ordinal));
        return $"h|{e.AccountId}|{from}|{to}|{seconds}|{subject}";
    }

    private static IReadOnlyList<string> TextsToRecord(MessageEnvelope e, long size)
    {
        var keys = new List<string>(2);
        if (e.Date is not { } date) return keys;
        var seconds = date.ToUnixTimeSeconds();
        if (!string.IsNullOrWhiteSpace(e.MessageIdHeader)) keys.Add(MidText(e, seconds, SizeClass(size)));
        if (HeaderText(e, seconds) is { } h) keys.Add(h);
        return keys;
    }

    /// <summary>
    /// The archive hash a message is already stored under, judged by Message-ID + date + size class + account, or null. Does not check
    /// the index. A message without Message-ID never matches here: a header-only fingerprint is too weak to merge two messages
    /// (see <see cref="FindWeak"/>).
    /// </summary>
    public string? Find(MessageEnvelope e, long size) => FindAll(e, size).FirstOrDefault();

    /// <summary>All candidates, best first: those of this archive, then those without an archive. The caller asks which one the archive holds.</summary>
    public IReadOnlyList<string> FindAll(MessageEnvelope e, long size)
    {
        if (e.Date is not { } date || string.IsNullOrWhiteSpace(e.MessageIdHeader)) return [];
        var seconds = date.ToUnixTimeSeconds();
        var cls = SizeClass(size);
        var texts = new[] { cls, cls - 1, cls + 1 }.Where(c => c >= 0).Select(c => MidText(e, seconds, c)).ToList();   // exact class first, then the neighbours
        return texts.SelectMany(Lookup).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A candidate for a message without Message-ID: the hash of an archived message with the same normalized headers (From, To, Date,
    /// Subject), or null. This is a hint for the report only. Two different messages can share these headers, so the caller must keep both.
    /// </summary>
    public string? FindWeak(MessageEnvelope e, long size)
    {
        if (e.Date is not { } date || !string.IsNullOrWhiteSpace(e.MessageIdHeader)) return null;
        return HeaderText(e, date.ToUnixTimeSeconds()) is { } key ? Lookup(key).FirstOrDefault() : null;
    }

    private IEnumerable<string> Lookup(string text)
    {
        if (_pending.TryGetValue(text, out var pending)) yield return pending.Sha;
        if (ArchiveId is not null && Stored(KeyOf(text)) is { } own) yield return own;
        if (Stored(Hash(text)) is { } any) yield return any;
    }

    private string? Stored(byte[] key)
    {
        _get.Parameters["$k"].Value = key;
        return _get.ExecuteScalar() as string;
    }

    /// <summary>
    /// Remembers the fingerprints of a message that is archived under <paramref name="sha"/>. The first hash recorded for a key wins, unless
    /// <paramref name="replace"/> says that the archive does not hold that one (any more).
    /// </summary>
    public void Record(MessageEnvelope e, long size, string sha, bool replace = false)
    {
        foreach (var key in TextsToRecord(e, size))
            if (replace || !_pending.ContainsKey(key)) _pending[key] = (sha, replace);
        if (_pending.Count >= PendingLimit) Commit();
    }

    // ---- hidden duplicates

    /// <summary>The copy that stands for this hidden duplicate, or null when the hash is no hidden duplicate.</summary>
    public string? SurvivorOf(string sha)
    {
        string? found = null;
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT survivor FROM hidden WHERE sha = $s";
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        // The copy that stayed may have been hidden by a later run itself. The limit ends a circle, which a damaged file could hold.
        for (var steps = 0; steps < 20; steps++)
        {
            s.Value = found ?? sha;
            if (cmd.ExecuteScalar() is not string next) return found == sha ? null : found;
            found = next;
        }
        return null;
    }

    /// <summary>This copy stands for at least one hidden duplicate.</summary>
    public bool StandsForOthers(string sha)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM hidden WHERE survivor = $s LIMIT 1";
        cmd.Parameters.AddWithValue("$s", sha);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Records hidden duplicates (survivor given) and duplicates that are shown again (survivor null).</summary>
    public void SetHidden(IEnumerable<(string Sha, string? Survivor)> duplicates)
    {
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        var v = cmd.Parameters.Add("$v", SqliteType.Text);
        foreach (var (sha, survivor) in duplicates)
        {
            cmd.CommandText = survivor is null ? "DELETE FROM hidden WHERE sha = $s" : "INSERT OR REPLACE INTO hidden (sha, survivor) VALUES ($s, $v)";
            s.Value = sha;
            v.Value = (object?)survivor ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Everything this PC takes for hidden.</summary>
    public IReadOnlyList<string> HiddenHere()
    {
        var list = new List<string>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT sha FROM hidden";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>Forgets all hidden duplicates; the caller then records what the journal says.</summary>
    public void ClearHidden()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM hidden";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Lets every key that names a hidden duplicate name the copy that stays. One pass over the table.</summary>
    public void PointKeysToSurvivors()
    {
        Commit(evenWithoutArchive: true);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE keys SET sha = (SELECT survivor FROM hidden h WHERE h.sha = keys.sha) WHERE sha IN (SELECT sha FROM hidden)";
        cmd.ExecuteNonQuery();
    }

    public void Commit() => Commit(evenWithoutArchive: !WaitsForArchiveId);

    private void Commit(bool evenWithoutArchive)
    {
        if (_pending.Count == 0 || ArchiveId is null && !evenWithoutArchive) return;
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        const string insert = "INSERT OR IGNORE INTO keys (key, sha) VALUES ($k, $s)", replace = "INSERT OR REPLACE INTO keys (key, sha) VALUES ($k, $s)";
        cmd.CommandText = insert;
        var k = cmd.Parameters.Add("$k", SqliteType.Blob);
        var s = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var (text, entry) in _pending.OrderBy(p => p.Value.Replace))
        {
            if (entry.Replace) cmd.CommandText = replace;
            k.Value = KeyOf(text);
            s.Value = entry.Sha;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        _pending.Clear();
        _hasKeys = true;
    }

    public void Dispose()
    {
        try { Commit(evenWithoutArchive: true); }
        finally
        {
            _get.Dispose();
            _connection.Dispose();
        }
    }
}
