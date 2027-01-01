using System.IO.Compression;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Engine.InMemory;
using Mailgrove.Index;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// The first run after an update. TestData/data-folder-1.2.6.zip was written by the published version 1.2.6 (two runs, twelve made-up mails E1 to E12
/// from <see cref="FakeOutlook"/>, every second one without a Message-ID): local data folder with cache, source map, cursor and index, and the archive.
/// </summary>
public sealed class UpgradeFrom126Tests : IDisposable
{
    private readonly IDisposable _language = Loc.Scope("en");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutlook _outlook = new() { UniqueExports = true };
    private readonly List<string> _exported = [];

    private string Share => Path.Combine(_dir, "archive");
    private string Local => Path.Combine(_dir, "local");

    public void Dispose()
    {
        _outlook.Dispose();
        _language.Dispose();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<AccountRunResult> RunAsync(bool delete = false)
    {
        _exported.Clear();
        using var index = new SqliteSearchIndex(Path.Combine(Local, "index.db"));
        await using var store = RealBackend.CreateStore(new AppSettings { LocalDataDir = Local, Storages = [new StorageTarget { Id = "s", DisplayName = "s", Kind = StorageKind.LocalFolder, Path = Share }] });
        var runner = new ArchiveRunner(store, index, new PlainTextMessageParser(), new DelegateMailSourceFactory(a =>
            new OutlookComMailSource(a, () => new HookedSession(new OutlookComSession(_outlook.Namespace)) { BeforeExport = _exported.Add }, Path.Combine(_dir, "export"), () => false)), Local);
        var account = new AccountSettings
        {
            Id = "acc", DisplayName = "acc", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst",
            Retention = new RetentionSettings { DeleteFromSourceAfterArchive = delete, DeleteOlderThanDays = 30 },
        };
        return await runner.RunAccountAsync(account, new AccountRunOptions { DryRunDelete = true }, null, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_run_on_a_data_folder_of_1_2_6_reads_nothing_again_and_archives_nothing_twice(bool withCache)
    {
        ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "TestData", "data-folder-1.2.6.zip"), _dir);
        // The cache folder is named after the path of the archive: give it the name that belongs to the path of this test.
        var other = Path.Combine(_dir, "other");
        await using (var s = new PackArchiveStore(Share, other, 1 << 30, "PC")) Assert.NotNull(await s.GetArchiveIdAsync(default));
        var name = Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(other, "state"))));
        var cache = Assert.Single(Directory.GetDirectories(Path.Combine(Local, "state")));
        if (withCache) Directory.Move(cache, Path.Combine(Local, "state", name));
        else Directory.Delete(cache, true);

        var t0 = new DateTimeOffset(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= 12; i++) _outlook.Add(i % 3 == 0 ? "G" : "F", "E" + i, t0.AddDays(i)).HasMessageId = i % 2 == 0;
        _outlook.Add("F", "NEW", t0.AddDays(20)).HasMessageId = false;

        var first = await RunAsync();
        Assert.Empty(first.Errors);
        Assert.Equal(["NEW"], _exported);
        Assert.Equal((1, 0), (first.Added, first.Duplicates));
        Assert.Null(ArchiveChangeNotice.Read(Local));

        var second = await RunAsync(delete: true);
        Assert.Empty(_exported);
        Assert.Equal(13, second.WouldDelete);                                  // all of them count as safe in the archive

        var ids = new List<string>();
        await using var look = new PackArchiveStore(Share, Path.Combine(_dir, "look"), 1 << 30, "PC");
        await foreach (var e in look.ReadJournalAsync(default)) if (e is { Type: JournalEventType.Added, Envelope: { } env }) ids.Add(env.SourceItemId);
        Assert.Equal(Enumerable.Range(1, 12).Select(i => "E" + i).Append("NEW").Order(), ids.Order());
    }
}
