using Mailgrove.Contracts;
using XstReader;

namespace Mailgrove.Sources.Pst;

/// <summary>Envelope extraction and filtering on XstReader messages.</summary>
internal static class PstMessageInfo
{
    private const ushort PidMessageClass = 0x001A;
    private const ushort PidSenderName = 0x0C1A;
    private const ushort PidSenderEmail = 0x0C1F;
    private const ushort PidSentRepName = 0x0042;
    private const ushort PidSentRepEmail = 0x0065;

    /// <summary>Mail and mail-like items (notes, meeting mails, reports, posts). Contacts, calendar, tasks are skipped.</summary>
    public static bool IsMailLike(XstMessage m)
    {
        var cls = m.Properties?.Get(PidMessageClass)?.Value as string;
        if (string.IsNullOrEmpty(cls)) return true;
        return cls.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("IPM.Schedule", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("IPM.Post", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("REPORT.", StringComparison.OrdinalIgnoreCase);
    }

    public static DateTimeOffset? GetDate(XstMessage m)
    {
        DateTime? dt = m.ReceivedTime ?? m.Date ?? m.SubmittedTime;
        if (dt is not { } d) return null;
        // PST times are UTC; XstReader returns them as DateTime of unspecified kind.
        return new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc));
    }

    public static bool IsOlderThan(XstMessage m, DateTimeOffset? limit) =>
        limit is null || GetDate(m) is not { } date || date < limit;

    public static string GetFrom(XstMessage m)
    {
        var props = m.Properties;
        var name = props?.Get(PidSenderName)?.Value as string ?? props?.Get(PidSentRepName)?.Value as string ?? m.From ?? "";
        var addr = props?.Get(PidSenderEmail)?.Value as string ?? props?.Get(PidSentRepEmail)?.Value as string ?? "";
        return Format(name, addr);
    }

    /// <summary>Recipients of the given XstReader recipient type ("To" or "Cc").</summary>
    public static IEnumerable<string> GetRecipients(XstMessage m, string type)
    {
        var items = m.Recipients?.Items;
        if (items is null) yield break;
        foreach (var r in items)
            if (string.Equals(r.RecipientType.ToString(), type, StringComparison.OrdinalIgnoreCase))
                yield return Format(r.DisplayName ?? "", r.Address ?? "");
    }

    private const ushort PidSenderSmtp = 0x5D01;
    private const ushort PidSentRepSmtp = 0x5D02;

    /// <summary>The sender's SMTP address (not an Exchange DN) for the address detection, or null.</summary>
    public static string? SenderAddress(XstMessage m)
    {
        var props = m.Properties;
        foreach (var id in new[] { PidSenderSmtp, PidSentRepSmtp, PidSenderEmail, PidSentRepEmail })
            if (props?.Get(id)?.Value as string is { } v && AddressDetection.Clean(v) is { } clean) return clean;
        return null;
    }

    /// <summary>To and Cc addresses of a received mail for the address detection (DNs and no-reply addresses are dropped later).</summary>
    public static IEnumerable<string> RecipientAddresses(XstMessage m)
    {
        var items = m.Recipients?.Items;
        if (items is null) yield break;
        foreach (var r in items)
        {
            var type = r.RecipientType.ToString();
            if (!string.Equals(type, "To", StringComparison.OrdinalIgnoreCase) && !string.Equals(type, "Cc", StringComparison.OrdinalIgnoreCase)) continue;
            if (AddressDetection.Clean(r.Address) is { } a) yield return a;
        }
    }

    public static MessageEnvelope BuildEnvelope(string accountId, string folderPath, string itemId, XstMessage m) => new()
    {
        AccountId = accountId,
        FolderPath = folderPath,
        Source = SourceKind.PstFile,
        SourceItemId = itemId,
        Format = MessageFormat.Eml,
        Date = GetDate(m),
        Subject = m.Subject ?? "",
        From = GetFrom(m),
        To = GetRecipients(m, "To").ToList(),
        Cc = GetRecipients(m, "Cc").ToList(),
        MessageIdHeader = string.IsNullOrWhiteSpace(m.InternetMessageId) ? null : m.InternetMessageId.Trim(),
        HasAttachments = m.Attachments.Files().Any(),
    };

    private static string Format(string name, string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return name;
        if (string.IsNullOrWhiteSpace(name) || name == address) return address;
        return $"{name} <{address}>";
    }
}
