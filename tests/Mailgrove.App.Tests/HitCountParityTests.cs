using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Mailgrove.Links;

namespace Mailgrove.App.Tests;

/// <summary>
/// Brief O4, bug "7 hits in the app, 18 in the agent": same index, same text, different scope. The app searched only the
/// selected folder (Posteingang = 7 of the 18), the agent the whole archive. Against the real SQLite index (not the fake).
/// </summary>
public sealed class HitCountParityTests : IDisposable
{
    private const string Query = "from:\"Anna Berger\"";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-parity-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteSearchIndex _index;

    public HitCountParityTests()
    {
        Directory.CreateDirectory(_dir);
        _index = new SqliteSearchIndex(Path.Combine(_dir, "index.db"));
        // 18 mails of Anna Berger: 7 in Posteingang, 11 elsewhere; plus 5 mails of other senders in Posteingang.
        var folders = Enumerable.Repeat("Posteingang", 7).Concat(Enumerable.Repeat("Rechnungen", 6)).Concat(Enumerable.Repeat("Projekte/Dachbau", 5)).ToList();
        var docs = folders.Select((f, i) => Doc(i, f, "Anna Berger <anna.berger@berger-bau.example>"))
            .Concat(Enumerable.Range(100, 5).Select(i => Doc(i, "Posteingang", "Petra Neumann <p.neumann@neumann-elektro.example>")))
            .ToList();
        _index.AddAsync(docs, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static IndexDocument Doc(int i, string folder, string from) =>
        new(new ArchivedMessage(i.ToString("x").PadLeft(64, '0'), 100, new MessageEnvelope
        {
            AccountId = "test-pst", FolderPath = folder, Source = SourceKind.OutlookStore, SourceItemId = "id" + i, Format = MessageFormat.Msg,
            Date = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i), Subject = "Betreff " + i, From = from,
        }, ""), "Text " + i, "");

    private async Task<ArchiveViewModel> Ready()
    {
        var settings = new StubSettings(new AppSettings
        {
            Accounts = [new AccountSettings { Id = "test-pst", DisplayName = "Mailgrove-Test (PST)", Kind = FakeData.Accounts[0].Kind }],
        });
        var vm = new ArchiveViewModel(_index, new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher()), settings);
        await vm.InitializeAsync();
        return vm;
    }

    private static FolderItem Posteingang(ArchiveViewModel vm) =>
        vm.FolderRoots.First(r => r.IsAccountRoot).Children.First(c => c.Name == "Posteingang");

    [Fact]
    public async Task Agent_query_and_app_without_folder_scope_count_the_same()
    {
        var agent = await _index.SearchAsync(new SearchQuery { Text = Query, Take = 20 }, CancellationToken.None);
        var vm = await Ready();
        vm.SearchText = Query;
        await vm.SearchNowAsync();

        Assert.Equal(18, agent.TotalCount);
        Assert.Equal(agent.TotalCount, vm.Results!.TotalCount);
        Assert.StartsWith("18 results", vm.ResultSummary);
        Assert.DoesNotContain("nur in", vm.ResultSummary);
    }

    [Fact]
    public async Task Selected_folder_narrows_to_7_and_the_summary_says_so()
    {
        var vm = await Ready();
        vm.SearchText = Query;
        vm.SelectedFolder = Posteingang(vm);
        await vm.SearchNowAsync();

        Assert.StartsWith("7 results", vm.ResultSummary);
        Assert.Contains("only in folder \"Posteingang\"", vm.ResultSummary);
    }

    [Fact]
    public async Task Link_from_outlook_resets_the_folder_scope_and_finds_all_18()
    {
        var vm = await Ready();
        vm.SelectedFolder = Posteingang(vm);
        await vm.SearchNowAsync();

        await vm.ApplyLinkAsync(new SearchLink { Query = Query });

        Assert.Same(vm.AllAccounts, vm.SelectedFolder);
        Assert.StartsWith("18 results", vm.ResultSummary);
        Assert.DoesNotContain("nur in", vm.ResultSummary);
        Assert.Equal(18, vm.Results!.TotalCount);
    }

    [Fact]
    public async Task Link_with_sender_field_gives_the_same_count_as_the_typed_query()
    {
        var vm = await Ready();
        vm.SelectedFolder = Posteingang(vm);
        await vm.ApplyLinkAsync(new SearchLink { From = "Anna Berger" });

        var typed = await _index.SearchAsync(new SearchQuery { Text = Query, Take = 20 }, CancellationToken.None);
        Assert.Equal(typed.TotalCount, vm.Results!.TotalCount);
    }

    public void Dispose()
    {
        _index.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
