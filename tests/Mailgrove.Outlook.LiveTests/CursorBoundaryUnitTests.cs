using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>
/// Not live (own fake session). Regression for a finding of the live run: the Restrict literal is floored to the minute, so
/// the last mails of the previous run came back every run, and because a re-exported .msg is not byte-identical the archive kept
/// a duplicate each time.
/// </summary>
public sealed class CursorBoundaryUnitTests
{
    private static readonly DateTimeOffset T0 = new(2023, 5, 1, 10, 0, 30, TimeSpan.Zero);

    private static OutlookItemInfo Item(string id, DateTimeOffset received) =>
        new(id, "S " + id, "A <a@x.test>", [], [], received, false, 1, null);

    private static async Task<List<string>> Read(OutlookComMailSource source, SourceCursor? cursor)
    {
        var ids = new List<string>();
        await foreach (var m in source.EnumerateAsync(cursor, new SourceFilter(), CancellationToken.None))
            ids.Add(m.Envelope.SourceItemId);
        return ids;
    }

    private static OutlookComMailSource Create(FakeSession fake) => new(
        new AccountSettings { Id = "a", DisplayName = "a", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\x.pst" },
        () => fake, Path.GetTempPath());

    [Fact]
    public async Task SecondRun_DoesNotReadTheBoundaryMailAgain_ButStillFindsALaterMailWithTheSameTimestamp()
    {
        var fake = new FakeSession();
        fake.Items.AddRange([Item("1", T0.AddMinutes(-5)), Item("2", T0)]);

        string state;
        using (var first = Create(fake))
        {
            Assert.Equal(["1", "2"], await Read(first, null));
            state = first.CurrentCursor.State;
        }

        // Same second as "2", delivered after the cursor was taken: must still be found; "1" and "2" must not come back.
        fake.Items.Add(Item("3", T0));
        fake.Items.Add(Item("4", T0.AddMinutes(1)));
        string state2;
        using (var second = Create(fake))
        {
            Assert.Equal(["3", "4"], await Read(second, new SourceCursor("a", state)));
            state2 = second.CurrentCursor.State;
        }

        using var third = Create(fake);
        Assert.Empty(await Read(third, new SourceCursor("a", state2)));
    }

    [Fact]
    public async Task LegacyCursor_WithoutIds_StillWorks()
    {
        var fake = new FakeSession();
        fake.Items.AddRange([Item("1", T0.AddMinutes(-5)), Item("2", T0), Item("3", T0.AddMinutes(2))]);
        var legacy = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, long> { ["Ordner"] = T0.UtcTicks });

        using var source = Create(fake);
        var ids = await Read(source, new SourceCursor("a", legacy));
        Assert.Equal(["2", "3"], ids);   // older than the mark skipped; the mark itself is read once (unknown whether it was done)
    }

    private sealed class FakeSession : IOutlookSession
    {
        public List<OutlookItemInfo> Items { get; } = [];

        public OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null) => new("S", "Test", filePath);
        public IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store) => [new OutlookFolderInfo("F", "Ordner")];
        public IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder) => new ListCursor([]);
        public OutlookStamp ExportMsg(OutlookStoreInfo store, string entryId, string targetPath) { File.WriteAllText(targetPath, "MSG:" + entryId); return new OutlookStamp(null, "", DateTime.UtcNow); }
        public IReadOnlyList<string> Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent) => [];
        public void Dispose() { }

        public IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore)
        {
            // Like Outlook: the filter literal has minute resolution, so everything of the cursor's minute comes back.
            DateTimeOffset? floor = receivedFrom is { } f ? new DateTimeOffset(f.Year, f.Month, f.Day, f.Hour, f.Minute, 0, f.Offset) : null;
            var hits = Items.Where(i => (floor is null || i.Received >= floor) && (receivedBefore is null || i.Received < receivedBefore))
                .OrderBy(i => i.Received).ToList();
            return new ListCursor(hits);
        }

        private sealed class ListCursor(List<OutlookItemInfo> items) : IOutlookItemCursor
        {
            private int _next;
            public OutlookItemInfo? Next() => _next < items.Count ? items[_next++] : null;
            public void Dispose() { }
        }
    }
}
