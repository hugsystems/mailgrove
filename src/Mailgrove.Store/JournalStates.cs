using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>
/// What the journal of one location says about every message in the end: hidden or not, and where it was seen since. Built in one pass; the lines
/// themselves stay on disk and are read again when they are needed (<see cref="Read"/>), so several hundred thousand messages fit in memory.
/// </summary>
internal sealed class JournalStates
{
    /// <summary>A journal line: file, position, length. <paramref name="Place"/>: number of its account and folder in the shared pool.</summary>
    internal readonly record struct LineRef(int File, long Offset, int Length, int Place, long Ticks);

    /// <summary>The last line of a place that notes its marks. <paramref name="Key"/>: hash of the marks, to compare them without reading the line again.</summary>
    internal readonly record struct NoteRef(LineRef Line, ulong Key, long SeenAt);

    /// <summary>A line that names a further address. <paramref name="Key"/>: hash of place, address and the hidden copy that a deduplication has moved it from, because an undo takes back only what came from that one.</summary>
    internal readonly record struct DeliveryRef(LineRef Line, ulong Key);

    private static ulong KeyOf(string text) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan())));

    internal sealed class State
    {
        /// <summary>An Added event was read. A place in front of it does not count: a rebuild of the index does not know the message there yet.</summary>
        public bool Added;
        public bool Hidden;
        /// <summary>Time of the last tombstone (0 = none) and the latest time any event names, also one before the tombstone, in UTC ticks.</summary>
        public long HiddenAt, LastAt;
        public LineRef Tombstone;
        public string? Survivor;
        /// <summary>Added and located events since the last tombstone, one per place.</summary>
        public readonly List<LineRef> Places = new(1);
        /// <summary>The last note about the marks of each place since the last tombstone, in the order of the journal.</summary>
        public IReadOnlyList<NoteRef> Notes => _notes ?? [];
        private List<NoteRef>? _notes;

        public void Note(NoteRef note)
        {
            _notes ??= new(1);
            _notes.RemoveAll(n => n.Line.Place == note.Line.Place);
            _notes.Add(note);
        }

        /// <summary>The lines that name an address the message was delivered to (<see cref="MessageEnvelope.DeliveredTo"/>), since the last tombstone: for every place, address and origin the first one.</summary>
        public IReadOnlyList<DeliveryRef> Deliveries => _deliveries ?? [];
        private List<DeliveryRef>? _deliveries;

        public void Deliver(DeliveryRef delivery)
        {
            _deliveries ??= new(1);
            if (!_deliveries.Any(d => d.Key == delivery.Key)) _deliveries.Add(delivery);
        }

        public void ForgetNotes() => (_notes, _deliveries) = (null, null);
    }

    private readonly List<string> _files = [];
    public Dictionary<Sha256Key, State> Messages { get; } = new();

    /// <param name="places">Shared by the journals that are compared, so that a place has the same number in all of them.</param>
    public static JournalStates Load(IEnumerable<string> files, Dictionary<string, int> places, Func<string, string, int, JournalEvent> parse, CancellationToken ct)
    {
        var result = new JournalStates();
        foreach (var path in files)
        {
            var file = result._files.Count;
            result._files.Add(path);
            var lineNo = 0;
            foreach (var (offset, bytes) in Lines(path))
            {
                lineNo++;
                if (bytes.Length == 0) continue;
                if ((lineNo & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                var ev = parse(Encoding.UTF8.GetString(bytes), path, lineNo);
                if (!Sha256Key.TryParse(ev.Sha256, out var key)) continue;
                if (!result.Messages.TryGetValue(key, out var state)) result.Messages[key] = state = new State();
                var ticks = ev.Timestamp.UtcTicks;
                if (ev.Type == JournalEventType.Tombstoned)
                {
                    state.Hidden = true;
                    state.HiddenAt = ticks;
                    state.LastAt = Math.Max(state.LastAt, ticks);
                    state.Tombstone = new LineRef(file, offset, bytes.Length, -1, ticks);
                    state.Survivor = DuplicateMark.Parse(ev.Reason)?.Sha256;
                    state.Places.Clear();
                    state.ForgetNotes();
                    continue;
                }
                if (ev.Envelope is not { } e) continue;
                state.Added |= ev.Type == JournalEventType.Added;
                if (!state.Added) continue;
                state.Hidden = false;
                state.LastAt = Math.Max(state.LastAt, ticks);
                var place = e.AccountId + "\n" + e.FolderPath;
                if (!places.TryGetValue(place, out var number)) places[place] = number = places.Count;
                if (!state.Places.Any(p => p.Place == number)) state.Places.Add(new LineRef(file, offset, bytes.Length, number, ticks));
                if (e.DeliveredTo is { } addresses)
                {
                    var from = DuplicateMark.Parse(ev.Reason)?.ToString();
                    foreach (var address in addresses) state.Deliver(new DeliveryRef(new LineRef(file, offset, bytes.Length, number, ticks), KeyOf(place + "\n" + from + "\n" + address.ToUpperInvariant())));
                }
                if (ev.Marks is { } marks) state.Note(new NoteRef(new LineRef(file, offset, bytes.Length, number, ticks), KeyOf(marks.Key), (marks.SeenAt ?? ev.Timestamp).UtcTicks));
            }
        }
        return result;
    }

    /// <summary>The event of a line, without what belongs to the journal it stands in (pack and chain hash).</summary>
    public JournalEvent Read(LineRef line)
    {
        using var fs = new FileStream(_files[line.File], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        fs.Position = line.Offset;
        var bytes = new byte[line.Length];
        fs.ReadExactly(bytes);
        var ev = JsonSerializer.Deserialize<JournalEvent>(bytes, StoreJson.Options) ?? throw new InvalidDataException(_files[line.File]);
        return ev with { PackId = null, Prev = null };
    }

    private static IEnumerable<(long Offset, byte[] Line)> Lines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var buffer = new byte[256 * 1024];
        using var rest = new MemoryStream();
        long start = 0;
        int read;
        while ((read = fs.Read(buffer)) > 0)
        {
            var from = 0;
            for (int end; (end = Array.IndexOf(buffer, (byte)'\n', from, read - from)) >= 0; from = end + 1)
            {
                rest.Write(buffer, from, end - from);
                var line = rest.ToArray();
                rest.SetLength(0);
                yield return (start, line);
                start += line.Length + 1;
            }
            rest.Write(buffer, from, read - from);
        }
        if (rest.Length > 0) yield return (start, rest.ToArray());
    }
}
