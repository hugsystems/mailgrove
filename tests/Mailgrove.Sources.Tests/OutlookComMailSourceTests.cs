using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>Source logic against a fake Outlook session. Real COM is untested (no classic Outlook installed).</summary>
public sealed class OutlookComMailSourceTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));

    public OutlookComMailSourceTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    private static AccountSettings Account(string? path = @"C:\mail\archiv.pst", string? name = null) => new()
    {
        Id = "ol", DisplayName = "Outlook", Kind = SourceKind.OutlookStore,
        OutlookStoreFilePath = path, OutlookStoreDisplayName = name,
    };

    private OutlookComMailSource Create(FakeOutlookSession fake, AccountSettings? account = null) =>
        new(account ?? Account(), () => fake, _tmp);

    private static OutlookItemInfo Item(string id, DateTimeOffset received, string subject = "S") =>
        new(id, subject, "A <a@x.test>", ["b@x.test"], [], received, true, 1234, "<" + id + "@x>");

    [Fact]
    public async Task EnumeratesFolders_ExportsMsg_AndFillsEnvelope()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Posteingang"] = [Item("E1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero), "Hallo")];
        fake.Folders["Posteingang/Rechnungen"] = [Item("E2", new(2023, 2, 1, 10, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);

        var items = await source.ReadAllAsync(null);

        Assert.Equal(2, items.Count);
        var first = items[0];
        Assert.Equal("Posteingang", first.Envelope.FolderPath);
        Assert.Equal("E1", first.Envelope.SourceItemId);          // EntryID
        Assert.Equal(MessageFormat.Msg, first.Envelope.Format);
        Assert.Equal(SourceKind.OutlookStore, first.Envelope.Source);
        Assert.Equal("Hallo", first.Envelope.Subject);
        Assert.Equal("<E1@x>", first.Envelope.MessageIdHeader);
        Assert.True(first.Envelope.HasAttachments);
        Assert.Equal("Posteingang/Rechnungen", items[1].Envelope.FolderPath);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("MSG:E1"), first.Content);
        Assert.Equal(@"C:\mail\archiv.pst", fake.OpenedFilePath);
    }

    private static readonly DateTimeOffset Sent2019 = new(2019, 5, 6, 7, 8, 9, TimeSpan.Zero);

    [Fact]
    public async Task UndatedSentItems_AreArchivedOnce_WithTheirSentDate_AndNotAgainOnTheNextRun()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Gesendete Objekte"] = [Item("G1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero))];
        fake.Undated["Gesendete Objekte"] = [Item("S1", Sent2019, "alt 1"), Item("S2", Sent2019.AddDays(1), "alt 2")];
        using var first = Create(fake);

        var items = await first.ReadAllAsync(null);

        Assert.Equal(["G1", "S1", "S2"], items.Select(i => i.Envelope.SourceItemId).ToArray());
        Assert.Equal(Sent2019, items[1].Envelope.Date);                  // archived with the sent date
        Assert.Empty(((ISourceNotes)first).Notes);                        // nothing was left out

        // Next run, same data: nothing is exported again (the EntryIDs are in the cursor)...
        var cursor = first.CurrentCursor;
        using var second = Create(fake);
        Assert.Empty(await second.ReadAllAsync(cursor));

        // ...but a new undated item still is.
        fake.Undated["Gesendete Objekte"].Add(Item("S3", Sent2019.AddDays(2)));
        using var third = Create(fake);
        var next = await third.ReadAllAsync(second.CurrentCursor);
        Assert.Equal(["S3"], next.Select(i => i.Envelope.SourceItemId).ToArray());
    }

    [Fact]
    public async Task Drafts_AreNotArchived_AndReportedAsDrafts()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Entwürfe"] = [Item("D1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero))];
        fake.Undated["Entwürfe"] = [Item("D2", Sent2019) with { IsDraft = true }, Item("D3", Sent2019) with { IsDraft = true }];
        fake.Folders["Posteingang"] = [Item("P1", new(2023, 3, 1, 10, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);

        var items = await source.ReadAllAsync(null);

        Assert.Equal(["D1", "P1"], items.Select(i => i.Envelope.SourceItemId).ToArray());
        var note = Assert.Single(((ISourceNotes)source).Notes);
        Assert.Contains("2", note);
        Assert.Contains("Entwürfe", note);
        Assert.DoesNotContain("Posteingang", note);
        Assert.DoesNotContain("received date", note);                    // reworded: only real drafts are meant

        // The cursor stays at the last real date and holds no key for a draft: a later mail is still found.
        var cursor = source.CurrentCursor;
        Assert.DoesNotContain("D2", cursor.State);
        fake.Folders["Entwürfe"].Add(Item("D4", new(2024, 5, 1, 10, 0, 0, TimeSpan.Zero)));
        var next = await source.ReadAllAsync(cursor);
        Assert.Contains("D4", next.Select(i => i.Envelope.SourceItemId));
    }

    [Fact]
    public async Task Cursor_KeepsUndatedIdsSeparateFromTheHighWaterMark_AndSurvivesARoundTrip()
    {
        var t = new DateTimeOffset(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", t)];
        fake.Undated["F"] = [Item("S1", Sent2019)];
        using var source = Create(fake);
        await source.ReadAllAsync(null);

        var state = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(source.CurrentCursor.State)!;
        Assert.Equal(t.UtcTicks, state["F"]);                                          // the mark is the dated mail, not the sent date
        Assert.Equal(Sent2019.UtcTicks, state["F\u0002undated\u0002S1"]);
        Assert.Contains("F\u0001E1", state.Keys);                                      // the id of the mark is still there

        // A new, later dated mail moves the mark and prunes the old mark ids, but not the undated keys.
        fake.Folders["F"].Add(Item("E2", t.AddDays(3)));
        var round = new SourceCursor("ol", System.Text.Json.JsonSerializer.Serialize(state));
        using var again = Create(fake);
        var items = await again.ReadAllAsync(round);
        Assert.Equal(["E2"], items.Select(i => i.Envelope.SourceItemId).ToArray());
        var after = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(again.CurrentCursor.State)!;
        Assert.Contains("F\u0002undated\u0002S1", after.Keys);
        Assert.DoesNotContain("F\u0001E1", after.Keys);
    }

    [Fact]
    public async Task OldCursor_WithoutUndatedKeys_StillLoads_AndArchivesTheUndatedItemsOnce()
    {
        var t = new DateTimeOffset(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", t), Item("E2", t.AddDays(1))];
        fake.Undated["F"] = [Item("S1", Sent2019)];
        // Format of 1.2.2: folder mark and the ids at the mark only.
        var old = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, long> { ["F"] = t.UtcTicks, ["F\u0001E1"] = t.UtcTicks });

        using var source = Create(fake);
        var items = await source.ReadAllAsync(new SourceCursor("ol", old));

        Assert.Equal(["E2", "S1"], items.Select(i => i.Envelope.SourceItemId).OrderBy(x => x).ToArray());   // E1 was done, the undated one was never archived
        using var next = Create(fake);
        Assert.Empty(await next.ReadAllAsync(source.CurrentCursor));
    }

    [Fact]
    public async Task UndatedItems_FollowTheOlderThanFilter()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [];
        fake.Undated["F"] = [Item("OLD", Sent2019), Item("NEW", new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);

        var items = await source.EnvelopesAsync(null, new SourceFilter { OlderThan = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero) });

        Assert.Equal(["OLD"], items.Select(i => i.SourceItemId).ToArray());
    }

    [Fact]
    public async Task ItemsThatCannotBeRead_AreCountedInANotice_AndTheRestGoesOn()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Posteingang"] = [Item("E1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero))];
        fake.SkippedPerFolder["Posteingang"] = 2;
        fake.Folders["Anderer"] = [Item("E2", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);

        var items = await source.EnvelopesAsync(null);

        Assert.Equal(2, items.Count);
        var note = Assert.Single(((ISourceNotes)source).Notes);
        Assert.Contains("Posteingang (2)", note);
        Assert.DoesNotContain("Anderer", note);
    }

    // ---- Skipped items are retried, never lost (1.2.6) ----------------------------------------------

    private const string RetryKey = "\u0002retry\u0002";

    private static Dictionary<string, long> StateOf(OutlookComMailSource source) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(source.CurrentCursor.State)!;

    /// <summary>One run with a new source object on the saved cursor (like the next night's run). Returns the ids handed out and the source.</summary>
    private async Task<(List<string> Ids, OutlookComMailSource Source)> RunAsync(FakeOutlookSession fake, SourceCursor? cursor)
    {
        var source = Create(fake);
        var ids = (await source.EnvelopesAsync(cursor)).Select(e => e.SourceItemId).ToList();
        return (ids, source);
    }

    [Fact]
    public async Task SkippedItem_OlderThanTheNextArchivedOne_IsRetriedInTheNextRun_AndArchived()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1)), Item("E3", T0.AddDays(2))];
        fake.Unreadable.Add("E2");

        var (first, s1) = await RunAsync(fake, null);
        Assert.Equal(["E1", "E3"], first);                                   // E2 is skipped and the mark moves past it
        Assert.Contains("F" + RetryKey + "E2", StateOf(s1).Keys);            // ... but the cursor remembers it
        var cursor1 = s1.CurrentCursor;
        s1.Dispose();

        fake.Unreadable.Clear();                                             // Outlook can read it now
        var (second, s2) = await RunAsync(fake, cursor1);
        Assert.Equal(["E2"], second);                                        // retried by id and archived, E1/E3 not again
        Assert.Equal(["E2"], fake.RetryCalls);
        Assert.DoesNotContain(StateOf(s2).Keys, k => k.Contains(RetryKey));  // off the list
        var cursor2 = s2.CurrentCursor;
        s2.Dispose();

        var (third, s3) = await RunAsync(fake, cursor2);
        Assert.Empty(third);
        Assert.Single(fake.RetryCalls);
        s3.Dispose();
    }

    [Fact]
    public async Task SkippedItem_NewerThanTheMark_IsArchivedByTheRetryExactlyOnce()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1))];
        fake.Unreadable.Add("E2");                                           // the newest item is the unreadable one: the mark stays at E1

        var (first, s1) = await RunAsync(fake, null);
        Assert.Equal(["E1"], first);
        var cursor1 = s1.CurrentCursor;
        s1.Dispose();

        fake.Unreadable.Clear();
        var (second, s2) = await RunAsync(fake, cursor1);
        Assert.Equal(["E2"], second);                                        // once: the retry archives it, the normal pass must not hand it out again
        var cursor2 = s2.CurrentCursor;
        s2.Dispose();

        var (third, s3) = await RunAsync(fake, cursor2);
        Assert.Empty(third);                                                 // and not in the run after that either
        s3.Dispose();
    }

    [Fact]
    public async Task StillFailing_IsKeptWithACounter_GivenUpAfterTheLimit_AndStaysInTheNotice()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1)), Item("E3", T0.AddDays(2))];
        fake.Unreadable.Add("E2");

        var (_, s) = await RunAsync(fake, null);
        var cursor = s.CurrentCursor;
        s.Dispose();

        for (var attempt = 1; attempt <= OutlookComMailSource.MaxRetryAttempts; attempt++)
        {
            var (ids, next) = await RunAsync(fake, cursor);
            Assert.Empty(ids);
            Assert.Equal(attempt, fake.RetryCalls.Count);                    // one read by id per run
            Assert.Equal(attempt, StateOf(next)["F" + RetryKey + "E2"] % 10); // the counter
            Assert.Contains("F" + RetryKey + "E2", StateOf(next).Keys);      // kept
            var notice = string.Join(" | ", ((ISourceNotes)next).Notes);
            Assert.Contains("F (1)", notice);                                // while it is retried, it is in the notice too
            cursor = next.CurrentCursor;
            next.Dispose();
        }

        // The limit is reached: no further read, but nothing is silent.
        var (after, last) = await RunAsync(fake, cursor);
        Assert.Empty(after);
        Assert.Equal(OutlookComMailSource.MaxRetryAttempts, fake.RetryCalls.Count);
        Assert.Contains("F" + RetryKey + "E2", StateOf(last).Keys);
        var notes = ((ISourceNotes)last).Notes;
        Assert.Contains(notes, n => n.Contains("F (1)"));
        Assert.Contains(notes, n => n.Contains(FakeOutlookSession.UnreadableReason));     // with the reason
        Assert.Contains(notes, n => n.Contains(OutlookComMailSource.MaxRetryAttempts.ToString()));   // and that it is not retried any more
        last.Dispose();
    }

    [Fact]
    public async Task SkippedItem_WhoseEntryIdCannotBeRead_IsOnlyCounted()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1)), Item("E3", T0.AddDays(2))];
        fake.UnreadableWithoutId.Add("E2");

        var (ids, s) = await RunAsync(fake, null);

        Assert.Equal(["E1", "E3"], ids);
        Assert.DoesNotContain(StateOf(s).Keys, k => k.Contains(RetryKey));
        Assert.Contains(((ISourceNotes)s).Notes, n => n.Contains("F (1)"));
        var cursor = s.CurrentCursor;
        s.Dispose();
        var (again, s2) = await RunAsync(fake, cursor);
        Assert.Empty(again);
        Assert.Empty(fake.RetryCalls);                                       // nothing to read by id
        s2.Dispose();
    }

    [Fact]
    public async Task CursorOfVersion125_WithoutRetryKeys_StillLoads()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1))];
        var old = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, long> { ["F"] = T0.UtcTicks, ["F\u0001E1"] = T0.UtcTicks });

        var (ids, s) = await RunAsync(fake, new SourceCursor("ol", old));

        Assert.Equal(["E2"], ids);
        Assert.Empty(fake.RetryCalls);
        Assert.DoesNotContain(StateOf(s).Keys, k => k.Contains(RetryKey));
        s.Dispose();
    }

    [Fact]
    public async Task RetryList_IsCappedPerFolder_TheOldestAreDropped_AndSaidInANotice()
    {
        var fake = new FakeOutlookSession();
        var total = OutlookComMailSource.MaxRetriesPerFolder + 3;
        var items = Enumerable.Range(0, total).Select(i => Item("S" + i, T0.AddMinutes(i))).ToList();
        items.Add(Item("OK", T0.AddMinutes(total + 1)));
        fake.Folders["F"] = items;
        foreach (var i in items.Where(i => i.EntryId != "OK")) fake.Unreadable.Add(i.EntryId);

        var (_, s) = await RunAsync(fake, null);

        var kept = StateOf(s).Keys.Where(k => k.StartsWith("F" + RetryKey, StringComparison.Ordinal)).ToList();
        Assert.Equal(OutlookComMailSource.MaxRetriesPerFolder, kept.Count);
        Assert.DoesNotContain("F" + RetryKey + "S0", kept);
        Assert.DoesNotContain("F" + RetryKey + "S2", kept);
        Assert.Contains("F" + RetryKey + "S3", kept);
        Assert.Contains(((ISourceNotes)s).Notes, n => n.Contains(" 3 ") && n.Contains(OutlookComMailSource.MaxRetriesPerFolder.ToString()));
        s.Dispose();
    }

    // ---- Outlook goes away mid-run (RPC server unavailable) ----------------------------------------

    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private static FakeOutlookSession FourMails()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", T0), Item("E2", T0.AddDays(1)), Item("E3", T0.AddDays(2)), Item("E4", T0.AddDays(3))];
        return fake;
    }

    [Fact]
    public async Task OutlookGoneMidFolder_AndRunningAgain_OpensOneNewSession_AndContinuesFromTheCursor()
    {
        var dead = FourMails();
        dead.RpcFailAfterItems = 2;                       // E1 and E2 are handed out, then Outlook is gone
        var alive = FourMails();
        var sessions = new Queue<FakeOutlookSession>([dead, alive]);
        var created = 0;
        using var source = new OutlookComMailSource(Account(), () => { created++; return sessions.Dequeue(); }, _tmp, () => true);

        var items = await source.EnvelopesAsync(null);

        Assert.Equal(["E1", "E2", "E3", "E4"], items.Select(i => i.SourceItemId).ToArray());   // each exactly once
        Assert.Equal(2, created);
        Assert.True(dead.Disposed);
        Assert.Equal(T0.AddDays(1), alive.RequestedFrom["F"]);                                 // went on from the cursor, not from the start
    }

    [Fact]
    public async Task OutlookGoneMidFolder_NotRunning_EndsWithAClearMessage_NeverStartsOutlookAgain_AndKeepsTheProgress()
    {
        var dead = FourMails();
        dead.RpcFailAfterItems = 2;
        var created = 0;
        using var source = new OutlookComMailSource(Account(), () => { created++; return dead; }, _tmp, () => false);

        var seen = new List<string>();
        var ex = await Assert.ThrowsAsync<SourceUnavailableException>(async () =>
        {
            await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
                seen.Add(m.Envelope.SourceItemId);
        });

        Assert.Equal(["E1", "E2"], seen);
        Assert.Equal(1, created);                                                              // no second session, Outlook is not started
        Assert.Equal(Mailgrove.Localization.Loc.Get("Source.OutlookLost"), ex.Message);
        Assert.DoesNotContain("RPC", ex.Message);
        Assert.DoesNotContain("0x8007", ex.Message);
        Assert.True(dead.Disposed);
        var state = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(source.CurrentCursor.State)!;
        Assert.Equal(T0.AddDays(1).UtcTicks, state["F"]);                                      // cursor at the last handed-out mail
    }

    [Fact]
    public async Task OutlookGoneAgainAfterTheNewSession_EndsTheAccount()
    {
        var first = FourMails(); first.RpcFailAfterItems = 1;
        var second = FourMails(); second.RpcFailAfterItems = 1;
        var sessions = new Queue<FakeOutlookSession>([first, second]);
        using var source = new OutlookComMailSource(Account(), () => sessions.Dequeue(), _tmp, () => true);

        await Assert.ThrowsAsync<SourceUnavailableException>(() => source.EnvelopesAsync(null));

        Assert.Empty(sessions);                                                                // exactly two sessions, never a third
    }

    [Fact]
    public async Task OutlookGoneWhileExporting_IsNotBlamedOnTheItem()
    {
        var fake = FourMails();
        fake.RpcFailOnExport = true;
        using var source = Create(fake);

        var ex = await Assert.ThrowsAsync<SourceUnavailableException>(async () =>
        {
            await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
                await m.OpenContent(CancellationToken.None);
        });

        Assert.Equal(Mailgrove.Localization.Loc.Get("Source.OutlookLost"), ex.Message);
        Assert.Empty(Directory.GetFiles(_tmp, "*.msg"));
    }

    [Fact]
    public void OutlookRpc_RecognisesTheThreeServerGoneErrors_AlsoWrapped()
    {
        foreach (var code in new[] { 0x800706BA, 0x80010108, 0x800706BE })
        {
            var com = new System.Runtime.InteropServices.COMException("x", unchecked((int)code));
            Assert.True(OutlookRpc.IsServerGone(com));
            Assert.True(OutlookRpc.IsServerGone(new InvalidOperationException("wrapped", com)));
            Assert.True(OutlookRpc.IsServerGone(new AggregateException(com)));
        }
        Assert.False(OutlookRpc.IsServerGone(new System.Runtime.InteropServices.COMException("other", unchecked((int)0x80004005))));
        Assert.False(OutlookRpc.IsServerGone(new IOException("x")));
        Assert.False(OutlookRpc.IsServerGone(null));
    }

    [Fact]
    public async Task NoUndatedItems_NoNotes()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);
        await source.ReadAllAsync(null);
        Assert.Empty(((ISourceNotes)source).Notes);
    }

    [Fact]
    public async Task ExportedTempFile_IsDeletedWhenStreamIsDisposed()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", DateTimeOffset.UtcNow.AddDays(-1))];
        using var source = Create(fake);

        await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
        {
            await using (await m.OpenContent(CancellationToken.None))
                Assert.Single(Directory.GetFiles(_tmp, "*.msg"));
        }
        Assert.Empty(Directory.GetFiles(_tmp, "*.msg"));
    }

    [Fact]
    public async Task Cursor_IsHighWaterMarkPerFolder_AndNextRunStartsThere()
    {
        var t1 = new DateTimeOffset(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddDays(5);
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", t1), Item("E2", t2)];
        using var source = Create(fake);

        Assert.Equal(2, (await source.EnvelopesAsync(null)).Count);
        var cursor = source.CurrentCursor;
        Assert.Equal("ol", cursor.AccountId);
        Assert.Equal(t2.UtcTicks, System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(cursor.State)!["F"]);

        fake.Folders["F"].Add(Item("E3", t2.AddDays(1)));
        fake.RequestedFrom.Clear();
        var next = await source.EnvelopesAsync(cursor);

        Assert.Equal(t2, fake.RequestedFrom["F"]);                 // restricted to ReceivedTime >= last
        Assert.Contains(next, e => e.SourceItemId == "E3");
        Assert.DoesNotContain(next, e => e.SourceItemId == "E1");  // older than the mark: not returned again
    }

    [Fact]
    public async Task OlderThan_IsPassedToSession_AndExcludedFoldersAreSkipped()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Inbox"] = [Item("E1", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Spam"] = [Item("E2", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Spam/Sub"] = [Item("E3", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);
        var limit = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var items = await source.EnvelopesAsync(null, new SourceFilter { OlderThan = limit, ExcludedFolders = ["Spam"] });

        Assert.Equal(["E1"], items.Select(i => i.SourceItemId).ToArray());
        Assert.Equal(limit, fake.RequestedBefore["Inbox"]);
        Assert.DoesNotContain("Spam", fake.RequestedBefore.Keys);
    }

    [Fact]
    public async Task Delete_ForwardsIds_AndPermanentFlag()
    {
        var fake = new FakeOutlookSession();
        using var source = Create(fake);

        fake.Holds("E1", "E2", "E3");
        await source.ReadForDeletingAsync();

        await source.DeleteAsync([Env("E1"), Env("E2")], permanent: false, CancellationToken.None);
        await source.DeleteAsync([Env("E3")], permanent: true, CancellationToken.None);

        Assert.Equal([(new[] { "E1", "E2" }, false), (new[] { "E3" }, true)],
            fake.Deleted.Select(d => (d.Ids.ToArray(), d.Permanent)).ToArray());
    }

    [Fact]
    public async Task Delete_HandsReceivedTimeSubjectAndMessageIdToTheSession_ForTheContentCheck()
    {
        var fake = new FakeOutlookSession();
        using var source = Create(fake);
        var received = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        fake.Holds("E1");
        await source.ReadForDeletingAsync();

        await source.DeleteAsync([Env("E1") with { Date = received, Subject = "Invoice 17", MessageIdHeader = "<a@example.com>" }],
            permanent: false, CancellationToken.None);

        var target = Assert.Single(fake.DeletedTargets);
        Assert.Equal(new OutlookDeleteTarget("E1", received, "Invoice 17", "<a@example.com>", FakeOutlookSession.StampOf("E1")), target);
    }

    [Theory]
    [InlineData("<a@example.com>", "Invoice", 0, "<a@example.com>", "Other subject", true)]    // Message-ID decides when present
    [InlineData("<a@example.com>", "Invoice", 0, "<b@example.com>", "Invoice", false)]         // same subject, other Message-ID
    [InlineData("<a@example.com>", "Invoice", 0, null, "Invoice", false)]                      // item lost its Message-ID: not provably the same
    [InlineData(null, "Invoice", 0, null, "Invoice", true)]                                    // no Message-ID archived: subject decides
    [InlineData(null, "Invoice", 0, null, "Something else", false)]
    [InlineData(null, "", 0, null, "", true)]                                                  // empty subject is a known value
    [InlineData("<a@example.com>", "Invoice", 2, "<a@example.com>", "Invoice", false)]         // received time differs
    [InlineData("<a@example.com>", "Invoice", 0, "<a@example.com>", "Invoice", true)]
    public void ContentCheck_ComparesReceivedTimeAndMessageIdOrSubject(string? archivedId, string archivedSubject, int secondsApart,
        string? actualId, string actualSubject, bool expected)
    {
        var received = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var target = new OutlookDeleteTarget("E1", received, archivedSubject, archivedId);

        Assert.Equal(expected, OutlookDeleteCheck.Matches(target, received.AddSeconds(secondsApart), actualSubject, actualId));
    }

    [Fact]
    public void ContentCheck_WithoutArchivedDateOrSubject_NeverMatches()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(OutlookDeleteCheck.Matches(new OutlookDeleteTarget("E1", null, "S", "<a@x>"), now, "S", "<a@x>"));
        Assert.False(OutlookDeleteCheck.Matches(new OutlookDeleteTarget("E1", now, null, null), now, "S", null));
    }

    private static MessageEnvelope Env(string id, string folder = "Inbox", SourceKind kind = SourceKind.OutlookStore) => new()
    {
        AccountId = "outlook-test", FolderPath = folder, Source = kind, SourceItemId = id, Format = MessageFormat.Msg,
    };

    [Fact]
    public async Task Delete_ForeignEnvelope_ThrowsAndDeletesNothing()
    {
        var fake = new FakeOutlookSession();
        using var source = Create(fake);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.DeleteAsync([Env("E1"), Env("X", kind: SourceKind.Imap)], permanent: false, CancellationToken.None));

        Assert.Empty(fake.Deleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MountTemporarily_IsForwardedToTheSession(bool mount)
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Inbox"] = [Item("E1", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        var account = new AccountSettings
        {
            Id = "o", DisplayName = "o", Kind = SourceKind.OutlookStore,
            OutlookStoreFilePath = @"C:\maillt.pst", OutlookMountTemporarily = mount,
        };
        using var source = new OutlookComMailSource(account, () => fake, _tmp);

        await source.EnvelopesAsync(null, new SourceFilter());

        Assert.Equal(mount, fake.MountRequested);
        Assert.Equal(@"C:\maillt.pst", fake.OpenedFilePath);
    }

    [Fact]
    public async Task DeletedItemsFolder_IsNotEnumerated()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Inbox"] = [Item("E1", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Gelöschte Elemente"] = [Item("E2", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Gelöschte Elemente/Alt"] = [Item("E3", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.DeletedItems.Add("Gelöschte Elemente");
        fake.DeletedItems.Add("Gelöschte Elemente/Alt");
        using var source = Create(fake);

        var items = await source.EnvelopesAsync(null, new SourceFilter());

        Assert.Equal(["E1"], items.Select(i => i.SourceItemId).ToArray());
    }

    [Fact]
    public async Task DeletedItemsFolder_IsReadWhenTheFilterAsksForIt_AndItsMessagesAreFlagged()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Inbox"] = [Item("E1", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Gelöschte Elemente"] = [Item("E2", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.Folders["Gelöschte Elemente/Alt"] = [Item("E3", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))];
        fake.DeletedItems.Add("Gelöschte Elemente");
        fake.DeletedItems.Add("Gelöschte Elemente/Alt");
        using var source = Create(fake);

        var messages = new List<SourceMessage>();
        await foreach (var m in source.EnumerateAsync(null, new SourceFilter { IncludeTrash = true }, CancellationToken.None)) messages.Add(m);

        Assert.Equal(["E1", "E2", "E3"], messages.Select(m => m.Envelope.SourceItemId).OrderBy(x => x).ToArray());
        Assert.Equal([false, true, true], messages.OrderBy(m => m.Envelope.SourceItemId).Select(m => m.FromTrash).ToArray());
    }

    /// <summary>What this source has not read can have been changed since it was archived, whatever the caller says about it.</summary>
    [Fact]
    public async Task Delete_LeavesAloneWhatWasNotRead()
    {
        var fake = new FakeOutlookSession();
        fake.Holds("E1", "E2");
        using var source = Create(fake);
        await source.ReadForDeletingAsync(only: "E1");

        await source.DeleteAsync([Env("E1"), Env("E2")], permanent: true, CancellationToken.None);
        Assert.Equal(["E1"], Assert.Single(fake.Deleted).Ids.ToArray());
        Assert.Equal(["E2"], source.LeftAlone);

        // A new look at the mailbox: what was read before it does not count any more.
        await source.ReadForDeletingAsync(only: "none");
        await source.DeleteAsync([Env("E1")], permanent: true, CancellationToken.None);
        Assert.Single(fake.Deleted);
        Assert.Equal(["E1"], source.LeftAlone);
    }

    /// <summary>Whatever sits in Deleted Items is never deleted or moved, even if a caller offers it (Outlook's Delete() there removes it for good).</summary>
    [Fact]
    public async Task Delete_NeverTouchesItemsInDeletedItems()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Inbox"] = [];
        fake.Folders["Gelöschte Elemente"] = [];
        fake.Folders["Gelöschte Elemente/Alt"] = [];
        fake.DeletedItems.Add("Gelöschte Elemente");
        fake.DeletedItems.Add("Gelöschte Elemente/Alt");
        using var source = Create(fake);
        fake.Holds("E1", "E2", "E3", "E4");
        await source.ReadForDeletingAsync();

        await source.DeleteAsync([Env("E1", "Inbox"), Env("E2", "Gelöschte Elemente"), Env("E3", "Gelöschte Elemente/Alt")], permanent: true, CancellationToken.None);
        await source.DeleteAsync([Env("E4", "Gelöschte Elemente")], permanent: false, CancellationToken.None);

        var call = Assert.Single(fake.Deleted);                       // the second call had nothing left to do
        Assert.Equal(["E1"], call.Ids.ToArray());
    }

    [Fact]
    public async Task Delete_EmptyList_DoesNotOpenOutlook()
    {
        var fake = new FakeOutlookSession();
        using var source = Create(fake);
        await source.DeleteAsync([], true, CancellationToken.None);
        Assert.False(fake.WasOpened);
    }

    [Fact]
    public async Task UnknownStore_FailsWithClearMessage()
    {
        var fake = new FakeOutlookSession { StoreExists = false };
        using var source = Create(fake);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.EnvelopesAsync(null));
        Assert.Contains("not found", ex.Message);
    }

    [Fact]
    public async Task Dispose_ReleasesSession()
    {
        var fake = new FakeOutlookSession();
        var source = Create(fake);
        await source.EnvelopesAsync(null);
        source.Dispose();
        Assert.True(fake.Disposed);
    }

    // ---- Restrict filter -----------------------------------------------------------------------

    [Fact]
    public void RestrictFilter_UsesLocalShortFormat_AndBothBounds()
    {
        var culture = CultureInfo.GetCultureInfo("de-DE");
        var from = new DateTimeOffset(2024, 3, 5, 14, 7, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2024, 3, 5)));
        var before = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2025, 1, 2)));

        var filter = OutlookRestrictFilter.Build(from, before, culture);

        Assert.Equal("[ReceivedTime] >= '05.03.2024 14:07' AND [ReceivedTime] < '02.01.2025 00:00'", filter);
        Assert.Equal("[ReceivedTime] < '02.01.2025 00:00'", OutlookRestrictFilter.Build(null, before, culture));
        Assert.Null(OutlookRestrictFilter.Build(null, null, culture));
    }

    [Fact]
    public void StaTimeout_NamesTheStepAndTheFolder_InEnglish_AndFailsFastWithTheSameStep()
    {
        using var scope = Mailgrove.Localization.Loc.Scope("en");
        using var sta = new StaThread("test");

        var ex = Assert.Throws<TimeoutException>(() => sta.Invoke(() => Thread.Sleep(3000), TimeSpan.FromSeconds(1),
            step: () => Mailgrove.Localization.Loc.Format("Step.NextItem", "Inbox/Projects")));

        Assert.Equal("Outlook did not answer within 1 s (next item in \"Inbox/Projects\")", ex.Message);
        var again = Assert.Throws<TimeoutException>(() => sta.Invoke(() => 1, step: () => "another step"));
        Assert.Contains("next item in \"Inbox/Projects\"", again.Message);      // the step that hung, not the one that was asked for now
    }

    [Fact]
    public void StaTimeout_IsInGerman_WhenTheLanguageIsGerman()
    {
        using var scope = Mailgrove.Localization.Loc.Scope("de");
        using var sta = new StaThread("test");

        var ex = Assert.Throws<TimeoutException>(() => sta.Invoke(() => Thread.Sleep(2000), TimeSpan.FromMilliseconds(100),
            step: () => Mailgrove.Localization.Loc.Format("Step.RestrictFolder", "Posteingang/Projekte")));

        Assert.StartsWith("Outlook hat nicht innerhalb von", ex.Message);
        Assert.Contains("Posteingang/Projekte", ex.Message);
    }

    [Fact]
    public void StaTimeout_WithoutAStepName_StillSaysWhatTimedOut()
    {
        using var scope = Mailgrove.Localization.Loc.Scope("en");
        using var sta = new StaThread("test");

        var ex = Assert.Throws<TimeoutException>(() => sta.Invoke(() => Thread.Sleep(2000), TimeSpan.FromMilliseconds(100)));

        Assert.Equal("Outlook did not answer within 0 s (Outlook call)", ex.Message);
    }

    [Fact]
    public async Task ExportTimeout_EndsTheAccountWithTheStepInTheMessage_AndIsNotBlamedOnTheItem()
    {
        var fake = new FakeOutlookSession { TimeoutOnExport = "Outlook did not answer within 120 s (export item)" };
        fake.Folders["F"] = [Item("E1", T0)];
        using var source = Create(fake);

        var ex = await Assert.ThrowsAsync<SourceUnavailableException>(() => source.ReadAllAsync(null));

        Assert.Equal("Outlook did not answer within 120 s (export item)", ex.Message);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public void StaThread_RunsOnStaThread_AndTimesOut()
    {
        using var sta = new StaThread("test") { DefaultTimeout = TimeSpan.FromSeconds(5) };
        Assert.Equal(ApartmentState.STA, sta.Invoke(() => Thread.CurrentThread.GetApartmentState()));
        Assert.Throws<InvalidOperationException>(() => sta.Invoke<int>(() => throw new InvalidOperationException("boom")));

        Assert.Throws<TimeoutException>(() => sta.Invoke(() => Thread.Sleep(2000), TimeSpan.FromMilliseconds(100)));
        // After a timeout the session is considered unusable and fails fast.
        Assert.Throws<TimeoutException>(() => sta.Invoke(() => 1));
    }
}

internal sealed class FakeOutlookSession : IOutlookSession
{
    public OutlookStoreInfo Store { get; set; } = new("STORE1", "Archiv", @"C:\mail\archiv.pst");
    public string? OpenedStoreId { get; private set; }

    public Dictionary<string, List<OutlookItemInfo>> Folders { get; } = new();
    public Dictionary<string, DateTimeOffset?> RequestedFrom { get; } = new();
    public Dictionary<string, DateTimeOffset?> RequestedBefore { get; } = new();
    public List<(IReadOnlyList<string> Ids, bool Permanent)> Deleted { get; } = new();
    /// <summary>Folder paths the fake reports as "Deleted Items" (the COM session sets this flag from the store).</summary>
    public HashSet<string> DeletedItems { get; } = new();
    public bool StoreExists { get; set; } = true;
    public string? OpenedFilePath { get; private set; }
    public bool WasOpened { get; private set; }
    public bool Disposed { get; private set; }

    public bool? MountRequested { get; private set; }

    public OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null)
    {
        WasOpened = true;
        OpenedFilePath = filePath;
        OpenedStoreId = storeId;
        MountRequested = mountIfMissing;
        return StoreExists ? Store : throw new InvalidOperationException("Outlook store not found");
    }

    public IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store) =>
        Folders.Keys.Select(k => new OutlookFolderInfo("FID:" + k, k, DeletedItems.Contains(k))).ToList();

    /// <summary>Items without a receive date per folder (<see cref="OutlookItemInfo.Received"/> is the fallback date).</summary>
    public Dictionary<string, List<OutlookItemInfo>> Undated { get; } = new();
    /// <summary>Per folder: how many items the cursor reports as unreadable (skipped).</summary>
    public Dictionary<string, int> SkippedPerFolder { get; } = new();
    /// <summary>Outlook "goes away" (COMException 0x800706BA) when this many dated items were handed out in total; null = never.</summary>
    public int? RpcFailAfterItems { get; set; }
    /// <summary>ExportMsg fails with the RPC error.</summary>
    public bool RpcFailOnExport { get; set; }
    private int _handedOut;

    public IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore)
    {
        RequestedFrom[folder.Path] = receivedFrom;
        RequestedBefore[folder.Path] = receivedBefore;
        var items = Folders[folder.Path]
            .Where(i => (receivedFrom is null || i.Received >= receivedFrom) && (receivedBefore is null || i.Received < receivedBefore))
            .OrderBy(i => i.Received).ToList();
        // An item the fake cannot read is not handed out; the cursor counts it and, when its EntryID is readable, reports it.
        var unreadable = items.Where(i => Unreadable.Contains(i.EntryId) || UnreadableWithoutId.Contains(i.EntryId)).ToList();
        var readable = items.Except(unreadable).ToList();
        var reported = unreadable.Where(i => Unreadable.Contains(i.EntryId)).Select(i => new OutlookSkippedItem(i.EntryId, UnreadableReason)).ToList();
        return new ListCursor(readable, SkippedPerFolder.GetValueOrDefault(folder.Path) + unreadable.Count,
            LeftOut.TryGetValue(folder.Path, out var left) ? left : null,
            () => { if (RpcFailAfterItems is { } n && _handedOut++ >= n) { RpcFailAfterItems = null; throw Rpc(); } },
            reported, UnreadableReason, unreadable.Count);
    }

    /// <summary>Items that exist but cannot be read right now (the cursor skips them and reports their EntryID).</summary>
    public HashSet<string> Unreadable { get; } = new();
    /// <summary>Like <see cref="Unreadable"/>, but even the EntryID cannot be read: the cursor only counts them.</summary>
    public HashSet<string> UnreadableWithoutId { get; } = new();
    public const string UnreadableReason = "COMException 0x80004005: item unreadable";
    /// <summary>EntryIDs <see cref="GetItemById"/> was called with, in order.</summary>
    public List<string> RetryCalls { get; } = new();

    /// <summary>With <see cref="StillUnreadableInThePass"/>: GetItemById reads every item through this, only the pass over the folder cannot.</summary>
    public Func<string, OutlookRetriedItem>? FindById { get; set; }
    public bool StillUnreadableInThePass { get; set; }

    public OutlookRetriedItem? GetItemById(OutlookStoreInfo store, string entryId)
    {
        RetryCalls.Add(entryId);
        if (FindById is not null && StillUnreadableInThePass) return FindById(entryId);
        if (Unreadable.Contains(entryId) || UnreadableWithoutId.Contains(entryId))
            throw new System.Runtime.InteropServices.COMException("item unreadable", unchecked((int)0x80004005));
        var (path, items) = Folders.First(f => f.Value.Any(i => i.EntryId == entryId));
        return new OutlookRetriedItem(items.First(i => i.EntryId == entryId), "FID:" + path, path);
    }

    public IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder) =>
        new ListCursor(Undated.TryGetValue(folder.Path, out var list) ? list.ToList() : [], 0, null, null);

    internal static System.Runtime.InteropServices.COMException Rpc() =>
        new("Der RPC-Server ist nicht verfügbar. (0x800706BA)", unchecked((int)0x800706BA));

    public List<string> UnreadableFoldersList { get; } = new();
    public IReadOnlyList<string> UnreadableFolders => UnreadableFoldersList;
    /// <summary>Per folder: classes the cursor reports as left out (name → count).</summary>
    public Dictionary<string, Dictionary<string, int>> LeftOut { get; } = new();
    /// <summary>ExportMsg fails for these entry ids with a non-RPC error (IRM-protected, corrupt).</summary>
    public HashSet<string> ExportFails { get; } = new();

    /// <summary>ExportMsg runs into the COM time limit; the text is what the real session would say.</summary>
    public string? TimeoutOnExport { get; set; }

    public OutlookStamp ExportMsg(OutlookStoreInfo store, string entryId, string targetPath)
    {
        if (TimeoutOnExport is { } timeout) throw new TimeoutException(timeout);
        if (RpcFailOnExport) throw Rpc();
        if (ExportFails.Contains(entryId))
        {
            File.WriteAllText(targetPath, "partial");   // SaveAs can leave a half-written file behind
            throw new System.Runtime.InteropServices.COMException("Der Vorgang ist fehlgeschlagen.", unchecked((int)0x80004005));
        }
        File.WriteAllText(targetPath, "MSG:" + entryId);
        return StampOf(entryId);
    }

    /// <summary>Items in the folder "F".</summary>
    public void Holds(params string[] ids) => Folders["F"] = ids.Select((id, i) => new OutlookItemInfo(id, "s", "a", [], [], new DateTimeOffset(2024, 1, 1 + i, 0, 0, 0, TimeSpan.Zero), false, 1, null)).ToList();

    public static OutlookStamp StampOf(string entryId) => new(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), entryId, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    /// <summary>What the source handed over for the content check (received time, subject, Message-ID per item).</summary>
    public List<OutlookDeleteTarget> DeletedTargets { get; } = new();

    public IReadOnlyList<string> Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent)
    {
        DeletedTargets.AddRange(targets);
        Deleted.Add((targets.Select(t => t.EntryId).ToList(), permanent));
        return [];
    }

    public void Dispose() => Disposed = true;

    private sealed class ListCursor(List<OutlookItemInfo> items, int skipped, Dictionary<string, int>? leftOut, Action? beforeEach,
        List<OutlookSkippedItem>? reported = null, string? reason = null, int reasonCount = 0) : IOutlookItemCursor
    {
        private int _next;
        public int Skipped => skipped;
        public IReadOnlyList<OutlookSkippedItem> SkippedItems => reported ?? [];
        public IReadOnlyDictionary<string, int> SkipReasons =>
            reason is not null && reasonCount > 0 ? new Dictionary<string, int> { [reason] = reasonCount } : new Dictionary<string, int>();
        public IReadOnlyDictionary<string, int> LeftOutClasses => leftOut ?? new Dictionary<string, int>();
        public OutlookItemInfo? Next()
        {
            beforeEach?.Invoke();
            return _next < items.Count ? items[_next++] : null;
        }
        public void Dispose() { }
    }
}

internal static class ReadingOutlook
{
    /// <summary>Lists everything and opens the content, like a run does before it deletes.</summary>
    public static async Task ReadForDeletingAsync(this OutlookComMailSource source, string? only = null)
    {
        await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
            if (only is null || m.Envelope.SourceItemId == only) await (await m.OpenContent(CancellationToken.None)).DisposeAsync();
    }
}
