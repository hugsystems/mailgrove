using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailgrove.Store;

/// <summary>
/// Local record of what an IMAP target holds: Mailgrove hash ↔ folder + UIDVALIDITY/UID, appended to <c>map.jsonl</c> after every
/// message that was written <b>and read back successfully</b>. It is only a cache: the same facts are on the server (header
/// <c>X-Mailgrove-Sha256</c>), so losing the folder is harmless (the next run reads the headers of the folders it touches).
/// Removals are written as lines of their own, so the file is append-only and a crash never leaves half a state.
/// </summary>
internal sealed class ImapMap
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal sealed record Entry(
        [property: JsonPropertyName("sha")] string Sha,
        [property: JsonPropertyName("folder")] string Folder,
        [property: JsonPropertyName("validity")] uint Validity,
        [property: JsonPropertyName("uid")] uint Uid,
        [property: JsonPropertyName("sent")] string? SentHash = null,
        [property: JsonPropertyName("conv")] string? Conversion = null,
        [property: JsonPropertyName("norm")] bool? LineBreaksNormalized = null,
        [property: JsonPropertyName("at")] DateTimeOffset? At = null,
        [property: JsonPropertyName("gone")] bool? Gone = null)
    {
        [JsonIgnore] public string Key => MakeKey(Sha, Folder);

        /// <summary>Hash of the bytes the server must hold behind our header: the original for .eml, the converted MIME for .msg.</summary>
        [JsonIgnore] public string ExpectedContentHash => SentHash ?? Sha;
    }

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly string _mapFile;
    private readonly Dictionary<string, Entry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _perSha = new(StringComparer.Ordinal);

    public ImapMap(string directory)
    {
        _dir = directory;
        _mapFile = Path.Combine(directory, "map.jsonl");
        Load();
    }

    public static string MakeKey(string sha, string folder) => sha + "\n" + folder;

    private void Load()
    {
        if (File.Exists(_mapFile))
        {
            foreach (var line in File.ReadLines(_mapFile, Encoding.UTF8))
            {
                if (line.Length == 0) continue;
                Entry? e;
                try { e = JsonSerializer.Deserialize<Entry>(line, Json); }
                catch (JsonException) { continue; }   // a torn last line of a crash: that message is simply delivered again
                if (e is null) continue;
                if (e.Gone == true) Remove(e.Key, write: false);
                else Put(e);
            }
        }
    }

    private void Put(Entry e)
    {
        if (_byKey.TryGetValue(e.Key, out var old)) _perSha[old.Sha] = _perSha.GetValueOrDefault(old.Sha) - 1;
        _byKey[e.Key] = e;
        _perSha[e.Sha] = _perSha.GetValueOrDefault(e.Sha) + 1;
    }

    private void Remove(string key, bool write)
    {
        if (!_byKey.Remove(key, out var old)) return;
        _perSha[old.Sha] = _perSha.GetValueOrDefault(old.Sha) - 1;
        if (_perSha[old.Sha] <= 0) _perSha.Remove(old.Sha);
        if (write) Append(new Entry(old.Sha, old.Folder, old.Validity, old.Uid, Gone: true));
    }

    public int Count { get { lock (_gate) return _byKey.Count; } }

    public int DistinctMessages { get { lock (_gate) return _perSha.Count; } }

    public bool Contains(string key) { lock (_gate) return _byKey.ContainsKey(key); }

    public bool HasMessage(string sha) { lock (_gate) return _perSha.ContainsKey(sha); }

    public IReadOnlyList<Entry> Snapshot() { lock (_gate) return _byKey.Values.ToList(); }

    public IReadOnlyList<Entry> EntriesOf(string sha) { lock (_gate) return _byKey.Values.Where(e => e.Sha == sha).ToList(); }

    public int CountInFolder(string folder)
    {
        lock (_gate) return _byKey.Values.Count(e => e.Folder == folder);
    }

    public void Add(Entry entry)
    {
        lock (_gate)
        {
            Put(entry);
            Append(entry);
        }
    }

    public void Forget(string key)
    {
        lock (_gate) Remove(key, write: true);
    }

    private void Append(Entry e)
    {
        Directory.CreateDirectory(_dir);
        File.AppendAllText(_mapFile, JsonSerializer.Serialize(e, Json) + "\n", new UTF8Encoding(false));
    }

}
