using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailgrove.OutlookAddin.Archive;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    public class ArgumentQuotingTests
    {
        [Theory]
        [InlineData("abc", "abc")]
        [InlineData("a b", "\"a b\"")]
        [InlineData("", "\"\"")]
        [InlineData("from:\"Anna Berger\"", "\"from:\\\"Anna Berger\\\"\"")]
        [InlineData(@"C:\Pfad mit Leerzeichen\", "\"C:\\Pfad mit Leerzeichen\\\\\"")]
        [InlineData(@"a\""b", "\"a\\\\\\\"b\"")]
        public void Quotes_like_CommandLineToArgvW_expects(string arg, string expected)
        {
            Assert.Equal(expected, ArgumentQuoting.Quote(arg));
        }
    }

    public class AgentLocatorTests
    {
        [Fact]
        public void Finds_agent_in_the_parent_of_the_addin_folder_first_the_addin_folder_itself_before()
        {
            var found = AgentLocator.Find(@"C:\App\outlook-addin", () => null, p => p == @"C:\App\Mailgrove.Agent.exe");
            Assert.Equal(@"C:\App\Mailgrove.Agent.exe", found);
            var same = AgentLocator.Find(@"C:\App\outlook-addin", () => null, p => true);
            Assert.Equal(@"C:\App\outlook-addin\Mailgrove.Agent.exe", same);
        }

        [Fact]
        public void Falls_back_to_the_folder_of_the_registered_app_and_returns_null_if_nothing_exists()
        {
            var viaApp = AgentLocator.Find(@"D:\Other", () => "\"E:\\Mailgrove\\Mailgrove.App.exe\"", p => p == @"E:\Mailgrove\Mailgrove.Agent.exe");
            Assert.Equal(@"E:\Mailgrove\Mailgrove.Agent.exe", viaApp);
            Assert.Null(AgentLocator.Find(@"D:\Other", () => throw new InvalidOperationException(), p => false));
        }
    }

    public class AgentArchiveClientTests
    {
        private static (AgentArchiveClient Client, FakeProcessRunner Runner) Make(Func<IReadOnlyList<string>, ProcessResult> respond, string? agent = @"C:\App\Mailgrove.Agent.exe")
        {
            var runner = new FakeProcessRunner { Respond = respond };
            return (new AgentArchiveClient(() => agent, runner), runner);
        }

        private static ProcessResult Ok(string json) { return new ProcessResult { ExitCode = 0, StdOut = json + "\r\n" }; }

        private const string TwoHits =
            "{\"version\":1,\"total\":14,\"shown\":2,\"elapsedMs\":12,\"hits\":[" +
            "{\"sha256\":\"" + "a" + "\",\"date\":\"2024-08-12T10:00:00+02:00\",\"accountId\":\"test-pst\",\"folder\":\"Projekte/Dachbau\",\"from\":\"Anna Berger <anna@berger-bau.example>\",\"subject\":\"Dachbau: Nachtrag Dämmung\",\"hasAttachments\":true,\"format\":\"msg\",\"messageId\":\"<x@y>\",\"snippet\":\"s\"}," +
            "{\"sha256\":\"b\",\"date\":null,\"accountId\":\"t\",\"folder\":\"\",\"from\":\"\",\"subject\":\"\",\"hasAttachments\":false,\"format\":\"eml\",\"messageId\":null,\"snippet\":\"\"}]}";

        [Fact]
        public async Task Search_builds_the_arguments_and_parses_hits()
        {
            var (client, runner) = Make(args => Ok(TwoHits));
            var r = await client.SearchAsync(new SearchRequest
            {
                Text = "from:\"Anna Berger\"", AccountId = "test-pst", FromDay = new DateTime(2024, 1, 5), ToDay = new DateTime(2024, 12, 31), Limit = 200,
            }, CancellationToken.None);

            var call = runner.Calls.Single();
            Assert.Equal(@"C:\App\Mailgrove.Agent.exe", call.Exe);
            Assert.Equal(new[] { "search", "--json", "--limit", "200", "--account", "test-pst", "--from", "2024-01-05", "--to", "2024-12-31", "from:\"Anna Berger\"" }, call.Args.ToArray());
            Assert.Equal(AgentArchiveClient.SearchTimeout, call.Timeout);
            Assert.Equal(14, r.Total);
            Assert.Equal(12, r.ElapsedMs);
            Assert.Equal(2, r.Hits.Count);
            var h = r.Hits[0];
            Assert.Equal("Dachbau: Nachtrag Dämmung", h.Subject);
            Assert.Equal("Projekte/Dachbau", h.Folder);
            Assert.Equal("Anna Berger", h.FromDisplay);
            Assert.True(h.HasAttachments);
            Assert.Equal("msg", h.Format);
            Assert.Equal("<x@y>", h.MessageId);
            Assert.Equal(new DateTimeOffset(2024, 8, 12, 10, 0, 0, TimeSpan.FromHours(2)), h.Date);
            Assert.Null(r.Hits[1].Date);
            Assert.Equal("eml", r.Hits[1].Format);
        }

        [Fact]
        public async Task Hits_and_accounts_carry_what_the_pane_needs_to_find_a_mail_in_Outlook_and_older_agents_still_parse()
        {
            var (client, _) = Make(args => args[0] == "accounts"
                ? Ok("{\"version\":1,\"accounts\":[{\"id\":\"ost\",\"name\":\"O\",\"count\":5,\"kind\":\"outlook\",\"address\":\"me@example.test\",\"storeId\":\"S1\"}," +
                     "{\"id\":\"old\",\"name\":\"Old\",\"count\":1}]}")
                : Ok("{\"version\":1,\"total\":2,\"hits\":[{\"sha256\":\"a\",\"accountId\":\"ost\",\"source\":\"outlook\",\"itemId\":\"00AB\"},{\"sha256\":\"b\",\"accountId\":\"old\"}]}"));

            var hits = (await client.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None)).Hits;
            var accounts = await client.AccountsAsync(CancellationToken.None);

            Assert.Equal(("outlook", "00AB"), (hits[0].Source, hits[0].ItemId));
            Assert.Equal(("", ""), (hits[1].Source, hits[1].ItemId));                         // an older agent: no jump, archive preview
            Assert.Equal(("outlook", "me@example.test", "S1"), (accounts[0].Kind, accounts[0].Address, accounts[0].StoreId));
            Assert.Equal(("", (string?)null, (string?)null), (accounts[1].Kind, accounts[1].Address, accounts[1].StoreId));
        }

        [Fact]
        public async Task A_query_that_looks_like_an_option_gets_a_leading_blank()
        {
            var (client, runner) = Make(args => Ok("{\"version\":1,\"total\":0,\"hits\":[]}"));
            await client.SearchAsync(new SearchRequest { Text = "--limit 5" }, CancellationToken.None);
            Assert.Equal(" --limit 5", runner.Calls[0].Args.Last());
        }

        [Fact]
        public async Task Accounts_and_extract_are_parsed()
        {
            var (client, runner) = Make(args => args[0] == "accounts"
                ? Ok("{\"version\":1,\"accounts\":[{\"id\":\"test-pst\",\"name\":\"Mailgrove-Test (PST)\",\"count\":124}]}")
                : Ok("{\"version\":1,\"path\":\"C:\\\\Temp\\\\x.msg\",\"format\":\"msg\",\"size\":12,\"sha256\":\"x\"}"));
            var accounts = await client.AccountsAsync(CancellationToken.None);
            Assert.Equal("test-pst", accounts[0].Id);
            Assert.Equal("Mailgrove-Test (PST)", accounts[0].Name);
            Assert.Equal(124, accounts[0].Count);

            var e = await client.ExtractAsync(new string('a', 64), @"C:\Temp\x.msg", CancellationToken.None);
            Assert.Equal(@"C:\Temp\x.msg", e.Path);
            Assert.Equal("msg", e.Format);
            Assert.Equal(new[] { "extract", new string('a', 64), "--out", @"C:\Temp\x.msg" }, runner.Calls[1].Args.ToArray());
            Assert.Equal(AgentArchiveClient.ExtractTimeout, runner.Calls[1].Timeout);
        }

        [Theory]
        [InlineData("index-missing", "IndexMissing", "search index")]
        [InlineData("share-unreachable", "ShareUnreachable", "not reachable")]
        [InlineData("not-found", "NotFound", "not found")]
        [InlineData("search-failed", "Failed", "Datenbank kaputt")]
        public async Task Agent_error_objects_become_readable_german_errors(string code, string kindName, string contains)
        {
            var (client, _) = Make(args => new ProcessResult { ExitCode = 1, StdOut = "{\"version\":1,\"error\":{\"code\":\"" + code + "\",\"message\":\"Datenbank kaputt\"}}\r\n" });
            var ex = await Assert.ThrowsAsync<ArchiveException>(() => client.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
            Assert.Equal((ArchiveErrorKind)Enum.Parse(typeof(ArchiveErrorKind), kindName), ex.Kind);
            Assert.Contains(contains, ex.Message);
        }

        [Fact]
        public async Task Missing_agent_garbage_output_and_timeouts_are_explained()
        {
            var (none, _) = Make(args => throw new InvalidOperationException(), agent: null);
            var missing = await Assert.ThrowsAsync<ArchiveException>(() => none.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
            Assert.Equal(ArchiveErrorKind.AgentMissing, missing.Kind);
            Assert.Contains("search component", missing.Message);

            var (garbage, _) = Make(args => new ProcessResult { ExitCode = 134, StdOut = "", StdErr = "Unhandled exception. Boom\r\n   at ..." });
            var g = await Assert.ThrowsAsync<ArchiveException>(() => garbage.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
            Assert.Equal(ArchiveErrorKind.Failed, g.Kind);
            Assert.Contains("exit 134", g.Message);
            Assert.Contains("Unhandled exception. Boom", g.Message);

            var (slow, runner) = Make(args => throw new TimeoutException());
            runner.Throw = new TimeoutException();
            var t = await Assert.ThrowsAsync<ArchiveException>(() => slow.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
            Assert.Equal(ArchiveErrorKind.Timeout, t.Kind);

            var (startFail, r2) = Make(args => throw new InvalidOperationException());
            r2.Throw = new System.ComponentModel.Win32Exception(2, "nicht gefunden");
            var s = await Assert.ThrowsAsync<ArchiveException>(() => startFail.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
            Assert.Equal(ArchiveErrorKind.AgentMissing, s.Kind);
        }

        [Fact]
        public async Task Cancellation_passes_through_unchanged()
        {
            var (client, runner) = Make(args => throw new InvalidOperationException());
            runner.Throw = new OperationCanceledException();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SearchAsync(new SearchRequest { Text = "x" }, CancellationToken.None));
        }

        [Fact]
        public void From_display_handles_names_plain_addresses_and_empty()
        {
            Assert.Equal("Anna Berger", new ArchiveHit { From = "\"Anna Berger\" <a@b.example>" }.FromDisplay);
            Assert.Equal("a@b.example", new ArchiveHit { From = "<a@b.example>" }.FromDisplay);
            Assert.Equal("a@b.example", new ArchiveHit { From = "a@b.example" }.FromDisplay);
            Assert.Equal("", new ArchiveHit { From = "" }.FromDisplay);
        }
    }

    /// <summary>The real runner against a real process: cmd.exe stands in for the agent (no window, output, exit code, kill).</summary>
    public class ProcessRunnerTests
    {
        private static string Cmd { get { return Path.Combine(Environment.SystemDirectory, "cmd.exe"); } }

        [Fact]
        public async Task Captures_utf8_output_and_exit_code()
        {
            var r = await new ProcessRunner().RunAsync(Cmd, new[] { "/c", "echo hallo & exit 3" }, TimeSpan.FromSeconds(20), CancellationToken.None);
            Assert.Equal(3, r.ExitCode);
            Assert.Contains("hallo", r.StdOut);
        }

        [Fact]
        public async Task Timeout_kills_the_process()
        {
            var started = DateTime.UtcNow;
            await Assert.ThrowsAsync<TimeoutException>(() =>
                new ProcessRunner().RunAsync(Cmd, new[] { "/c", "ping -n 30 127.0.0.1 >nul" }, TimeSpan.FromMilliseconds(600), CancellationToken.None));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task Cancellation_kills_the_process()
        {
            using (var cts = new CancellationTokenSource())
            {
                var task = new ProcessRunner().RunAsync(Cmd, new[] { "/c", "ping -n 30 127.0.0.1 >nul" }, TimeSpan.FromSeconds(60), cts.Token);
                await Task.Delay(300);
                cts.Cancel();
                var started = DateTime.UtcNow;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
                Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
            }
        }

        [Fact]
        public async Task Missing_exe_is_a_win32_exception()
        {
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
                new ProcessRunner().RunAsync(@"C:\gibt\es\nicht.exe", new string[0], TimeSpan.FromSeconds(5), CancellationToken.None));
        }
    }
}
