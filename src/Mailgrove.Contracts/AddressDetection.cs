namespace Mailgrove.Contracts;

/// <summary>
/// U6: proposes the address(es) a PST belongs to, from <see cref="AddressEvidence"/>. Pure function, no I/O.
/// <list type="bullet">
/// <item>Senders of the Sent folders are the strongest signal: those are the owner's own addresses. Every sender with a real share counts, so
/// two aliases are both proposed.</item>
/// <item>Without Sent mails, the To/Cc addresses that appear in most of the received mails are proposed (the mailbox owner is in nearly every one).</item>
/// <item>Nothing clear: no proposal (the import goes to "Other sources" until the user picks an address).</item>
/// <item>An address an account or import already uses comes first.</item>
/// </list>
/// </summary>
public static class AddressDetection
{
    public const int MaxProposals = 3;

    /// <summary>A sender needs at least this share of all counted sent mails (a forwarded one-off is not an alias).</summary>
    private const double MinSenderShare = 0.10;
    /// <summary>A recipient needs to appear in at least this share of the sampled received mails, and in at least 3.</summary>
    private const double MinRecipientShare = 0.30;
    private const int MinRecipientMails = 3;

    private static readonly string[] IgnoredLocalParts =
        ["noreply", "no-reply", "no_reply", "donotreply", "do-not-reply", "do_not_reply", "mailer-daemon", "postmaster", "bounce", "bounces",
         "newsletter", "notifications", "notification", "listserv", "majordomo", "root", "daemon"];

    /// <summary>Lower case and trimmed; null for what is no usable address (Exchange legacy DN, no '@', no-reply, list and bounce addresses).</summary>
    public static string? Clean(string? raw)
    {
        var t = raw?.Trim().Trim('<', '>', '"', '\'', ' ');
        if (string.IsNullOrEmpty(t)) return null;
        if (t.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) || t.StartsWith("/", StringComparison.Ordinal)) return null;   // Exchange legacy DN
        if (t.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase)) t = t[5..];
        var n = AddressGroups.Normalize(t);
        if (n is null) return null;
        var local = n[..n.IndexOf('@')];
        if (IgnoredLocalParts.Contains(local) || local.Contains("-request", StringComparison.Ordinal) || local.Contains("-bounce", StringComparison.Ordinal)
            || local.EndsWith("-owner", StringComparison.Ordinal) || local.StartsWith("noreply", StringComparison.Ordinal) || local.StartsWith("no-reply", StringComparison.Ordinal))
            return null;
        return n;
    }

    public static IReadOnlyList<string> Propose(AddressEvidence? evidence, IEnumerable<string>? knownAddresses = null)
    {
        if (evidence is null) return [];
        var known = (knownAddresses ?? []).Select(AddressGroups.Normalize).Where(a => a is not null).Select(a => a!).ToHashSet(StringComparer.Ordinal);

        var candidates = FromCounts(evidence.SentSenders, share: MinSenderShare, minCount: 1, itemBase: null, relativeToTop: 0);
        if (candidates.Count == 0)
            candidates = FromCounts(evidence.ReceivedRecipients, share: MinRecipientShare, minCount: MinRecipientMails, itemBase: evidence.ReceivedItems, relativeToTop: 0.5);
        // known first, otherwise the order of the counts
        return candidates.Select((c, i) => (c.Address, Known: known.Contains(c.Address), Rank: i))
            .OrderByDescending(x => x.Known).ThenBy(x => x.Rank)
            .Select(x => x.Address).Take(MaxProposals).ToList();
    }

    private static List<(string Address, int Count)> FromCounts(IReadOnlyDictionary<string, int> raw, double share, int minCount, int? itemBase, double relativeToTop)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, n) in raw)
            if (Clean(key) is { } a) counts[a] = counts.GetValueOrDefault(a) + n;
        if (counts.Count == 0) return [];
        // Sent: the share is of all counted senders. Received: the share of the received mails that were looked at.
        var total = itemBase is > 0 ? itemBase.Value : counts.Values.Sum();
        // Received: a list address that is in many mails but clearly fewer than the owner's address is not an alias (at least half of the top count).
        var top = counts.Values.Max();
        return counts.Where(kv => kv.Value >= minCount && kv.Value >= share * total && kv.Value >= relativeToTop * top)
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (kv.Key, kv.Value)).ToList();
    }
}
