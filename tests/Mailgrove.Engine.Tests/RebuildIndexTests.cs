using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

public class RebuildIndexTests
{
    private static MessageEnvelope Env(string folder, string id, string subject = "S") => new()
    {
        AccountId = "a", FolderPath = folder, Source = SourceKind.Imap, SourceItemId = id,
        Format = MessageFormat.Eml, Subject = subject,
    };

    private static MemoryStream Raw(string subject, string body) =>
        new(Encoding.UTF8.GetBytes($"Subject: {subject}\r\n\r\n{body}"));

    [Fact]
    public async Task Rebuild_ReplaysJournal_AddsLocations_AndHonoursTombstones()
    {
        using var f = new Fixture();
        var m1 = await f.Store.PutAsync(Env("Inbox", "1", "one"), Raw("one", "alpha"), default);
        var m2 = await f.Store.PutAsync(Env("Inbox", "2", "two"), Raw("two", "beta"), default);
        var m3 = await f.Store.PutAsync(Env("Inbox", "3", "three"), Raw("three", "gamma"), default);
        var dup = await f.Store.PutAsync(Env("Archive", "4", "one"), Raw("one", "alpha"), default);
        await f.Store.FlushAsync(default);
        await f.Store.TombstoneAsync(m3.Sha256, "test", default);
        Assert.True(dup.WasDuplicate);

        // Index with stale garbage that must disappear.
        await f.Index.AddAsync([new IndexDocument(new ArchivedMessage("stale", 1, Env("X", "x"), ""), "old", "")], default);

        var result = await new IndexRebuilder(f.Store, f.Index, f.Parser).RebuildAsync(null, default);

        Assert.DoesNotContain("stale", f.Index.AllHashes);
        Assert.Equal(new[] { m1.Sha256, m2.Sha256 }.Order().ToArray(), f.Index.AllHashes.Order().ToArray());
        Assert.Equal(["Archive", "Inbox"], f.Index.LocationsOf(m1.Sha256).Select(l => l.FolderPath).Order().ToArray());
        Assert.Equal(3, result.Added);
        Assert.Equal(1, result.Located);
        Assert.Equal(1, result.Tombstoned);
        Assert.Empty(result.Errors);
        // Body text comes from the parsed raw message.
        var hit = await f.Index.SearchAsync(new SearchQuery { Text = "alpha" }, default);
        Assert.Single(hit.Hits);
    }

    [Fact]
    public async Task Rebuild_ParserFailure_FallsBackToEnvelopeOnly_AndCountsError()
    {
        using var f = new Fixture();
        var m = await f.Store.PutAsync(Env("Inbox", "1", "broken"), Raw("broken", "BOOM"), default);
        await f.Store.FlushAsync(default);
        var parser = new ThrowingParser();

        var result = await new IndexRebuilder(f.Store, f.Index, parser).RebuildAsync(null, default);

        Assert.Contains(m.Sha256, f.Index.AllHashes);
        Assert.Single(result.Errors);
    }

    [Fact]
    public async Task Rebuild_MissingBlob_IsReportedAndOthersContinue()
    {
        using var f = new Fixture();
        var m1 = await f.Store.PutAsync(Env("Inbox", "1"), Raw("one", "a"), default);
        var m2 = await f.Store.PutAsync(Env("Inbox", "2"), Raw("two", "b"), default);
        await f.Store.FlushAsync(default);
        f.Store.RemoveBlob(m1.Sha256);

        var result = await new IndexRebuilder(f.Store, f.Index, f.Parser).RebuildAsync(null, default);

        Assert.Equal([m2.Sha256], f.Index.AllHashes.ToArray());
        Assert.Single(result.Errors);
    }

    [Fact]
    public async Task Rebuild_ReportsProgress()
    {
        using var f = new Fixture();
        await f.Store.PutAsync(Env("Inbox", "1"), Raw("one", "a"), default);
        await f.Store.FlushAsync(default);
        var seen = new List<RunProgress>();

        await new IndexRebuilder(f.Store, f.Index, f.Parser)
            .RebuildAsync(new Prog(seen.Add), default);

        Assert.Contains(seen, p => p.Phase == "RebuildIndex" && p.Processed == 1);
    }

    private sealed class Prog(Action<RunProgress> a) : IProgress<RunProgress>
    {
        public void Report(RunProgress value) => a(value);
    }

    private sealed class ThrowingParser : IMessageParser
    {
        public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) =>
            throw new InvalidDataException("cannot parse");

        public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => new("", 0);

        public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
