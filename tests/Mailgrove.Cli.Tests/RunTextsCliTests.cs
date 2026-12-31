using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>"status", "runs list" and "runs show" say what a run was: a deduplication archives nothing, and a refill counts archive files and emails. The JSON output stays as it was.</summary>
[Collection("cli")]
public sealed class RunTextsCliTests : IDisposable
{
    private readonly CliHarness _h = new();
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => _h.Dispose();

    private async Task SeedAsync()
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir });
        var history = new RunHistory(_h.Dir);
        RunHistoryEntry Entry(int hour, string kind, long added = 0, long duplicates = 0) => new(T0.AddHours(hour), T0.AddHours(hour).AddMinutes(4), RunState.Succeeded, added, duplicates, 0, 0, [], Scheduled: false, Kind: kind);
        await history.AppendAsync(Entry(1, "run", 12, 3));
        await history.AppendAsync(Entry(2, "dedup", duplicates: 236));
        await history.AppendAsync(Entry(3, "dedup-undo", duplicates: 1));
        await history.AppendAsync(Entry(4, "sync", 1200) with { Packs = 1, Target = "nas" });
    }

    [Theory]
    [InlineData("status")]
    [InlineData("runs", "list")]
    public async Task Every_kind_of_run_has_its_own_text(params string[] command)
    {
        await SeedAsync();
        var lines = (await _h.RunAsync(command)).Out.Split('\n').Select(l => l.TrimEnd()).ToList();
        Assert.Contains(lines, l => l.EndsWith("Succeeded  new 12, duplicates 3, deleted 0, errors 0"));
        Assert.Contains(lines, l => l.EndsWith("Succeeded  Hide duplicates: 236 duplicates hidden, errors 0"));
        Assert.Contains(lines, l => l.EndsWith("Succeeded  Show duplicates again: 1 duplicate shown again, errors 0"));
        Assert.Contains(lines, l => l.EndsWith("Succeeded  Refill → nas: 1 archive file, 1,200 emails copied, errors 0") || l.EndsWith("Succeeded  Refill → nas: 1 archive file, 1200 emails copied, errors 0"));
        Assert.DoesNotContain(lines, l => l.Contains("duplicates 236") || l.Contains("duplicates 1,"));
    }

    [Theory]
    [InlineData("1", "Refill → nas: 1 archive file")]
    [InlineData("2", "Show duplicates again: 1 duplicate shown again")]
    [InlineData("3", "Hide duplicates: 236 duplicates hidden")]
    public async Task One_run_has_the_same_text(string number, string text)
    {
        await SeedAsync();
        Assert.Contains(text, (await _h.RunAsync("runs", "show", number)).Out);
    }

    private const string Notice = "mail: Notice: 3 emails that were missing are in the archive now.", Failure = "mail: The server does not answer.";

    private async Task SeedNoticesAsync()
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir });
        await new RunHistory(_h.Dir).AppendAsync(new RunHistoryEntry(T0, T0.AddMinutes(4), RunState.Failed, 3, 0, 0, 0, [Notice, Failure, "Notice: Nothing is deleted."], Scheduled: false));
        await new RunHistory(_h.Dir).AppendAsync(new RunHistoryEntry(T0.AddHours(1), T0.AddHours(1), RunState.Succeeded, 0, 0, 0, 0, ["Hinweis: Alt"], Scheduled: false));   // L10N-DATA: of an older version
        new RunStatusStore(_h.Dir).Write(new RunStatus { State = RunState.Failed, StartedAt = T0, Errors = [Notice, Failure] });
    }

    private async Task<string> RunInAsync(string language, params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        await Mailgrove.Agent.Cli.CliHost.RunAsync([.. args, "--settings", _h.SettingsPath, "--lang", language], new StringReader(""), o, e, false);
        return o.ToString() + e;
    }

    /// <summary>A notice is no error: it has its own word, without the marker of the file, and is counted by itself.</summary>
    [Theory]
    [InlineData("en", "Note: mail: 3 emails that were missing", "Error: mail: The server does not answer.", "errors 1, notes 2")]
    [InlineData("de", "Hinweis: mail: 3 emails that were missing", "Fehler: mail: The server does not answer.", "Fehler 1, Hinweise 2")]
    public async Task Notices_are_shown_and_counted_as_notices(string language, string notice, string failure, string count)
    {
        await SeedNoticesAsync();
        foreach (var text in new[] { await RunInAsync(language, "status"), await RunInAsync(language, "runs", "show", "2") })
        {
            Assert.Contains("  " + notice, text);
            Assert.Contains("  " + failure, text);
            Assert.DoesNotContain("Notice: ", text);
        }
        foreach (var text in new[] { await RunInAsync(language, "status"), await RunInAsync(language, "runs", "list"), await RunInAsync(language, "runs", "show", "2") }) Assert.Contains(count, text);
        Assert.Contains(language == "en" ? "errors 0, notes 1" : "Fehler 0, Hinweise 1", await RunInAsync(language, "runs", "list"));
        Assert.Contains(language == "en" ? "  Note: Alt" : "  Hinweis: Alt", await RunInAsync(language, "runs", "show", "1"));
    }

    /// <summary>The output of "run" itself. The exit code and the JSON output are those of before.</summary>
    [Fact]
    public void A_run_prints_its_notices_as_notices()
    {
        var summary = new RunSummary(T0, T0, 3, 0, 0, [Notice, Failure]);
        CoordinatorResult Result(CoordinatorOutcome outcome, RunSummary s) => new(outcome, new RunReport(s, 0, false, []), s.Errors.FirstOrDefault());
        var (o, e, before, beforeError) = (new StringWriter(), new StringWriter(), Console.Out, Console.Error);
        using var language = Mailgrove.Localization.Loc.Scope("en");
        try
        {
            Console.SetOut(o);
            Console.SetError(e);
            Assert.Equal(1, Mailgrove.Agent.AgentProgram.Report(Result(CoordinatorOutcome.CompletedWithErrors, summary), false, null, "Cli.RunCancelled"));
            Assert.Equal(0, Mailgrove.Agent.AgentProgram.Report(Result(CoordinatorOutcome.Completed, summary with { Errors = [Notice] }), false, null, "Cli.RunCancelled"));
        }
        finally { Console.SetOut(before); Console.SetError(beforeError); }
        Assert.Equal(["Note: mail: 3 emails that were missing are in the archive now.", "Error: mail: The server does not answer.", "Note: mail: 3 emails that were missing are in the archive now."],
            e.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd()));
    }

    [Fact]
    public async Task The_json_output_keeps_the_entries_as_they_are_stored()
    {
        await SeedNoticesAsync();
        Assert.Equal([Notice, Failure, "Notice: Nothing is deleted."], (await _h.RunAsync("runs", "show", "2", "--json")).Json().GetProperty("run").GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([Notice, Failure], (await _h.RunAsync("status", "--json")).Json().GetProperty("run").GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task The_json_output_is_the_same_as_before()
    {
        await SeedAsync();
        var runs = (await _h.RunAsync("runs", "list", "--json")).Json().GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(["sync", "dedup-undo", "dedup", "run"], runs.Select(r => r.GetProperty("kind").GetString()));
        Assert.Equal(236, runs[2].GetProperty("duplicates").GetInt64());
        Assert.Equal(["kind", "state", "startedAt", "finishedAt", "scheduled", "added", "duplicates", "deleted", "wouldDelete", "packs", "bytes", "target", "errors"], runs[2].EnumerateObject().Select(p => p.Name));
    }

    /// <summary>The engine counts bytes there and names no account.</summary>
    [Theory]
    [InlineData("dedup", "read", 0, "Finding duplicates")]
    [InlineData("dedup", "compare", 200, "Finding duplicates: 38 %")]
    [InlineData("dedup", "apply", 200, "Hiding duplicates: 38 %")]
    [InlineData("dedup-undo", "undo", 200, "Showing duplicates again: 38 %")]
    [InlineData("Enumerate", null, 0, "Account mail, phase Enumerate, processed 76")]
    public async Task While_it_runs_status_shows_what_happens(string phase, string? item, int total, string text)
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir });
        new RunStatusStore(_h.Dir).Write(new RunStatus { State = RunState.Running, StartedAt = T0, Phase = phase, CurrentItem = item, Processed = 76, Total = total == 0 ? null : total, CurrentAccountId = phase == "Enumerate" ? "mail" : null });
        var lines = (await _h.RunAsync("status")).Out.Split('\n').Select(l => l.Trim()).ToList();
        Assert.Contains(text, lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("Account ,"));
        var run = (await _h.RunAsync("status", "--json")).Json().GetProperty("run");
        Assert.Equal((phase, 76), (run.GetProperty("phase").GetString(), run.GetProperty("processed").GetInt32()));
    }

    /// <summary>An import that an earlier version did not archive completely: the list says so. The JSON output keeps its fields.</summary>
    [Fact]
    public async Task The_list_of_imports_says_which_one_to_repeat()
    {
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir, Imports = [new ImportEntry { Id = "pst-1", DisplayName = "archive-2019", PstFilePath = @"C:\mail\archive-2019.pst" }] });
        Assert.DoesNotContain("missing", (await _h.RunAsync("import", "list")).Out);
        using (var map = new SourceMap(_h.Dir, "pst-1.pst-0a1b2c3d"))
        {
            await map.SetBatchAsync(Enumerable.Range(0, 3).Select(i => new SourceMapRecord("Inbox", "i" + i, new string('a', 64), null, IsProven: i == 0)).ToList(), default);
            map.Test((_, _, _) => false, default);
        }
        Assert.Contains("2 emails may be missing, import the file again", (await _h.RunAsync("import", "list")).Out);
        Assert.Equal(["id", "name", "file", "address", "addresses", "lastImportedAt"], (await _h.RunAsync("import", "list", "--json")).Json().GetProperty("imports")[0].EnumerateObject().Select(p => p.Name));
    }
}

/// <summary>Progress lines come one after the other, in order, and never after the command has ended. A writer that is not made for several threads breaks otherwise.</summary>
[Collection("cli")]
public sealed class ProgressOrderCliTests : IDisposable
{
    private readonly CliHarness _h = new();
    public void Dispose() => _h.Dispose();

    /// <summary>Slow, and it notices two calls at the same time.</summary>
    private sealed class WatchingWriter : TextWriter
    {
        private int _inside;
        public override Encoding Encoding => Encoding.UTF8;
        public bool Overlapped { get; private set; }
        public List<string> Lines { get; } = [];
        public override void WriteLine(string? value)
        {
            if (Interlocked.Increment(ref _inside) > 1) Overlapped = true;
            Thread.Sleep(3);
            lock (Lines) Lines.Add(value ?? "");
            Interlocked.Decrement(ref _inside);
        }
    }

    [Fact]
    public async Task A_restore_reports_in_order_and_from_one_place_at_a_time()
    {
        var archive = Path.Combine(_h.Dir, "nas-archive");
        var old = new AppSettings
        {
            LocalDataDir = Path.Combine(_h.Dir, "pc-a"),
            Storages = [new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.LocalFolder, Path = archive, Required = true }],
            Accounts = [new AccountSettings { Id = "anna", DisplayName = "Anna", Kind = SourceKind.Imap, ImapHost = "imap.example.test", CredentialTarget = "Mailgrove/anna" }],
        };
        Directory.CreateDirectory(old.LocalDataDir);
        await SyntheticArchive.ArchiveAsync(old, _h.Credentials);
        var error = new WatchingWriter();

        Assert.Equal(0, await Mailgrove.Agent.Cli.CliHost.RunAsync(["restore", archive, "--settings", _h.SettingsPath, "--lang", "en"], new StringReader(""), new StringWriter(), error, false));

        var atTheEnd = error.Lines.Count;
        await Task.Delay(300);
        Assert.False(error.Overlapped, "two progress lines were written at the same time");
        Assert.Equal(atTheEnd, error.Lines.Count);
        var numbers = error.Lines.Where(l => l.StartsWith("RebuildIndex: ")).Select(l => int.Parse(l["RebuildIndex: ".Length..])).ToList();
        Assert.True(numbers.Count >= SyntheticSource.Count, string.Join(' ', error.Lines));
        Assert.Equal(numbers.Order(), numbers);
    }
}
