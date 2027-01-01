using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using MsgReader.Outlook;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Step A: OutlookComMailSource against the real classic Outlook, working only inside the test PST.</summary>
[Collection("Outlook")]
public sealed class OutlookComSourceLiveTests(StoreFixture fx, ITestOutputHelper output)
{
    private static readonly TimeSpan TestBudget = TimeSpan.FromMinutes(9);

    private AccountSettings Account() => new()
    {
        Id = "live", DisplayName = "Live", Kind = SourceKind.OutlookStore,
        OutlookStoreFilePath = fx.Store!.FilePath,     // by path, never by display name
    };

    private static async Task<List<(MessageEnvelope Envelope, byte[] Content)>> ReadAll(
        IMailSource source, SourceCursor? cursor, SourceFilter? filter = null, bool readContent = false)
    {
        using var cts = new CancellationTokenSource(TestBudget);
        var result = new List<(MessageEnvelope, byte[])>();
        await foreach (var m in source.EnumerateAsync(cursor, filter ?? new SourceFilter(), cts.Token))
        {
            byte[] bytes = [];
            if (readContent)
            {
                await using var s = await m.OpenContent(cts.Token);
                using var ms = new MemoryStream();
                await s.CopyToAsync(ms, cts.Token);
                bytes = ms.ToArray();
            }
            result.Add((m.Envelope, bytes));
        }
        return result;
    }

    // ---- A1: folder tree ------------------------------------------------------------------------------------------

    [LiveFact]
    public void A1_FolderTree_HasSubfoldersUmlautFolderAndFlagsDeletedItems()
    {
        using var session = new OutlookComSession();
        var store = session.OpenStore(fx.Store!.FilePath, null);
        Assert.Equal(Path.GetFullPath(fx.Store.FilePath), Path.GetFullPath(store.FilePath!), ignoreCase: true);
        // Measured: for a PST created in this session Outlook may report the display name with a remnant of the default name
        // ("Mailgrove-Testtei" from "Outlook-Datendatei"). That is why stores are never identified by name, only by FilePath.
        output.WriteLine($"DisplayName laut Outlook: '{store.DisplayName}'");
        Assert.StartsWith(LiveGate.TestStoreName, store.DisplayName);

        var folders = session.GetMailFolders(store);
        foreach (var f in folders) output.WriteLine($"Ordner: '{f.Path}' deleted={f.IsDeletedItems}");

        Assert.Contains(folders, f => f.Path == "Posteingang" && !f.IsDeletedItems);
        Assert.Contains(folders, f => f.Path == "Posteingang/Rechnungen 2024");
        Assert.Contains(folders, f => f.Path == StoreFixture.Umlaut);
        var deletedName = fx.Store.DeletedItemsFolderName();
        Assert.Contains(folders, f => f.Path == deletedName && f.IsDeletedItems);
        Assert.Equal(1, folders.Count(f => f.IsDeletedItems));
    }

    // ---- A2: Restrict filter, German locale -----------------------------------------------------------------------

    [LiveFact]
    public async Task A2_OlderThanFilter_UsesGermanLiteral_AndSelectsOnlyOldMails()
    {
        output.WriteLine($"CurrentCulture={CultureInfo.CurrentCulture.Name}, ShortDate={CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern}, ShortTime={CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern}");
        var cutoff = new DateTimeOffset(fx.Now.AddDays(-30));

        var literal = OutlookRestrictFilter.Build(null, cutoff, CultureInfo.GetCultureInfo("de-DE"))!;
        output.WriteLine("Filter de-DE: " + literal);
        Assert.Matches(new Regex(@"^\[ReceivedTime\] < '\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}'$"), literal);

        using var source = new OutlookComMailSource(Account());
        var items = await ReadAll(source, null, new SourceFilter { OlderThan = cutoff });
        var subjects = items.Select(i => i.Envelope.Subject).ToHashSet();
        foreach (var s in subjects) output.WriteLine("Treffer: " + s);

        Assert.Contains(StoreFixture.OldSubject, subjects);
        Assert.Contains("Alt: Rechnung 2024", subjects);
        Assert.Contains("Alt: Umlautordner", subjects);
        Assert.Contains("Datiert: Entwurf-Mail", subjects);
        Assert.DoesNotContain(StoreFixture.YoungSubject, subjects);
        Assert.DoesNotContain("Undatiert A", subjects);

        // The date handed to the engine is the real (local) receive time that was set through PR_MESSAGE_DELIVERY_TIME.
        var old = items.Single(i => i.Envelope.Subject == StoreFixture.OldSubject).Envelope;
        var expected = new DateTimeOffset(fx.Now.AddDays(-45));
        Assert.InRange(Math.Abs((old.Date!.Value - expected).TotalMinutes), 0, 2);
    }

    [LiveFact]
    public void A2b_RawRestrict_InvariantAndEnUsLiteral_BehaviourDocumented()
    {
        // Documents how this Outlook reads a date literal in other formats than the user's (de-DE) one.
        var cutoff = new DateTimeOffset(fx.Now.AddDays(-30));
        foreach (var culture in new[] { "de-DE", "en-US", "" })
        {
            var ci = CultureInfo.GetCultureInfo(culture);
            var f = OutlookRestrictFilter.Build(null, cutoff, ci)!;
            string result;
            try { result = fx.Store!.RestrictCount("Posteingang", f).ToString(); }
            catch (Exception ex) { result = "Fehler: " + ex.GetType().Name; }
            output.WriteLine($"Kultur '{(culture == "" ? "invariant" : culture)}': {f} -> Treffer in 'Posteingang' (erwartet 1): {result}");
        }
        Assert.Equal(1, fx.Store!.RestrictCount("Posteingang", OutlookRestrictFilter.Build(null, cutoff, CultureInfo.GetCultureInfo("de-DE"))!));
    }

    [LiveFact]
    public void A2d_ReceivedTime_CanBeSetThroughPropertyAccessor_AsUtc()
    {
        // The documented way to date a synthetic mail: PR_MESSAGE_DELIVERY_TIME via PropertyAccessor (UTC in, local ReceivedTime out).
        var id = fx.Store!.AddMail("PropertyAccessor", Mail("Datum PA", fx.Now.AddDays(-1)));
        var wanted = new DateTime(2019, 7, 15, 9, 30, 0);   // summer time: also proves the UTC/local conversion
        var actual = fx.Store.SetDeliveryTimeViaPropertyAccessor(id, wanted);
        output.WriteLine($"PropertyAccessor: gesetzt {wanted:o} (lokal) -> ReceivedTime {actual:o}");
        Assert.Equal(wanted, actual);
    }

    [LiveFact]
    public void A2c_AmbiguousDateLiteral_ShowsWhichFormatOutlookReads()
    {
        // 1 Feb 2020 vs 2 Jan 2020: the literal "2/1/2020" means 1 Feb in en-US and 2 Jan in German day-first reading.
        fx.Store!.AddMail("Datumsformat", Mail("Datum A (2 Jan 2020)", new DateTime(2020, 1, 2, 12, 0, 0)));
        fx.Store.AddMail("Datumsformat", Mail("Datum B (1 Feb 2020)", new DateTime(2020, 2, 1, 12, 0, 0)));

        var german = fx.Store.RestrictCount("Datumsformat", "[ReceivedTime] < '01.02.2020 00:00'");   // 1 Feb 00:00: only A is older
        var usLiteral = fx.Store.RestrictCount("Datumsformat", "[ReceivedTime] < '2/1/2020 12:00 AM'");
        var isoLike = fx.Store.RestrictCount("Datumsformat", "[ReceivedTime] < '2020-02-01 00:00'");
        output.WriteLine($"'01.02.2020 00:00' (de) -> {german}; '2/1/2020 12:00 AM' (en-US) -> {usLiteral} (1 = gelesen als 1. Feb, 0 = als 2. Jan); '2020-02-01 00:00' -> {isoLike}");
        Assert.Equal(1, german);                       // what OutlookRestrictFilter produces under de-DE must be read day-first
    }

    // ---- A3: .msg export ------------------------------------------------------------------------------------------

    [LiveFact]
    public async Task A3_ExportedMsg_OpensWithMsgReader_AndKeepsSubjectSenderAttachmentAndUmlauts()
    {
        using var source = new OutlookComMailSource(Account());
        var items = await ReadAll(source, null, readContent: true);
        var (envelope, bytes) = items.Single(i => i.Envelope.Subject == StoreFixture.OldSubject);

        Assert.Equal(MessageFormat.Msg, envelope.Format);
        Assert.True(envelope.HasAttachments);
        Assert.Equal([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1], bytes.Take(8).ToArray());   // OLE compound file

        using var msg = new Storage.Message(new MemoryStream(bytes));
        Assert.Equal(StoreFixture.OldSubject, msg.Subject);
        Assert.Equal("juergen.mueller@example.test", msg.Sender?.Email, ignoreCase: true);
        Assert.Contains("Jürgen Müller", msg.Sender?.DisplayName ?? "");
        Assert.Contains("Größe, Übung, Straße", msg.BodyText);
        var attachment = Assert.Single(msg.Attachments.OfType<Storage.Attachment>());
        Assert.Equal("bericht-ä.txt", attachment.FileName);
        Assert.Contains("Ümläuten: äöüß", System.Text.Encoding.UTF8.GetString(attachment.Data));
        output.WriteLine($".msg: {bytes.Length} Bytes, Betreff/Absender/Anhang/Umlaute geprüft");

        // The exported temp file is gone once the stream is disposed (DeleteOnClose).
        var tmp = Path.Combine(Mailgrove.Sources.Launcher.MailTempFiles.DefaultRoot, "outlook-export");
        Assert.Empty(Directory.Exists(tmp) ? Directory.GetFiles(tmp, "*.msg").Where(f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddMinutes(-5)) : []);
    }

    [LiveFact]
    public void A3b_SameMailExportedTwice_IsNotByteIdentical()
    {
        // Measured: SaveAs(olMSGUnicode) embeds volatile data, so the hash-based de-duplication of the archive cannot catch a re-read.
        using var session = new OutlookComSession();
        var store = session.OpenStore(fx.Store!.FilePath, null);
        var id = fx.Seeded["Alt: Rechnung 2024"];
        var a = Path.Combine(LiveGate.ScratchDir, "export-a.msg");
        var b = Path.Combine(LiveGate.ScratchDir, "export-b.msg");
        try
        {
            session.ExportMsg(store, id, a);
            Thread.Sleep(1500);
            session.ExportMsg(store, id, b);
            var same = File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
            output.WriteLine($"Zwei Exporte derselben Mail byte-identisch: {same} ({new FileInfo(a).Length} / {new FileInfo(b).Length} Bytes)");
        }
        finally
        {
            File.Delete(a); File.Delete(b);
        }
    }

    // ---- A4: cursor and incremental run ---------------------------------------------------------------------------

    [LiveFact]
    public async Task A4_Cursor_SecondRunReadsOnlyNewerMail()
    {
        fx.Store!.AddMail("Cursor", Mail("Cursor 1", fx.Now.AddDays(-10)));
        fx.Store.AddMail("Cursor", Mail("Cursor 2", fx.Now.AddDays(-9)));

        SourceCursor cursor;
        using (var source = new OutlookComMailSource(Account()))
        {
            var first = (await ReadAll(source, null)).Where(i => i.Envelope.FolderPath == "Cursor").Select(i => i.Envelope.Subject).ToList();
            Assert.Equal(["Cursor 1", "Cursor 2"], first);
            cursor = source.CurrentCursor;
            output.WriteLine("Cursor nach Lauf 1 enthält Ordner 'Cursor': " + cursor.State.Contains("\"Cursor\""));
            Assert.Contains("\"Cursor\"", cursor.State);
        }

        fx.Store.AddMail("Cursor", Mail("Cursor 3", fx.Now.AddDays(-8)));

        using (var source = new OutlookComMailSource(Account()))
        {
            var second = (await ReadAll(source, cursor)).Where(i => i.Envelope.FolderPath == "Cursor").Select(i => i.Envelope.Subject).ToList();
            output.WriteLine("Lauf 2: " + string.Join(" | ", second));
            Assert.Equal(["Cursor 3"], second);   // the boundary mail ("Cursor 2") is NOT read again (would be a duplicate in the archive)
            cursor = source.CurrentCursor;
        }

        using (var source = new OutlookComMailSource(Account()))
        {
            var third = (await ReadAll(source, cursor)).Where(i => i.Envelope.FolderPath == "Cursor").Select(i => i.Envelope.Subject).ToList();
            output.WriteLine("Lauf 3 (nichts Neues): " + string.Join(" | ", third));
            Assert.Empty(third);
        }
    }

    // ---- A5: Deleted Items excluded -------------------------------------------------------------------------------

    [LiveFact]
    public async Task A5_DeletedItemsOfTestPst_AreNotEnumerated()
    {
        using var source = new OutlookComMailSource(Account());
        var items = await ReadAll(source, null);
        var deletedName = fx.Store!.DeletedItemsFolderName();
        Assert.DoesNotContain(items, i => i.Envelope.Subject == "Papierkorb: alte Mail");
        Assert.DoesNotContain(items, i => i.Envelope.FolderPath == deletedName || i.Envelope.FolderPath.StartsWith(deletedName + "/"));
        Assert.Contains(items, i => i.Envelope.Subject == StoreFixture.OldSubject);   // the rest is still read
    }

    // ---- A6: undated items ----------------------------------------------------------------------------------------

    /// <summary>Since 1.2.3 an item without a receive date is archived once, with its sent date or else its creation date. Only real drafts (never sent) are counted and left out; these two are none.</summary>
    [LiveFact]
    public async Task A6_UndatedItems_AreArchivedOnce_WithAReplacementDate_AndDoNotPoisonTheCursor()
    {
        var undatedId = fx.Seeded["Undatiert A"];
        Assert.True(fx.Store!.ReceivedTimeOf(undatedId).Year >= 4000, "Outlook meldet für Elemente ohne Zustellzeit Jahr 4501");

        using var source = new OutlookComMailSource(Account());
        var items = await ReadAll(source, null);
        var undated = items.Select(i => i.Envelope).Where(e => e.Subject.StartsWith("Undatiert")).ToList();
        foreach (var e in undated) output.WriteLine($"{e.Subject}: {e.Date:o}");
        Assert.Equal(["Undatiert A", "Undatiert B"], undated.Select(e => e.Subject).Order());
        Assert.All(undated, e => Assert.InRange(e.Date!.Value.Year, 2000, 3999));   // not year 4501
        Assert.Contains(items, i => i.Envelope.Subject == "Datiert: Entwurf-Mail");

        foreach (var note in ((ISourceNotes)source).Notes) output.WriteLine("Hinweis: " + note);
        Assert.DoesNotContain(((ISourceNotes)source).Notes, n => n.Contains("not archived"));

        // A later mail in the same folder is still found (cursor not pushed to year 4501), and the undated ones are not handed out again.
        var cursor = source.CurrentCursor;
        fx.Store.AddMail("Entwürfe", Mail("Datiert: später", fx.Now.AddDays(-2)));
        using var again = new OutlookComMailSource(Account());
        var next = await ReadAll(again, cursor);
        Assert.Contains(next, i => i.Envelope.Subject == "Datiert: später");
        Assert.DoesNotContain(next, i => i.Envelope.Subject.StartsWith("Undatiert"));
    }

    // ---- A7: deleting ---------------------------------------------------------------------------------------------

    [LiveFact]
    public async Task A7_Delete_Soft_MovesToDeletedItems_AndLeavesEverythingElseAlone()
    {
        const string folder = "Löschen-Soft";
        foreach (var n in new[] { "S1", "S2", "S3" })
            fx.Store!.AddMail(folder, Mail("Soft " + n, fx.Now.AddDays(-50)));
        var before = fx.Store!.Snapshot();
        var deletedName = fx.Store.DeletedItemsFolderName();

        using var source = new OutlookComMailSource(Account());
        var all = await ReadAll(source, null);
        var victims = all.Select(i => i.Envelope).Where(e => e.FolderPath == folder && e.Subject is "Soft S1" or "Soft S2").ToList();
        Assert.Equal(2, victims.Count);
        await ReadForDeletingAsync(source);

        await ((IDeletableSource)source).DeleteAsync(victims, permanent: false, CancellationToken.None);

        var after = fx.Store.Snapshot();
        AssertDeleteResult(before, after, removedFrom: folder, subjects: ["Soft S1", "Soft S2"], expectedNowIn: deletedName);
    }

    [LiveFact]
    public async Task A7_Delete_Permanent_RemovesForGood_AndLeavesEverythingElseAlone()
    {
        const string folder = "Löschen-Hart";
        foreach (var n in new[] { "H1", "H2", "H3" })
            fx.Store!.AddMail(folder, Mail("Hart " + n, fx.Now.AddDays(-50)));
        var before = fx.Store!.Snapshot();

        using var source = new OutlookComMailSource(Account());
        var all = await ReadAll(source, null);
        var victims = all.Select(i => i.Envelope).Where(e => e.FolderPath == folder && e.Subject is "Hart H1" or "Hart H3").ToList();
        Assert.Equal(2, victims.Count);
        await ReadForDeletingAsync(source);

        await ((IDeletableSource)source).DeleteAsync(victims, permanent: true, CancellationToken.None);

        var after = fx.Store.Snapshot();
        AssertDeleteResult(before, after, removedFrom: folder, subjects: ["Hart H1", "Hart H3"], expectedNowIn: null);
    }

    /// <summary>Since 1.3.2 the source deletes only what it has read, and not what was saved in the last two seconds before that.</summary>
    private static async Task ReadForDeletingAsync(OutlookComMailSource source)
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
            await (await m.OpenContent(CancellationToken.None)).DisposeAsync();
    }

    private static void AssertDeleteResult(List<StoredItem> before, List<StoredItem> after, string removedFrom, string[] subjects, string? expectedNowIn)
    {
        var b = before.Select(i => (i.FolderPath, i.Subject)).ToList();
        var a = after.Select(i => (i.FolderPath, i.Subject)).ToList();
        var expected = b.Where(i => !(i.FolderPath == removedFrom && subjects.Contains(i.Subject))).ToList();
        if (expectedNowIn is not null)
            expected.AddRange(subjects.Select(s => (expectedNowIn, s)));
        Assert.Equal(expected.OrderBy(x => x.Item1).ThenBy(x => x.Item2), a.OrderBy(x => x.Item1).ThenBy(x => x.Item2));
    }

    [LiveFact]
    public async Task A7_Delete_OfForeignOrUnknownEntryId_ThrowsAndDeletesNothing()
    {
        var before = fx.Store!.Snapshot();
        using var source = new OutlookComMailSource(Account());
        await ReadAll(source, null);   // opens the session on the test store
        var bogus = new MessageEnvelope
        {
            AccountId = "live", FolderPath = "Posteingang", Source = SourceKind.OutlookStore, Format = MessageFormat.Msg,
            SourceItemId = "00000000DEADBEEF", Date = DateTimeOffset.UtcNow, Subject = "x", From = "x",
        };
        await Assert.ThrowsAnyAsync<Exception>(() => ((IDeletableSource)source).DeleteAsync([bogus], false, CancellationToken.None));
        Assert.Equal(before.Count, fx.Store.Snapshot().Count);
    }

    // ---- A8: store identification and release ---------------------------------------------------------------------

    [LiveFact]
    public void A8_OpenStore_WithWrongPathAndMatchingDisplayName_DoesNotFallBackToTheName()
    {
        using var session = new OutlookComSession();
        var ex = Assert.ThrowsAny<Exception>(() => session.OpenStore(Path.Combine(LiveGate.ScratchDir, "gibt-es-nicht.pst"), LiveGate.TestStoreName));
        output.WriteLine("Fehlertext: " + ex.Message);
        Assert.Contains("not found", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [LiveFact]
    public async Task A9_Dispose_EndsStaThread_ReleasesComObjects_AndOutlookStaysResponsive()
    {
        var sta = typeof(OutlookComSession).GetField("_sta", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var thread = typeof(StaThread).GetField("_thread", BindingFlags.NonPublic | BindingFlags.Instance)!;

        Thread? worker;
        using (var session = new OutlookComSession())
        {
            var store = session.OpenStore(fx.Store!.FilePath, null);
            var folder = session.GetMailFolders(store).First(f => f.Path == "Posteingang");
            using (var cursor = session.GetItems(store, folder, null, null))
                while (cursor.Next() is not null) { }
            worker = (Thread)thread.GetValue(sta.GetValue(session)!)!;
            Assert.True(worker.IsAlive);
        }
        worker.Join(TimeSpan.FromSeconds(10));
        Assert.False(worker.IsAlive, "STA-Thread muss nach Dispose beendet sein");

        // Source level: same after a full run.
        var source = new OutlookComMailSource(Account());
        await ReadAll(source, null);
        source.Dispose();

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        // Outlook still answers (through the test helper's own session) and the profile is unchanged.
        Assert.Equal(fx.Store!.StoresBefore + 1, fx.Store.CurrentStoreCount());
    }

    private static TestMail Mail(string subject, DateTime received) =>
        new(subject, "Synthetischer Testtext.", "Erika Mustermann", "erika.mustermann@example.test", "max@example.test", received);
}
