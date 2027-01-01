namespace Mailgrove.Contracts;

/// <summary>
/// Fingerprint of the content of one message, without the bytes around it that change from export to export. Two messages of the same
/// <see cref="MessageFormat"/> with the same <paramref name="Hash"/> are the same message. <paramref name="Parts"/> holds a short hash per part
/// (order: <see cref="PartNames"/>), only to say what differs.
/// </summary>
public sealed record ContentPrint(string Hash, string Parts)
{
    /// <summary>Goes into every hash; raise it when the rule changes: fingerprints of another rule then never match, and the file that keeps them is thrown away.</summary>
    public const int Version = 9;
    public const int PartLength = 8;
    public const string OtherProperties = "properties";
    public static IReadOnlyList<string> PartNames { get; } = ["messageId", "date", "sender", "recipients", "subject", "text", "attachments", "delivery", "fields", OtherProperties];

    /// <summary>Why there is nothing to compare, as a word ("damaged", "attachmentWithoutContent", "noSender", "noDate"); null: the print is valid.</summary>
    public string? Problem { get; init; }
    public bool IsValid => Problem is null;

    /// <summary>.msg only: the other properties of the message, by name, each with a short hash. A name is not content.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>.msg only: categories and flag. They are not part of the hash: an email that is marked is still the same email.</summary>
    public MailMarks? Marks { get; init; }

    /// <summary>The addresses that the headers say it was delivered to (X-Original-To, Delivered-To, X-Envelope-To). Not part of the hash either: the same email can arrive at two addresses.</summary>
    public IReadOnlyList<string> DeliveredTo { get; init; } = [];

    /// <summary>The message cannot be read completely: nothing may be said about it, and it is never taken for another message.</summary>
    public static ContentPrint Unreadable(string problem) => new("", "") { Problem = problem };

    /// <summary>
    /// For one item of a source that is read again: it is still as it was. Also for a message that is never taken for another one (no sender, no date, an attachment that is only a link), because
    /// <see cref="Hash"/> then holds everything else there is. Not when it is damaged.
    /// </summary>
    public bool IsUnchangedFrom(ContentPrint other) => Hash.Length > 0 && Problem == other.Problem && string.Equals(Hash, other.Hash, StringComparison.Ordinal);

    /// <summary>The same message.</summary>
    public bool IsSameAs(ContentPrint other) => IsValid && other.IsValid && string.Equals(Hash, other.Hash, StringComparison.Ordinal);

    /// <summary>The parts in which two messages differ; differing properties one by one when both prints name them.</summary>
    public IReadOnlyList<string> DifferencesTo(ContentPrint other)
    {
        if (!IsValid || !other.IsValid) return [];
        var parts = PartNames.Where((_, i) => !Parts.AsSpan(i * PartLength, PartLength).SequenceEqual(other.Parts.AsSpan(i * PartLength, PartLength))).ToList();
        if (Properties.Count == 0 || other.Properties.Count == 0 || !parts.Remove(OtherProperties)) return parts;
        parts.AddRange(Properties.Keys.Union(other.Properties.Keys).Where(k => Properties.GetValueOrDefault(k) != other.Properties.GetValueOrDefault(k)).Order(StringComparer.Ordinal).Select(k => "property " + k));
        return parts;
    }
}

/// <summary>Optional for <see cref="IMessageParser"/> (implemented by MessageParser): compares messages by their content.</summary>
public interface IMessageComparer
{
    /// <summary>The fingerprint. Never throws for a broken message: the result then says so (<see cref="ContentPrint.Problem"/>).</summary>
    ContentPrint Print(Stream raw, MessageFormat format);
}

/// <summary>Optional for <see cref="ISearchIndex"/> (implemented by SqliteSearchIndex): finds messages that may be copies of each other.</summary>
public interface IDuplicateLookup
{
    /// <summary>
    /// The hashes of the indexed messages of all accounts with this Message-ID, or without one those that have none either, with this subject in this
    /// second. Messages of the same size come first: probably the same, but neither a proof nor a condition. A hint only: the content must be compared.
    /// </summary>
    Task<IReadOnlyList<string>> FindSimilarAsync(string? messageId, DateTimeOffset? date, string subject, long size, CancellationToken ct);
    /// <summary>The id of the source item that put the message into this folder, or null when it is not shown there.</summary>
    Task<string?> GetItemIdAsync(string sha256, string accountId, string folderPath, CancellationToken ct);
    /// <summary>The message is shown under this account.</summary>
    Task<bool> IsLocatedInAsync(string sha256, string accountId, CancellationToken ct);
}

/// <summary>Optional for <see cref="IArchiveStore"/>: writes journal events that belong together.</summary>
public interface IJournalWriter
{
    /// <summary>
    /// Writes the events to the journal of every location, all of them or none, and flushes. Throws an <see cref="IOException"/> when a required
    /// location did not take them (it gets them with a later flush, in order), and refuses tombstones that the retention forbids before anything is written.
    /// </summary>
    Task CommitEventsAsync(IReadOnlyList<JournalEvent> events, CancellationToken ct);

    /// <summary>
    /// The journal of every location that can be read now and is not behind, each by itself: two PCs can have written to them in another order. The first one is the one that
    /// <see cref="IArchiveStore.ReadJournalAsync"/> reads. Empty: this store has only that one.
    /// </summary>
    Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadJournalsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<IAsyncEnumerable<JournalEvent>>>([]);
}

/// <summary>
/// The reason of the journal events a deduplication writes (docs/FORMAT.md, section 4.1): <c>dedup:&lt;run&gt;:&lt;hash&gt;</c>. On a tombstone the hash is
/// the copy that stays, on a located event the copy that is hidden. <c>dedup-undo:&lt;run&gt;:&lt;hash&gt;</c> is written when a run is undone.
/// </summary>
public sealed record DuplicateMark(string RunId, string Sha256)
{
    private const string Prefix = "dedup:", UndoPrefix = "dedup-undo:";

    public override string ToString() => Prefix + RunId + ":" + Sha256;
    public string ToUndoString() => UndoPrefix + RunId + ":" + Sha256;

    public static DuplicateMark? Parse(string? reason)
    {
        if (reason is null || !reason.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var parts = reason.Split(':');
        return parts.Length == 3 && parts[1].Length > 0 && parts[2].Length == 64 && parts[2].All(char.IsAsciiHexDigit) ? new DuplicateMark(parts[1], parts[2]) : null;
    }
}
