using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>
/// One pass over the journal for what this PC does not know by itself: which item of a source was stored under which hash (every added and located line names the item whose
/// content it is about), and which copy stands for each hidden duplicate. About 32 bytes per line.
/// </summary>
internal sealed class JournalFacts
{
    private readonly HashSet<(UInt128 Item, ulong Sha)> _items = [];
    /// <summary>Hidden duplicate -> the copy that stays, as the journal says it in the end.</summary>
    public Dictionary<string, string> Hidden { get; } = new(StringComparer.Ordinal);

    /// <summary>Null when the journal cannot be read completely right now.</summary>
    public static async Task<JournalFacts?> ReadAsync(IArchiveStore store, ILog log, CancellationToken ct)
    {
        try
        {
            if (await store.GetArchiveIdAsync(ct) is null) return null;
            var facts = new JournalFacts();
            await foreach (var e in store.ReadJournalAsync(ct).WithCancellation(ct))
            {
                if (e.Type == JournalEventType.Tombstoned)
                {
                    if (DuplicateMark.Parse(e.Reason) is { } mark) facts.Hidden[e.Sha256] = mark.Sha256; else facts.Hidden.Remove(e.Sha256);
                    continue;
                }
                facts.Hidden.Remove(e.Sha256);
                if (e.Envelope is { } env) facts._items.Add((ItemOf(SourceMap.FileNameOf(env.AccountId), env.FolderPath, env.SourceItemId), PrefixOf(e.Sha256)));
            }
            return facts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Warn($"The journal could not be read completely ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    /// <summary>The journal says that this item has this content. <paramref name="account"/>: as in the name of the source map.</summary>
    public bool Names(string account, string folder, string itemId, string sha256) => _items.Contains((ItemOf(account, folder, itemId), PrefixOf(sha256)));

    private static UInt128 ItemOf(string account, string folder, string itemId) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"{account}\n{folder}\n{itemId}")));

    private static ulong PrefixOf(string sha256) => ulong.TryParse(sha256.AsSpan(0, Math.Min(16, sha256.Length)), System.Globalization.NumberStyles.HexNumber, null, out var n) ? n : 0;
}
