using System.Runtime.CompilerServices;
using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>"mailgrove dedup", "dedup undo" and "dedup runs" on an archive with two PST files that hold the same emails with other bytes.</summary>
[Collection("cli")]
public sealed class DedupCliTests : IDisposable
{
    private const int Mails = 5;
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    /// <summary>The same emails for every account; one header differs from export to export.</summary>
    private sealed class PstLikeSource(string account) : IMailSource
    {
        public SourceKind Kind => SourceKind.PstFile;
        public SourceCursor CurrentCursor => new(account, "0");

        public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            for (var i = 0; i < Mails; i++)
            {
                var date = new DateTimeOffset(2024, 3, 1 + i, 9, 0, 0, TimeSpan.Zero);
                var envelope = new MessageEnvelope
                {
                    AccountId = account, FolderPath = "Inbox", Source = SourceKind.PstFile, SourceItemId = account + i, Format = MessageFormat.Eml,
                    Date = date, Subject = "Offer " + i, From = "anna@example.test", To = ["me@example.test"], MessageIdHeader = $"<offer-{i}@example.test>",
                };
                var bytes = Encoding.UTF8.GetBytes($"X-Export: {account}\r\nMessage-ID: <offer-{i}@example.test>\r\nDate: {date:R}\r\nSubject: Offer {i}\r\nFrom: Anna <anna@example.test>\r\nTo: me@example.test\r\n\r\nText {i}\r\n");
                yield return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
            }
        }
    }

    /// <summary>A parser that cannot compare contents: the archive then looks as version 1.3.0 left it.</summary>
    private sealed class OldParser(IMessageParser inner) : IMessageParser
    {
        public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) => inner.Parse(raw, format, knownEnvelope);
        public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => inner.RenderSafeHtml(raw, format, allowRemoteContent);
        public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int i, Stream destination, CancellationToken ct) => inner.ExtractAttachmentAsync(raw, format, i, destination, ct);
    }

    private async Task SeedAsync()
    {
        var settings = new AppSettings
        {
            LocalDataDir = _h.Dir,
            Storages = [new StorageTarget { Id = "local", DisplayName = "Local", Kind = StorageKind.LocalFolder, Path = _h.StorageDir, Required = true }],
            Imports = [new ImportEntry { Id = "pst-1", DisplayName = "archive-2019", PstFilePath = @"C:\mail\archive-2019.pst" }, new ImportEntry { Id = "pst-2", DisplayName = "archive-copy", PstFilePath = @"C:\mail\archive-copy.pst" }],
        };
        _h.Seed(settings);
        await using var store = RealBackend.CreateStore(settings, _h.Credentials);
        using var index = RealBackend.CreateIndex(settings);
        var runner = new ArchiveRunner(store, index, new OldParser(RealBackend.CreateParser()), new DelegateMailSourceFactory(a => new PstLikeSource(a.Id)), _h.Dir);
        foreach (var id in new[] { "pst-1", "pst-2" })
            Assert.Equal(Mails, (await runner.RunAccountAsync(new AccountSettings { Id = id, DisplayName = id, Kind = SourceKind.PstFile }, new AccountRunOptions(), null, default)).Added);
    }

    private async Task<int> FoundAsync() => (await _h.RunAsync("search", "Offer", "--json")).Json().GetProperty("total").GetInt32();

    [Fact]
    public async Task Count_apply_list_and_undo()
    {
        await SeedAsync();
        Assert.Equal(2 * Mails, await FoundAsync());
        var journal = Directory.GetFiles(Path.Combine(_h.StorageDir, "journal"), "*", SearchOption.AllDirectories);

        var dry = await _h.RunAsync("dedup");
        Assert.Equal(0, dry.Exit);
        Assert.Contains("Emails in the archive: 10", dry.Out);
        Assert.Contains("Duplicates: 5 (", dry.Out);
        Assert.Contains("archive-copy (pst-2): 5 (", dry.Out);
        Assert.Contains("Unclear (both stay): 0", dry.Out);
        Assert.Contains("nothing was changed", dry.Out);
        Assert.Equal(journal, Directory.GetFiles(Path.Combine(_h.StorageDir, "journal"), "*", SearchOption.AllDirectories));
        Assert.Equal(2 * Mails, await FoundAsync());

        var applied = await _h.RunAsync("dedup", "--apply");
        Assert.Equal(0, applied.Exit);
        Assert.Contains("5 duplicates hidden.", applied.Out);
        Assert.Equal(Mails, await FoundAsync());
        Assert.Equal(Mails, (await _h.RunAsync("search", "Offer", "--account", "pst-2", "--json")).Json().GetProperty("total").GetInt32());

        var runs = (await _h.RunAsync("dedup", "runs", "--json")).Json().GetProperty("runs");
        var id = runs[0].GetProperty("id").GetString()!;
        Assert.Contains("mailgrove dedup undo " + id, applied.Out);
        Assert.Equal(5, runs[0].GetProperty("hidden").GetInt32());
        Assert.Contains(id, (await _h.RunAsync("dedup", "runs")).Out);

        var undone = await _h.RunAsync("dedup", "undo", id);
        Assert.Equal(0, undone.Exit);
        Assert.Contains("5 emails are shown again.", undone.Out);
        Assert.Equal(2 * Mails, await FoundAsync());
        Assert.Contains("No run hides emails", (await _h.RunAsync("dedup", "runs")).Out);
        Assert.Contains((await _h.RunAsync("runs", "list", "--json")).Json().GetProperty("runs").EnumerateArray(), r => r.GetProperty("kind").GetString() == "dedup-undo");
        Assert.Equal(0, (await _h.RunAsync("verify", "--deep")).Exit);
    }

    /// <summary>The PC is lost: the restored index hides the same copies, and this PC knows which copy stands for them.</summary>
    [Fact]
    public async Task A_restore_keeps_the_duplicates_hidden()
    {
        await SeedAsync();
        await _h.RunAsync("dedup", "--apply");
        var hidden = Directory.GetFiles(Path.Combine(_h.StorageDir, "journal"), "*.jsonl", SearchOption.AllDirectories).SelectMany(File.ReadAllLines)
            .Where(l => l.Contains("\"tombstoned\"")).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("sha256").GetString()!).ToList();
        Assert.Equal(Mails, hidden.Count);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(_h.Dir)) File.Delete(f);
        foreach (var d in Directory.GetDirectories(_h.Dir).Where(d => d != _h.StorageDir)) Directory.Delete(d, true);

        Assert.Equal(0, (await _h.RunAsync("restore", _h.StorageDir, "--yes")).Exit);
        Assert.Equal(Mails, await FoundAsync());
        using (var db = new SecondaryDedup(_h.Dir)) Assert.All(hidden, h => Assert.NotNull(db.SurvivorOf(h)));
        Assert.Equal("5 emails are shown again.", (await _h.RunAsync("dedup", "undo", (await _h.RunAsync("dedup", "runs", "--json")).Json().GetProperty("runs")[0].GetProperty("id").GetString()!)).Out.Trim().Split('\n').Last().Trim());
        Assert.Equal(2 * Mails, await FoundAsync());
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void Every_reason_has_a_text(string language)
    {
        using var _ = Mailgrove.Localization.Loc.Scope(language);
        foreach (var reason in ContentPrint.PartNames.Concat(["damaged", "attachmentWithoutContent", "noSender", "noDate", "format", "sameFolder"]))
            Assert.DoesNotContain("[", Mailgrove.Localization.Loc.Get("Dedup.Reason." + reason));
    }

    [Fact]
    public async Task Json_and_the_report_file()
    {
        await SeedAsync();
        var file = Path.Combine(_h.Dir, "report.csv");
        var r = (await _h.RunAsync("dedup", "--report", file, "--source", "pst-1", "--source", "pst-2", "--json"));
        var json = r.Json();
        Assert.Equal(0, r.Exit);
        Assert.Equal(["version", "ok", "run", "messages", "duplicates", "duplicateBytes", "different", "unclear", "changed", "notConfirmed", "report", "sources", "kinds", "error"], json.EnumerateObject().Select(p => p.Name));
        Assert.Equal((5, 0, 0), (json.GetProperty("duplicates").GetInt32(), json.GetProperty("changed").GetInt32(), json.GetProperty("unclear").GetInt32()));
        Assert.Equal("pst-2", json.GetProperty("sources")[0].GetProperty("id").GetString());
        Assert.Equal(6, File.ReadAllLines(file).Length);
        Assert.Single(r.Out.Trim().Split('\n'));                                // no progress lines between
    }

    [Fact]
    public async Task Wrong_input_and_a_busy_archive_change_nothing()
    {
        await SeedAsync();
        Assert.Equal((1, "blocked"), await _h.RunAsync("dedup", "--apply", "--source", "nobody", "--json") is var a ? (a.Exit, a.Json().GetProperty("error").GetProperty("code").GetString()) : default);
        Assert.Equal(1, (await _h.RunAsync("dedup", "undo", "20200101T000000Z-abcdef")).Exit);
        Assert.Equal(2, (await _h.RunAsync("dedup", "undo")).Exit);
        using (SingleInstance.TryAcquire())                                     // an archive run, an import, a refill or an index rebuild
            Assert.Equal((3, "already-running"), await _h.RunAsync("dedup", "--apply", "--json") is var c ? (c.Exit, c.Json().GetProperty("error").GetProperty("code").GetString()) : default);
        using (var check = ArchiveLocks.TryForVerify())                         // a check
        {
            Assert.NotNull(check);
            Assert.Equal(3, (await _h.RunAsync("dedup", "--apply")).Exit);
            Assert.Equal(0, (await _h.RunAsync("verify")).Exit);                // two checks do not disturb each other
        }
        using (var dedup = ArchiveLocks.TryForDedup())
        {
            Assert.NotNull(dedup);
            Assert.Equal(3, (await _h.RunAsync("verify")).Exit);
            Assert.Equal(3, (await _h.RunAsync("index", "rebuild")).Exit);
        }
        Assert.Equal(2 * Mails, await FoundAsync());
    }

    [Fact]
    public async Task An_unreachable_archive_is_reported_as_such()
    {
        await SeedAsync();
        Directory.Move(_h.StorageDir, _h.StorageDir + "-away");
        Assert.Equal(4, (await _h.RunAsync("dedup")).Exit);
        Assert.Equal(4, (await _h.RunAsync("dedup", "--apply")).Exit);
        Assert.False(Directory.Exists(_h.StorageDir));
    }
}
