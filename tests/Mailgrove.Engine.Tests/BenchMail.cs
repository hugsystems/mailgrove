using System.Text;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// An invented email as a mailbox holds it. <see cref="Bytes"/> writes it out: another <paramref name="export"/> number gives other bytes with the
/// same content, like Outlook does when it exports the same item twice.
/// </summary>
internal sealed record BenchMail(string Key)
{
    public string? MessageId { get; init; } = Key + "@example.com";
    public string Subject { get; init; } = "Subject " + Key;
    public string From { get; init; } = "Anna Example <anna@example.com>";
    public string To { get; init; } = "Bert Example <bert@example.com>";
    public string Cc { get; init; } = "";
    public string Bcc { get; init; } = "";
    public string Text { get; init; } = "Text of " + Key;
    public string? ListId { get; init; }
    /// <summary>Delivered by a server (a received mail); false = the copy in "Sent".</summary>
    public bool Received { get; init; } = true;
    public (string Name, string Content)[] Attachments { get; init; } = [];
    public DateTimeOffset Date { get; init; } = new(2024, 3, 1, 10, 0, 0, TimeSpan.Zero);
    /// <summary>What the header says; the text is written in UTF-8, or byte by byte when it is another one.</summary>
    public string Charset { get; init; } = "utf-8";
    /// <summary>Text in front of the first part (only with attachments).</summary>
    public string? Preamble { get; init; }
    public string? Importance { get; init; }
    /// <summary>Header lines about the delivery ("Delivered-To: anna@example.com"), as they are.</summary>
    public string[] DeliveryHeaders { get; init; } = [];
    /// <summary>Bytes no reader can make sense of.</summary>
    public bool Garbage { get; init; }

    public byte[] Bytes(int export)
    {
        if (Garbage) return Encoding.ASCII.GetBytes($"\0\0broken {Key} {export}\0");
        var sb = new StringBuilder();
        void Header(string name, string? value) { if (!string.IsNullOrEmpty(value)) sb.Append(name).Append(": ").Append(value).Append("\r\n"); }
        if (Received) Header("Received", $"from mx{export}.example.net by mail.example.com; Fri, 01 Mar 2024 10:00:0{export % 10} +0000");
        foreach (var line in DeliveryHeaders) sb.Append(line).Append("\r\n");
        Header("X-Export", export.ToString());
        Header("From", From); Header("To", To); Header("Cc", Cc); Header("Bcc", Bcc);
        Header("Subject", Subject); Header("Date", Date.ToString("r")); Header("List-Id", ListId);
        Header("Message-ID", MessageId is null ? null : "<" + MessageId + ">");
        Header("Importance", Importance);
        Header("MIME-Version", "1.0");
        if (Attachments.Length == 0) return (Charset == "utf-8" ? Encoding.UTF8 : Encoding.Latin1).GetBytes(sb + $"Content-Type: text/plain; charset={Charset}\r\n\r\n" + Text + "\r\n");
        var boundary = "b" + export;
        sb.Append($"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n\r\n{(Preamble is null ? "" : Preamble + "\r\n")}--{boundary}\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{Text}\r\n");
        foreach (var (name, content) in Attachments)
            sb.Append($"--{boundary}\r\nContent-Type: application/octet-stream; name=\"{name}\"\r\nContent-Disposition: attachment; filename=\"{name}\"\r\n" +
                      $"Content-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(content))}\r\n");
        return Encoding.UTF8.GetBytes(sb + $"--{boundary}--\r\n");
    }
}
