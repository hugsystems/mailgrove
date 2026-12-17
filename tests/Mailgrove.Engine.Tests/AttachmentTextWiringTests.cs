using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using static Mailgrove.Engine.Tests.Fixture;

namespace Mailgrove.Engine.Tests;

/// <summary>Attachment text reaches the index in a normal run and in "rebuild-index" (when the parser can extract it).</summary>
public class AttachmentTextWiringTests
{
    /// <summary>Plain-text parser that "finds" a word in the attachments of every message and reports one broken attachment.</summary>
    private sealed class AttachmentParser(string word, bool problem = false) : IMessageParser, IAttachmentTextSource
    {
        private readonly PlainTextMessageParser _inner = new();
        public int Calls { get; private set; }
        public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) => _inner.Parse(raw, format, knownEnvelope);
        public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => _inner.RenderSafeHtml(raw, format, allowRemoteContent);
        public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct) =>
            _inner.ExtractAttachmentAsync(raw, format, attachmentIndex, destination, ct);

        public Task<AttachmentTextResult> ExtractAttachmentTextAsync(Stream raw, MessageFormat format, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(0, raw.Position);   // the stream must be rewound for the second read
            return Task.FromResult(new AttachmentTextResult($"liste.txt {word}", problem ? ["kaputt.pdf: übersprungen (InvalidDataException)"] : []));
        }
    }

    private sealed class CollectingLog : ILog
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) { }
    }

    [Fact]
    public async Task Run_IndexesAttachmentText_AndLogsBrokenAttachments()
    {
        using var f = new Fixture();
        f.Add("a", Item("1", body: "nichts"));
        var parser = new AttachmentParser("Zahnbürste", problem: true);
        var log = new CollectingLog();
        var runner = new ArchiveRunner(f.Store, f.Index, parser, new DelegateMailSourceFactory(a => f.Sources[a.Id]), f.Dir.Path, null, f.Clock, log);

        var report = await runner.RunAsync([Account("a")]);

        Assert.Empty(report.Summary.Errors);
        Assert.Equal(1, (await f.Index.SearchAsync(new SearchQuery { Text = "Zahnbürste" }, default)).TotalCount);
        Assert.Contains(log.Warnings, w => w.Contains("kaputt.pdf"));
    }

    [Fact]
    public async Task Rebuild_IndexesAttachmentText_FromTheArchive()
    {
        using var f = new Fixture();
        var env = new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.Imap, SourceItemId = "1", Format = MessageFormat.Eml, Subject = "S" };
        await f.Store.PutAsync(env, new MemoryStream(Encoding.UTF8.GetBytes("Subject: S\r\n\r\nnichts")), default);
        await f.Store.FlushAsync(default);
        var parser = new AttachmentParser("Zahnbürste");

        // Index as an older version built it: no attachment text.
        await new IndexRebuilder(f.Store, f.Index, f.Parser).RebuildAsync(null, default);
        Assert.Equal(0, (await f.Index.SearchAsync(new SearchQuery { Text = "Zahnbürste" }, default)).TotalCount);

        var result = await new IndexRebuilder(f.Store, f.Index, parser).RebuildAsync(null, default);

        Assert.Empty(result.Errors);
        Assert.Equal(1, parser.Calls);
        Assert.Equal(1, (await f.Index.SearchAsync(new SearchQuery { Text = "Zahnbürste" }, default)).TotalCount);
    }

    [Fact]
    public async Task ParserWithoutAttachmentText_StillWorks()
    {
        using var f = new Fixture();
        f.Add("a", Item("1"));
        var report = await f.Runner().RunAsync([Account("a")]);
        Assert.Equal(1, report.Summary.Added);
    }
}
