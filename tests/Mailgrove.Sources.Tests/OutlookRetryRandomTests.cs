using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Outlook;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Random runs with fixed seeds through source, session and engine: read, export, time limit and RPC failures, new mail (also between the pass
/// over the folders and the retry), moves with the same id, deletions. The rules are checked after every run; after some runs without
/// failures every mail is in the archive exactly once, or the run report names it.
/// Left out because 1.2.5 does not cover it either: mail that arrives with a date below the mark, and mail without a Message-ID that is
/// moved after it was archived or that shares a run with a failed export of an item that is not on the list (the cursor is not saved then).
/// </summary>
public abstract class OutlookRetryRandomTests(ITestOutputHelper log, int part)
{
    /// <summary>The seeds are split over this many classes, which run at the same time. MAILGROVE_TEST_SEEDS sets another number of seeds (default 60).</summary>
    private const int Parts = 12;
    private const int FaultyRuns = 12, CleanRuns = 4;
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Folders = ["F", "G", "H/Sub"];

    [Fact]
    public async Task EveryMailIsArchivedExactlyOnce_OrNamedInTheReport()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("MAILGROVE_TEST_SEEDS"), out var n) ? n : 60;
        for (var seed = 1 + part; seed <= seeds; seed += Parts) await RunSeedAsync(seed);
    }

    private async Task RunSeedAsync(int seed)
    {
        using var a = new OutlookArchive { Compares = true };                   // like the real parser: an item that was moved is recognised by its content
        var world = new World(a, new Random(seed), exportFailsAnywhere: seed % 3 == 0);
        for (var i = 0; i < 12; i++) world.Arrive(first: true);

        for (var run = 1; run <= FaultyRuns; run++)
        {
            world.Prepare();
            var report = await a.RunAsync();
            world.CheckRules($"seed {seed}, run {run}", report);
            world.BetweenRuns();
        }

        world.Calm();
        RunReport last = null!;
        for (var run = 1; run <= CleanRuns; run++)
        {
            last = await a.RunAsync();
            world.CheckRules($"seed {seed}, clean run {run}", last);
        }
        log.WriteLine(world.CheckEnd($"seed {seed}", last));
    }

    private sealed class World(OutlookArchive a, Random random, bool exportFailsAnywhere)
    {
        private readonly List<FakeOutlook.Item> _mails = [];
        private readonly HashSet<string> _notArchivable = [], _quarantined = [];
        private readonly List<string> _trace = [];
        private int _number;

        private bool Chance(double p) => random.NextDouble() < p;
        private T Pick<T>(IReadOnlyList<T> list) => list[random.Next(list.Count)];

        /// <summary>A new mail, never dated below the mark its folder has at this moment.</summary>
        public void Arrive(bool first = false)
        {
            var folder = Pick(Folders);
            var state = a.Source is null ? [] : OutlookArchive.Parse(a.Source.CurrentCursor);
            long? mark = state.TryGetValue(folder, out var ticks) ? ticks : null;
            var step = random.Next(4) switch
            {
                0 => TimeSpan.Zero,
                1 => TimeSpan.FromSeconds(random.Next(1, 90)),
                2 => TimeSpan.FromMinutes(random.Next(1, 60)),
                _ => TimeSpan.FromHours(random.Next(1, 100)),
            };
            DateTimeOffset? date = (mark is { } m ? new DateTimeOffset(m, TimeSpan.Zero) : T0) + step;
            var kind = random.Next(100);
            if (kind < 8) date = null;
            else if (kind < 12) date = new DateTimeOffset(4300, 1, 1, 0, 0, 0, TimeSpan.Zero);
            else if (kind < 18 && first) date = new DateTimeOffset(1601, 1, 1, 12, 0, 0, TimeSpan.Zero);

            var item = a.Outlook.Add(folder, "M" + ++_number, date);
            item.HasMessageId = exportFailsAnywhere || Chance(0.5);
            if (date is null && Chance(0.3)) { item.Sent = false; _notArchivable.Add(item.Id); }
            else if (date is null && Chance(0.3)) { item.Class = 46; item.HasReceivedTime = false; }
            else if (Chance(0.03)) { item.Class = 26; _notArchivable.Add(item.Id); }
            _mails.Add(item);
            _trace.Add($"  {item.Id} arrives in {folder}, {(date is { } d ? d.ToString("yyyy-MM-dd HH:mm:ss") : "no date")}, id={item.HasMessageId}");
        }

        /// <summary>The failures of the next run.</summary>
        public void Prepare()
        {
            _trace.Add("run");
            a.OutlookRunning = Chance(0.5);
            a.Options = Chance(0.5) ? new RunnerOptions { FlushEveryBytes = 1 } : null;
            foreach (var mail in _mails)
            {
                mail.Fail.Clear();
                if (Chance(0.2))
                {
                    if (Chance(0.6)) mail.Fail["*"] = FakeOutlook.Failed;
                    else if (Chance(0.5)) mail.Fail["Class"] = FakeOutlook.Failed;
                    else
                    {
                        mail.Fail["ReceivedTime"] = FakeOutlook.Failed;
                        if (Chance(0.6)) mail.Fail["delivery"] = FakeOutlook.Failed;
                    }
                }
                else if (Chance(0.15) && (exportFailsAnywhere || a.Remembers(mail.Id))) mail.Fail["SaveAs"] = FakeOutlook.Failed;
                if (mail.Fail.Count > 0) _trace.Add($"  {mail.Id} fails: {string.Join(",", mail.Fail.Keys)}");
            }

            // Outlook goes away, or does not answer, at up to two random calls.
            var faults = new Dictionary<(string Call, int Number), bool>();
            for (var i = 0; i < 2; i++)
                if (Chance(0.35)) faults[(Pick(["retry", "export", "undated", "next"]), random.Next(1, 8))] = Chance(0.5);
            var counts = new Dictionary<string, int>();
            void Call(string call, string what)
            {
                var number = counts[call] = counts.GetValueOrDefault(call) + 1;
                if (!faults.Remove((call, number), out var timeout)) return;
                _trace.Add($"  {(timeout ? "timeout" : "RPC gone")} at {call} {what}");
                throw timeout ? new TimeoutException("Outlook did not answer") : new COMException("The RPC server is unavailable.", unchecked((int)0x800706BA));
            }
            a.Wrap = s => new HookedSession(s)
            {
                BeforeNext = f => Call("next", f),
                BeforeUndated = f => Call("undated", f),
                BeforeExport = id => Call("export", id),
                BeforeRetry = id =>
                {
                    if (Chance(0.3)) Arrive();
                    if (Chance(0.1) && _mails.Find(m => m.Id == id) is { } moving) Move(moving);
                    if (Chance(0.3)) foreach (var mail in _mails) if (mail.Id == id) mail.Fail.Clear();
                    Call("retry", id);
                },
            };
        }

        private void Move(FakeOutlook.Item mail)
        {
            var to = Pick(Folders);
            _trace.Add($"  {mail.Id} moves to {to}");
            a.Outlook.Move(mail, to);
        }

        public void BetweenRuns()
        {
            for (var i = random.Next(4); i > 0; i--) Arrive();
            foreach (var mail in _mails.Where(m => a.Remembers(m.Id) || (m.HasMessageId && a.Copies(m.Id) == 1)).ToList())
                if (Chance(0.08)) Move(mail);
            if (Chance(0.2))
            {
                var mail = Pick(_mails);
                _trace.Add($"  {mail.Id} is deleted");
                a.Outlook.Remove(mail);
                _mails.Remove(mail);
            }
        }

        public void Calm()
        {
            _trace.Add("no more failures");
            foreach (var mail in _mails) mail.Fail.Clear();
            a.Wrap = null;
        }

        private string Trace(string where, string what) => $"{where}: {what}\n{string.Join("\n", _trace)}";

        public void CheckRules(string where, RunReport report)
        {
            foreach (var error in report.Summary.Errors) _trace.Add("  > " + error);
            _quarantined.UnionWith(_mails.Where(m => File.Exists(new QuarantineStore(a.Dir).QuarantinePath)
                && File.ReadAllText(new QuarantineStore(a.Dir).QuarantinePath).Contains($"\"{m.Id}\"")).Select(m => m.Id));
            var state = a.State;
            foreach (var mail in _mails)
            {
                var copies = a.Copies(mail.Id);
                Assert.True(copies <= 1, Trace(where, $"{mail.Id} is archived {copies} times"));
                Assert.True(copies == 0 || !_notArchivable.Contains(mail.Id), Trace(where, $"{mail.Id} is not to be archived"));
                if (copies == 1 || _notArchivable.Contains(mail.Id) || _quarantined.Contains(mail.Id)) continue;
                foreach (var done in new[] { OutlookArchive.AtMarkKey, OutlookArchive.UndatedKey, OutlookArchive.DoneKey })
                    Assert.False(state.Keys.Any(k => k.EndsWith(done + mail.Id, StringComparison.Ordinal)), Trace(where, $"{mail.Id} is not archived, but noted as done"));
                var path = Folders.First(f => ReferenceEquals(a.Outlook[f], mail.Folder));
                if (mail.Delivery is { Year: < 4000 } date && state.TryGetValue(path, out var mark) && date.Ticks < mark)
                    Assert.True(a.Remembers(mail.Id), Trace(where, $"{mail.Id} is not archived, the mark is past it and the list does not know it"));
            }
        }

        public string CheckEnd(string where, RunReport last)
        {
            int archived = 0, reported = 0;
            foreach (var mail in _mails.Where(m => !_notArchivable.Contains(m.Id)))
            {
                if (a.Copies(mail.Id) == 1) { archived++; continue; }
                reported++;
                Assert.True(_quarantined.Contains(mail.Id)
                    || (a.Remembers(mail.Id) && last.Summary.Errors.Any(e => e.Contains(OutlookComMailSource.MaxRetryAttempts + " attempts"))),
                    Trace(where, $"{mail.Id} is neither archived nor reported"));
            }
            Assert.True(archived > reported * 5, Trace(where, $"only {archived} archived, {reported} reported"));
            return $"{where}: {archived} archived, {reported} reported";
        }
    }
}

public sealed class OutlookRetryRandomTests1(ITestOutputHelper log) : OutlookRetryRandomTests(log, 0);
public sealed class OutlookRetryRandomTests2(ITestOutputHelper log) : OutlookRetryRandomTests(log, 1);
public sealed class OutlookRetryRandomTests3(ITestOutputHelper log) : OutlookRetryRandomTests(log, 2);
public sealed class OutlookRetryRandomTests4(ITestOutputHelper log) : OutlookRetryRandomTests(log, 3);
public sealed class OutlookRetryRandomTests5(ITestOutputHelper log) : OutlookRetryRandomTests(log, 4);
public sealed class OutlookRetryRandomTests6(ITestOutputHelper log) : OutlookRetryRandomTests(log, 5);
public sealed class OutlookRetryRandomTests7(ITestOutputHelper log) : OutlookRetryRandomTests(log, 6);
public sealed class OutlookRetryRandomTests8(ITestOutputHelper log) : OutlookRetryRandomTests(log, 7);
public sealed class OutlookRetryRandomTests9(ITestOutputHelper log) : OutlookRetryRandomTests(log, 8);
public sealed class OutlookRetryRandomTests10(ITestOutputHelper log) : OutlookRetryRandomTests(log, 9);
public sealed class OutlookRetryRandomTests11(ITestOutputHelper log) : OutlookRetryRandomTests(log, 10);
public sealed class OutlookRetryRandomTests12(ITestOutputHelper log) : OutlookRetryRandomTests(log, 11);
