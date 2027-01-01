using Mailgrove.Contracts;
using MimeKit;

namespace Mailgrove.Index;

/// <summary>
/// The addresses an email was delivered to, from the headers that the servers on its way add. They are no part of the content: the same email delivered to two addresses is one email. To and Cc often do not name
/// them (an alias, a mailing list, a blind copy).
/// </summary>
internal static class DeliveryHeaders
{
    private static readonly string[] Names = ["X-Original-To", "Delivered-To", "X-Envelope-To"];
    /// <summary>Limits for an email that was made to be a nuisance: every address can get into a line of the journal.</summary>
    private const int MaxAddresses = 100, MaxLength = 500;

    public static IReadOnlyList<string> Read(IEnumerable<(string Name, string Value)> headers)
    {
        var found = new List<string>();
        foreach (var (name, value) in headers)
            if (Names.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase)) found.AddRange(AddressesOf(value));
        return DeliveryAddresses.Union(found)?.Take(MaxAddresses).ToList() ?? [];
    }

    private static IEnumerable<string> AddressesOf(string value)
    {
        value = ContentPrinter.Collapse(new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()));
        if (value.Length == 0) return [];
        if (InternetAddressList.TryParse(Strict, value, out var list) && list.Mailboxes.Select(m => m.Address.Trim()).ToList() is { Count: > 0 } addresses && addresses.All(a => a.Contains('@'))) return addresses.Select(Cut);
        // Not a list of addresses: kept as it is written, because nobody can say what is meant.
        return [Cut(value)];
    }

    /// <summary>Never between the two halves of a character: half of one does not survive being written, and would look like a new address every time.</summary>
    private static string Cut(string text) => text.Length <= MaxLength ? text : text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)];

    private static readonly ParserOptions Strict = new() { AddressParserComplianceMode = RfcComplianceMode.Strict, AllowUnquotedCommasInAddresses = false };
}
