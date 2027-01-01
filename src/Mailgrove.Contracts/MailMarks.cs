using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailgrove.Contracts;

/// <summary>
/// What the user has marked an email with in Outlook: categories and the flag for follow-up. The file in the archive never changes, so a change of the marks is a note in the journal
/// (field <c>marks</c> of a located event, docs/FORMAT.md, section 4.2). The account, the folder and the item the marks were read from stand in the envelope of the same event.
/// </summary>
public sealed record MailMarks
{
    public const string NoFlag = "none", Flagged = "flagged", Complete = "complete";

    public static MailMarks None { get; } = new();

    public IReadOnlyList<string> Categories { get; init; } = [];
    /// <summary><see cref="NoFlag"/>, <see cref="Flagged"/> or <see cref="Complete"/>. A text, so that a word of a later version makes no journal line unreadable.</summary>
    public string Flag { get; init; } = NoFlag;
    /// <summary>The text of the flag ("Follow up"), as it is in Outlook.</summary>
    public string? Text { get; init; }
    /// <summary>Day (yyyy-MM-dd) of the local calendar, or day and time.</summary>
    public string? Start { get; init; }
    public string? Due { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    /// <summary>Outlook sets this with every flag; a sender can ask for a reply as well. It is kept because nobody can tell the two apart.</summary>
    public bool? ReplyRequested { get; init; }
    /// <summary>When the email is there more than once in an account and the copies have different flags: the further ones. Only their flag, text, days and time are set.</summary>
    public IReadOnlyList<MailMarks>? OtherFlags { get; init; }
    /// <summary>When the marks were read in Outlook. Decides between two places, and between two locations.</summary>
    public DateTimeOffset? SeenAt { get; init; }

    [JsonIgnore] public bool IsEmpty => Key == None.Key;

    /// <summary>The marks without the time they were read. The order of the categories says nothing.</summary>
    [JsonIgnore]
    public string Key
    {
        get
        {
            var sb = new StringBuilder();
            void Add(string? value) => sb.Append(value?.Length ?? -1).Append(':').Append(value).Append('\n');
            foreach (var c in Categories.Order(StringComparer.Ordinal)) Add(c);
            sb.Append("|\n");
            Add(Flag); Add(Text); Add(Start); Add(Due); Add(CompletedAt?.UtcTicks.ToString()); Add(ReplyRequested == true ? "1" : null);
            foreach (var f in (OtherFlags ?? []).Select(f => f.Key).Order(StringComparer.Ordinal)) Add(f);
            return sb.ToString();
        }
    }

    public bool IsSameAs(MailMarks other) => Key == other.Key;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>For the local files (index, fingerprints).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static MailMarks? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<MailMarks>(json, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The marks of two copies of one email together: all categories, and every flag. Nothing of either is left out, the order does not matter, and doing it again changes nothing.
    /// </summary>
    public static MailMarks Merge(MailMarks a, MailMarks b)
    {
        if (a.IsEmpty || b.IsEmpty || a.IsSameAs(b)) return (a.IsEmpty ? b : a) with { SeenAt = Later(a.SeenAt, b.SeenAt) };
        // A flag that is still open first; the rest only so that the result is always the same.
        var flags = a.Flags.Concat(b.Flags).DistinctBy(f => f.Key).OrderBy(f => f.Flag == Complete).ThenBy(f => f.Key, StringComparer.Ordinal).ToList();
        return (flags.Count == 0 ? None : flags[0]) with
        {
            Categories = a.Categories.Union(b.Categories, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            OtherFlags = flags.Count > 1 ? flags.Skip(1).ToList() : null, SeenAt = Later(a.SeenAt, b.SeenAt),
        };
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;

    /// <summary>Every flag by itself, without categories.</summary>
    [JsonIgnore] public IEnumerable<MailMarks> Flags => (Flag == NoFlag ? [] : new[] { this with { Categories = [], OtherFlags = null, SeenAt = null } }).Concat(OtherFlags ?? []);

    /// <summary>What an account says about an email: its last note, or without one the marks in the file. The last note holds the marks of all copies in the account, see <see cref="NewState"/>.</summary>
    public static MailMarks? OfAccount(MailMarks? inFile, string accountId, IEnumerable<PlacedMarks> places) =>
        places.Where(p => p.Marks is not null && p.AccountId == accountId).Select(p => p.Marks!).OrderByDescending(m => m.SeenAt).FirstOrDefault() ?? inFile;

    /// <summary>What is shown for an email: the marks of all accounts together. So an unmarked copy takes nothing away, and no mark is hidden behind another one.</summary>
    public static MailMarks Shown(MailMarks? inFile, IReadOnlyList<PlacedMarks> places) =>
        places.Count == 0 ? inFile ?? None : places.Select(p => p.AccountId).Distinct(StringComparer.Ordinal).Select(a => OfAccount(inFile, a, places) ?? None).Aggregate(Merge);

    /// <summary>
    /// What must be noted after an item of this account was read with these marks. Null: nothing, the archive says it already.
    /// <para>
    /// For a single email the marks of now are the new state, also when one was taken away. When the account has or had another copy of it (<paramref name="otherCopies"/>), nobody can tell a mark that was
    /// taken away from one that only the other copy has. Then marks are only added: one too many is shown rather than one too few.
    /// </para>
    /// </summary>
    /// <param name="inFile">Null: not known now. Then the marks are noted, which does no harm.</param>
    public static MailMarks? NewState(MailMarks now, MailMarks? inFile, string accountId, IReadOnlyList<PlacedMarks> places, bool otherCopies)
    {
        if (OfAccount(inFile, accountId, places) is not { } last) return now;
        var next = otherCopies ? Merge(last, now) : now;
        return next.IsSameAs(last) ? null : next;
    }

    /// <summary>These marks with a time that is later than every note before: the last one counts, also when a clock was set back or two copies are read in the same moment.</summary>
    public MailMarks SeenAfter(DateTimeOffset now, IEnumerable<PlacedMarks> places) =>
        this with { SeenAt = places.Select(p => p.Marks?.SeenAt).Max() is { } last && last >= now ? last.AddTicks(1) : now };
}

/// <summary>A place of an email and what was noted there last. <paramref name="Marks"/> null: nothing, so the marks in the file count.</summary>
public sealed record PlacedMarks(string AccountId, string FolderPath, MailMarks? Marks);

/// <summary>Optional for <see cref="ISearchIndex"/> (implemented by SqliteSearchIndex): keeps the noted marks, so that they can be shown without reading the journal.</summary>
public interface IMarksIndex
{
    /// <summary>The last note of a place. A no-op when the message is not in the index.</summary>
    Task SetMarksAsync(string sha256, string accountId, string folderPath, MailMarks marks, CancellationToken ct);
    /// <summary>All places of the message with what is noted there.</summary>
    Task<IReadOnlyList<PlacedMarks>> GetMarksAsync(string sha256, CancellationToken ct);
    /// <summary>The addresses that were noted for this message in any folder of the account (<see cref="MessageEnvelope.DeliveredTo"/> of the locations that were added). Not those in its file.</summary>
    Task<IReadOnlyList<string>> GetDeliveredToAsync(string sha256, string accountId, CancellationToken ct);
}

/// <summary>
/// Optional for <see cref="IArchiveStore"/>: what must be in the journal before something is deleted in a source. A store without it cannot confirm a note, so an email that needs one stays.
/// </summary>
public interface IConfirmsEvents
{
    /// <summary>The journal of every required location, each by itself. Throws an <see cref="IOException"/> when one of them cannot be reached.</summary>
    Task<IReadOnlyList<IAsyncEnumerable<JournalEvent>>> ReadRequiredJournalsAsync(CancellationToken ct);
    /// <summary>Every event that was given to the store is in the journal of every required location.</summary>
    Task<bool> AreEventsConfirmedAsync(CancellationToken ct);
}
