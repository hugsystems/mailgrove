using System.Text.RegularExpressions;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// The engine reports an item it could not read as one text in the run history: <c>[account: ]folder [item id]: reason</c>, and a note of
/// the source as <c>[account: ]Notice: text</c>. The import dialog lists the item and the reason apart, so this takes the text apart again.
/// </summary>
public static partial class ImportSkippedParser
{
    [GeneratedRegex(@"^(?:(?<account>[^:\[\]]+): )?(?<item>.+? \[[^\]]+\]): (?<reason>.+)$", RegexOptions.Singleline)]
    private static partial Regex ItemError();

    public static ImportSkipped Parse(string entry)
    {
        if (RunNotice.IsNotice(entry))
        {
            var at = entry.IndexOf(RunNotice.Prefix, StringComparison.Ordinal);
            return new ImportSkipped(at >= 0 ? entry[(at + RunNotice.Prefix.Length)..] : entry, "");
        }
        var m = ItemError().Match(entry);
        return m.Success ? new ImportSkipped(m.Groups["item"].Value, m.Groups["reason"].Value.Trim()) : new ImportSkipped(entry, "");
    }
}
