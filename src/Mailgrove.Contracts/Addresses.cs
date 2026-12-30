namespace Mailgrove.Contracts;

// U1: address view, import entries. Pure functions on AppSettings; nothing here touches the archive.

/// <summary>
/// A one-time PST import as the settings keep it (not an account: it is never listed under accounts and never runs by itself).
/// <see cref="Id"/> is the archive account id the mails were stored under, so folder paths and archived mails stay as they were.
/// </summary>
public sealed record ImportEntry
{
    public required string Id { get; init; }
    /// <summary>Shown in the tree: the PST file name.</summary>
    public required string DisplayName { get; init; }
    public required string PstFilePath { get; init; }
    /// <summary>Address the import belongs to; null or empty = "Other sources".</summary>
    public string? EmailAddress { get; init; }
    /// <summary>
    /// U6: further addresses of the same PST (aliases, several accounts in one file). The import appears under every address of
    /// <see cref="AllAddresses"/> in the address view, once per address; its emails are not split.
    /// </summary>
    public IReadOnlyList<string> ExtraAddresses { get; init; } = [];
    /// <summary>All normalized addresses, <see cref="EmailAddress"/> first. Empty = "Other sources".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> AllAddresses => AddressGroups.AddressesOf(this);
    /// <summary>Set when a run finished (UTC). Null while it never completed.</summary>
    public DateTimeOffset? LastImportedAt { get; init; }
    /// <summary>Old accounts with a manual group keep it, so the tree stays the same after the migration.</summary>
    public string? AccountGroupId { get; init; }

    /// <summary>The transient account the runner needs. Never saved to the account list.</summary>
    public AccountSettings ToAccount() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Kind = SourceKind.PstFile,
        PstFilePath = PstFilePath,
        EmailAddress = EmailAddress,
        AccountGroupId = AccountGroupId,
        OneTimeImport = true,
    };
}

/// <summary>Which address a source belongs to, and the group mappings that make the tree show one node per address.</summary>
public static class AddressGroups
{
    /// <summary>Group id of everything without an address.</summary>
    public const string OtherId = "addr:other";

    /// <summary>Lower-case, trimmed address, or null when the text is no address (no '@', spaces, empty).</summary>
    public static string? Normalize(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        var at = t.IndexOf('@');
        if (at <= 0 || at != t.LastIndexOf('@') || at == t.Length - 1 || t.Any(char.IsWhiteSpace)) return null;
        return t.ToLowerInvariant();
    }

    /// <summary>
    /// IMAP: the address, otherwise the user name if that is an address. Outlook store: the address from discovery.
    /// PST: the address the user set. Null = "Other sources".
    /// </summary>
    public static string? AddressOf(AccountSettings a, string? userName = null) =>
        Normalize(a.EmailAddress) ?? (a.Kind == SourceKind.Imap ? Normalize(userName) : null);

    public static string? AddressOf(ImportEntry e) => Normalize(e.EmailAddress);

    /// <summary>All addresses of an import (primary first), normalized, without duplicates.</summary>
    public static IReadOnlyList<string> AddressesOf(ImportEntry e) =>
        new[] { Normalize(e.EmailAddress) }.Concat((e.ExtraAddresses ?? []).Select(Normalize)).Where(a => a is not null).Select(a => a!).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>"a@x.com, b@x.com" or "a@x.com;b@x.com" as a list. Null when one of the parts is no address (the caller names it).</summary>
    public static IReadOnlyList<string>? ParseList(string? text, out string? bad)
    {
        bad = null;
        var result = new List<string>();
        foreach (var part in (text ?? "").Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var n = Normalize(part);
            if (n is null) { bad = part; return null; }
            if (!result.Contains(n)) result.Add(n);
        }
        return result;
    }

    /// <summary>The list as one line for a text box ("a@x.com, b@x.com").</summary>
    public static string JoinList(IEnumerable<string> addresses) => string.Join(", ", addresses);

    public static string GroupIdOf(string? address) => address is null ? OtherId : "addr:" + address;

    /// <summary>
    /// Mappings for <see cref="IAccountGrouping.SetAccountGroupsAsync"/> in the address view. Manual account groups take precedence:
    /// an account in a manual group keeps that group. Imports follow their address.
    /// </summary>
    public static IReadOnlyList<AccountGroupMapping> Mappings(AppSettings settings, string otherName, Func<AccountSettings, string?>? userName = null)
    {
        var result = new List<AccountGroupMapping>();
        foreach (var a in settings.Accounts)
        {
            if (!string.IsNullOrWhiteSpace(a.AccountGroupId)) { result.Add(new(a.Id, AccountGroups.GroupIdOf(a), AccountGroups.GroupNameOf(settings, a))); continue; }
            result.Add(ForAddress(a.Id, AddressOf(a, userName?.Invoke(a)), otherName));
        }
        foreach (var i in settings.Imports)
        {
            if (!string.IsNullOrWhiteSpace(i.AccountGroupId))
            {
                var name = settings.AccountGroups.FirstOrDefault(g => g.Id == i.AccountGroupId)?.DisplayName ?? i.AccountGroupId!;
                result.Add(new(i.Id, i.AccountGroupId!, name));
                continue;
            }
            // One mapping per address: an import with two addresses is a member of both address groups.
            var addresses = AddressesOf(i);
            if (addresses.Count == 0) result.Add(ForAddress(i.Id, null, otherName));
            else foreach (var a in addresses) result.Add(ForAddress(i.Id, a, otherName));
        }
        return result;
    }

    private static AccountGroupMapping ForAddress(string accountId, string? address, string otherName) =>
        new(accountId, GroupIdOf(address), address ?? otherName);

    /// <summary>Addresses known to the settings (for the dropdown of the import dialog), sorted, without duplicates.</summary>
    public static IReadOnlyList<string> KnownAddresses(AppSettings settings, Func<AccountSettings, string?>? userName = null) =>
        settings.Accounts.Select(a => AddressOf(a, userName?.Invoke(a)))
            .Concat(settings.Imports.SelectMany(AddressesOf))
            .Where(x => x is not null).Select(x => x!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
}

/// <summary>Moves the old "PST imported once" accounts into import entries.</summary>
public static class ImportMigration
{
    /// <summary>
    /// Accounts with <see cref="AccountSettings.OneTimeImport"/> become <see cref="ImportEntry"/>s with the same id (archived mails and
    /// folder paths stay), the file name as display name, the e-mail address and manual group kept. Everything else is untouched.
    /// Running it twice changes nothing.
    /// </summary>
    public static AppSettings Apply(AppSettings s)
    {
        var old = s.Accounts.Where(a => a.OneTimeImport && a.Kind == SourceKind.PstFile && !string.IsNullOrWhiteSpace(a.PstFilePath)).ToList();
        if (old.Count == 0) return s;
        var entries = s.Imports.ToList();
        foreach (var a in old)
        {
            if (entries.Any(e => e.Id == a.Id)) continue;
            entries.Add(new ImportEntry
            {
                Id = a.Id,
                DisplayName = System.IO.Path.GetFileName(a.PstFilePath!),
                PstFilePath = a.PstFilePath!,
                EmailAddress = string.IsNullOrWhiteSpace(a.EmailAddress) ? null : a.EmailAddress.Trim(),
                AccountGroupId = a.AccountGroupId,
            });
        }
        var rest = s.Accounts.Where(a => !old.Contains(a)).ToList();
        return s with { Accounts = rest, Imports = entries };
    }
}

/// <summary>What the analysis of a PST file found, and what a quick sample read says about the speed.</summary>
public sealed record PstAnalysis(long MailCount, long TotalBytes, int FolderCount, int SampleCount, TimeSpan SampleElapsed)
{
    /// <summary>U6: which addresses the mails point to (headers only), the base of <see cref="AddressDetection"/>. Null = not looked at.</summary>
    public AddressEvidence? Evidence { get; init; }
}

/// <summary>
/// Addresses counted in a PST: senders of the items in the Sent folders (the owner's own addresses), and the To/Cc addresses of the other
/// mails. Counted over a sample of at most a few hundred items per kind; only headers are read.
/// </summary>
public sealed record AddressEvidence(
    IReadOnlyDictionary<string, int> SentSenders, int SentItems,
    IReadOnlyDictionary<string, int> ReceivedRecipients, int ReceivedItems);

/// <summary>Estimated duration as a range, from the speed of the sample read.</summary>
public sealed record ImportEstimate(TimeSpan Low, TimeSpan High)
{
    /// <summary>The real run is slower than a bare read (archive file, index): the range is wide on purpose.</summary>
    private const double LowFactor = 1.5;
    private const double HighFactor = 3.0;

    public static ImportEstimate? From(PstAnalysis a)
    {
        if (a.MailCount <= 0 || a.SampleCount <= 0 || a.SampleElapsed <= TimeSpan.Zero) return null;
        var perMail = a.SampleElapsed.TotalSeconds / a.SampleCount;
        var raw = perMail * a.MailCount;
        return new ImportEstimate(RoundDown(TimeSpan.FromSeconds(raw * LowFactor)), RoundUp(TimeSpan.FromSeconds(raw * HighFactor)));
    }

    /// <summary>Rounds to a step that reads well: 1 minute below 10 minutes, 5 minutes below 2 hours, 15 minutes above.</summary>
    private static TimeSpan Step(TimeSpan t) => t < TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(1) : t < TimeSpan.FromHours(2) ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(15);

    private static TimeSpan RoundDown(TimeSpan t)
    {
        var step = Step(t);
        var n = Math.Floor(t / step);
        return n < 1 ? TimeSpan.Zero : step * n;
    }

    private static TimeSpan RoundUp(TimeSpan t)
    {
        var step = Step(t);
        return step * Math.Max(1, Math.Ceiling(t / step));
    }
}

/// <summary>Result of an import run, shown at the end of the dialog.</summary>
public sealed record ImportResult(long New, long AlreadyInArchive, IReadOnlyList<ImportSkipped> Skipped);

public sealed record ImportSkipped(string Item, string Reason);
