using System.Text;
using System.Text.Json;
using Mailgrove.Agent;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.Engine.Tests;

/// <summary>"preview &lt;sha&gt; --json": header, text, sanitized HTML and attachment list for the reading preview of the Outlook pane.</summary>
public class PreviewCommandTests
{
    private static async Task<(InMemoryArchiveStore Store, string Sha)> StoreWith(byte[] bytes)
    {
        var store = new InMemoryArchiveStore();
        var put = await store.PutAsync(new MessageEnvelope
        {
            AccountId = "a", FolderPath = "F", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Eml,
        }, new MemoryStream(bytes), CancellationToken.None);
        return (store, put.Sha256);
    }

    private static async Task<(int Exit, JsonElement Json, string Raw)> Preview(string[] args, IArchiveStore store, Func<bool>? reachable = null)
    {
        var cmd = CommandLine.Parse(args);
        Assert.Null(cmd.Error);
        var output = new StringWriter();
        var exit = await JsonCommands.PreviewAsync(cmd, () => store, RealBackend.CreateParser, reachable ?? (() => true), output, CancellationToken.None);
        var line = output.ToString().TrimEnd();
        Assert.DoesNotContain('\n', line);   // exactly one JSON object
        return (exit, JsonDocument.Parse(line).RootElement.Clone(), line);
    }

    private const string HtmlMail =
        "From: Anna Berger <anna.berger@berger-bau.example>\r\n" +
        "To: Petra Neumann <p.neumann@neumann-elektro.example>\r\n" +
        "Cc: kaufmann@example.test\r\n" +
        "Subject: =?utf-8?B?RGFjaGJhdTogTmFjaHRyYWcgRMOkbW11bmc=?=\r\n" +
        "Date: Tue, 12 Aug 2025 10:00:00 +0200\r\n" +
        "Message-ID: <abc@berger-bau.example>\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: multipart/mixed; boundary=\"B\"\r\n\r\n" +
        "--B\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" +
        "<html><body><p>Hallo <b>Petra</b>,</p><script>alert(1)</script><img src=\"https://tracker.example/p.gif\" width=\"200\" height=\"100\" alt=\"Logo\"></body></html>\r\n" +
        "--B\r\nContent-Type: application/pdf; name=\"Abnahme.pdf\"\r\nContent-Disposition: attachment; filename=\"Abnahme.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
        "JVBERi0xLjQK\r\n--B--\r\n";

    /// <summary>The marks in the file, or what was noted since. They are only added to the output.</summary>
    [Fact]
    public async Task Preview_shows_flag_and_categories()
    {
        var store = new InMemoryArchiveStore();
        using var index = new InMemorySearchIndex();
        var env = new MessageEnvelope { AccountId = "a", FolderPath = "F", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Msg };
        async Task<JsonElement> Marks(MarkedMsg msg, MailMarks? noted)
        {
            var put = await store.PutAsync(env, new MemoryStream(msg.Bytes()), default);
            await index.AddAsync([new IndexDocument(new ArchivedMessage(put.Sha256, put.Size, env, ""), "", "")], default);
            if (noted is not null) await index.SetMarksAsync(put.Sha256, "a", "F", noted, default);
            var output = new StringWriter();
            Assert.Equal(0, await JsonCommands.PreviewAsync(CommandLine.Parse(["preview", put.Sha256, "--json"]), () => store, RealBackend.CreateParser, () => true, output, default, () => index));
            return JsonDocument.Parse(output.ToString()).RootElement.GetProperty("marks").Clone();
        }
        Assert.Equal(JsonValueKind.Null, (await Marks(new MarkedMsg("p1"), null)).ValueKind);
        var inFile = await Marks(new MarkedMsg("p2", Flag: 2, Categories: ["Customer"]), null);
        Assert.Equal(("flagged", "Follow up", "2024-03-15", "Customer"), (inFile.GetProperty("flag").GetString(), inFile.GetProperty("text").GetString(), inFile.GetProperty("due").GetString(), inFile.GetProperty("categories")[0].GetString()));
        Assert.Equal("complete", (await Marks(new MarkedMsg("p3", Flag: 2), new MailMarks { Flag = MailMarks.Complete })).GetProperty("flag").GetString());
        Assert.Equal(JsonValueKind.Null, (await Marks(new MarkedMsg("p4", Flag: 2), MailMarks.None)).ValueKind);
    }

    [Theory]
    [InlineData("en", "Follow up · due 1/15/2027", "Completed on 1/16/2027")]
    [InlineData("de", "Zur Nachverfolgung · fällig am 15.01.2027", "Erledigt am 16.01.2027")]
    public void The_flag_as_a_line(string language, string flagged, string complete)
    {
        using var _ = Mailgrove.Localization.Loc.Scope(language);
        Assert.Equal(flagged, MarksText.Flag(new MailMarks { Flag = MailMarks.Flagged, Due = "2027-01-15" }));
        Assert.Equal("Call", MarksText.Flag(new MailMarks { Flag = MailMarks.Flagged, Text = "Call" }));
        Assert.Equal(complete, MarksText.Flag(new MailMarks { Flag = MailMarks.Complete, CompletedAt = new DateTimeOffset(new DateTime(2027, 1, 16, 12, 0, 0, DateTimeKind.Local)) }));
        Assert.Equal("", MarksText.Flag(new MailMarks { Categories = ["a"] }));
    }

    [Fact]
    public async Task Preview_returns_header_text_sanitized_html_and_attachments_in_one_json_line()
    {
        var (store, sha) = await StoreWith(Encoding.UTF8.GetBytes(HtmlMail));
        var (exit, json, raw) = await Preview(["preview", sha, "--json"], store);

        Assert.Equal(0, exit);
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(sha, json.GetProperty("sha256").GetString());
        Assert.Equal("eml", json.GetProperty("format").GetString());
        Assert.Equal("Dachbau: Nachtrag Dämmung", json.GetProperty("subject").GetString());
        Assert.Contains("Anna Berger", json.GetProperty("from").GetString());
        Assert.Contains("p.neumann@neumann-elektro.example", json.GetProperty("to")[0].GetString());
        Assert.Contains("kaufmann@example.test", json.GetProperty("cc")[0].GetString());
        Assert.Equal(2025, json.GetProperty("date").GetDateTimeOffset().Year);
        Assert.Contains("Hallo", json.GetProperty("text").GetString());
        Assert.DoesNotContain("alert(1)", json.GetProperty("html").GetString());
        Assert.DoesNotContain("tracker.example", json.GetProperty("html").GetString());
        Assert.True(json.GetProperty("blockedRemote").GetInt32() >= 1);
        var attachment = json.GetProperty("attachments").EnumerateArray().Single();
        Assert.Equal("Abnahme.pdf", attachment.GetProperty("name").GetString());
        Assert.Equal("application/pdf", attachment.GetProperty("contentType").GetString());
        Assert.Contains("Dämmung", raw);   // umlauts stay readable
    }

    [Fact]
    public async Task Preview_text_only_skips_the_html_but_keeps_header_text_and_attachments()
    {
        var (store, sha) = await StoreWith(Encoding.UTF8.GetBytes(HtmlMail));
        var (exit, json, _) = await Preview(["preview", sha, "--json", "--text-only"], store);

        Assert.Equal(0, exit);
        Assert.Equal("", json.GetProperty("html").GetString());
        Assert.Contains("Hallo", json.GetProperty("text").GetString());
        Assert.Equal("Abnahme.pdf", json.GetProperty("attachments")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Preview_detects_msg_by_ole_signature_and_never_throws_on_unreadable_content()
    {
        var garbage = new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3, 4 };
        var (store, sha) = await StoreWith(garbage);
        var (exit, json, _) = await Preview(["preview", sha, "--json"], store);
        Assert.Equal(0, exit);
        Assert.Equal("msg", json.GetProperty("format").GetString());
        Assert.Equal("", json.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Preview_unknown_hash_is_not_found_when_the_share_is_reachable_and_exit_4_when_it_is_not()
    {
        var (store, _) = await StoreWith([1]);
        var unknown = new string('b', 64);

        var (exit, json, _) = await Preview(["preview", unknown, "--json"], store, () => true);
        Assert.Equal(1, exit);
        Assert.Equal("not-found", json.GetProperty("error").GetProperty("code").GetString());

        var (exit2, json2, _) = await Preview(["preview", unknown, "--json"], store, () => false);
        Assert.Equal(4, exit2);
        Assert.Equal("share-unreachable", json2.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("nicht-hex")]
    [InlineData("ABC")]
    public async Task Preview_rejects_invalid_hashes(string sha)
    {
        var (store, _) = await StoreWith([1]);
        var (exit, json, _) = await Preview(["preview", sha, "--json"], store);
        Assert.Equal(2, exit);
        Assert.Equal("usage", json.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Preview_command_line_needs_a_hash_and_takes_exactly_one()
    {
        Assert.NotNull(CommandLine.Parse(["preview", "--json"]).Error);
        Assert.NotNull(CommandLine.Parse(["preview", new string('a', 64), "zweites", "--json"]).Error);
        var ok = CommandLine.Parse(["preview", new string('a', 64), "--json"]);
        Assert.Null(ok.Error);
        Assert.True(ok.Flag("json"));
    }
}
