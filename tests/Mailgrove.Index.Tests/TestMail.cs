using System.Text;
using Mailgrove.Contracts;
using MimeKit;

namespace Mailgrove.Index.Tests;

/// <summary>Builds synthetic messages and index documents for tests. No real mail data.</summary>
internal static class TestMail
{
    public static MemoryStream ToStream(MimeMessage m)
    {
        var ms = new MemoryStream();
        m.WriteTo(ms);
        ms.Position = 0;
        return ms;
    }

    public static MimeMessage Simple(string subject, string text, string from = "Max Müller <max@example.test>",
        string to = "info@example.test", DateTimeOffset? date = null)
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse(from));
        m.To.Add(MailboxAddress.Parse(to));
        m.Subject = subject;
        m.Date = date ?? new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero);
        m.MessageId = "id-" + Guid.NewGuid().ToString("N") + "@example.test";
        m.Body = new TextPart("plain") { Text = text };
        return m;
    }

    public static MessageEnvelope Env(string account = "acc1", string folder = "Posteingang", string subject = "",
        string from = "", DateTimeOffset? date = null, bool attachments = false, string[]? to = null, string itemId = "1") => new()
    {
        AccountId = account,
        FolderPath = folder,
        Source = SourceKind.Imap,
        SourceItemId = itemId,
        Format = MessageFormat.Eml,
        Subject = subject,
        From = from,
        To = to ?? ["info@example.test"],
        Date = date ?? new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero),
        HasAttachments = attachments,
    };

    private static int _seq;

    public static IndexDocument Doc(string body, string subject = "Betreff", string from = "a@example.test",
        string account = "acc1", string folder = "Posteingang", DateTimeOffset? date = null, bool attachments = false,
        string attachmentNames = "", string[]? to = null)
    {
        var n = Interlocked.Increment(ref _seq);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("doc" + n + body + subject)))
            .ToLowerInvariant();
        var env = Env(account, folder, subject, from, date, attachments, to, itemId: n.ToString());
        return new IndexDocument(new ArchivedMessage(sha, 1000, env, "pack-1"), body, attachmentNames);
    }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mailgrove-idx-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path, true); } catch { /* best effort */ }
    }
}
