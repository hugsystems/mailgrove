using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// Reading the emails of an earlier version again: it can be interrupted in every way. An email only counts as gone when a complete look at the mailbox did not find it, and the whole thing always
/// comes to an end.
/// </summary>
public sealed class LegacyRecheckEndTests
{
    /// <summary>Runs until a run lists the mailbox only once (the archive pass): nothing is left to read again.</summary>
    internal static async Task<int> UntilDoneAsync(LegacyBench b, string account, int atMost)
    {
        for (var runs = 1; ; runs++)
        {
            Assert.True(runs <= atMost, $"still not done after {atMost} runs");
            var r = await b.RunAsync(account);
            Assert.False(r.Aborted);
            Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
            if (b.Source.Listings == 1) return runs;
        }
    }

    public static TheoryData<string> Interruptions => ["connection lost", "connection lost near the end", "listing fails after some", "cancelled", "no more time", "limit of emails"];

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task An_email_that_could_not_be_read_when_it_was_interrupted_is_read_later(string how)
    {
        using var b = new LegacyBench();
        await b.ManyAsync(30);
        using var cts = new CancellationTokenSource();
        var opened = 0;
        b.Prepare = s =>
        {
            void Broken() => throw new IOException("connection lost");
            switch (how)
            {
                case "connection lost": s.OnOpen = _ => { if (++opened > 5) Broken(); }; break;                          // 20 in a row
                case "connection lost near the end": s.OnOpen = id => { if (id is "x27" or "x28" or "x29") Broken(); }; break;
                case "listing fails after some": s.OnOpen = id => { if (id is "x7" or "x8") Broken(); }; s.OnNext = id => { if (id == "x9") Broken(); }; break;
                case "cancelled": s.OnOpen = id => { if (id is "x7" or "x8") Broken(); if (id == "x9") { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); } }; break;
                case "no more time": s.OnOpen = id => { if (id is "x7" or "x8") { b.Clock.Advance(TimeSpan.FromMinutes(6)); Broken(); } }; break;
                case "limit of emails": s.OnOpen = id => { if (id is "x7" or "x8") Broken(); }; break;
            }
        };
        if (how == "limit of emails") b.Options = new RunnerOptions { RecheckItemsPerRun = 9 };
        await b.RunAsync("many", ct: cts.Token);
        b.Prepare = null;

        await UntilDoneAsync(b, "many", 12);

        await b.AssertHoldsAsync(b.Mailboxes["many"]);
        using var map = new SourceMap(b.Local, "many");
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>The file with the cursor of a finished pass is still there (it was locked when it should go). The next pass must not begin at its end.</summary>
    [Fact]
    public async Task The_cursor_of_an_earlier_pass_is_not_used()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(4);
        b.Prepare = s => s.OnOpen = id => { if (id == "x1") throw new IOException("cannot be read now"); };
        await b.RunAsync("many");
        b.Prepare = null;
        long pass;
        using (var map = new SourceMap(b.Local, "many")) pass = map.RecheckPass;
        File.WriteAllText(Path.Combine(b.Local, "cursors", "many.recheck.json"), $$"""{"accountId":"many","state":"8","processed":{{pass - 1}}}""");
        await UntilDoneAsync(b, "many", 4);
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
    }

    /// <summary>A folder that was left out is read again while a pass is past it already. This pass says nothing about the emails in it.</summary>
    [Fact]
    public async Task A_folder_that_comes_back_in_the_middle_of_a_pass_is_not_gone()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(6);
        var box = b.Mailboxes["many"];
        // Known under "Old" since 1.3.0; the ones of "Side" come first in the mailbox.
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", "many.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE map SET folder = 'Side' WHERE item_id IN ('x0', 'x1', 'x2')";
            Assert.Equal(3, cmd.ExecuteNonQuery());
        }
        b.Mailboxes["many"] = [.. box.Skip(6).Take(3).Select(i => i with { Folder = "Side" }), .. box.Take(6), .. box.Skip(9)];
        b.Excluded = ["Side"];
        b.Options = new RunnerOptions { RecheckItemsPerRun = 1 };
        await b.RunAsync("many");                                                // reads x3 and stops
        b.Excluded = [];
        b.Options = null;
        await UntilDoneAsync(b, "many", 5);
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
    }

    /// <summary>The user has turned off "include trash" since. An email that an earlier version knows there is still there, not gone.</summary>
    [Fact]
    public async Task An_entry_in_the_trash_is_read_again_also_when_the_trash_is_left_out_now()
    {
        using var b = new LegacyBench { IncludeTrash = false };
        await b.ManyAsync(3);
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", "many.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE map SET folder = 'Trash' WHERE item_id = 'x1'";
            cmd.ExecuteNonQuery();
        }
        b.Mailboxes["many"] = b.Mailboxes["many"].Select(i => i.Id == "x1" ? i with { Folder = "Trash" } : i).Append(new LegacyMails.Item("new", "Trash", new BenchMail("new"), 1)).ToList();
        await UntilDoneAsync(b, "many", 4);
        await b.AssertHoldsAsync(b.Mailboxes["many"].Where(i => i.Id != "new"));
        Assert.False(await b.HoldsAsync(new BenchMail("new")));                  // what has no entry stays out, as the user wants it
    }

    /// <summary>The server does not open the trash, and the user does not even want it. The folders behind it are read all the same.</summary>
    [Fact]
    public async Task A_trash_that_cannot_be_opened_does_not_hold_up_the_others_when_it_is_left_out()
    {
        using var b = new LegacyBench { IncludeTrash = false };
        var box = b.Mailboxes["imap"];
        b.Mailboxes["imap"] = [.. box.Where(i => i.Folder == "Trash"), .. box.Where(i => i.Folder != "Trash")];
        b.Prepare = s => s.BrokenFolder = "Trash";
        await UntilDoneAsync(b, "imap", 6);
        await b.AssertHoldsAsync(b.Mailboxes["imap"].Where(i => i.Folder != "Trash"));
    }

    /// <summary>An entry in such a trash is still there for all we know: it is not gone, and it is read when the trash opens again.</summary>
    [Theory]
    [InlineData("many", "x1")]
    [InlineData("imap", "8:1")]
    public async Task An_entry_in_a_trash_that_cannot_be_opened_is_not_gone(string account, string id)
    {
        using var b = new LegacyBench { IncludeTrash = false };
        await b.ManyAsync(3);
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", account + ".db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"UPDATE map SET folder = 'Trash' WHERE item_id = '{id}'";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        b.Mailboxes[account] = b.Mailboxes[account].Select(i => i.Id == id ? i with { Folder = "Trash" } : i).ToList();
        b.Prepare = s => s.BrokenFolder = "Trash";
        await UntilDoneAsync(b, account, 14);
        using (var map = new SourceMap(b.Local, account)) Assert.Equal(new RecheckCounts(0, 0, 1), map.Rechecks);
        b.Prepare = null;
        b.Clock.Advance(TimeSpan.FromDays(8));
        await UntilDoneAsync(b, account, 4);
        await b.AssertHoldsAsync(b.Mailboxes[account].Where(i => i.Folder != "Trash" || i.Id == id));
    }

    /// <summary>The process ended after "too often without progress" was written and before "not until tomorrow" was.</summary>
    [Fact]
    public async Task A_pause_without_a_date_does_not_last_for_ever()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(3);
        using (var map = new SourceMap(b.Local, "many")) { map.RecheckStuck = 5; Assert.Null(map.RecheckNextAt); }
        await b.RunAsync("many");
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
        using (var map = new SourceMap(b.Local, "many")) Assert.Equal(0, map.RecheckStuck);
    }

    /// <summary>Whatever gives an email up says in the same moment when it is tried again: nobody else would ever look at it. A date that is there stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_is_given_up_has_a_date(bool inThePass)
    {
        using var dir = new TempDir();
        using var map = new SourceMap(dir.Path, "a");
        var next = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= SourceMap.MaxRecheckAttempts; i++)
        {
            Assert.Null(map.RecheckNextAt);
            if (inThePass) { map.NoteRecheckMet("F", "1", "sha"); map.FinishRechecks(_ => false, complete: true, canMove: false, next); }
            else Assert.Equal(i == SourceMap.MaxRecheckAttempts, map.NoteRecheckFailed("F", "1", "sha", next));
        }
        Assert.Equal((1, next), (map.Rechecks.Unreadable, map.RecheckNextAt!.Value));
        map.NoteRecheckFailed("F", "1", "sha", next.AddDays(7));
        Assert.Equal(next, map.RecheckNextAt);
    }

    /// <summary>A map as 1.3.1 could leave it: given up, and no date. The next run tries again, and later runs do so once a week.</summary>
    [Fact]
    public async Task What_was_given_up_without_a_date_is_tried_again()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(3);
        b.Prepare = s => s.OnOpen = id => { if (id == "x1") throw new IOException("cannot be read"); };
        for (var i = 0; i < 4; i++) await b.RunAsync("many");
        using (var map = new SourceMap(b.Local, "many"))
        {
            Assert.Equal(1, map.Rechecks.Unreadable);
            map.RecheckNextAt = null;
        }
        b.Prepare = null;
        await b.RunAsync("many");
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
    }

    /// <summary>A trash that never opens: looked for in three runs, then once a week, and not for ever. When it opens in between, it is read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Looking_for_a_closed_trash_comes_to_an_end(bool opensLater)
    {
        using var b = new LegacyBench();
        b.Mailboxes["ol"].Add(new LegacyMails.Item("T1", "Trash", LegacyMails.Other("y", "Trash y"), 6));
        File.WriteAllText(Path.Combine(b.Local, "cursors", "ol.json"), """{"accountId":"ol","state":"6"}""");       // skipped by 1.3.0 without a trace
        b.Prepare = s => s.ClosedFolder = "Trash";
        Assert.Equal(3, await UntilDoneAsync(b, "ol", 4) - 1);
        if (opensLater) b.Prepare = null;
        var weeks = 0;
        for (; weeks < 20; weeks++)
        {
            b.Clock.Advance(TimeSpan.FromDays(8));
            if (await UntilDoneAsync(b, "ol", 2) == 1) break;
        }
        Assert.Equal(opensLater ? 1 : 5, weeks);
        Assert.Equal(opensLater, await b.HoldsAsync(LegacyMails.Other("y", "Trash y")));
    }

    /// <summary>1.3.0 has moved an email to the trash that it had not stored, and the user leaves the trash out. In Outlook the item keeps its id, so it is found there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_outlook_item_that_an_earlier_version_moved_to_the_trash_is_read_again(bool includeTrash)
    {
        using var b = new LegacyBench { IncludeTrash = includeTrash };
        new SourceMap(b.Local, "ol").Dispose();                                  // adds the column "proof"
        using (var c = new SqliteConnection($"Data Source={Path.Combine(b.Local, "sourcemap", "ol.db")};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            // The only one that is still to be checked: nothing else may be the reason for the look at the mailbox.
            cmd.CommandText = "INSERT INTO gone (folder, item_id) VALUES ('Old', 'E3'); UPDATE map SET proof = substr(sha, 1, 16) WHERE item_id <> 'E3'";
            cmd.ExecuteNonQuery();
        }
        b.Mailboxes["ol"] = b.Mailboxes["ol"].Select(i => i.Id == "E3" ? i with { Folder = "Trash" } : i).ToList();
        await UntilDoneAsync(b, "ol", 4);
        await b.AssertHoldsAsync(b.Mailboxes["ol"].Where(i => i.Id == "E3"));
        using var map = new SourceMap(b.Local, "ol");
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>Moved by the user, and the archive pass has stored it under the new folder already. The entry under the old folder is not an email that is gone.</summary>
    [Theory]
    [InlineData("New")]
    [InlineData("Trash")]
    public async Task A_moved_item_that_is_archived_already_is_not_reported_as_gone(string target)
    {
        using var b = new LegacyBench();
        await b.ManyAsync(4);
        // The end of the mailbox is new to the archive pass.
        b.Mailboxes["many"] = [.. b.Mailboxes["many"].Where(i => i.Id != "x1"), b.Mailboxes["many"].Single(i => i.Id == "x1") with { Folder = target }];
        File.WriteAllText(Path.Combine(b.Local, "cursors", "many.json"), """{"accountId":"many","state":"7"}""");
        var said = (await b.RunAsync("many")).Errors.ToList();
        said.AddRange((await b.RunAsync("many")).Errors);
        Assert.DoesNotContain(said, e => e.Contains("not found"));
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
        using var map = new SourceMap(b.Local, "many");
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>In the trash without any entry: it is known by nothing but this pass, so it must be written down before it is opened.</summary>
    [Theory]
    [InlineData("cancelled")]
    [InlineData("mailbox gone")]
    public async Task An_email_in_the_trash_that_could_not_be_read_is_not_forgotten(string how)
    {
        using var b = new LegacyBench();
        using var cts = new CancellationTokenSource();
        b.Prepare = s => s.OnOpen = id =>
        {
            if (id == "6:1") throw new IOException("cannot be read now");
            if (id != "6:2") return;
            if (how == "mailbox gone") throw new SourceUnavailableException("gone", new IOException());
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        };
        await b.RunAsync("imap", ct: cts.Token);
        b.Prepare = null;
        await UntilDoneAsync(b, "imap", 6);
        await b.AssertHoldsAsync(b.Mailboxes["imap"]);
        using var map = new SourceMap(b.Local, "imap");
        Assert.Equal(new RecheckCounts(0, 0, 0), map.Rechecks);
    }

    /// <summary>Could not be read once, and then the user deletes it: the next complete look does not find it, and that is the end of it.</summary>
    [Fact]
    public async Task An_email_that_failed_once_and_was_deleted_then_does_not_keep_it_going()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(4);
        b.Prepare = s => s.OnOpen = id => { if (id == "x3") throw new IOException("cannot be read now"); };
        await b.RunAsync("many");
        b.Prepare = null;
        b.Mailboxes["many"].RemoveAll(i => i.Id == "x3");
        File.WriteAllText(Path.Combine(b.Local, "cursors", "many.json"), """{"accountId":"many","state":"7"}""");
        await UntilDoneAsync(b, "many", 4);
        using var map = new SourceMap(b.Local, "many");
        Assert.Equal(new RecheckCounts(0, 1, 0), map.Rechecks);
    }

    /// <summary>Never readable: tried in three runs, then once a week, one look at the mailbox each time.</summary>
    [Fact]
    public async Task Emails_that_never_can_be_read_come_to_an_end()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(45);
        b.Prepare = s => s.OnOpen = id => { if (id != "x44") throw new IOException("cannot be read"); };       // 44 in a row
        await UntilDoneAsync(b, "many", 12);
        Assert.True(await b.HoldsAsync(LegacyMails.Other("n44", "Other 44")));
        for (var week = 0; week < 3; week++)
        {
            b.Clock.Advance(TimeSpan.FromDays(8));
            Assert.InRange(await UntilDoneAsync(b, "many", 5), 2, 5);
        }
        Assert.Equal(90, b.Mailboxes["many"].Count);
    }

    /// <summary>Stopped in the delete pass: what was read again there is saved. Outlook writes other bytes the next time, so it would be stored twice.</summary>
    [Theory]
    [InlineData("cancelled")]
    [InlineData("mailbox gone")]
    public async Task A_delete_pass_that_is_stopped_stores_nothing_twice(string how)
    {
        using var b = new LegacyBench();
        await b.ManyAsync(6);
        // Reading again after the delete pass is paused, so that nothing else saves it.
        using (var map = new SourceMap(b.Local, "many")) { map.RecheckStuck = 5; map.RecheckNextAt = b.Clock.GetUtcNow().AddDays(1); }
        using var cts = new CancellationTokenSource();
        b.Prepare = s => s.OnOpen = id =>
        {
            if (id != "x4") return;
            if (how == "mailbox gone") throw new SourceUnavailableException("Outlook was closed", new IOException());
            cts.Cancel();
        };
        await b.RunAsync("many", deleteAfterDays: 30, ct: cts.Token);
        b.Prepare = null;
        using (var map = new SourceMap(b.Local, "many")) { map.RecheckStuck = 0; map.RecheckNextAt = null; }
        await b.RunAsync("many", deleteAfterDays: 30);
        await b.AssertHoldsAsync(Enumerable.Range(0, 6).SelectMany(i => new[] { new LegacyMails.Item("", "", new BenchMail("n" + i), 1), new LegacyMails.Item("", "", LegacyMails.Other("n" + i, "Other " + i), 1) }));
        Assert.Empty(b.Mailboxes["many"]);
    }

    /// <summary>Many old emails in a row that cannot be read, and behind them emails that are archived without doubt: those are deleted in the same run.</summary>
    [Fact]
    public async Task Unreadable_old_emails_do_not_hold_up_deleting()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(25);
        var box = b.Mailboxes["many"];
        b.Mailboxes["many"] = [.. box.Skip(25), .. box.Take(25)];                                             // the unreadable ones first
        b.Prepare = s => s.OnOpen = id => { if (id[0] == 'x') throw new IOException("cannot be read"); };
        var r = await b.RunAsync("many", deleteAfterDays: 30);
        Assert.Equal(25, r.Deleted);
        Assert.False(r.DeletePassFailed);
        Assert.DoesNotContain(r.Errors, e => !RunNotice.IsNotice(e));
        Assert.All(b.Mailboxes["many"], i => Assert.Equal('x', i.Id[0]));
        Assert.Equal(25, b.Mailboxes["many"].Count);
    }

    /// <summary>The connection is gone while old emails are read again: the delete pass ends with an error, and nothing is deleted on the strength of a list that is not complete.</summary>
    [Fact]
    public async Task A_lost_connection_still_ends_the_delete_pass()
    {
        using var b = new LegacyBench();
        await b.ManyAsync(25);
        var box = b.Mailboxes["many"];
        b.Mailboxes["many"] = [.. box.Skip(25), .. box.Take(25)];
        b.Prepare = s =>
        {
            var lost = false;
            s.OnOpen = _ => { lost = true; throw new IOException("connection lost"); };
            // Like IMAP: the envelopes of a part are there already, the next part is asked for over the connection.
            s.OnNext = id => { if (lost && id == "o10") throw new IOException("connection lost"); };
        };
        var r = await b.RunAsync("many", deleteAfterDays: 30);
        Assert.Equal((0, true), (r.Deleted, r.DeletePassFailed));
        Assert.Equal(50, b.Mailboxes["many"].Count);
        b.Prepare = null;
        await UntilDoneAsync(b, "many", 12);
        await b.AssertHoldsAsync(b.Mailboxes["many"]);
    }

    /// <summary>Held by a program that would even let it be deleted (some backups do): it must still be there afterwards, with everything in it.</summary>
    [Fact]
    public async Task A_locked_source_map_is_never_deleted()
    {
        using var b = new LegacyBench();
        var file = Path.Combine(b.Local, "sourcemap", "imap.db");
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
#pragma warning disable CA1416 // Mailgrove is a Windows program
            held.Lock(0x40000000, 512);                                          // where SQLite has its locks
            Assert.ThrowsAny<SqliteException>(() => new SourceMap(b.Local, "imap", busySeconds: 1).Dispose());
            held.Unlock(0x40000000, 512);
#pragma warning restore CA1416
        }
        using (var map = new SourceMap(b.Local, "imap")) Assert.True(map.HasUntested);
        Assert.Equal(3, (await b.RunAsync("imap")).Added);
    }

    /// <summary>Another program writes to the source map while it is opened. That is neither a new file nor a damaged one: the entries stay, and the trash is still to be read.</summary>
    [Fact]
    public async Task A_locked_source_map_is_neither_new_nor_damaged()
    {
        using var b = new LegacyBench();
        var file = Path.Combine(b.Local, "sourcemap", "imap.db");
        using var held = new SqliteConnection($"Data Source={file};Pooling=False");
        held.Open();
        using var lockIt = held.CreateCommand();
        lockIt.CommandText = "PRAGMA journal_mode = DELETE; BEGIN EXCLUSIVE";
        lockIt.ExecuteNonQuery();
        // Free again while the second attempt of the old code waits. Whatever the timing is, the file must not count as new.
        var release = Task.Run(async () => { await Task.Delay(1600); lockIt.CommandText = "ROLLBACK"; lockIt.ExecuteNonQuery(); held.Close(); });
        try { using var map = new SourceMap(b.Local, "imap", busySeconds: 1); Assert.Null(map.RecheckState); }
        catch (SqliteException) { /* locked: the run ends for this account, and the next one opens it */ }
        await release;
        using (var map = new SourceMap(b.Local, "imap"))
        {
            Assert.Null(map.RecheckState);
            Assert.True(map.HasUntested);
        }
        Assert.Equal(3, (await b.RunAsync("imap")).Added);                       // with the one in the trash
        await b.AssertHoldsAsync(b.Mailboxes["imap"]);
    }
}

[CollectionDefinition("alone", DisableParallelization = true)]
public sealed class AloneCollection;

/// <summary>
/// Not next to other tests: they close all pooled database connections of the test process, and then files disappear while this one copies the state of the disk.
/// </summary>
[Collection("alone")]
public sealed class LegacyRecheckStoppedTests
{
    /// <summary>The process is ended at any moment, with emails that could not be read shortly before.</summary>
    [Fact]
    public async Task Ended_at_any_moment_nothing_counts_as_gone()
    {
        // 16 items are listed and 8 of them opened.
        foreach (var moment in new[] { 1, 6, 10, 12, 13, 14, 15, 16, 19, 21, 24 })
        {
            using var b = new LegacyBench { Options = new RunnerOptions { FlushEveryBytes = 1 } };          // the cursor is saved after every email
            await b.ManyAsync(8);
            var folder = b.Dir.Path + "-snapshot";
            try
            {
                var events = 0;
                Exception? notCopied = null;                                     // the run would take it for an error of the mailbox
                void Moment()
                {
                    if (++events != moment) return;
                    try { b.SnapshotTo(folder); } catch (Exception ex) { notCopied = ex; }
                }
                b.Prepare = s =>
                {
                    s.OnNext = _ => Moment();
                    s.OnOpen = id => { Moment(); if (id is "x1" or "x2" or "x5") throw new IOException("cannot be read now"); };
                };
                await b.RunAsync("many");
                Assert.True(events >= moment, "never got there");
                Assert.Null(notCopied);
                b.GoOnFrom(folder);
                b.Prepare = null;
                b.Options = null;
                await LegacyRecheckEndTests.UntilDoneAsync(b, "many", 6);
                await b.AssertHoldsAsync(b.Mailboxes["many"]);
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        }
    }
}
