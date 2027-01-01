using System.Security.Cryptography;
using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

/// <summary>
/// Content fingerprints of archived messages by their hash (&lt;localData&gt;/fingerprints.db), so that a message is not read from the archive again
/// to compare it. A hash always has the same content, so an entry is only out of date when the rule changes (<see cref="ContentPrint.Version"/>): then the file starts empty. It can
/// be deleted at any time. A damaged file is put aside and never stops anything (<see cref="DamagedCopy"/>); without a file the fingerprints stay in memory.
/// </summary>
public sealed class PrintCache : IDisposable
{
    private const int PendingLimit = 500;
    private readonly object _gate = new();
    private readonly string _path;
    private SqliteConnection? _connection;
    private SqliteCommand? _get;
    private readonly Dictionary<string, ContentPrint> _pending = new(StringComparer.Ordinal);
    // Names of .msg properties are long and always the same few hundred: each is stored once, a message holds its number.
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _names = [];

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "fingerprints.db");

    public PrintCache(string localDataDir)
    {
        Directory.CreateDirectory(localDataDir);
        _path = PathFor(localDataDir);
        Guard(() => { Open(); return true; }, false);
    }

    /// <summary>The name under which a damaged file was kept, or null.</summary>
    public string? DamagedCopy { get; private set; }

    /// <summary>
    /// Runs something on the file. Damage: the file is put aside, a new one is made and the action tried once more. When there is no way to use a file, the answer is
    /// <paramref name="without"/>: a fingerprint that is not known is computed again.
    /// </summary>
    private T Guard<T>(Func<T> action, T without)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_connection is null && attempt > 0) Open();
                return action();
            }
            catch (SqliteException ex)
            {
                Close();
                if (attempt > 0 || !DamagedDatabase.Is(ex) || DamagedDatabase.PutAside(_path) is not { } copy) return without;
                DamagedCopy = copy;
            }
        }
    }

    private void Close()
    {
        _get?.Dispose();
        _connection?.Dispose();
        (_get, _connection) = (null, null);
        _names.Clear();
        _numbers.Clear();
    }

    private void Open()
    {
        if (_connection is not null) return;
        _connection = Open(_path);
        _get = _connection.CreateCommand();
        _get.CommandText = "SELECT print, parts, problem, properties, marks, delivered FROM prints WHERE sha = $s";
        _get.Parameters.Add("$s", SqliteType.Blob);
        using var names = _connection.CreateCommand();
        names.CommandText = "SELECT id, name FROM names";
        using var r = names.ExecuteReader();
        while (r.Read()) { _names[r.GetInt32(0)] = r.GetString(1); _numbers[r.GetString(1)] = r.GetInt32(0); }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                """;
            cmd.ExecuteNonQuery();
            if (VersionOf(connection) != ContentPrint.Version)
            {
                // Made by another rule: fingerprints of the two must never be compared.
                cmd.CommandText = $"BEGIN; DROP TABLE IF EXISTS prints; DROP TABLE IF EXISTS names; PRAGMA user_version = {ContentPrint.Version}; COMMIT; VACUUM;";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS prints (sha BLOB NOT NULL PRIMARY KEY, print BLOB, parts BLOB, problem TEXT, properties BLOB, marks TEXT, delivered TEXT) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS names (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
                """;
            cmd.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static int VersionOf(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>False: nothing is known yet.</summary>
    public bool TryGet(string sha256, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ContentPrint? print)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(sha256, out print)) return true;
            if (_connection is null) return false;
            return (print = Guard(() => Read(sha256), null)) is not null;
        }
    }

    private ContentPrint? Read(string sha256)
    {
        _get!.Parameters["$s"].Value = Convert.FromHexString(sha256);
        using var r = _get.ExecuteReader();
        if (!r.Read()) return null;
        var (hash, parts) = ((byte[])r[0], (byte[])r[1]);
        var marks = r.IsDBNull(4) ? null : MailMarks.FromJson(r.GetString(4));
        var delivered = DeliveryAddresses.FromJson(r.IsDBNull(5) ? null : r.GetString(5));
        if (!r.IsDBNull(2)) return ContentPrint.Unreadable(r.GetString(2)) with { Hash = Hex(hash), Marks = marks, DeliveredTo = delivered };
        // Something else than what is written here: as good as not known.
        return hash.Length != 32 || parts.Length * 2 != ContentPrint.PartNames.Count * ContentPrint.PartLength ? null : new ContentPrint(Hex(hash), Hex(parts)) { Properties = Unpack((byte[])r[3]), Marks = marks, DeliveredTo = delivered };
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    /// <summary>Six bytes per property: number of the name, first four bytes of the hash.</summary>
    private byte[] Pack(IReadOnlyDictionary<string, string> properties, SqliteCommand addName)
    {
        var bytes = new byte[properties.Count * 6];
        var at = 0;
        foreach (var (name, hash) in properties)
        {
            if (!_numbers.TryGetValue(name, out var number))
            {
                number = _numbers.Count + 1;
                if (number > ushort.MaxValue) continue;                          // only the report loses a name
                addName.Parameters["$i"].Value = number;
                addName.Parameters["$n"].Value = name;
                addName.ExecuteNonQuery();
                _numbers[name] = number;
                _names[number] = name;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), (ushort)number);
            Convert.FromHexString(hash).CopyTo(bytes, at + 2);
            at += 6;
        }
        return bytes[..at];
    }

    private Dictionary<string, string> Unpack(byte[] bytes)
    {
        var result = new Dictionary<string, string>(bytes.Length / 6, StringComparer.Ordinal);
        for (var at = 0; at + 6 <= bytes.Length; at += 6)
            if (_names.TryGetValue(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at)), out var name)) result[name] = Hex(bytes[(at + 2)..(at + 6)]);
        return result;
    }

    public void Set(string sha256, ContentPrint print)
    {
        lock (_gate)
        {
            _pending[sha256] = print;
            if (_pending.Count >= PendingLimit) Commit();
        }
    }

    public void Commit()
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            if (_connection is null || !Guard(() => { Write(); return true; }, false))
            {
                if (_pending.Count >= PendingLimit * 10) _pending.Clear();       // no file: memory is not unlimited
                return;
            }
            _pending.Clear();
        }
    }

    private void Write()
    {
        using var tx = _connection!.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO prints (sha, print, parts, problem, properties, marks, delivered) VALUES ($s, $p, $t, $e, $o, $m, $d)";
        using var addName = _connection.CreateCommand();
        addName.Transaction = tx;
        addName.CommandText = "INSERT OR IGNORE INTO names (id, name) VALUES ($i, $n)";
        addName.Parameters.Add("$i", SqliteType.Integer);
        addName.Parameters.Add("$n", SqliteType.Text);
        var (e, o) = (cmd.Parameters.Add("$e", SqliteType.Text), cmd.Parameters.Add("$o", SqliteType.Blob));
        var (m, d) = (cmd.Parameters.Add("$m", SqliteType.Text), cmd.Parameters.Add("$d", SqliteType.Text));
        var (s, p, t) = (cmd.Parameters.Add("$s", SqliteType.Blob), cmd.Parameters.Add("$p", SqliteType.Blob), cmd.Parameters.Add("$t", SqliteType.Blob));
        foreach (var (sha, print) in _pending)
        {
            s.Value = Convert.FromHexString(sha);
            p.Value = Convert.FromHexString(print.Hash);
            t.Value = Convert.FromHexString(print.Parts);
            e.Value = (object?)print.Problem ?? DBNull.Value;
            o.Value = Pack(print.Properties, addName);
            m.Value = (object?)print.Marks?.ToJson() ?? DBNull.Value;
            d.Value = (object?)DeliveryAddresses.ToJson(print.DeliveredTo) ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// The fingerprint of an archived message, read from the archive if it is not known yet. The bytes are checked against the hash on the way: a
    /// damaged copy has none. Throws when the message cannot be read right now.
    /// </summary>
    public async Task<ContentPrint> GetOrReadAsync(IArchiveStore store, IMessageComparer comparer, string sha256, MessageFormat format, CancellationToken ct)
    {
        if (TryGet(sha256, out var known)) return known;
        await using var stream = await store.OpenAsync(sha256, ct).ConfigureAwait(false);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (hash != sha256) return ContentPrint.Unreadable("damaged");   // not remembered: another location may have an intact copy
        stream.Position = 0;
        var print = comparer.Print(stream, format);
        Set(sha256, print);
        return print;
    }

    public void Dispose()
    {
        try { Commit(); }
        finally { lock (_gate) Close(); }
    }
}
