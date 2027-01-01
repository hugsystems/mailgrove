using System.Buffers.Binary;
using System.Globalization;
using Mailgrove.Contracts;

namespace Mailgrove.Index;

/// <summary>
/// What the user has marked an email with. These values are taken out of the fingerprint and go into a note in the journal, so that an email that was flagged or got a category is still the same
/// email. Measured with classic Outlook (set, saved, exported): which properties change is written in docs/FORMAT.md, section 10.1.
/// <para>
/// A sender can flag an email for its recipients, and then some of the same properties are set. So each one is decided by itself, and only a value that is understood completely is taken out. Everything
/// else stays in the fingerprint and keeps two copies apart.
/// </para>
/// </summary>
internal static partial class MsgPrinter
{
    private const string Strings = "{00020329-0000-0000-c000-000000000046}/", TaskSet = "{00062003-0000-0000-c000-000000000046}/", CommonSet = "{00062008-0000-0000-c000-000000000046}/";
    private const int ResponseRequested = 0x0063, ReplyRequested = 0x0C17, ToDoFlags = 0x0E2B, FlagStatus = 0x1090, FlagCompleted = 0x1091, FlagColour = 0x1095;
    private const string FlagText = CommonSet + "0x8530", CommonStart = CommonSet + "0x8516", CommonEnd = CommonSet + "0x8517", ReminderSet = CommonSet + "0x8503",
        ToDoDate = CommonSet + "0x85A0", ToDoOrder = CommonSet + "0x85A1", ToDoTitle = CommonSet + "0x85A4",
        TaskStatus = TaskSet + "0x8101", TaskPercent = TaskSet + "0x8102", TaskStart = TaskSet + "0x8104", TaskDue = TaskSet + "0x8105", TaskCompleted = TaskSet + "0x810F", TaskIsComplete = TaskSet + "0x811C";
    /// <summary>Set in <see cref="ToDoFlags"/>: the sender has flagged the email for its recipients.</summary>
    private const int FlaggedForRecipients = 8;

    private static MailMarks TakeMarks(Dictionary<int, Value> values, string? messageClass, string? subject)
    {
        var byName = new Dictionary<string, Value>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values.Values.Where(v => v.Id >= 0x8000)) byName.TryAdd(v.Name[..v.Name.LastIndexOf(" type", StringComparison.Ordinal)], v);
        Value? Named(string name) => byName.GetValueOrDefault(name);
        Value? Tagged(int id) => values.GetValueOrDefault(id);
        void Drop(Value? v) { if (v is not null) values.Remove(v.Id); }

        // Categories. They can come from the sender too, but the note holds every one of them as it is written, so nothing is lost whoever it was. The same for every kind of item.
        var marks = MailMarks.None;
        if (Named(Strings + "Keywords") is { Texts: { } categories } keywords && categories.All(IsPlainText))
        {
            marks = marks with { Categories = categories };
            Drop(keywords);
        }

        // In a task or a meeting the same properties are the thing itself (a due date, the time of the meeting).
        if (messageClass is null || !messageClass.Equals("IPM.Note", StringComparison.OrdinalIgnoreCase) && !messageClass.StartsWith("IPM.Note.", StringComparison.OrdinalIgnoreCase)) return marks;

        // Set to nothing says the same as not there: Outlook leaves some of them behind when a flag is taken away. That is no wish of a sender either.
        foreach (var v in new[]
                 {
                     Tagged(ResponseRequested), Tagged(ReplyRequested), Tagged(ToDoFlags), Tagged(FlagStatus), Tagged(FlagColour), Named(FlagText), Named(ReminderSet), Named(TaskStatus), Named(TaskPercent),
                     Named(TaskIsComplete), Named(ToDoTitle),
                 })
            if (v is not null && IsNothing(v)) Drop(v);
        // Only the place in the to-do list, so it goes with a flag or without one: Outlook leaves the date behind when a flag is taken away (measured: 1 January 4501, which is "none" there). That they
        // were there still counts for the question below whose flag it is.
        Drop(Named(ToDoDate));
        Drop(Named(ToDoOrder));

        var toDo = Tagged(ToDoFlags);
        if (toDo is not null && Number(toDo) is not { } || toDo is not null && (Number(toDo) & FlaggedForRecipients) != 0) return marks;   // the flag of the sender is what the email says
        // Only Outlook of the recipient makes a to-do of an email. Without one of these the flag has come with the email.
        var ownFlag = toDo is not null || new[] { TaskStatus, TaskPercent, TaskStart, TaskDue, TaskCompleted, TaskIsComplete, ToDoDate, ToDoOrder, ToDoTitle }.Any(n => Named(n) is not null) || Tagged(FlagCompleted) is not null;
        var status = Tagged(FlagStatus) is { } s ? Number(s) : 0;
        if (!ownFlag || status is not (1 or 2)) return marks;
        var complete = status == 1;
        // The text must fit into a note as it is. (A sender can have written it: the note keeps it word by word, and what the headers say about a flag of the sender stays in the fingerprint.)
        var text = Named(FlagText)?.AsText();
        if (Named(FlagText) is not null && (text is null || !IsPlainText(text))) return marks;
        // Asked for by the sender, or set by Outlook together with the flag: nobody can tell. So the note keeps it.
        var (response, reply) = (Tagged(ResponseRequested), Tagged(ReplyRequested));
        if (response is { Type: not 0x000B } || reply is { Type: not 0x000B }) return marks;

        marks = marks with { Flag = complete ? MailMarks.Complete : MailMarks.Flagged, Text = string.IsNullOrEmpty(text) ? null : text, ReplyRequested = response is not null || reply is not null ? true : null };
        foreach (var v in new[] { Tagged(FlagStatus), toDo, Named(FlagText), response, reply }) Drop(v);
        if (Tagged(FlagColour) is { } colour && Number(colour) == 6) Drop(colour);                                    // red, the only one since Outlook 2007; another one was chosen
        if (Named(ToDoTitle) is { } title && title.AsText() is { } t && t.Trim() == (subject ?? "").Trim()) Drop(title);  // another title was written by the user

        // How far the task is, only as far as the flag says the same.
        if (Named(TaskStatus) is { } state && Number(state) == 2 && complete) Drop(state);
        if (Named(TaskPercent) is { Type: 0x0005, Small.Length: 8 } percent && BinaryPrimitives.ReadDoubleLittleEndian(percent.Small) == 1.0 && complete) Drop(percent);
        if (Named(TaskIsComplete) is { } done && complete) Drop(done);

        // Days: of the local calendar in the task, and the same as an instant in the common properties. When the two do not belong together, the second one stays where it is.
        string? Day(string day, string instant)
        {
            var (local, utc) = (Named(day), Named(instant));
            var (l, u) = (Time(local), Time(utc));
            if (local is not null && l is null || utc is not null && u is null) return null;
            if (l is null)
            {
                Drop(utc);
                return u?.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
            }
            Drop(local);
            if (u is { } i && (i - l.Value).Duration() <= TimeSpan.FromHours(26)) Drop(utc);
            return l.Value.TimeOfDay == TimeSpan.Zero ? l.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : l.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        }
        marks = marks with { Start = Day(TaskStart, CommonStart), Due = Day(TaskDue, CommonEnd) };

        if (complete && Tagged(FlagCompleted) is { } at && Time(at) is { } completed)
        {
            marks = marks with { CompletedAt = new DateTimeOffset(completed, TimeSpan.Zero) };
            Drop(at);
            if (Named(TaskCompleted) is { } day && Time(day) is { } d && (d - completed).Duration() <= TimeSpan.FromHours(38)) Drop(day);     // the day of it, at midnight
        }
        else if (complete && Named(TaskCompleted) is { } only && Time(only) is { } onlyDay)
        {
            marks = marks with { CompletedAt = new DateTimeOffset(onlyDay, TimeSpan.Zero) };
            Drop(only);
        }
        return marks;
    }

    /// <summary>False, zero or an empty text.</summary>
    private static bool IsNothing(Value v) => v.Type switch
    {
        0x000B or 0x0002 or 0x0003 or 0x0005 or 0x0014 => v.Small!.All(b => b == 0),
        0x001F or 0x001E => v.AsText() is { Length: 0 },
        _ => false,
    };

    private static int? Number(Value v) => v is { Type: 0x0003, Small.Length: 4 } ? BinaryPrimitives.ReadInt32LittleEndian(v.Small) : null;

    private static DateTime? Time(Value? v)
    {
        if (v is not { Type: 0x0040, Small.Length: 8 }) return null;
        var ticks = BinaryPrimitives.ReadInt64LittleEndian(v.Small);
        return ticks > 0 && ticks <= DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(ticks) : null;
    }

    /// <summary>Survives being written as UTF-8 (no half of a surrogate pair).</summary>
    private static bool IsPlainText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsHighSurrogate(text[i]) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
            i++;
        }
        return true;
    }
}
