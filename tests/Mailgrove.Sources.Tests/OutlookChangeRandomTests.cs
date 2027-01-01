using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Random runs with fixed seeds: emails are copied (so that an account has them twice, with the same marks or others), changed, flagged, given categories and moved (with a new id or with the old one), between two runs and in the middle of one, with and without deleting, while
/// exports or deletions fail, Outlook goes away, the run is stopped and the storage does not confirm. After every run the marks of everything that was deleted so far are still shown. At every deletion the archive must hold the email as it is at that moment, with its marks. At the end everything is deleted, and no
/// content is stored twice.
/// </summary>
public abstract class OutlookChangeRandomTests(int part, bool real = false)
{
    private const int Parts = 8;
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Folders = ["Inbox", "Project", "Old/Sub"];

    [Fact]
    public async Task Nothing_is_deleted_that_the_archive_does_not_hold_as_it_is()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("MAILGROVE_TEST_SEEDS"), out var n) ? n : real ? 16 : 48;
        for (var seed = 1 + part; seed <= seeds; seed += Parts) await RunSeedAsync(seed, real);
    }

    /// <param name="real">With the store, the index and the parser of the agent, real .msg files, and two required locations. One of them is away instead of not confirming.</param>
    private static async Task RunSeedAsync(int seed, bool real)
    {
        using var a = new OutlookArchive { Compares = true, ReallyDelete = true, Index = new() { FindsSimilar = true }, Locations = real ? ["one", "two"] : [] };
        a.Outlook.RealFiles = real;
        var random = new Random(seed);
        bool Chance(double p) => random.NextDouble() < p;
        (a.Outlook.NewIdOnMove, a.Outlook.TrashPath, a.Permanent, a.IncludeTrash) = (Chance(0.5), "Deleted Items", Chance(0.3), Chance(0.5));
        var (copied, deleted) = (new HashSet<string>(), new List<(string Name, string Text, string Marks)>());
        var (mails, trace, wrong) = (new List<FakeOutlook.Item>(), new List<string>(), new List<string>());
        a.Outlook.OnDelete = item =>
        {
            trace.Add($"    {item.Id}: {item.State} is deleted");
            if (a.WhatIsWrong(item, exactly: !copied.Contains(item.Name)) is { } w) wrong.Add(w);
            deleted.Add((item.Name, item.Text, item.Marks));
            mails.Remove(item);
        };
        var number = 0;
        var all = new List<FakeOutlook.Item>();
        void Arrive()
        {
            var item = a.Outlook.Add(Folders[random.Next(Folders.Length)], "M" + ++number, T0.AddHours(number));
            item.HasMessageId = Chance(0.5);
            (item.DeliveryNumber, item.DeliveredTo) = real ? (1, "box0@example.com") : (0, null);
            if (Chance(0.2)) item.Mark(2, "Follow up");
            mails.Add(item);
            all.Add(item);
            trace.Add($"  {item.Name} arrives");
        }
        void Touch()
        {
            if (mails.Count == 0) return;
            var item = mails[random.Next(mails.Count)];
            switch (random.Next(8))
            {
                case 6 or 7:
                    var copy = a.Outlook.Copy(item, Folders[random.Next(Folders.Length)], $"{item.Name}-c{++number}");
                    copied.Add(item.Name);
                    mails.Add(copy);
                    all.Add(copy);
                    item = copy;
                    break;
                case 0: item.Edit(" text " + random.Next(4)); break;
                case 1: item.Mark(random.Next(3), "text " + random.Next(2), Chance(0.5) ? new DateTime(2027, 1, 1 + random.Next(20)) : null); break;
                case 2: item.Categorize(Enumerable.Range(0, random.Next(3)).Select(i => "c" + random.Next(3)).Distinct().ToArray()); break;
                case 3: item.Mark(0); item.Categorize(); break;
                default: a.Outlook.Move(item, Folders[random.Next(Folders.Length)]); break;
            }
            trace.Add($"  now {item.Id}: {item.State} in {item.Folder.Name}");
        }

        var stopAt = 0;
        Action? stopNow = null;
        for (var i = 0; i < 8; i++) Arrive();
        for (var run = 0; run < 12; run++)
        {
            var calm = run >= 9;
            a.DeleteFromSource = calm || Chance(0.6);
            trace.Add($"run {run}, deleting {a.DeleteFromSource}");
            foreach (var m in mails) m.Fail.Clear();
            (a.Store.ConfirmsNotes, a.Wrap, a.OutlookRunning) = (calm || Chance(0.8), null, Chance(0.5));
            a.Options = new RunnerOptions { DeleteBatchSize = random.Next(1, 5), FlushEveryBytes = Chance(0.5) ? 1 : 1 << 20 };
            if (!calm)
            {
                foreach (var m in mails) if (Chance(0.1)) m.Fail["SaveAs"] = FakeOutlook.Failed;
                var gone = Chance(0.2) ? random.Next(1, 15) : 0;
                var calls = 0;
                void Meanwhile() { if (Chance(0.15)) Touch(); }
                a.Wrap = s => new HookedSession(s)
                {
                    BeforeExport = _ => { Meanwhile(); if (a.Phase == "Delete" && stopAt > 0 && --stopAt == 0) stopNow!(); if (++calls == gone) throw new COMException("The RPC server is unavailable.", unchecked((int)0x800706BA)); },
                    AfterExport = (_, _) => Meanwhile(), BeforeUndated = _ => Meanwhile(),
                    DeleteInstead = (delete, targets) =>
                    {
                        // An error after a part of them. (When one was moved at the same time, nobody can say which of the two happened to it: a mark too many can stay then.)
                        if (!Chance(0.2) || !targets.All(t => mails.Any(m => m.Id == t.EntryId))) return delete(targets);
                        delete(targets.Take(random.Next(targets.Count + 1)).ToList());
                        trace.Add("  deleting failed");
                        throw FakeOutlook.Failed();
                    },
                };
            }
            using var stop = new CancellationTokenSource();
            a.Cancel = stop.Token;
            stopNow = stop.Cancel;
            if (!calm && Chance(0.2)) stopAt = random.Next(1, 15); else stopAt = 0;
            var away = real && a.Store is { ConfirmsNotes: false } && Directory.Exists(a.PathOf("two"));
            var before = deleted.Count;
            if (away) Directory.Move(a.PathOf("two"), a.PathOf("away"));
            await a.RunAsync();
            if (away) Directory.Move(a.PathOf("away"), a.PathOf("two"));
            if (away && deleted.Count > before) wrong.Add("deleted while a location was away");
            if (!away) foreach (var d in deleted) if (a.WhatIsHidden(d.Name, d.Text, d.Marks) is { } hidden) wrong.Add(hidden);
            Assert.True(wrong.Count == 0, $"seed {seed}, run {run}: {string.Join("; ", wrong)}\n{string.Join("\n", trace)}");
            if (calm) continue;
            for (var i = random.Next(6); i > 0; i--) Touch();
            for (var i = random.Next(3); i > 0; i--) Arrive();
        }

        // An export that failed in three runs puts an email into the quarantine: it is named in the report and stays in the mailbox.
        var quarantine = new QuarantineStore(a.Dir).QuarantinePath;
        var given = File.Exists(quarantine) ? File.ReadAllText(quarantine) : "";
        mails.RemoveAll(m => given.Contains($"\"{m.Id}\""));
        Assert.True(mails.Count == 0, $"seed {seed}: still there: {string.Join(", ", mails.Select(m => m.State))}\n{string.Join("\n", trace)}");
        // One file per content of an email, however often it was marked and moved. (Without a Message-ID, an item with a new id in a folder that has had the same content is another email: it could be a
        // notice that was sent twice. That was so before.)
        var twice = all.Where(m => !m.HasMessageId && (a.Outlook.NewIdOnMove || copied.Contains(m.Name))).Select(m => m.Name).ToHashSet();
        var files = new Dictionary<string, int>();
        foreach (var (name, content) in a.Contents())
        {
            if (twice.Contains(name.Split('-')[0].TrimEnd('\''))) continue;
            files[content] = files.GetValueOrDefault(content) + 1;
        }
        Assert.True(files.Values.All(n => n == 1), $"seed {seed}: stored more than once: {string.Join(", ", files.Where(f => f.Value > 1))}\n{string.Join("\n", trace)}");
    }
}

public sealed class OutlookChangeRandomTests1() : OutlookChangeRandomTests(0);
public sealed class OutlookChangeRandomTests2() : OutlookChangeRandomTests(1);
public sealed class OutlookChangeRandomTests3() : OutlookChangeRandomTests(2);
public sealed class OutlookChangeRandomTests4() : OutlookChangeRandomTests(3);
public sealed class OutlookChangeRandomTests5() : OutlookChangeRandomTests(4);
public sealed class OutlookChangeRandomTests6() : OutlookChangeRandomTests(5);
public sealed class OutlookChangeRandomTests7() : OutlookChangeRandomTests(6);
public sealed class OutlookChangeRandomTests8() : OutlookChangeRandomTests(7);
public sealed class OutlookChangeRealStoreRandomTests1() : OutlookChangeRandomTests(0, real: true);
public sealed class OutlookChangeRealStoreRandomTests2() : OutlookChangeRandomTests(1, real: true);
public sealed class OutlookChangeRealStoreRandomTests3() : OutlookChangeRandomTests(2, real: true);
public sealed class OutlookChangeRealStoreRandomTests4() : OutlookChangeRandomTests(3, real: true);
public sealed class OutlookChangeRealStoreRandomTests5() : OutlookChangeRandomTests(4, real: true);
public sealed class OutlookChangeRealStoreRandomTests6() : OutlookChangeRandomTests(5, real: true);
public sealed class OutlookChangeRealStoreRandomTests7() : OutlookChangeRandomTests(6, real: true);
public sealed class OutlookChangeRealStoreRandomTests8() : OutlookChangeRandomTests(7, real: true);
