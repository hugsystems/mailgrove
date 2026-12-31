namespace Mailgrove.Engine;

/// <summary>
/// Run results only have one list of messages (<c>RunSummary.Errors</c>). Entries starting with <see cref="Prefix"/> are notices
/// (something was skipped on purpose, e.g. Outlook items without a date): shown to the user, but they do not make the run a failure.
/// The runner prefixes entries of a multi-account run with "&lt;account&gt;: ", so the marker may follow that.
/// </summary>
public static class RunNotice
{
    public const string Prefix = "Notice: ";
    // older builds wrote this marker into runs.jsonl; those entries must still count as notices
    private const string LegacyPrefix = "Hinweis: ";   // L10N-DATA

    public static string Make(string text) => Prefix + text;

    public static bool IsNotice(string entry) =>
        entry.StartsWith(Prefix, StringComparison.Ordinal) || entry.Contains(": " + Prefix, StringComparison.Ordinal) ||
        entry.StartsWith(LegacyPrefix, StringComparison.Ordinal) || entry.Contains(": " + LegacyPrefix, StringComparison.Ordinal);

    /// <summary>The entry without the marker, for a place that says by itself that it is a notice ("account: text" stays "account: text").</summary>
    public static string TextOf(string entry)
    {
        foreach (var marker in new[] { Prefix, LegacyPrefix })
        {
            if (entry.StartsWith(marker, StringComparison.Ordinal)) return entry[marker.Length..];
            var at = entry.IndexOf(": " + marker, StringComparison.Ordinal);
            if (at >= 0) return entry[..(at + 2)] + entry[(at + 2 + marker.Length)..];
        }
        return entry;
    }

    /// <summary>True if the list holds at least one real error.</summary>
    public static bool HasFailures(IEnumerable<string> entries) => entries.Any(e => !IsNotice(e));
}
