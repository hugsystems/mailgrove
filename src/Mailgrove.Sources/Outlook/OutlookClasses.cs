namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Which Outlook item classes (<c>OlObjectClass</c>) are archived from a mail folder. In an archive every message that was sent or
/// received is mail, not only <c>IPM.Note</c>. Values from the OlObjectClass list (Microsoft Learn), not guessed.
/// </summary>
internal static class OutlookClasses
{
    private static readonly Dictionary<int, string> Archivable = new()
    {
        [43] = "Mail",
        [45] = "Post",
        [46] = "Report",
        [47] = "Remote item",
        [49] = "Task request",
        [50] = "Task request update",
        [51] = "Task request accepted",
        [52] = "Task request declined",
        [53] = "Meeting request",
        [54] = "Meeting cancellation",
        [55] = "Meeting response (declined)",
        [56] = "Meeting response (accepted)",
        [57] = "Meeting response (tentative)",
        [104] = "Sharing",
        [181] = "Meeting forward notification",
    };

    /// <summary>Classes that are not messages (appointment, contact, task, note, ...). They are counted in a notice, never exported.</summary>
    private static readonly Dictionary<int, string> Known = new()
    {
        [26] = "Appointment", [40] = "Contact", [41] = "Document", [42] = "Journal", [44] = "Note", [48] = "Task",
        [69] = "Distribution list", [102] = "Conflict", [113] = "Storage item",
    };

    public static bool IsArchivable(int olObjectClass) => Archivable.ContainsKey(olObjectClass);

    /// <summary>Readable name for a class that is left out (for the notice).</summary>
    public static string NameOf(int olObjectClass) =>
        Known.TryGetValue(olObjectClass, out var name) ? name : Archivable.TryGetValue(olObjectClass, out var a) ? a : "class " + olObjectClass;
}

/// <summary>Sender and recipient addresses. Exchange reports the legacy DN (/O=...) as the address; the SMTP address is needed.</summary>
internal static class OutlookAddresses
{
    /// <summary>
    /// SMTP address of the sender: PR_SENDER_SMTP_ADDRESS, then (for type "EX") the Exchange user's primary SMTP address, then the
    /// address as Outlook reports it (for "EX" that is the DN, the last resort). Null when there is nothing.
    /// </summary>
    public static string? PickSender(string? senderEmailType, string? senderEmailAddress, string? smtpProperty, string? exchangeSmtp)
    {
        if (IsSmtp(smtpProperty)) return smtpProperty!.Trim();
        if (string.Equals(senderEmailType, "EX", StringComparison.OrdinalIgnoreCase) && IsSmtp(exchangeSmtp)) return exchangeSmtp!.Trim();
        return string.IsNullOrWhiteSpace(senderEmailAddress) ? null : senderEmailAddress;
    }

    /// <summary>True when the sender needs the (costly) Exchange lookup: an EX address and no usable SMTP property.</summary>
    public static bool NeedsExchangeLookup(string? senderEmailType, string? smtpProperty) =>
        string.Equals(senderEmailType, "EX", StringComparison.OrdinalIgnoreCase) && !IsSmtp(smtpProperty);

    /// <summary>"Name &lt;smtp&gt;", or just the name / address when one part is missing or both are the same.</summary>
    public static string FormatRecipient(string? displayName, string? smtp)
    {
        var name = displayName?.Trim();
        var address = IsSmtp(smtp) ? smtp!.Trim() : null;
        if (address is null) return name ?? "";
        if (string.IsNullOrEmpty(name) || string.Equals(name, address, StringComparison.OrdinalIgnoreCase)) return address;
        return $"{name} <{address}>";
    }

    private static bool IsSmtp(string? value) => !string.IsNullOrWhiteSpace(value) && value.Contains('@') && !value.StartsWith('/');
}
