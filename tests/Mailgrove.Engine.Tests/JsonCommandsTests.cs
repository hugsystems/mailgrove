using System.Text.Json;
using Mailgrove.Agent;
using Mailgrove.Contracts;
using Mailgrove.Engine.InMemory;

namespace Mailgrove.Engine.Tests;

/// <summary>Machine interface of the agent for the Outlook add-in: "search --json" and "extract" (brief O4).</summary>
public class JsonCommandsTests
{
    private sealed class RecordingIndex(SearchResult result) : ISearchIndex
    {
        public SearchQuery? Last;
        public bool Disposed;
        public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct) { Last = query; return Task.FromResult(result); }
        public void Dispose() => Disposed = true;
        public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct) => throw new NotSupportedException();
        public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ContainsAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private static SearchHit Hit(string subject, MessageFormat format = MessageFormat.Msg) =>
        new(new ArchivedMessage(new string('a', 64), 10, new MessageEnvelope
        {
            AccountId = "test-pst", FolderPath = "Projekte/Dachbau", Source = SourceKind.OutlookStore, SourceItemId = "x",
            Format = format, Date = new DateTimeOffset(2024, 8, 12, 10, 0, 0, TimeSpan.FromHours(2)),
            Subject = subject, From = "Anna Berger <anna.berger@berger-bau.example>", HasAttachments = true,
        }, ""), "…Dachbau…", 1);

    private static async Task<(int Exit, JsonElement Json)> Search(string[] args, ISearchIndex index, string? problem = null)
    {
        var cmd = CommandLine.Parse(args);
        Assert.Null(cmd.Error);
        var output = new StringWriter();
        var exit = await JsonCommands.SearchAsync(cmd, () => index, problem, output, CancellationToken.None);
        var line = output.ToString().TrimEnd();
        Assert.DoesNotContain('\n', line);          // exactly one JSON object
        return (exit, JsonDocument.Parse(line).RootElement.Clone());
    }

    [Fact]
    public async Task Search_writes_schema_1_with_total_hits_and_umlauts_unescaped()
    {
        var index = new RecordingIndex(new SearchResult([Hit("Dachbau: Nachtrag Dämmung")], 14, TimeSpan.FromMilliseconds(12.4)));
        var (exit, json) = await Search(["search", "--json", "--limit", "5", "Dachbau"], index);

        Assert.Equal(0, exit);
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(14, json.GetProperty("total").GetInt64());
        Assert.Equal(1, json.GetProperty("shown").GetInt32());
        Assert.Equal(12, json.GetProperty("elapsedMs").GetInt64());
        var hit = json.GetProperty("hits")[0];
        Assert.Equal("Dachbau: Nachtrag Dämmung", hit.GetProperty("subject").GetString());
        Assert.Equal("Projekte/Dachbau", hit.GetProperty("folder").GetString());
        Assert.Equal("test-pst", hit.GetProperty("accountId").GetString());
        Assert.Equal("msg", hit.GetProperty("format").GetString());
        Assert.True(hit.GetProperty("hasAttachments").GetBoolean());
        Assert.Equal(new string('a', 64), hit.GetProperty("sha256").GetString());
        Assert.Equal(2024, hit.GetProperty("date").GetDateTimeOffset().Year);
        // U1: where the mail came from and its id there, so that the Outlook pane can select it in Outlook
        Assert.Equal("outlook", hit.GetProperty("source").GetString());
        Assert.Equal("x", hit.GetProperty("itemId").GetString());
        Assert.Equal(5, index.Last!.Take);
        Assert.Equal("Dachbau", index.Last.Text);
        Assert.True(index.Disposed);
    }

    [Fact]
    public async Task Search_passes_filters_and_end_date_is_inclusive()
    {
        var index = new RecordingIndex(new SearchResult([], 0, TimeSpan.Zero));
        var (exit, _) = await Search(["search", "--json", "--account", "test-pst", "--folder", "Projekte", "--from", "2024-01-01", "--to", "2024-01-31", "from:\"Anna Berger\""], index);

        Assert.Equal(0, exit);
        var q = index.Last!;
        Assert.Equal("from:\"Anna Berger\"", q.Text);
        Assert.Equal("test-pst", q.AccountId);
        Assert.Equal("Projekte", q.FolderPath);
        Assert.Equal(new DateTime(2024, 1, 1), q.From!.Value.DateTime);
        Assert.Equal(new DateTime(2024, 1, 31, 23, 59, 59), q.To!.Value.DateTime);   // the index includes the bound: midnight would let in the next day
        Assert.Equal(JsonCommands.DefaultLimit, q.Take);
    }

    [Theory]
    [InlineData("--limit", "0")]
    [InlineData("--limit", "1001")]
    [InlineData("--limit", "abc")]
    [InlineData("--limit", "-3")]
    [InlineData("--from", "2024-13-01")]
    [InlineData("--to", "gestern")]
    public async Task Search_bad_options_are_a_json_usage_error_with_exit_2(string option, string value)
    {
        var index = new RecordingIndex(new SearchResult([], 0, TimeSpan.Zero));
        var (exit, json) = await Search(["search", "--json", option, value, "x"], index);

        Assert.Equal(2, exit);
        Assert.Equal("usage", json.GetProperty("error").GetProperty("code").GetString());
        Assert.Null(index.Last);
    }

    [Fact]
    public async Task Search_without_index_reports_index_missing_and_does_not_open_the_database()
    {
        var opened = false;
        var cmd = CommandLine.Parse(["search", "--json", "x"]);
        var output = new StringWriter();
        var exit = await JsonCommands.SearchAsync(cmd, () => { opened = true; throw new InvalidOperationException(); }, "Der Suchindex fehlt noch.", output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.False(opened);
        var error = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("error");
        Assert.Equal("index-missing", error.GetProperty("code").GetString());
        Assert.Contains("Suchindex", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Search_failure_of_the_index_becomes_search_failed()
    {
        var cmd = CommandLine.Parse(["search", "--json", "x"]);
        var output = new StringWriter();
        var exit = await JsonCommands.SearchAsync(cmd, () => throw new IOException("Datenbank gesperrt"), null, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal("search-failed", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Search_cancellation_exits_130()
    {
        using var cts = new CancellationTokenSource();
        var cmd = CommandLine.Parse(["search", "--json", "x"]);
        var output = new StringWriter();
        var exit = await JsonCommands.SearchAsync(cmd, () => throw new OperationCanceledException(), null, output, cts.Token);

        Assert.Equal(130, exit);
        Assert.Equal("cancelled", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Plain_search_accepts_limit_and_json_flag_syntax()
    {
        Assert.Null(CommandLine.Parse(["search", "--limit", "5", "a", "b"]).Error);
        Assert.Equal("a b", CommandLine.Parse(["search", "--json", "a", "b"]).Positional);
        Assert.NotNull(CommandLine.Parse(["search", "--json", "--limit"]).Error);
    }

    [Fact]
    public async Task Accounts_lists_id_name_and_count_and_reports_a_missing_index()
    {
        var tree = new List<FolderNode> { new("test-pst", "test-pst", "", 124, []) };
        var output = new StringWriter();
        var exit = await JsonCommands.AccountsAsync(() => new TreeIndex(tree), t => t.Select(n => n with { AccountName = "Mailgrove-Test (PST)" }).ToList(), null, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var a = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("accounts")[0];
        Assert.Equal("test-pst", a.GetProperty("id").GetString());
        Assert.Equal("Mailgrove-Test (PST)", a.GetProperty("name").GetString());
        Assert.Equal(124, a.GetProperty("count").GetInt64());
        // without a description of the account the new fields are null
        Assert.Equal(JsonValueKind.Null, a.GetProperty("kind").ValueKind);
        Assert.Equal(JsonValueKind.Null, a.GetProperty("storeId").ValueKind);

        var missing = new StringWriter();
        Assert.Equal(1, await JsonCommands.AccountsAsync(() => throw new InvalidOperationException(), t => t, "fehlt", missing, CancellationToken.None));
        Assert.Contains("index-missing", missing.ToString());
        Assert.True(CommandLine.Parse(["accounts", "--json"]).Flag("json"));
    }

    [Fact]
    public async Task Accounts_describe_kind_address_and_Outlook_store_from_the_settings()
    {
        var tree = new List<FolderNode> { new("ost", "ost", "", 5, []), new("imap", "imap", "", 7, []) };
        var settings = new AppSettings
        {
            Accounts =
            [
                new AccountSettings { Id = "ost", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreId = "STORE1", EmailAddress = "Me@Example.test" },
                new AccountSettings { Id = "imap", DisplayName = "i", Kind = SourceKind.Imap, ImapHost = "h", EmailAddress = "me@example.test" },
            ],
        };
        var output = new StringWriter();

        await JsonCommands.AccountsAsync(() => new TreeIndex(tree), t => t, null, output, CancellationToken.None, settings);

        var list = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("accounts");
        var ost = list[0]; var imap = list[1];
        Assert.Equal("outlook", ost.GetProperty("kind").GetString());
        Assert.Equal("STORE1", ost.GetProperty("storeId").GetString());
        Assert.Equal("me@example.test", ost.GetProperty("address").GetString());
        Assert.Equal("imap", imap.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, imap.GetProperty("storeId").ValueKind);
        Assert.Equal("me@example.test", imap.GetProperty("address").GetString());
    }

    private sealed class TreeIndex(IReadOnlyList<FolderNode> tree) : ISearchIndex
    {
        public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct) => Task.FromResult(tree);
        public void Dispose() { }
        public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct) => throw new NotSupportedException();
        public Task AddAsync(IReadOnlyList<IndexDocument> docs, CancellationToken ct) => throw new NotSupportedException();
        public Task AddLocationAsync(string sha256, MessageEnvelope envelope, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ContainsAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task<ArchivedMessage?> GetAsync(string sha256, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    // ---- extract ----

    private static async Task<(int Exit, JsonElement Json)> Extract(string[] args, IArchiveStore store, Func<bool>? reachable = null)
    {
        var cmd = CommandLine.Parse(args);
        Assert.Null(cmd.Error);
        var output = new StringWriter();
        var exit = await JsonCommands.ExtractAsync(cmd, () => store, reachable ?? (() => true), output, CancellationToken.None);
        return (exit, JsonDocument.Parse(output.ToString().TrimEnd()).RootElement.Clone());
    }

    private static async Task<(InMemoryArchiveStore Store, string Sha)> StoreWith(byte[] bytes)
    {
        var store = new InMemoryArchiveStore();
        var put = await store.PutAsync(new MessageEnvelope
        {
            AccountId = "a", FolderPath = "F", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Eml,
        }, new MemoryStream(bytes), CancellationToken.None);
        return (store, put.Sha256);
    }

    [Fact]
    public async Task Extract_writes_the_bytes_unchanged_and_reports_path_and_format()
    {
        var eml = System.Text.Encoding.UTF8.GetBytes("Subject: Grüße\r\n\r\nText");
        var (store, sha) = await StoreWith(eml);
        var dir = Path.Combine(Path.GetTempPath(), "mg-extract-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(dir, "neu", "mail.eml");
        try
        {
            var (exit, json) = await Extract(["extract", sha, "--out", target], store);

            Assert.Equal(0, exit);
            Assert.Equal(eml, await File.ReadAllBytesAsync(target));
            Assert.Equal("eml", json.GetProperty("format").GetString());
            Assert.Equal(target, json.GetProperty("path").GetString());
            Assert.Equal(eml.Length, json.GetProperty("size").GetInt64());
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*.part"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Extract_succeeds_when_the_target_is_held_open_and_already_holds_exactly_this_message()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("Subject: nochmal\r\n\r\nText");
        var (store, sha) = await StoreWith(bytes);
        var target = Path.Combine(Path.GetTempPath(), "mg-extract-" + Guid.NewGuid().ToString("N") + ".eml");
        try
        {
            Assert.Equal(0, (await Extract(["extract", sha, "--out", target], store)).Exit);
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))   // Outlook still shows the mail from this file
            {
                var (exit, json) = await Extract(["extract", sha, "--out", target], store);
                Assert.Equal(0, exit);
                Assert.Equal(target, json.GetProperty("path").GetString());
            }
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".*.part"));

            // a different file under that name, held open, is NOT accepted
            File.WriteAllText(target, "etwas anderes");
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var (exit, json) = await Extract(["extract", sha, "--out", target], store);
                Assert.Equal(1, exit);
                Assert.Equal("failed", json.GetProperty("error").GetProperty("code").GetString());
            }
        }
        finally { try { File.Delete(target); } catch (IOException) { } }
    }

    [Fact]
    public async Task Extract_detects_msg_by_ole_signature()
    {
        var msg = new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3, 4 };
        var (store, sha) = await StoreWith(msg);
        var target = Path.Combine(Path.GetTempPath(), "mg-extract-" + Guid.NewGuid().ToString("N") + ".msg");
        try
        {
            var (exit, json) = await Extract(["extract", sha, "--out", target], store);
            Assert.Equal(0, exit);
            Assert.Equal("msg", json.GetProperty("format").GetString());
            Assert.Equal(msg, await File.ReadAllBytesAsync(target));
        }
        finally { File.Delete(target); }
    }

    [Theory]
    [InlineData("nicht-hex")]
    [InlineData("ABC")]
    public async Task Extract_rejects_invalid_hashes_without_touching_the_store(string sha)
    {
        var (store, _) = await StoreWith([1]);
        var (exit, json) = await Extract(["extract", sha, "--out", Path.Combine(Path.GetTempPath(), "x.eml")], store);
        Assert.Equal(2, exit);
        Assert.Equal("usage", json.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Extract_unknown_hash_is_not_found_when_the_share_is_reachable_and_exit_4_when_it_is_not()
    {
        var (store, _) = await StoreWith([1]);
        var unknown = new string('b', 64);
        var target = Path.Combine(Path.GetTempPath(), "mg-extract-" + Guid.NewGuid().ToString("N") + ".eml");

        var (exit, json) = await Extract(["extract", unknown, "--out", target], store, () => true);
        Assert.Equal(1, exit);
        Assert.Equal("not-found", json.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(target));

        var (exit2, json2) = await Extract(["extract", unknown, "--out", target], store, () => false);
        Assert.Equal(4, exit2);
        Assert.Equal("share-unreachable", json2.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Extract_requires_hash_and_out()
    {
        Assert.NotNull(CommandLine.Parse(["extract", new string('a', 64)]).Error);
        Assert.NotNull(CommandLine.Parse(["extract", "--out", "x"]).Error);
        Assert.Null(CommandLine.Parse(["extract", new string('a', 64), "--out", "x"]).Error);
    }
}
