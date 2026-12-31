using System.Buffers.Binary;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Microsoft.Data.Sqlite;
using OpenMcdf;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// An email was archived as it came in. Then the user has read, answered or forwarded it and moved it to another folder of the PST file, where it has a new id. Outlook notes in the item what was done with
/// it; that is no other content, and the look through the mailbox must not store it once more.
/// </summary>
public sealed class AnsweredMailTests
{
    private const string Id = "answered";
    private static readonly DateTime Sent = new(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    private static void SetFixed(Storage s, uint tag, long value)
    {
        const string list = "__properties_version1.0";
        byte[] l;
        using (var read = s.OpenStream(list)) { l = new byte[read.Length]; read.ReadExactly(l); }
        var at = 32;
        while (at < l.Length && BinaryPrimitives.ReadUInt32LittleEndian(l.AsSpan(at)) != tag) at += 16;
        if (at == l.Length)
        {
            Array.Resize(ref l, at + 16);
            BinaryPrimitives.WriteUInt32LittleEndian(l.AsSpan(at), tag);
            BinaryPrimitives.WriteUInt32LittleEndian(l.AsSpan(at + 4), 6);
        }
        BinaryPrimitives.WriteInt64LittleEndian(l.AsSpan(at + 8), value);
        s.Delete(list);
        using var write = s.CreateStream(list);
        write.Write(l);
        write.Flush();
    }

    /// <param name="state">What the user did with it: Outlook writes icon, last action and its time, and the read mark.</param>
    private static byte[] Msg(int export, bool messageId, string state = "new", string change = "")
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.com", "Max"), change == "subject" ? "Offer 2" : "Offer", draft: false) { BodyText = change == "text" ? "Other text" : "Text", SentOn = Sent };
        if (messageId) email.InternetMessageId = "<offer@example.com>";
        email.Recipients.AddTo(change == "recipient" ? "bert@example.com" : "anna@example.com", "Anna");
        email.Attachments.Add(new MemoryStream([1, 2, change == "attachment" ? (byte)4 : (byte)3]), "a.bin");
        using var plain = new MemoryStream();
        email.Save(plain);
        using var edit = new MemoryStream();
        edit.Write(plain.ToArray());
        edit.Position = 0;
        using (var root = RootStorage.Open(edit, StorageModeFlags.LeaveOpen))
        {
            SetFixed(root, 0x30070040, 1000 + export);
            SetFixed(root, 0x30080040, 2000 + export);
            var (icon, action) = state switch { "new" => (0xFFFFFFFF, 0), "read" => (0x100u, 0), "answered" => (0x105u, 102), _ => (0x106u, 104) };
            SetFixed(root, 0x10800003, icon);
            if (action != 0) { SetFixed(root, 0x10810003, action); SetFixed(root, 0x10820040, Sent.AddDays(1).ToFileTimeUtc()); }
            root.Flush();
        }
        return edit.ToArray();
    }

    /// <summary>How many copies the look through the mailbox adds.</summary>
    private static async Task<long> AddedAsync(bool messageId, string state, string change)
    {
        using var b = new LegacyBench();
        BenchMail Mail(string subject) => new(Id) { Subject = subject, MessageId = messageId ? "offer@example.com" : null, Date = new DateTimeOffset(Sent) };
        var row = new FolderSource.Row("E1", "Inbox", 1, Mail("Offer")) { NewIds = true, Msg = e => Msg(e, messageId) };
        var rows = new List<FolderSource.Row> { row, new("top", "Projects", 100, new BenchMail("top")) };
        async Task<AccountRunResult> RunAsync()
        {
            await using var store = b.OpenStore();
            using var index = new SqliteSearchIndex(Path.Combine(b.Local, "index.db"));
            return await new ArchiveRunner(store, index, new MessageParser(), new DelegateMailSourceFactory(a => new FolderSource(a.Id, a.Kind, rows, ["Inbox", "Projects"]) { Export = b.NextExport() }), b.Local, null, b.Clock)
                .RunAccountAsync(b.Account(Id) with { Kind = SourceKind.OutlookStore }, new AccountRunOptions { AllowDelete = false }, null, default);
        }
        Assert.Equal(2, (await RunAsync()).Added);
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", Id + ".db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM meta WHERE key LIKE 'recheck%'";               // as after the update
            cmd.ExecuteNonQuery();
        }
        row.Msg = e => Msg(e, messageId, state, change);
        row.MoveTo("Projects", Mail(change == "subject" ? "Offer 2" : "Offer"));
        var added = (await RunAsync()).Added;
        Assert.NotNull(row.Seen);
        Assert.Equal(0, (await RunAsync()).Added);
        return added;
    }

    public static TheoryData<string, bool> States() { var d = new TheoryData<string, bool>(); foreach (var s in new[] { "new", "read", "answered", "forwarded" }) { d.Add(s, true); d.Add(s, false); } return d; }

    [Theory]
    [MemberData(nameof(States))]
    public async Task What_the_user_did_with_it_makes_no_second_copy(string state, bool messageId) => Assert.Equal(0, await AddedAsync(messageId, state, ""));

    public static TheoryData<string, bool> Changes() { var d = new TheoryData<string, bool>(); foreach (var s in new[] { "text", "subject", "recipient", "attachment" }) { d.Add(s, true); d.Add(s, false); } return d; }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Other_content_is_stored_also_when_it_was_answered(string change, bool messageId) => Assert.Equal(1, await AddedAsync(messageId, "answered", change));
}
