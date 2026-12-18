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

    [Fact]
    public async Task UndatedItems_AreSkipped_CountedAndReported_AndDoNotPoisonTheCursor()
    {
        // Outlook reports "no date" as ReceivedTime 4501-01-01 (drafts, some imported items).
        var undated = new DateTimeOffset(4501, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fake = new FakeOutlookSession();
        fake.Folders["Entwürfe"] = [Item("D1", new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero)), Item("D2", undated), Item("D3", undated)];
        fake.Folders["Posteingang"] = [Item("P1", new(2023, 3, 1, 10, 0, 0, TimeSpan.Zero))];
        using var source = Create(fake);

        var items = await source.ReadAllAsync(null);

        Assert.Equal(["D1", "P1"], items.Select(i => i.Envelope.SourceItemId).ToArray());
        var note = Assert.Single(((ISourceNotes)source).Notes);
        Assert.Contains("2", note);
        Assert.Contains("Entwürfe", note);
        Assert.DoesNotContain("Posteingang", note);

        // The cursor stays at the last real date: a later mail is still found.
        var cursor = source.CurrentCursor;
        fake.Folders["Entwürfe"].Add(Item("D4", new(2024, 5, 1, 10, 0, 0, TimeSpan.Zero)));
        var next = await source.ReadAllAsync(cursor);
        Assert.Contains("D4", next.Select(i => i.Envelope.SourceItemId));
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

        await source.DeleteAsync([Env("E1") with { Date = received, Subject = "Invoice 17", MessageIdHeader = "<a@example.com>" }],
            permanent: false, CancellationToken.None);

        var target = Assert.Single(fake.DeletedTargets);
        Assert.Equal(new OutlookDeleteTarget("E1", received, "Invoice 17", "<a@example.com>"), target);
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

    public IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore)
    {
        RequestedFrom[folder.Path] = receivedFrom;
        RequestedBefore[folder.Path] = receivedBefore;
        var items = Folders[folder.Path]
            .Where(i => (receivedFrom is null || i.Received >= receivedFrom) && (receivedBefore is null || i.Received < receivedBefore))
            .OrderBy(i => i.Received).ToList();
        return new ListCursor(items);
    }

    public int CountUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder) =>
        Folders[folder.Path].Count(i => i.Received.Year >= 4000);

    public void ExportMsg(OutlookStoreInfo store, string entryId, string targetPath) =>
        File.WriteAllText(targetPath, "MSG:" + entryId);

    /// <summary>What the source handed over for the content check (received time, subject, Message-ID per item).</summary>
    public List<OutlookDeleteTarget> DeletedTargets { get; } = new();

    public void Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent)
    {
        DeletedTargets.AddRange(targets);
        Deleted.Add((targets.Select(t => t.EntryId).ToList(), permanent));
    }

    public void Dispose() => Disposed = true;

    private sealed class ListCursor(List<OutlookItemInfo> items) : IOutlookItemCursor
    {
        private int _next;
        public OutlookItemInfo? Next() => _next < items.Count ? items[_next++] : null;
        public void Dispose() { }
    }
}
