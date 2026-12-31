using System.Runtime.InteropServices;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// One Outlook account with the real source, the real session code (on <see cref="FakeOutlook"/>) and the real <see cref="ArchiveRunner"/>.
/// Exports are never byte-identical, like those of Outlook.
/// </summary>
internal sealed class OutlookArchive : IDisposable
{
    public const string RetryKey = "\u0002retry\u0002", UndatedKey = "\u0002undated\u0002", DoneKey = "\u0002done\u0002", AtMarkKey = "\u0001";

    private readonly IDisposable _language = Loc.Scope("en");
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    public FakeOutlook Outlook { get; } = new() { UniqueExports = true };
    public InMemoryArchiveStore Store { get; } = new();
    public InMemorySearchIndex Index { get; } = new();
    public bool OutlookRunning { get; set; }
    /// <summary>Compares the content like the real parser: two exports of an unchanged item are the same.</summary>
    public bool Compares { get; set; }
    public bool DeleteFromSource { get; set; }
    public RunnerOptions? Options { get; set; }
    public bool IncludeTrash { get; set; } = true;
    public IReadOnlyList<string> Excluded { get; set; } = [];
    /// <summary>How dates are written in filters, instead of the usual way of the region.</summary>
    public WindowsDateFormat? Dates { get; set; }
    /// <summary>Puts something between the source and the real session (faults that would otherwise need a real time limit, hooks).</summary>
    public Func<IOutlookSession, IOutlookSession>? Wrap { get; set; }
    public OutlookComMailSource? Source { get; private set; }

    public void Dispose()
    {
        Outlook.Dispose();
        _language.Dispose();
        try { Directory.Delete(Dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public Task<RunReport> RunAsync()
    {
        Directory.CreateDirectory(Dir);
        var account = new AccountSettings
        {
            Id = "ol", DisplayName = "Outlook", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst",
            Retention = new RetentionSettings { DeleteFromSourceAfterArchive = DeleteFromSource, DeleteOlderThanDays = 1 },
            IncludeTrash = IncludeTrash, ExcludedFolders = Excluded,
        };
        var runner = new ArchiveRunner(Store, Index, Compares ? new ComparingParser() : new PlainTextMessageParser(), new DelegateMailSourceFactory(a =>
            Source = new OutlookComMailSource(a, () =>
            {
                IOutlookSession session = new OutlookComSession(Outlook.Namespace, dates: Dates ?? (Outlook.Region is { } region ? WindowsDateFormat.Of(region) : null));
                return Wrap is null ? session : Wrap(session);
            }, Path.Combine(Dir, "export"), () => OutlookRunning)), Dir, Options);
        return runner.RunAsync([account], dryRunDelete: true);
    }

    /// <summary>The saved cursor (empty: none).</summary>
    public Dictionary<string, long> State
    {
        get
        {
            var path = new CursorStore(Dir).PathFor("ol");
            if (!File.Exists(path)) return [];
            return Parse(JsonSerializer.Deserialize<SourceCursor>(File.ReadAllText(path), SettingsService.JsonOptions)!);
        }
    }

    public static Dictionary<string, long> Parse(SourceCursor cursor) => JsonSerializer.Deserialize<Dictionary<string, long>>(cursor.State)!;

    public bool Has(string middle, string id) => State.Keys.Any(k => k.EndsWith(middle + id, StringComparison.Ordinal));
    public bool Remembers(string id) => Has(RetryKey, id);
    public long Attempts(string id) => State.Single(k => k.Key.EndsWith(RetryKey + id, StringComparison.Ordinal)).Value % 10;

    /// <summary>How many copies of the mail were written to the archive (all runs).</summary>
    public int Copies(string id) => Store.Journal.Count(e => e.Type == JournalEventType.Added && e.Envelope?.SourceItemId == id);
    public JournalEvent Archived(string id) => Store.Journal.Single(e => e.Type == JournalEventType.Added && e.Envelope?.SourceItemId == id);
}

/// <summary>The parser of the tests, which can also compare: the number that <see cref="FakeOutlook.UniqueExports"/> puts behind the content does not count.</summary>
internal sealed class ComparingParser : IMessageParser, IMessageComparer
{
    private readonly PlainTextMessageParser _inner = new();
    public ParsedMessage Parse(Stream raw, MessageFormat format, MessageEnvelope? knownEnvelope = null) => _inner.Parse(raw, format, knownEnvelope);
    public RenderedHtml RenderSafeHtml(Stream raw, MessageFormat format, bool allowRemoteContent = false) => _inner.RenderSafeHtml(raw, format, allowRemoteContent);
    public Task ExtractAttachmentAsync(Stream raw, MessageFormat format, int attachmentIndex, Stream destination, CancellationToken ct) => _inner.ExtractAttachmentAsync(raw, format, attachmentIndex, destination, ct);
    public ContentPrint Print(Stream raw, MessageFormat format)
    {
        using var reader = new StreamReader(raw, leaveOpen: true);
        var text = reader.ReadToEnd();
        return new ContentPrint(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text[..text.LastIndexOf('#')]))).ToLowerInvariant(), new string('0', ContentPrint.PartNames.Count * ContentPrint.PartLength));
    }
}

/// <summary>A real session with hooks before single calls. A hook may throw what Outlook (or the time limit of the session) would.</summary>
internal sealed class HookedSession(IOutlookSession inner) : IOutlookSession
{
    public Action<string>? BeforeRetry, BeforeExport, BeforeUndated, BeforeNext;
    /// <summary>Entry id and path of the exported file.</summary>
    public Action<string, string>? AfterExport;

    public OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null) =>
        inner.OpenStore(filePath, displayName, mountIfMissing, storeId);
    /// <summary>This folder cannot be opened: it is not in the list, and the session names it.</summary>
    public string? ClosedFolder;
    public IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store) => inner.GetMailFolders(store).Where(f => f.Path != ClosedFolder).ToList();
    public IReadOnlyList<string> UnreadableFolders => ClosedFolder is null ? inner.UnreadableFolders : [.. inner.UnreadableFolders, ClosedFolder];
    public IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore) =>
        BeforeNext is null ? inner.GetItems(store, folder, receivedFrom, receivedBefore)
            : new HookedCursor(inner.GetItems(store, folder, receivedFrom, receivedBefore), () => BeforeNext(folder.Path));
    public IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder)
    {
        BeforeUndated?.Invoke(folder.Path);
        return inner.GetUndatedItems(store, folder);
    }
    public OutlookRetriedItem? GetItemById(OutlookStoreInfo store, string entryId)
    {
        BeforeRetry?.Invoke(entryId);
        return inner.GetItemById(store, entryId);
    }
    public void ExportMsg(OutlookStoreInfo store, string entryId, string targetPath)
    {
        BeforeExport?.Invoke(entryId);
        inner.ExportMsg(store, entryId, targetPath);
        AfterExport?.Invoke(entryId, targetPath);
    }
    public void Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent) => inner.Delete(store, targets, permanent);
    public void Dispose() => inner.Dispose();
}

/// <summary>
/// The list of unreadable Outlook items together with the engine. Rules: the saved cursor never says "done" about an item that is not
/// archived; an item leaves the list only when it is archived, gone, of a class that is not archived, or dropped by the limit; nothing is archived twice.
/// </summary>
public sealed class OutlookRetryRunnerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly OutlookArchive _a = new();
    private FakeOutlook Outlook => _a.Outlook;

    public void Dispose() => _a.Dispose();

    private static COMException Gone() => new("The RPC server is unavailable.", unchecked((int)0x800706BA));

    /// <summary>Outlook reports success, but the file is gone before it is opened (a virus scanner took it): a failed export like any other.</summary>
    [Fact]
    public async Task TheExportedFileOfARememberedItemCannotBeOpened_CountsAsAnAttempt_AndTheCursorMovesOn()
    {
        Outlook.Add("F", "E1", T0);
        var x = Outlook.Add("F", "X", T0.AddDays(1));
        x.Fail["*"] = FakeOutlook.Failed;
        Outlook.Add("F", "E2", T0.AddDays(2));
        await _a.RunAsync();
        x.Fail.Clear();
        Assert.True(_a.Remembers("X"));

        _a.Wrap = s => new HookedSession(s) { AfterExport = (id, path) => { if (id == "X") File.Delete(path); } };
        for (var run = 1; run <= OutlookComMailSource.MaxRetryAttempts + 2; run++)
        {
            var date = T0.AddDays(10 + run);
            Outlook.Add("F", "N" + run, date).HasMessageId = false;
            await _a.RunAsync();

            Assert.Equal(Math.Min(run, OutlookComMailSource.MaxRetryAttempts), _a.Attempts("X"));
            Assert.Equal(date.UtcTicks, _a.State["F"]);
        }

        Assert.Equal(1, _a.Copies("N1"));
        Assert.Equal(0, _a.Copies("X"));
        Assert.True(_a.Remembers("X"));
    }

    // ---- R1: an archived item that was unreadable once is not archived again ---------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]     // read by its id, not by the pass over the folder
    [InlineData(true, true)]
    public async Task AnArchivedMail_UnreadableOnceInTheMinuteOfTheMark_IsNotArchivedAgain(bool hasMessageId, bool markMovesOn)
    {
        var e1 = Outlook.Add("F", "E1", T0.AddSeconds(5));
        var e2 = Outlook.Add("F", "E2", T0.AddSeconds(30));
        e1.HasMessageId = e2.HasMessageId = hasMessageId;
        await _a.RunAsync();
        e1.Fail["*"] = FakeOutlook.Failed;
        if (markMovesOn) Outlook.Add("F", "E3", T0.AddDays(1));
        await _a.RunAsync();
        Assert.True(_a.Remembers("E1"));

        e1.Fail.Clear();
        var report = await _a.RunAsync();

        Assert.Equal(1, _a.Copies("E1"));
        Assert.Equal(1, _a.Copies("E2"));
        Assert.Equal(0, report.Summary.Added);
        Assert.Equal(0, report.Summary.Duplicates);
        Assert.False(_a.Remembers("E1"));
        Assert.Empty(report.Summary.Errors);
    }

    [Fact]
    public async Task AnArchivedMail_UnreadableOnce_AndMovedWithTheSameId_IsNotArchivedAgain()
    {
        _a.Compares = true;                                                     // it is read again there, and only the content says that it is the same
        var e1 = Outlook.Add("F", "E1", T0.AddSeconds(5));
        Outlook.Add("F", "E2", T0.AddSeconds(30));
        e1.HasMessageId = false;
        await _a.RunAsync();
        e1.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        e1.Fail.Clear();
        Outlook.Move(e1, "G");

        for (var i = 0; i < 3; i++) await _a.RunAsync();

        Assert.Equal(1, _a.Copies("E1"));
        Assert.False(_a.Remembers("E1"));
    }

    /// <summary>The user has changed it and moved it, and it could not be read there once. What was archived in the old folder is not what it says now.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnArchivedMail_ChangedAndMoved_AndUnreadableOnce_IsArchivedAgain(bool delete, bool hasMessageId)
    {
        _a.Compares = true;
        var e1 = Outlook.Add("F", "E1", T0.AddSeconds(5));
        Outlook.Add("F", "E2", T0.AddSeconds(30));
        e1.HasMessageId = hasMessageId;
        await _a.RunAsync();
        e1.Text = " changed";
        Outlook.Move(e1, "G");
        e1.Fail["*"] = FakeOutlook.Failed;
        _a.DeleteFromSource = delete;                                           // a dry run: the number is what would be deleted
        for (var i = 0; i < 2; i++)
        {
            var waiting = await _a.RunAsync();
            Assert.True(_a.Remembers("E1"));
            Assert.False(waiting.Accounts.Single().Aborted);
            Assert.Equal(delete ? 1 : 0, waiting.WouldDelete);
        }

        e1.Fail.Clear();
        var report = await _a.RunAsync();
        Assert.Equal(2, _a.Copies("E1"));
        Assert.False(_a.Remembers("E1"));
        Assert.Equal(delete ? 2 : 0, report.WouldDelete);
        await _a.RunAsync();
        Assert.Equal(2, _a.Copies("E1"));
        await using var stored = await _a.Store.OpenAsync(_a.Store.Journal.Last(e => e.Type == JournalEventType.Added && e.Envelope?.SourceItemId == "E1").Sha256, default);
        Assert.StartsWith("MSG:E1 changed", new StreamReader(stored).ReadToEnd());
    }

    // ---- d) the archive lost what the source map says it has --------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheArchiveWasRolledBack_AnOldSourceMapDoesNotMakeTheItemArchived(bool hasMessageId)
    {
        var e1 = Outlook.Add("F", "E1", T0.AddSeconds(5));
        Outlook.Add("F", "E2", T0.AddSeconds(30));
        e1.HasMessageId = hasMessageId;
        await _a.RunAsync();
        e1.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        e1.Fail.Clear();
        _a.Store.LoseOnShare(_a.Archived("E1").Sha256);                    // same archive id, but an older state of it

        await _a.RunAsync();

        Assert.Equal(2, _a.Copies("E1"));                                  // the first copy is gone: written again
        Assert.False(_a.Remembers("E1"));
    }

    [Fact]
    public async Task TheArchiveWasReplaced_EverythingIsArchivedAgain_AlsoTheRememberedItem()
    {
        var e1 = Outlook.Add("F", "E1", T0.AddSeconds(5));
        var e2 = Outlook.Add("F", "E2", T0.AddSeconds(30));
        e1.HasMessageId = e2.HasMessageId = false;
        await _a.RunAsync();
        e1.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        e1.Fail.Clear();
        _a.Store.ReplaceShare();

        await _a.RunAsync();
        await _a.RunAsync();

        Assert.Equal(2, _a.Copies("E1"));
        Assert.Equal(2, _a.Copies("E2"));
    }

    // ---- R2: remembered items that cannot be exported -----------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwentyRememberedItemsThatCannotBeExported_DoNotStopTheAccount(bool delete)
    {
        _a.DeleteFromSource = delete;
        var bad = Enumerable.Range(0, 20).Select(i => Outlook.Add("F", "B" + i, T0.AddMinutes(i))).ToList();
        Outlook.Add("F", "OK", T0.AddDays(1)).HasMessageId = false;
        foreach (var b in bad) b.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        foreach (var b in bad) { b.Fail.Clear(); b.Fail["SaveAs"] = FakeOutlook.Failed; }
        Outlook.Add("F", "NEW", T0.AddDays(2)).HasMessageId = false;

        for (var run = 1; run <= OutlookComMailSource.MaxRetryAttempts + 2; run++)
        {
            var report = await _a.RunAsync();
            Assert.Equal(T0.AddDays(2).UtcTicks, _a.State["F"]);          // the cursor is saved
            Assert.Equal(Math.Min(run, OutlookComMailSource.MaxRetryAttempts), _a.Attempts("B7"));
            Assert.Contains(report.Summary.Errors, e => e.Contains("F (20)"));
            Assert.Contains(report.Summary.Errors, e => e.Contains("0x80004005"));
            if (run <= OutlookComMailSource.MaxRetryAttempts) Assert.Contains(report.Summary.Errors, e => e.Contains("F [B7]: "));
            Assert.Equal(delete, report.Accounts[0].DeletePassRan);
            Assert.False(report.Accounts[0].DeletePassFailed);
            if (delete) Assert.Equal(2, report.WouldDelete);
        }

        Assert.Equal(1, _a.Copies("OK"));
        Assert.Equal(1, _a.Copies("NEW"));
        Assert.All(bad, b => Assert.True(_a.Remembers(b.Id)));
        Assert.False(File.Exists(new QuarantineStore(_a.Dir).QuarantinePath));
    }

    [Fact]
    public async Task ARememberedItemWhoseExportFails_IsArchivedOnceTheExportWorks()
    {
        var x = Outlook.Add("F", "X", T0);
        Outlook.Add("F", "OK", T0.AddDays(1));
        x.HasMessageId = false;
        x.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        x.Fail.Clear();
        x.Fail["SaveAs"] = FakeOutlook.Failed;
        for (var i = 0; i < 3; i++) await _a.RunAsync();
        Assert.Equal(3, _a.Attempts("X"));

        x.Fail.Clear();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("X"));
        Assert.False(_a.Remembers("X"));
    }

    /// <summary>a) The export worked, but the copy of it did not (disk full). The source does not see that, so the cursor must not be saved.</summary>
    [Fact]
    public async Task TheSpoolFailsWhileARememberedItemIsArchived_ItIsNotLost()
    {
        var x = Outlook.Add("F", "X", T0);
        Outlook.Add("F", "OK", T0.AddDays(1));
        x.HasMessageId = false;
        x.ExportSize = 9 * 1024 * 1024;                                    // too large for memory: needs the temp folder
        x.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        x.Fail.Clear();
        var before = _a.State;
        var tmp = Path.Combine(_a.Dir, "tmp");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        File.WriteAllText(tmp, "");                                        // a file where the temp folder belongs

        for (var i = 0; i < QuarantineStore.MaxFailedRuns + 2; i++)        // more often than the quarantine would allow
        {
            var report = await _a.RunAsync();
            Assert.Contains(report.Summary.Errors, e => e.Contains("F [X]: "));
            Assert.Equal(before, _a.State);
        }
        Assert.Equal(0, _a.Copies("X"));

        File.Delete(tmp);
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("X"));
        Assert.False(_a.Remembers("X"));
        Assert.False(File.Exists(new QuarantineStore(_a.Dir).QuarantinePath));
    }

    /// <summary>b) The pass over the folder reads it at exactly the mark: a failed export must not note it as archived there.</summary>
    [Fact]
    public async Task ExportFailureExactlyAtTheMark_TheItemStaysOnTheList_AndIsArchivedLater()
    {
        Outlook.Add("F", "E1", T0);
        var x = Outlook.Add("F", "X", T0);
        x.HasMessageId = false;
        x.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        Assert.Equal(T0.UtcTicks, _a.State["F"]);
        x.Fail.Clear();
        x.Fail["SaveAs"] = FakeOutlook.Failed;

        await _a.RunAsync();
        Assert.True(_a.Remembers("X"));
        Assert.False(_a.Has("F" + OutlookArchive.AtMarkKey, "X"));

        x.Fail.Clear();
        await _a.RunAsync();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("X"));
        Assert.False(_a.Remembers("X"));
    }

    [Fact]
    public async Task ExportFailureOfARememberedItemWithoutADate_IsNotNotedAsArchived()
    {
        Outlook.Add("F", "E1", T0);
        var x = Outlook.Add("F", "X", null);
        x.HasMessageId = false;
        x.Fail["ReceivedTime"] = FakeOutlook.Failed;                       // on the list, and the undated pass reads it in the same run
        x.Fail["SaveAs"] = FakeOutlook.Failed;
        await _a.RunAsync();
        Assert.True(_a.Remembers("X"));
        Assert.False(_a.Has(OutlookArchive.UndatedKey, "X"));

        x.Fail.Clear();
        await _a.RunAsync();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("X"));
        Assert.False(_a.Remembers("X"));
    }

    // ---- R3: the retry never moves the mark ----------------------------------------------------------------------------

    [Theory]
    [InlineData("F")]
    [InlineData("G")]      // the remembered item was moved: the mark of the target folder must not move either
    [InlineData("NEW")]    // a folder that has no mark yet
    public async Task AMailThatArrivesBeforeTheRetry_WithAnOlderDate_IsNotSkipped(string target)
    {
        Outlook.Add("F", "E1", T0);
        Outlook.Add("G", "G1", T0);
        var e2 = Outlook.Add("F", "E2", T0.AddDays(2));
        e2.HasMessageId = false;
        e2.Fail["*"] = FakeOutlook.Failed;
        _ = Outlook["NEW"];
        await _a.RunAsync();
        var arrived = false;
        _a.Wrap = s => new HookedSession(s)
        {
            BeforeRetry = id =>
            {
                if (arrived) return;
                arrived = true;
                e2.Fail.Clear();
                if (target != "F") Outlook.Move(e2, target);
                Outlook.Add(target, "LATE", T0.AddDays(1));
            },
        };
        var marks = Marks();

        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("E2"));
        Assert.Equal(marks, Marks());
        Assert.True(_a.Has(target + OutlookArchive.DoneKey, "E2"));

        await _a.RunAsync();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("LATE"));
        Assert.Equal(1, _a.Copies("E2"));
        Assert.True(_a.Has(target + OutlookArchive.DoneKey, "E2"));        // newer than the mark: still needed

        Outlook.Add(target, "TIE", T0.AddDays(2));                         // same date as E2: the mark is there now, not past it
        await _a.RunAsync();
        Assert.True(_a.Has(target + OutlookArchive.DoneKey, "E2"));
        Outlook.Add(target, "NEXT", T0.AddDays(3));
        await _a.RunAsync();
        Assert.DoesNotContain(_a.State.Keys, k => k.Contains(OutlookArchive.DoneKey));
        await _a.RunAsync();
        Assert.All(new[] { "E1", "E2", "LATE", "TIE", "NEXT" }, id => Assert.Equal(1, _a.Copies(id)));
    }

    private Dictionary<string, long> Marks() => _a.State.Where(k => k.Key.All(c => c >= ' ')).ToDictionary(k => k.Key, k => k.Value);

    [Fact]
    public async Task ADoneItemThatIsUnreadableForOnce_IsNotArchivedAgain()
    {
        Outlook.Add("F", "E1", T0);
        var e2 = Outlook.Add("F", "E2", T0.AddDays(2));
        e2.HasMessageId = false;
        e2.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        _a.Wrap = s => new HookedSession(s) { BeforeRetry = _ => e2.Fail.Clear() };
        await _a.RunAsync();
        Assert.True(_a.Has(OutlookArchive.DoneKey, "E2"));

        _a.Wrap = null;
        e2.Fail["*"] = FakeOutlook.Failed;
        var report = await _a.RunAsync();
        Assert.Empty(report.Summary.Errors);                               // it is archived: nothing to report
        e2.Fail.Clear();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("E2"));
    }

    // ---- R4: Outlook goes away on a remembered item ------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutlookGoneOnARememberedItem_CountsAsAnAttempt_AndTheOthersGetTheirTurn(bool whileExporting)
    {
        var b1 = Outlook.Add("F", "B1", T0);
        var b2 = Outlook.Add("F", "B2", T0.AddMinutes(5));
        Outlook.Add("F", "OK", T0.AddDays(1));
        b1.Fail["*"] = b2.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        b1.Fail.Clear();
        b2.Fail.Clear();
        if (whileExporting) b1.Fail["SaveAs"] = Gone;
        else Outlook.OpenFails = id => id == "B1" ? Gone() : null;

        var report = await _a.RunAsync();
        Assert.Contains(report.Summary.Errors, e => e.Contains("Outlook was closed or stopped responding"));
        Assert.Equal(1, _a.Attempts("B1"));                                // saved, although nothing was archived
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("B2"));
        for (var i = 0; i < 6; i++) report = await _a.RunAsync();

        Assert.Equal(OutlookComMailSource.MaxRetryAttempts, _a.Attempts("B1"));
        Assert.Contains(report.Summary.Errors, e => e.Contains("5 attempts"));
        Assert.DoesNotContain(report.Summary.Errors, e => e.Contains("Outlook was closed"));   // given up: the account runs through
        Assert.Equal(1, _a.Copies("B2"));
    }

    /// <summary>
    /// The export of a new mail in the pass over its folder: the session is dropped while the folder is still open. Releasing the folder must not
    /// hide that Outlook is gone, or the cursor is not saved and everything before it is archived again.
    /// </summary>
    [Fact]
    public async Task OutlookGoneWhileANewMailIsExported_TheCursorIsSaved_AndNothingIsArchivedTwice()
    {
        Outlook.Add("F", "E1", T0).HasMessageId = false;
        var e2 = Outlook.Add("F", "E2", T0.AddDays(1));
        e2.Fail["SaveAs"] = Gone;

        var report = await _a.RunAsync();
        Assert.Contains("Outlook was closed or stopped responding", Assert.Single(report.Summary.Errors));
        Assert.Equal(T0.UtcTicks, _a.State["F"]);

        e2.Fail.Clear();
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("E1"));
        Assert.Equal(1, _a.Copies("E2"));
    }

    /// <summary>The pass over the folder hands out a remembered item. When its export hangs every time, the item is given up there as well.</summary>
    [Fact]
    public async Task AnExportThatNeverAnswers_InThePassOverTheFolder_DoesNotStopEveryRun()
    {
        Outlook.Add("F", "E1", T0);
        var x = Outlook.Add("F", "X", T0.AddDays(1));                      // newer than the mark: every pass over the folder meets it
        x.Fail["*"] = FakeOutlook.Failed;
        await _a.RunAsync();
        x.Fail.Clear();
        Outlook.Add("G", "BEHIND", T0);
        _a.Wrap = s => new HookedSession(s) { BeforeExport = id => { if (id == "X") throw new TimeoutException("Outlook did not answer"); } };

        for (var i = 0; i < OutlookComMailSource.MaxRetryAttempts + 1; i++) await _a.RunAsync();

        Assert.Equal(1, _a.Copies("BEHIND"));
        Assert.True(_a.Remembers("X"));
    }

    /// <summary>c) Outlook goes away during the retry and is running again: one new session, one attempt, the others are archived once.</summary>
    [Fact]
    public async Task OutlookGoneDuringTheRetry_AndRunningAgain_GoesOnWithTheOtherItems()
    {
        _a.OutlookRunning = true;
        var items = Enumerable.Range(1, 4).Select(i => Outlook.Add("F", "B" + i, T0.AddDays(i))).ToList();
        Outlook.Add("F", "E1", T0);
        foreach (var i in items) { i.HasMessageId = false; i.Fail["*"] = FakeOutlook.Failed; }
        await _a.RunAsync();
        var sessions = 0;
        _a.Wrap = s =>
        {
            sessions++;
            return new HookedSession(s)
            {
                BeforeRetry = id =>
                {
                    foreach (var i in items) i.Fail.Clear();               // readable from now on, also for the second pass over the folder
                    if (id == "B2") throw Gone();
                },
            };
        };

        var report = await _a.RunAsync();
        Assert.Equal(2, sessions);
        Assert.DoesNotContain(report.Summary.Errors, e => e.Contains("Outlook was closed"));
        Assert.Equal(1, _a.Attempts("B2"));
        Assert.All(new[] { "B1", "B3", "B4" }, id => Assert.Equal(1, _a.Copies(id)));

        _a.Wrap = null;
        await _a.RunAsync();
        await _a.RunAsync();
        Assert.All(new[] { "E1", "B1", "B2", "B3", "B4" }, id => Assert.Equal(1, _a.Copies(id)));
    }

    // ---- R5: a receive date that is there but unusable ------------------------------------------------------------------------

    [Theory]
    [InlineData(1601)]
    [InlineData(4300)]
    public async Task AnUnusableReceiveDate_IsArchivedOnce_WithTheSentDate(int year)
    {
        var bad = Outlook.Add("F", "BAD", new DateTimeOffset(year, 1, 1, 12, 0, 0, TimeSpan.Zero));
        bad.HasMessageId = false;
        Outlook.Add("F", "E1", T0);
        Outlook.Add("ONLY", "BAD2", new DateTimeOffset(year, 1, 1, 12, 0, 0, TimeSpan.Zero)).HasMessageId = false;   // the folder never gets a mark

        for (var i = 0; i < 4; i++)
        {
            var report = await _a.RunAsync();
            Assert.Empty(report.Summary.Errors);
            Assert.False(_a.Remembers("BAD"));
            Assert.False(_a.Remembers("BAD2"));
        }

        Assert.Equal(new DateTimeOffset(bad.SentOn), _a.Archived("BAD").Envelope!.Date);
        Assert.Equal(1, _a.Copies("BAD2"));
        Assert.Equal(1, _a.Copies("E1"));
    }

    [Fact]
    public async Task ReceiptsAndDrafts_AreTreatedAsBefore()
    {
        Outlook.Add("F", "E1", T0);
        var receipt = Outlook.Add("F", "R1", null);
        receipt.Class = 46;
        receipt.HasReceivedTime = false;
        Outlook.Add("F", "D1", null).Sent = false;
        for (var i = 0; i < 2; i++)
        {
            var report = await _a.RunAsync();
            Assert.Contains("draft", Assert.Single(report.Summary.Errors));
            Assert.DoesNotContain(_a.State.Keys, k => k.Contains(OutlookArchive.RetryKey));
        }
        Assert.Equal(1, _a.Copies("R1"));
        Assert.Equal(0, _a.Copies("D1"));
    }

    /// <summary>The mark is past the item before the undated pass runs. When the run ends there, the saved cursor must know the item.</summary>
    [Fact]
    public async Task AnUnusableReceiveDate_IsNotForgotten_WhenTheRunEndsBeforeTheUndatedPass()
    {
        Outlook.Add("F", "BAD", new DateTimeOffset(1601, 1, 1, 12, 0, 0, TimeSpan.Zero));
        Outlook.Add("F", "E1", T0);
        Outlook.Add("F", "D1", null).Sent = false;
        _a.Wrap = s => new HookedSession(s) { BeforeUndated = _ => throw Gone() };
        await _a.RunAsync();
        Assert.Equal(T0.UtcTicks, _a.State["F"]);

        _a.Wrap = null;
        await _a.RunAsync();
        Assert.Equal(1, _a.Copies("BAD"));
        Assert.DoesNotContain(_a.State.Keys, k => k.Contains(OutlookArchive.RetryKey));
    }
}

internal sealed class HookedCursor(IOutlookItemCursor inner, Action beforeNext) : IOutlookItemCursor
{
    public OutlookItemInfo? Next() { beforeNext(); return inner.Next(); }
    public int Skipped => inner.Skipped;
    public IReadOnlyDictionary<string, int> LeftOutClasses => inner.LeftOutClasses;
    public IReadOnlyDictionary<string, int> SkipReasons => inner.SkipReasons;
    public IReadOnlyList<OutlookSkippedItem> SkippedItems => inner.SkippedItems;
    public IReadOnlyList<string> WithoutDate => inner.WithoutDate;
    public void Dispose() => inner.Dispose();
}
