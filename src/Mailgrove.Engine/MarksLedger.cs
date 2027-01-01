using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>
/// The noted marks (<see cref="MailMarks"/>) as the journal of every required location says them. The delete pass asks this and not the search index: the index is only a cache, and one location can lack
/// what another one has. A note that is written meanwhile counts for the question whether another one is needed, but nothing is deleted before the store has confirmed it.
/// </summary>
internal sealed class MarksLedger
{
    private readonly List<Dictionary<string, List<PlacedMarks>>> _locations = [];
    /// <summary>For every location: the addresses that its lines name for a message, by hash, and there by account (<see cref="MessageEnvelope.DeliveredTo"/>).</summary>
    private readonly List<Dictionary<string, Dictionary<string, HashSet<string>>>> _addresses = [];

    /// <summary>A note was written since the last <see cref="Confirmed"/>.</summary>
    public bool HasUnconfirmed { get; private set; }

    /// <summary>Reads every journal once. Throws when one of them cannot be read: then nobody knows what is noted.</summary>
    public static async Task<MarksLedger> LoadAsync(IArchiveStore store, CancellationToken ct)
    {
        var journals = store is IConfirmsEvents confirms ? await confirms.ReadRequiredJournalsAsync(ct) : [store.ReadJournalAsync(ct)];
        var ledger = new MarksLedger();
        foreach (var journal in journals)
        {
            var notes = new Dictionary<string, List<PlacedMarks>>(StringComparer.Ordinal);
            // A note in front of the email itself does not count, like a place (docs/FORMAT.md, section 4).
            var added = new HashSet<UInt128>();
            var addresses = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
            await foreach (var e in journal.WithCancellation(ct))
            {
                if (e.Type == JournalEventType.Added) added.Add(PrefixOf(e.Sha256));
                if (e.Type == JournalEventType.Tombstoned)
                {
                    notes.Remove(e.Sha256);
                    addresses.Remove(e.Sha256);
                }
                else if (e.Envelope is { } env && (e.Marks is not null || env.DeliveredTo is not null) && added.Contains(PrefixOf(e.Sha256)))
                {
                    if (e.Marks is { } marks) Set(notes, e.Sha256, env, marks);
                    Add(addresses, e.Sha256, env);
                }
            }
            ledger._locations.Add(notes);
            ledger._addresses.Add(addresses);
        }
        return ledger;
    }

    /// <summary>See <see cref="MailMarks.NewState"/>. One location that does not say it is enough: then it is noted, for all of them, with what any of them knows about other copies.</summary>
    public MailMarks? NewState(string sha256, string accountId, MailMarks now, MailMarks? inFile, bool otherCopies)
    {
        var missing = _locations.Select(notes => MailMarks.NewState(now, inFile, accountId, notes.GetValueOrDefault(sha256) ?? [], otherCopies)).OfType<MailMarks>().ToList();
        if (missing.Count == 0) return null;
        return !otherCopies ? now : _locations.Select(notes => MailMarks.OfAccount(inFile, accountId, notes.GetValueOrDefault(sha256) ?? []) ?? MailMarks.None).Append(now).Aggregate(MailMarks.Merge);
    }

    public IReadOnlyList<PlacedMarks> NotesOf(string sha256) => _locations.SelectMany(notes => notes.GetValueOrDefault(sha256) ?? []).ToList();

    /// <summary>One of these addresses stands in no line about this account in one of the locations.</summary>
    public bool LacksAddress(string sha256, string accountId, IReadOnlyList<string> addresses) =>
        _addresses.Any(location => DeliveryAddresses.Without(addresses, location.GetValueOrDefault(sha256)?.GetValueOrDefault(accountId)) is not null);

    /// <summary>A line was given to the store.</summary>
    public void Written(string sha256, MessageEnvelope envelope, MailMarks? marks)
    {
        if (marks is not null) foreach (var notes in _locations) Set(notes, sha256, envelope, marks);
        foreach (var addresses in _addresses) Add(addresses, sha256, envelope);
        HasUnconfirmed = true;
    }

    private static void Add(Dictionary<string, Dictionary<string, HashSet<string>>> addresses, string sha256, MessageEnvelope e)
    {
        if (e.DeliveredTo is not { } more) return;
        if (!addresses.TryGetValue(sha256, out var accounts)) addresses[sha256] = accounts = new(StringComparer.Ordinal);
        if (!accounts.TryGetValue(e.AccountId, out var known)) accounts[e.AccountId] = known = new(DeliveryAddresses.Comparer);
        known.UnionWith(more);
    }

    public void Confirmed() => HasUnconfirmed = false;

    private static void Set(Dictionary<string, List<PlacedMarks>> notes, string sha256, MessageEnvelope e, MailMarks marks)
    {
        if (!notes.TryGetValue(sha256, out var places)) notes[sha256] = places = [];
        places.RemoveAll(p => p.AccountId == e.AccountId && p.FolderPath == e.FolderPath);
        places.Add(new PlacedMarks(e.AccountId, e.FolderPath, marks));
    }

    private static UInt128 PrefixOf(string sha256) => UInt128.TryParse(sha256.AsSpan(0, Math.Min(32, sha256.Length)), System.Globalization.NumberStyles.HexNumber, null, out var n) ? n : 0;
}
