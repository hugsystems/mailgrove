using System.Runtime.CompilerServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// U6: the import queue on the command line (<c>import-pst --queue</c>, <c>import queue|pause|resume|cancel|set</c>), the queue worker, and the
/// search operators through <c>search</c>. The whole real stack runs in a temp folder; the PST is read directly (no Outlook is involved).
/// </summary>
[Collection("cli")]
public sealed class U6ImportQueueCliTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static string TestPst([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "Mailgrove.Sources.Tests", "TestData", "example-2013.ost"));

    private string Prepare(string name = "Alt 2013.pst")
    {
        var pst = Path.Combine(_h.Dir, name);
        File.Copy(TestPst(), pst);
        _h.Seed(new AppSettings
        {
            LocalDataDir = _h.Dir,
            PstImport = PstImportMode.Reconstruct,   // never through the running Outlook of the machine
            Storages = [new StorageTarget { Id = "lokal", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = _h.StorageDir }],
        });
        return pst;
    }

    private ImportQueueStore Queue => new(_h.Dir);

    [Fact]
    public async Task An_empty_queue_says_so_in_text_and_in_json()
    {
        Prepare();

        var text = await _h.RunAsync("import", "queue");
        Assert.Equal(0, text.Exit);
        Assert.Contains("The import queue is empty.", text.Out);

        var json = (await _h.RunAsync("import", "queue", "--json")).Json();
        Assert.Empty(json.GetProperty("entries").EnumerateArray());
        Assert.False(json.GetProperty("workerRunning").GetBoolean());
        Assert.True(JsonNull(json, "status"));
    }

    private static bool JsonNull(System.Text.Json.JsonElement e, string name) => e.GetProperty(name).ValueKind == System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task Queue_adds_the_file_returns_at_once_and_does_not_import()
    {
        var pst = Prepare();

        var r = await _h.RunAsync("import-pst", pst, "--address", "Alex.Meyer@example.com", "--address", "a.meyer@example.org", "--queue", "--no-worker", "--json");

        Assert.Equal(0, r.Exit);
        var json = r.Json();
        Assert.True(json.GetProperty("queued").GetBoolean());
        Assert.True(json.GetProperty("added").GetBoolean());
        Assert.Equal(1, json.GetProperty("place").GetInt32());
        Assert.False(json.GetProperty("workerStarted").GetBoolean());
        var entry = Assert.Single(_h.Settings.Imports);
        Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], entry.AllAddresses);
        Assert.Empty(_h.Settings.Accounts);
        var queued = Assert.Single(Queue.Read().Entries);
        Assert.Equal(entry.Id, queued.ImportId);
        Assert.Equal("alex.meyer@example.com, a.meyer@example.org", queued.Address);
        Assert.False(Directory.Exists(Path.Combine(_h.StorageDir)) && Directory.GetFiles(_h.StorageDir, "*", SearchOption.AllDirectories).Length > 0);   // nothing was archived
    }

    [Fact]
    public async Task Queue_lists_the_entries_in_order_in_text_and_json_and_the_same_file_is_queued_once()
    {
        var one = Prepare("one.pst");
        var two = Path.Combine(_h.Dir, "two.pst");
        File.Copy(TestPst(), two);
        Assert.Equal(0, (await _h.RunAsync("import-pst", one, "--queue", "--no-worker")).Exit);
        Assert.Equal(0, (await _h.RunAsync("import-pst", two, "--queue", "--no-worker")).Exit);
        var again = await _h.RunAsync("import-pst", one, "--queue", "--no-worker", "--json");
        Assert.False(again.Json().GetProperty("added").GetBoolean());

        var json = (await _h.RunAsync("import", "queue", "--json")).Json();

        var entries = json.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["one.pst", "two.pst"], entries.Select(e => e.GetProperty("name").GetString()));
        Assert.Equal([1, 2], entries.Select(e => e.GetProperty("place").GetInt32()));
        Assert.Equal("Import 1 of 2 · waiting", json.GetProperty("status").GetString());
        var text = (await _h.RunAsync("import", "queue")).Out;
        Assert.Contains("1. Waiting", text);
        Assert.Contains("2. Waiting", text);
    }

    [Fact]
    public async Task Pause_resume_and_cancel_change_the_queue_and_name_what_they_did()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst, "--queue", "--no-worker");
        var id = Assert.Single(_h.Settings.Imports).Id;

        Assert.Equal(0, (await _h.RunAsync("import", "pause", id)).Exit);
        Assert.Equal(ImportQueueState.Paused, Queue.Read().Find(id)!.State);
        Assert.Equal(1, (await _h.RunAsync("import", "pause", id, "--json")).Exit);   // already paused

        var resumed = await _h.RunAsync("import", "resume", id, "--no-worker", "--json");
        Assert.Equal(0, resumed.Exit);
        Assert.Equal(ImportQueueState.Waiting, Queue.Read().Find(id)!.State);

        var cancelled = await _h.RunAsync("import", "cancel", id, "--json");
        Assert.Equal(0, cancelled.Exit);
        Assert.False(cancelled.Json().GetProperty("wasRunning").GetBoolean());
        Assert.Empty(Queue.Read().Entries);
        Assert.Single(_h.Settings.Imports);                                  // the entry stays: only the queue entry is gone

        var unknown = await _h.RunAsync("import", "cancel", id, "--json");
        Assert.Equal(1, unknown.Exit);
        Assert.Equal("not-found", unknown.Json().GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Removing_the_import_entry_takes_it_out_of_the_queue_too()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst, "--queue", "--no-worker");
        var id = Assert.Single(_h.Settings.Imports).Id;

        Assert.Equal(0, (await _h.RunAsync("import", "remove", id, "--yes")).Exit);

        Assert.Empty(Queue.Read().Entries);
    }

    [Fact]
    public async Task Set_changes_the_addresses_afterwards_and_none_clears_them()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst, "--address", "old@example.com", "--queue", "--no-worker");
        var id = Assert.Single(_h.Settings.Imports).Id;

        var set = await _h.RunAsync("import", "set", id, "--address", "New@Example.com", "--address", "second@example.org", "--json");
        Assert.Equal(0, set.Exit);
        Assert.Equal(["new@example.com", "second@example.org"], _h.Settings.Imports[0].AllAddresses);
        Assert.Equal("new@example.com, second@example.org", Queue.Read().Find(id)!.Address);   // the queue shows the new address too
        var list = (await _h.RunAsync("import", "list", "--json")).Json().GetProperty("imports")[0];
        Assert.Equal(2, list.GetProperty("addresses").GetArrayLength());
        Assert.Equal("new@example.com", list.GetProperty("address").GetString());

        Assert.Equal(0, (await _h.RunAsync("import", "set", id, "--address", "none")).Exit);
        Assert.Empty(_h.Settings.Imports[0].AllAddresses);

        Assert.Equal(2, (await _h.RunAsync("import", "set", id)).Exit);                         // no --address: usage
        Assert.Equal(1, (await _h.RunAsync("import", "set", id, "--address", "nonsense")).Exit);
        Assert.Equal(1, (await _h.RunAsync("import", "set", "unknown", "--address", "a@example.com")).Exit);
    }

    [Fact]
    public async Task The_worker_imports_the_queue_one_by_one_and_leaves_it_empty_with_the_runs_in_the_history()
    {
        var one = Prepare("eins.pst");
        var two = Path.Combine(_h.Dir, "zwei.pst");
        File.Copy(TestPst(), two);
        await _h.RunAsync("import-pst", one, "--address", "me@example.test", "--queue", "--no-worker");
        await _h.RunAsync("import-pst", two, "--queue", "--no-worker");

        var r = await _h.RunAsync("import", "worker", "--json");

        Assert.True(r.Exit == 0, r.All);
        var json = r.Json();
        Assert.Equal(2, json.GetProperty("completed").GetInt32());
        Assert.Empty(Queue.Read().Entries);
        Assert.False(ImportWorkerLock.IsHeld(_h.Dir));
        var runs = (await _h.RunAsync("runs", "list", "--json")).Json().GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(2, runs.Count(x => x.GetProperty("kind").GetString() == "import-pst"));
        var accounts = (await _h.RunAsync("accounts", "--json")).Json().GetProperty("accounts");
        Assert.Equal(2, accounts.GetArrayLength());                                              // both PST files are in the archive, as imports
    }

    [Fact]
    public async Task A_second_worker_finds_the_first_one_and_stops()
    {
        Prepare();
        using var held = ImportWorkerLock.TryAcquire(_h.Dir);

        var r = await _h.RunAsync("import", "worker", "--json");

        Assert.Equal(0, r.Exit);
        Assert.True(r.Json().GetProperty("alreadyRunning").GetBoolean());
    }

    [Fact]
    public async Task An_import_with_a_time_range_takes_only_the_mails_inside_it()
    {
        var pst = Prepare();
        Assert.Equal(0, (await _h.RunAsync("import-pst", pst, "--from", "2999-01-01")).Exit);    // nothing is that new

        Assert.Equal(0, (await _h.RunAsync("accounts", "--json")).Json().GetProperty("accounts").GetArrayLength());
        Assert.Equal(2, (await _h.RunAsync("import-pst", pst, "--from", "garbage")).Exit);
    }

    // ---------------------------------------------------------------- search operators through the CLI

    [Fact]
    public async Task Search_takes_the_new_operators_and_gives_what_the_index_gives()
    {
        var pst = Prepare();
        Assert.Equal(0, (await _h.RunAsync("import-pst", pst)).Exit);
        async Task<long> Total(params string[] query) =>
            (await _h.RunAsync(query.Prepend("search").Append("--json").ToArray())).Json().GetProperty("total").GetInt64();

        // a date filter leaves out mails without a date (the test file has one): both bounds see the same dated mails
        var dated = await Total("after:2000-01-01");
        Assert.InRange(dated, 1, 3);
        Assert.Equal(dated, await Total("before:2999-12-31"));
        Assert.Equal(0, await Total("before:1999-12-31"));
        Assert.Equal(0, await Total("after:2999-01-01"));
        Assert.True(await Total("folder:\"Sent Items\"") >= 1);
        Assert.Equal(3, await Total("folder:\"Sent Items\"") + await Total("folder:Inbox"));   // a name matches a whole folder name
        Assert.Equal(0, await Total("folder:Gelöscht"));

        // the CLI gives what the index gives for the same text (one parser for the app, the CLI and the Outlook pane)
        using var index = Mailgrove.Agent.CompositionRoot.Current.CreateIndex(_h.Settings);
        foreach (var text in new[] { "folder:inbox", "folder:\"Sent Items\" after:2000-01-01", "body:the", "cc:example", "attachment:pdf", "from:a before:2999-01-01" })
        {
            var direct = (await index.SearchAsync(new SearchQuery { Text = text, Take = 20 }, default)).TotalCount;
            Assert.Equal(direct, await Total(text));
        }
    }

    [Fact]
    public async Task Hostile_search_text_gives_a_normal_answer_not_a_crash()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst);

        foreach (var text in new[] { "\"", "body:\") OR (", "NEAR(a b)", "folder:'; DROP TABLE messages;--", "{subject body} : x" })
        {
            var r = await _h.RunAsync("search", text, "--json");
            Assert.True(r.Exit == 0, text + " -> " + r.All);
            Assert.True(r.Json().GetProperty("total").GetInt64() >= 0);
        }
    }

    // ---------------------------------------------------------------- review of 1.3.0

    /// <summary>After a crash or a reboot nobody may have opened the app: the scheduled run looks after the queue, also when it has nothing to do itself.</summary>
    [Fact]
    public async Task A_scheduled_run_starts_the_import_worker_and_a_manual_one_does_not()
    {
        Prepare();
        await _h.RunAsync("run");
        Assert.Empty(_h.Platform.WorkerStarts);

        await _h.RunAsync("run", "--scheduled");

        var start = Assert.Single(_h.Platform.WorkerStarts);
        Assert.Equal((_h.Dir, _h.SettingsPath), (start.Dir, start.SettingsFile));
    }

    [Fact]
    public async Task Another_time_range_is_taken_over_while_waiting_and_refused_while_running()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst, "--queue", "--no-worker", "--from", "2010-01-01", "--to", "2015-12-31");

        var changed = await _h.RunAsync("import-pst", pst, "--queue", "--no-worker", "--json");
        Assert.Equal(0, changed.Exit);
        Assert.True(changed.Json().GetProperty("rangeChanged").GetBoolean());
        var entry = Assert.Single(Queue.Read().Entries);
        Assert.Null(entry.RangeFrom);

        Queue.MarkRunning(entry.ImportId);
        using var worker = ImportWorkerLock.TryAcquire(_h.Dir);
        var refused = await _h.RunAsync("import-pst", pst, "--queue", "--no-worker", "--from", "2020-01-01");
        Assert.Equal(3, refused.Exit);
        Assert.Contains("is running with another time range", refused.Err);
        Assert.Contains("import pause " + entry.ImportId, refused.Err);
        Assert.Null(Queue.Read().Find(entry.ImportId)!.RangeFrom);

        var same = await _h.RunAsync("import-pst", pst, "--queue", "--no-worker");     // the same range again is no conflict
        Assert.Equal(0, same.Exit);
    }

    [Fact]
    public async Task Cancel_names_the_import_that_it_stops_and_how_to_go_on()
    {
        var pst = Prepare();
        await _h.RunAsync("import-pst", pst, "--queue", "--no-worker");
        var id = Assert.Single(Queue.Read().Entries).ImportId;
        Queue.MarkRunning(id);
        using var worker = ImportWorkerLock.TryAcquire(_h.Dir);
        new RunStatusStore(_h.Dir).Write(new RunStatus { State = RunState.Running, CurrentAccountId = id });

        var text = await _h.RunAsync("cancel");
        Assert.Contains("mailgrove import resume " + id, text.Out);
        Assert.Equal(id, (await _h.RunAsync("cancel", "--json")).Json().GetProperty("import").GetString());

        // An archive run holds the lock and the import only waits for it: the run is meant.
        new RunStatusStore(_h.Dir).Write(new RunStatus { State = RunState.Running, CurrentAccountId = "anna" });
        Assert.True(JsonNull((await _h.RunAsync("cancel", "--json")).Json(), "import"));
    }

    [Fact]
    public async Task A_damaged_queue_is_reported()
    {
        Prepare();
        File.WriteAllText(Path.Combine(_h.Dir, ImportQueueStore.FileName), "{ broken");

        var text = await _h.RunAsync("import", "queue");
        Assert.Contains("The import queue was damaged", text.Out);
        var copy = (await _h.RunAsync("import", "queue", "--json")).Json().GetProperty("damagedCopy").GetString()!;
        Assert.Equal("{ broken", File.ReadAllText(Path.Combine(_h.Dir, copy)));
    }

    [Theory]
    [InlineData("after:yesterday")]
    [InlineData("invoice before:31.12.2024")]
    public async Task A_search_with_something_that_is_no_date_says_so(string query)
    {
        Prepare();
        var r = await _h.RunAsync("search", query, "--json");
        Assert.Equal(2, r.Exit);
        var error = r.Json().GetProperty("error");
        Assert.Equal("usage", error.GetProperty("code").GetString());
        Assert.Contains("is not a date", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Search_and_status_say_that_the_archive_was_replaced_until_the_index_is_rebuilt()
    {
        Prepare();
        ArchiveChangeNotice.Write(_h.Dir, new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), NullLog.Instance);

        Assert.Contains("only be in the old archive", (await _h.RunAsync("status")).Out);
        Assert.False(JsonNull((await _h.RunAsync("status", "--json")).Json(), "archiveChangedAt"));
        ArchiveChangeNotice.Clear(_h.Dir);
        Assert.True(JsonNull((await _h.RunAsync("status", "--json")).Json(), "archiveChangedAt"));
    }
}
