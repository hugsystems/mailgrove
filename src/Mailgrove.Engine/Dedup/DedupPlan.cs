using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

/// <summary>One message of the plan. <paramref name="Id"/> is only a number in this plan. <paramref name="ArchivedAt"/> is the same in every location, and so is the choice that follows from it.</summary>
internal sealed record PlanMail(long Id, string Sha256, MessageFormat Format, long Size, string Subject, string From, DateTimeOffset? Date, DateTimeOffset ArchivedAt,
    bool HasMessageId, string PackId, string? Survivor);

/// <summary>An address a copy was delivered to, noted for a place. <paramref name="From"/>: a deduplication has moved it here from this hidden copy. Null: it was read from the mailbox.</summary>
internal sealed record PlanAddress(string Address, DuplicateMark? From);

/// <summary>A place of a message, its envelope with all addresses that are noted for it (<see cref="Addresses"/>). <paramref name="Mark"/>: it came from a deduplication, which moved it here from the hidden copy.</summary>
/// <param name="Noted">The last note about flag and categories that was read from the mailbox. Null: none, so the marks in the file count.</param>
/// <param name="Got">A later note that a deduplication has moved here from a hidden copy, named by <paramref name="GotFrom"/>.</param>
internal sealed record PlanPlace(MessageEnvelope Envelope, DuplicateMark? Mark, MailMarks? Noted = null, MailMarks? Got = null, DuplicateMark? GotFrom = null)
{
    public string Key => Envelope.AccountId + "\n" + Envelope.FolderPath;
    public MailMarks? Marks => Got ?? Noted;
    public IReadOnlyList<PlanAddress> Addresses { get; private init; } = [];
    public PlanPlace With(IEnumerable<PlanAddress> addresses)
    {
        var all = addresses.DistinctBy(a => (a.Address.ToUpperInvariant(), a.From)).ToList();
        return this with { Addresses = all, Envelope = Envelope with { DeliveredTo = DeliveryAddresses.Union(all.Select(a => a.Address)) } };
    }

    /// <summary>The located lines that say the same as this place: usually one. A note or an address has a line of its own when it came from somewhere else than the place, so that an undo can still tell the two apart.</summary>
    public IEnumerable<JournalEvent> ToEvents(string sha256, DateTimeOffset at, string? reason)
    {
        JournalEvent Line(string? why, MailMarks? marks, IEnumerable<PlanAddress>? addresses = null) => new()
        {
            Type = JournalEventType.Located, Timestamp = at, Sha256 = sha256, Envelope = Envelope with { DeliveredTo = DeliveryAddresses.Union(addresses?.Select(a => a.Address)) }, Reason = why, Marks = marks,
        };
        var together = Mark is null ? Noted : GotFrom == Mark && Noted is null ? Got : null;
        yield return Line(reason, together, Addresses.Where(a => a.From == Mark));
        if (Noted is not null && !ReferenceEquals(together, Noted)) yield return Line(null, Noted);
        if (Got is not null && !ReferenceEquals(together, Got)) yield return Line(GotFrom!.ToString(), Got);
        foreach (var from in Addresses.Where(a => a.From != Mark).GroupBy(a => a.From)) yield return Line(from.Key?.ToString(), null, from);
    }
}

/// <summary>
/// What the journal says about every message, as a temporary database on the local disk: several hundred thousand messages with their places do not
/// have to fit in memory. Made anew for every run and deleted with it; nothing depends on it afterwards.
/// </summary>
internal sealed class DedupPlan : IDisposable
{
    private readonly string _path;
    private readonly SqliteConnection _connection;
    private SqliteTransaction? _tx;

    /// <param name="name">Another file for a second plan at the same time.</param>
    public DedupPlan(string localDataDir, string name = "dedup-plan.db")
    {
        _path = Path.Combine(localDataDir, name);
        Directory.CreateDirectory(localDataDir);
        DeleteFiles();
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        _connection.Open();
        Run("""
            PRAGMA journal_mode = OFF;
            PRAGMA synchronous = OFF;
            CREATE TABLE mail (id INTEGER PRIMARY KEY, sha TEXT NOT NULL UNIQUE, format INTEGER NOT NULL, date INTEGER, subject TEXT NOT NULL, sender TEXT NOT NULL,
                grp BLOB, has_id INTEGER NOT NULL, pack TEXT NOT NULL, size INTEGER NOT NULL, archived INTEGER NOT NULL,
                hidden INTEGER NOT NULL DEFAULT 0, run TEXT, survivor TEXT);
            CREATE TABLE place (mail INTEGER NOT NULL, old INTEGER NOT NULL, account TEXT NOT NULL, folder TEXT NOT NULL, envelope TEXT NOT NULL, mark TEXT, noted TEXT, got TEXT, got_mark TEXT, delivered TEXT,
                PRIMARY KEY (mail, old, account, folder)) WITHOUT ROWID;
            CREATE INDEX ix_survivor ON mail (survivor) WHERE survivor IS NOT NULL;
            CREATE TABLE print (mail INTEGER PRIMARY KEY, hash TEXT NOT NULL, parts TEXT NOT NULL, problem TEXT);
            CREATE TABLE pair (dup INTEGER PRIMARY KEY, keep INTEGER NOT NULL);
            """);
    }

    private void DeleteFiles()
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            try { File.Delete(_path + suffix); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _tx?.Dispose();
        foreach (var c in _commands.Values) c.Dispose();
        _connection.Dispose();
        DeleteFiles();
    }

    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);

    private SqliteCommand Command(string sql, params object?[] values)
    {
        if (!_commands.TryGetValue(sql, out var cmd))
        {
            _commands[sql] = cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            for (var i = 0; i < values.Length; i++) cmd.Parameters.Add(new SqliteParameter("$" + (i + 1), null));
        }
        cmd.Transaction = _tx;
        for (var i = 0; i < values.Length; i++) cmd.Parameters[i].Value = values[i] ?? DBNull.Value;
        return cmd;
    }

    private void Run(string sql, params object?[] values) => Command(sql, values).ExecuteNonQuery();
    private long Number(string sql, params object?[] values) => Convert.ToInt64(Command(sql, values).ExecuteScalar() ?? 0L);

    /// <summary>Everything until <see cref="Commit"/> is one transaction (much faster than one per statement).</summary>
    public void Begin() => _tx = _connection.BeginTransaction();
    public void Commit() { _tx?.Commit(); _tx?.Dispose(); _tx = null; }

    // ------------------------------------------------------------------ reading the journal

    /// <summary>Messages that may be the same share this key: the Message-ID, or without one the sender, second and subject.</summary>
    private static byte[]? GroupOf(MessageEnvelope e)
    {
        string text;
        if (!string.IsNullOrWhiteSpace(e.MessageIdHeader)) text = "m|" + e.MessageIdHeader.Trim().Trim('<', '>').Trim();
        else if (e.Date is { } date && (e.From.Length > 0 || e.Subject.Length > 0))
            text = $"h|{date.ToUnixTimeSeconds()}|{e.From.Trim().ToLowerInvariant()}|{e.Subject.Trim()}";
        else return null;
        return SHA256.HashData(Encoding.UTF8.GetBytes(text))[..16];
    }

    public void Add(JournalEvent ev)
    {
        var id = Command("SELECT id FROM mail WHERE sha = $1", ev.Sha256).ExecuteScalar() as long?;
        if (ev.Type == JournalEventType.Tombstoned)
        {
            if (id is null) return;
            var mark = DuplicateMark.Parse(ev.Reason);
            // Hidden a second time (by another PC): the places it had when it was hidden first are still the ones to give back.
            if (Command("SELECT 1 FROM place WHERE mail = $1 AND old = 0 LIMIT 1", id).ExecuteScalar() is not null)
            {
                Run("DELETE FROM place WHERE mail = $1 AND old = 1", id);
                Run("UPDATE place SET old = 1 WHERE mail = $1", id);
            }
            Run("UPDATE mail SET hidden = 1, run = $2, survivor = $3 WHERE id = $1", id, mark?.RunId, mark?.Sha256);
            return;
        }
        if (ev.Envelope is not { } e) return;
        if (id is null)
        {
            if (ev.Type != JournalEventType.Added) return;   // a place of a message this journal has no pack for
            Run("INSERT INTO mail (sha, format, date, subject, sender, grp, has_id, pack, size, archived) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                ev.Sha256, (long)e.Format, e.Date?.UtcTicks, e.Subject, e.From, GroupOf(e), string.IsNullOrWhiteSpace(e.MessageIdHeader) ? 0L : 1L, ev.PackId ?? "", e.Size ?? 0, ev.Timestamp.UtcTicks);
            id = Number("SELECT last_insert_rowid()");
        }
        else
        {
            Run("DELETE FROM place WHERE mail = $1 AND old = 1", id);
            Run("UPDATE mail SET hidden = 0, run = NULL, survivor = NULL WHERE id = $1 AND hidden = 1", id);
            // Stored again after a loss: a location that has only one of the two lines must still come to the same choice where it can.
            if (ev.Type == JournalEventType.Added && ev.PackId is not null) Run("UPDATE mail SET pack = $2, archived = MIN(archived, $3) WHERE id = $1", id, ev.PackId, ev.Timestamp.UtcTicks);
        }
        var from = DuplicateMark.Parse(ev.Reason);
        AddPlace(id.Value, e, from);
        if (ev.Marks is { } marks) Note(id.Value, e, marks, from);
    }

    /// <summary>The marks of a place. One that was read from the mailbox stands for itself; one that came from a hidden copy (<paramref name="from"/>) can be taken back.</summary>
    public void Note(long mail, MessageEnvelope e, MailMarks marks, DuplicateMark? from) =>
        Run(from is null ? "UPDATE place SET noted = $4, got = NULL, got_mark = NULL WHERE mail = $1 AND old = 0 AND account = $2 AND folder = $3 AND $5 IS NULL"
            : "UPDATE place SET got = $4, got_mark = $5 WHERE mail = $1 AND old = 0 AND account = $2 AND folder = $3", mail, e.AccountId, e.FolderPath, marks.ToJson(), from?.ToString());

    /// <summary>A place the message does not have yet, and the addresses in the envelope for one it has or has not: they add up.</summary>
    public void AddPlace(long mail, MessageEnvelope e, DuplicateMark? mark)
    {
        Run("INSERT OR IGNORE INTO place (mail, old, account, folder, envelope, mark) VALUES ($1, 0, $2, $3, $4, $5)", mail, e.AccountId, e.FolderPath,
            JsonSerializer.Serialize(e with { DeliveredTo = null }, SettingsService.CompactJsonOptions), mark?.ToString());
        if (e.DeliveredTo is { Count: > 0 } addresses) AddAddresses(mail, e, addresses.Select(a => new PlanAddress(a, mark)));
    }

    private void AddAddresses(long mail, MessageEnvelope e, IEnumerable<PlanAddress> more)
    {
        var known = AddressesOf(Command("SELECT delivered FROM place WHERE mail = $1 AND old = 0 AND account = $2 AND folder = $3", mail, e.AccountId, e.FolderPath).ExecuteScalar() as string);
        var all = known.Concat(more).DistinctBy(a => (a.Address.ToUpperInvariant(), a.From)).Select(a => new[] { a.Address, a.From?.ToString() });
        Run("UPDATE place SET delivered = $4 WHERE mail = $1 AND old = 0 AND account = $2 AND folder = $3", mail, e.AccountId, e.FolderPath, JsonSerializer.Serialize(all));
    }

    private static List<PlanAddress> AddressesOf(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<string?[][]>(json)!.Select(a => new PlanAddress(a[0]!, DuplicateMark.Parse(a[1]))).ToList();

    // ------------------------------------------------------------------ questions

    public long VisibleCount => Number("SELECT COUNT(*) FROM mail WHERE hidden = 0");

    public IReadOnlyList<string> UnknownSources(IReadOnlyList<string> sources) =>
        sources.Where(s => Command("SELECT 1 FROM place WHERE account = $1 LIMIT 1", s).ExecuteScalar() is null).ToList();

    private const string MailColumns = "m.id, m.sha, m.format, m.size, m.subject, m.sender, m.date, m.archived, m.has_id, m.pack, m.survivor";

    private static PlanMail ReadMail(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), (MessageFormat)r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetString(5),
        r.IsDBNull(6) ? null : new DateTimeOffset(r.GetInt64(6), TimeSpan.Zero), new DateTimeOffset(r.GetInt64(7), TimeSpan.Zero), r.GetInt64(8) != 0, r.GetString(9),
        r.IsDBNull(10) ? null : r.GetString(10));

    private List<T> List<T>(Func<SqliteDataReader, T> read, string sql, params object?[] values)
    {
        using var r = Command(sql, values).ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(read(r));
        return list;
    }

    public PlanMail Mail(long id) => List(ReadMail, $"SELECT {MailColumns} FROM mail m WHERE m.id = $1", id)[0];
    public PlanMail? Mail(string sha256) => List(ReadMail, $"SELECT {MailColumns} FROM mail m WHERE m.sha = $1", sha256).FirstOrDefault();
    public bool IsVisible(string sha256) => Command("SELECT 1 FROM mail WHERE sha = $1 AND hidden = 0", sha256).ExecuteScalar() is not null;

    private static string? Text(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetString(column);

    /// <summary>The places of a message; <paramref name="beforeHidden"/>: those it had when it was hidden.</summary>
    public IReadOnlyList<PlanPlace> Places(long mail, bool beforeHidden = false) =>
        List(r => new PlanPlace(JsonSerializer.Deserialize<MessageEnvelope>(r.GetString(0), SettingsService.JsonOptions)!, DuplicateMark.Parse(Text(r, 1)),
                MailMarks.FromJson(Text(r, 2)), MailMarks.FromJson(Text(r, 3)), DuplicateMark.Parse(Text(r, 4))) is var place && Text(r, 5) is { } delivered ? place.With(AddressesOf(delivered)) : place,
            "SELECT envelope, mark, noted, got, got_mark, delivered FROM place WHERE mail = $1 AND old = $2 ORDER BY account, folder", mail, beforeHidden ? 1L : 0L);

    /// <summary>Marks the messages that share a key with another one of the chosen sources (none = all), and returns them pack by pack.</summary>
    public IReadOnlyList<(long Id, string Sha256, MessageFormat Format, long Size)> Candidates(IReadOnlyList<string> sources)
    {
        Run("CREATE TEMP TABLE chosen (id INTEGER PRIMARY KEY)");
        if (sources.Count == 0) Run("INSERT INTO chosen SELECT id FROM mail WHERE hidden = 0 AND grp IS NOT NULL");
        else
            foreach (var s in sources)
                Run("INSERT OR IGNORE INTO chosen SELECT m.id FROM place p JOIN mail m ON m.id = p.mail WHERE p.account = $1 AND p.old = 0 AND m.hidden = 0 AND m.grp IS NOT NULL", s);
        Run("CREATE TEMP TABLE groups (grp BLOB PRIMARY KEY) WITHOUT ROWID");
        Run("INSERT INTO groups SELECT m.grp FROM chosen c JOIN mail m ON m.id = c.id GROUP BY m.grp HAVING COUNT(*) > 1");
        Run("DELETE FROM chosen WHERE id NOT IN (SELECT c.id FROM chosen c JOIN mail m ON m.id = c.id JOIN groups g ON g.grp = m.grp)");
        return List(r => (r.GetInt64(0), r.GetString(1), (MessageFormat)r.GetInt64(2), r.GetInt64(3)),
            "SELECT m.id, m.sha, m.format, m.size FROM chosen c JOIN mail m ON m.id = c.id ORDER BY m.pack, m.id");
    }

    public void SetPrint(long mail, ContentPrint print) => Run("INSERT OR REPLACE INTO print (mail, hash, parts, problem) VALUES ($1, $2, $3, $4)", mail, print.Hash, print.Parts, print.Problem);

    /// <summary>The candidates group by group, inside a group the one that was archived first in front (by its time and hash, never by the order of the journal). The prints come without the names of properties.</summary>
    public IEnumerable<IReadOnlyList<(PlanMail Mail, ContentPrint Print)>> Groups()
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = $"SELECT {MailColumns}, p.hash, p.parts, p.problem, m.grp FROM chosen c JOIN mail m ON m.id = c.id JOIN print p ON p.mail = m.id ORDER BY m.grp, m.archived, m.sha";
        using var r = cmd.ExecuteReader();
        var group = new List<(PlanMail, ContentPrint)>();
        byte[]? current = null;
        while (r.Read())
        {
            var grp = (byte[])r[14];
            if (current is not null && !grp.AsSpan().SequenceEqual(current)) { yield return group; group = []; }
            current = grp;
            group.Add((ReadMail(r), new ContentPrint(r.GetString(11), r.GetString(12)) { Problem = r.IsDBNull(13) ? null : r.GetString(13) }));
        }
        if (group.Count > 0) yield return group;
    }

    public void AddPairs(IEnumerable<(long Duplicate, long Keep)> pairs)
    {
        foreach (var (dup, keep) in pairs) Run("INSERT OR REPLACE INTO pair (dup, keep) VALUES ($1, $2)", dup, keep);
    }

    /// <summary>The pairs in the order of the packs of the copies that stay, so that each pack is read once.</summary>
    public IReadOnlyList<(long Duplicate, long Keep)> Pairs() =>
        List(r => (r.GetInt64(0), r.GetInt64(1)), "SELECT p.dup, p.keep FROM pair p JOIN mail k ON k.id = p.keep ORDER BY k.pack, k.id, p.dup");

    public (long Count, long Bytes) PairTotals() => List(r => (r.GetInt64(0), r.GetInt64(1)), "SELECT COUNT(*), COALESCE(SUM(m.size), 0) FROM pair p JOIN mail m ON m.id = p.dup")[0];

    /// <summary>Hidden duplicates per source.</summary>
    public IReadOnlyList<(string Source, long Count, long Bytes)> PairsPerSource() =>
        List(r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2)),
            "SELECT account, COUNT(*), SUM(size) FROM (SELECT DISTINCT p.dup, l.account, m.size FROM pair p JOIN place l ON l.mail = p.dup AND l.old = 0 JOIN mail m ON m.id = p.dup) GROUP BY account ORDER BY account");

    public IEnumerable<PlanMail> Duplicates() => Pairs().Select(p => Mail(p.Duplicate));

    // ------------------------------------------------------------------ earlier runs

    /// <summary>Everything that is hidden as a duplicate now.</summary>
    public IReadOnlyList<(string Sha256, string Survivor, string? RunId)> Hidden() =>
        List(r => (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)), "SELECT sha, survivor, run FROM mail WHERE hidden = 1 AND survivor IS NOT NULL ORDER BY id");

    /// <summary>
    /// What this journal lacks so that every hidden duplicate is shown through another copy, with all of its places. Two PCs that hide duplicates at the same time can hide copies under
    /// each other, or give places to a copy that the other one is hiding. In a circle the copy that was archived first is shown again: every PC and every location comes to the same one. A
    /// copy that was removed on purpose (a tombstone of something else than a deduplication) stays away, and so does what stands behind it.
    /// </summary>
    public (List<JournalEvent> Events, int ShownAgain) Unsettled(DateTimeOffset now)
    {
        var next = List(r => (Sha: r.GetString(0), Survivor: r.GetString(1)), "SELECT sha, survivor FROM mail WHERE hidden = 1 AND survivor IS NOT NULL").ToDictionary(x => x.Sha, x => x.Survivor, StringComparer.Ordinal);
        var ends = new Dictionary<string, string?>(StringComparer.Ordinal);            // hidden copy -> what shows it in the end; null: nothing, on purpose
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in next.Keys)
        {
            var path = new List<string>();
            var onPath = new HashSet<string>(StringComparer.Ordinal);
            var at = start;
            string? end;
            while (true)
            {
                if (ends.TryGetValue(at, out end)) break;
                if (!next.TryGetValue(at, out var following))
                {
                    if (IsVisible(at)) end = at;
                    else if (Mail(at) is not null) end = null;                        // removed on purpose
                    else shown.Add(end = path[^1]);                                   // this journal does not know the copy that should stand for it
                    break;
                }
                if (!onPath.Add(at))
                {
                    end = path.Skip(path.IndexOf(at)).Select(s => Mail(s)!).OrderBy(m => m.ArchivedAt).ThenBy(m => m.Sha256, StringComparer.Ordinal).First().Sha256;
                    shown.Add(end);
                    break;
                }
                path.Add(at);
                at = following;
            }
            foreach (var sha in path) ends[sha] = end;
        }

        Run("CREATE TEMP TABLE IF NOT EXISTS ends (mail INTEGER PRIMARY KEY, target INTEGER NOT NULL)");
        Run("DELETE FROM ends");
        var own = _tx is null;
        if (own) Begin();
        foreach (var (sha, end) in ends)
            if (end is not null) Run("INSERT INTO ends SELECT a.id, b.id FROM mail a, mail b WHERE a.sha = $1 AND b.sha = $2", sha, end);
        if (own) Commit();
        // The places of a copy that is shown again itself come first: they are its own.
        var events = List(r =>
        {
            var (sha, target, run) = (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2));
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(r.GetString(3), SettingsService.JsonOptions)!;
            var mark = new DuplicateMark(run, sha);
            return new JournalEvent
            {
                Type = JournalEventType.Located, Timestamp = now, Sha256 = target,
                Envelope = (sha == target ? envelope : envelope with { Size = r.GetInt64(4) }) with { DeliveredTo = DeliveryAddresses.Union(AddressesOf(Text(r, 7)).Select(a => a.Address)) },
                Reason = sha == target ? mark.ToUndoString() : mark.ToString(), Marks = MailMarks.FromJson(Text(r, 5) ?? Text(r, 6)),
            };
        }, """
            SELECT m.sha, t.sha, m.run, p.envelope, t.size, p.got, p.noted, p.delivered FROM ends e JOIN mail m ON m.id = e.mail JOIN mail t ON t.id = e.target JOIN place p ON p.mail = m.id AND p.old = 1
            WHERE NOT EXISTS (SELECT 1 FROM place q WHERE q.mail = t.id AND q.old = 0 AND q.account = p.account AND q.folder = p.folder)
            ORDER BY t.id, m.id <> t.id, m.id, p.account, p.folder
            """);
        return (events.DistinctBy(e => (e.Sha256, e.Envelope!.AccountId, e.Envelope.FolderPath)).ToList(), shown.Count);
    }

    /// <summary>What this message stands for right now.</summary>
    public IReadOnlyList<long> HiddenUnder(string survivor) => List(r => r.GetInt64(0), "SELECT id FROM mail WHERE survivor = $1 AND hidden = 1", survivor);

    public IReadOnlyList<(string RunId, long Count, long Bytes)> Runs() =>
        List(r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2)), "SELECT run, COUNT(*), SUM(size) FROM mail WHERE hidden = 1 AND run IS NOT NULL GROUP BY run ORDER BY run");

    public IReadOnlyList<long> HiddenBy(string runId) => List(r => r.GetInt64(0), "SELECT id FROM mail WHERE hidden = 1 AND run = $1 ORDER BY pack, id", runId);

    /// <summary>Visible messages that have places or marks from this run.</summary>
    public IReadOnlyList<long> MarkedBy(string runId) =>
        List(r => r.GetInt64(0), "SELECT DISTINCT p.mail FROM place p JOIN mail m ON m.id = p.mail WHERE p.old = 0 AND m.hidden = 0 AND (p.mark LIKE $1 OR p.got_mark LIKE $1 OR p.delivered LIKE '%' || $1) ORDER BY p.mail", "dedup:" + runId + ":%");

    public void KeepOnly(long mail, IReadOnlyList<PlanPlace> places)
    {
        Run("DELETE FROM place WHERE mail = $1 AND old = 0", mail);
        foreach (var p in places)
        {
            AddPlace(mail, p.Envelope with { DeliveredTo = null }, p.Mark);
            if (p.Addresses.Count > 0) AddAddresses(mail, p.Envelope, p.Addresses);
            if (p.Noted is not null) Note(mail, p.Envelope, p.Noted, null);
            if (p.Got is not null) Note(mail, p.Envelope, p.Got, p.GotFrom);
        }
    }

    public void Reveal(long mail)
    {
        Run("DELETE FROM place WHERE mail = $1 AND old = 0", mail);
        Run("UPDATE place SET old = 0 WHERE mail = $1", mail);
        Run("UPDATE mail SET hidden = 0, run = NULL, survivor = NULL WHERE id = $1", mail);
    }
}
