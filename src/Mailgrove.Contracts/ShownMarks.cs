using System.Globalization;
using Mailgrove.Localization;

namespace Mailgrove.Contracts;

/// <summary>What an email in the archive is marked with, for the reading pane and <c>mailgrove preview</c>: the notes in the index, or without one the marks in the archived file.</summary>
public static class ShownMarks
{
    /// <summary>Never throws because of the index: it is only a cache, and without it the marks in the file are shown.</summary>
    public static async Task<MailMarks> ReadAsync(string sha256, Func<Stream> open, MessageFormat format, IMessageParser parser, Func<ISearchIndex>? openIndex, CancellationToken ct, bool ownsIndex = true)
    {
        if (format != MessageFormat.Msg) return MailMarks.None;
        var inFile = (parser as IMessageComparer)?.Print(open(), format).Marks;
        IReadOnlyList<PlacedMarks> places = [];
        ISearchIndex? index = null;
        try
        {
            index = openIndex?.Invoke();
            if (index is IMarksIndex marked) places = await marked.GetMarksAsync(sha256, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { System.Diagnostics.Trace.TraceWarning("Mailgrove: noted marks not readable: " + ex.GetType().Name); }
        finally { if (ownsIndex) index?.Dispose(); }
        return MailMarks.Shown(inFile, places);
    }
}

/// <summary>The marks as a line for people.</summary>
public static class MarksText
{
    /// <summary>"Follow up · due 1/15/2027", "Completed on 1/12/2027"; several when copies of the email have different flags; empty when it is not flagged.</summary>
    public static string Flag(MailMarks marks) => string.Join("; ", marks.Flags.Select(One).Where(t => t.Length > 0).Distinct());

    private static string One(MailMarks marks)
    {
        if (marks.Flag == MailMarks.Complete)
            return marks.CompletedAt is { } at ? Loc.Format("Marks.CompleteOn", at.ToLocalTime().ToString("d", Loc.Culture)) : Loc.Get("Marks.Complete");
        if (marks.Flag != MailMarks.Flagged) return "";
        var text = string.IsNullOrWhiteSpace(marks.Text) ? Loc.Get("Marks.Flag") : marks.Text;
        return marks.Due is null ? text : text + " · " + Loc.Format("Marks.Due", Day(marks.Due));
    }

    private static string Day(string due) => DateTime.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day.ToString("d", Loc.Culture) : due;
}
