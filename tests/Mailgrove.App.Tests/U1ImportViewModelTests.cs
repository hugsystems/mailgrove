using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>U1: the import dialog (analysis, estimate, progress, pause/cancel/continue, result). No account is created.</summary>
public sealed class U1ImportViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-u1vm-" + Guid.NewGuid().ToString("N"));
    private readonly string _pst;

    public U1ImportViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        _pst = Path.Combine(_dir, "Alt 2019.pst");
        File.WriteAllText(_pst, "x");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    /// <summary>Scripted service: the test decides when the run reports progress and how it ends.</summary>
    private sealed class ScriptedImport : IImportService
    {
        public PstAnalysis Analysis { get; set; } = new(6000, 1_200_000_000, 12, 100, TimeSpan.FromSeconds(10));
        public Exception? AnalyzeError { get; set; }
        public TaskCompletionSource<ImportRunOutcome> Run { get; private set; } = new();
        public IProgress<RunProgress>? Progress { get; private set; }
        public int Started { get; private set; }
        public int Cancels { get; private set; }
        public string? LastAddress { get; private set; }

        public Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct) =>
            AnalyzeError is null ? Task.FromResult(Analysis) : Task.FromException<PstAnalysis>(AnalyzeError);

        public Task<ImportRunOutcome> RunAsync(string pstPath, string? address, IProgress<RunProgress> progress, CancellationToken ct)
        {
            Started++; LastAddress = address; Progress = progress; Run = new();
            return Run.Task;
        }

        public void Cancel() => Cancels++;
    }

    private static ImportResult Result(long n, long a, params ImportSkipped[] s) => new(n, a, s);

    private (ImportViewModel Vm, ScriptedImport Service, StubSettings Settings, ManualClock Clock) Create(AppSettings? settings = null)
    {
        var service = new ScriptedImport();
        var stub = new StubSettings(settings ?? new AppSettings { Accounts = [new AccountSettings { Id = "imap", DisplayName = "imap", Kind = SourceKind.Imap, EmailAddress = "me@example.test" }] });
        var clock = new ManualClock();
        return (new ImportViewModel(service, stub, clock), service, stub, clock);
    }

    /// <summary>The run reports through <see cref="Progress{T}"/>, which posts to the thread pool without a UI context: wait for it.</summary>
    private static async Task Reported(ImportViewModel vm, long done)
    {
        for (var i = 0; i < 200 && vm.Done != done; i++) await Task.Delay(10);
        Assert.Equal(done, vm.Done);
    }

    [Fact]
    public void Dropdown_offers_Other_and_the_known_addresses_and_preselects_the_first_address()
    {
        var (vm, _, _, _) = Create();

        Assert.Equal(new string?[] { null, "me@example.test" }, vm.Addresses.Select(a => a.Address).ToArray());
        Assert.Equal("me@example.test", vm.SelectedAddress.Address);
    }

    [Fact]
    public async Task Choosing_a_file_analyses_it_and_shows_mails_size_folders_and_a_time_range()
    {
        var (vm, _, _, _) = Create();

        await vm.SetFileAsync(_pst);

        Assert.Equal(ImportStage.Ready, vm.Stage);
        Assert.Equal("Alt 2019.pst", vm.FileName);
        Assert.Equal("6,000 emails", vm.AnalysisMails);
        Assert.Equal("1.1 GB", vm.AnalysisSize);
        Assert.Equal("12 folders", vm.AnalysisFolders);
        Assert.Equal("Estimated time: about 15–30 minutes", vm.AnalysisEstimate);
        Assert.True(vm.CanStart);
    }

    [Fact]
    public async Task A_file_without_mails_cannot_be_started()
    {
        var (vm, service, _, _) = Create();
        service.Analysis = new PstAnalysis(0, 4096, 0, 0, TimeSpan.Zero);

        await vm.SetFileAsync(_pst);

        Assert.False(vm.CanStart);
        Assert.Equal("This file has no emails to import.", vm.ErrorText);
    }

    [Fact]
    public async Task An_unreadable_file_names_the_problem_and_goes_back_to_choosing()
    {
        var (vm, service, _, _) = Create();
        service.AnalyzeError = new InvalidDataException("not a PST");

        await vm.SetFileAsync(_pst);

        Assert.Equal(ImportStage.Choose, vm.Stage);
        Assert.Contains("not a PST", vm.ErrorText);
    }

    [Fact]
    public async Task Starting_saves_an_import_entry_with_the_address_and_never_an_account()
    {
        var (vm, service, settings, _) = Create();
        await vm.SetFileAsync(_pst);

        var run = vm.StartAsync();

        Assert.Equal(ImportStage.Running, vm.Stage);
        var entry = Assert.Single(settings.Current.Imports);
        Assert.Equal("me@example.test", entry.EmailAddress);
        Assert.Equal("Alt 2019.pst", entry.DisplayName);
        Assert.Single(settings.Current.Accounts);                       // still only the IMAP account
        Assert.Equal("me@example.test", service.LastAddress);
        service.Run.SetResult(new ImportRunOutcome(false, false, Result(1, 0), null));
        await run;
    }

    [Fact]
    public async Task Other_means_no_address()
    {
        var (vm, service, settings, _) = Create();
        await vm.SetFileAsync(_pst);
        vm.SelectedAddress = vm.Addresses[0];

        var run = vm.StartAsync();
        service.Run.SetResult(new ImportRunOutcome(false, false, Result(1, 0), null));
        await run;

        Assert.Null(settings.Current.Imports.Single().EmailAddress);
        Assert.Null(service.LastAddress);
    }

    [Fact]
    public async Task A_typed_address_is_checked_and_added_to_the_dropdown()
    {
        var (vm, _, _, _) = Create();

        Assert.False(vm.TrySetCustomAddress("kein adresse"));
        Assert.Contains("is not an email address", vm.ErrorText);
        Assert.True(vm.TrySetCustomAddress(" New@Example.test "));
        Assert.Equal("new@example.test", vm.SelectedAddress.Address);
        Assert.Contains(vm.Addresses, a => a.Address == "new@example.test");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Progress_shows_done_of_total_size_elapsed_and_remaining_time()
    {
        var (vm, service, _, clock) = Create();
        await vm.SetFileAsync(_pst);
        var run = vm.StartAsync();

        service.Progress!.Report(new RunProgress("a", "import", 1000, 6000, null));
        await Reported(vm, 1000);
        clock.Advance(TimeSpan.FromSeconds(60));
        service.Progress.Report(new RunProgress("a", "import", 2000, 6000, null));
        await Reported(vm, 2000);
        vm.Tick();

        Assert.Equal(ImportStage.Running, vm.Stage);
        Assert.Equal(2000, vm.Done);
        Assert.Equal(6000, vm.Total);
        Assert.Equal(33, Math.Round(vm.Percent));
        Assert.Equal("2,000 of 6,000 emails", vm.ProgressText);
        Assert.Equal("about 381 MB of 1.1 GB", vm.SizeText);
        Assert.Equal("Elapsed: 1:00", vm.ElapsedText);
        Assert.Equal("Remaining: about 4:00", vm.RemainingText);       // 1,000 mails per minute, 4,000 to go
        Assert.True(vm.CanPause);
        Assert.True(vm.CanCancel);
        Assert.False(vm.CanStart);
        service.Run.SetResult(new ImportRunOutcome(false, false, Result(6000, 0), null));
        await run;
    }

    [Fact]
    public async Task Pause_stops_the_run_and_Continue_starts_the_same_file_again_with_summed_results()
    {
        var (vm, service, settings, clock) = Create();
        await vm.SetFileAsync(_pst);
        var first = vm.StartAsync();
        service.Progress!.Report(new RunProgress("a", "import", 500, 6000, null));
        await Reported(vm, 500);

        vm.Pause();
        Assert.Equal(1, service.Cancels);
        clock.Advance(TimeSpan.FromSeconds(30));
        service.Run.SetResult(new ImportRunOutcome(true, false, Result(500, 10), null));
        await first;

        Assert.Equal(ImportStage.Paused, vm.Stage);
        Assert.True(vm.CanStart);
        Assert.Equal("Continue", vm.StartText);
        Assert.False(vm.CanPause);

        var second = vm.StartAsync();
        Assert.Equal(2, service.Started);
        Assert.Single(settings.Current.Imports);                       // the same entry: the agent's cursor continues
        service.Run.SetResult(new ImportRunOutcome(false, false, Result(5400, 90), null));
        await second;

        Assert.Equal(ImportStage.Done, vm.Stage);
        Assert.Equal(5900, vm.NewCount);
        Assert.Equal(100, vm.AlreadyCount);
    }

    [Fact]
    public async Task Cancel_ends_in_Cancelled_and_the_same_file_can_be_continued()
    {
        var (vm, service, _, _) = Create();
        await vm.SetFileAsync(_pst);
        var run = vm.StartAsync();

        vm.Cancel();
        service.Run.SetResult(new ImportRunOutcome(true, false, Result(100, 0), null));
        await run;

        Assert.Equal(ImportStage.Cancelled, vm.Stage);
        Assert.Equal("Continue", vm.StartText);
        Assert.True(vm.CanStart);
        Assert.Equal(100, vm.NewCount);
    }

    [Fact]
    public async Task The_result_lists_new_already_archived_and_skipped_with_reason()
    {
        var (vm, service, _, _) = Create();
        await vm.SetFileAsync(_pst);
        var run = vm.StartAsync();

        service.Run.SetResult(new ImportRunOutcome(false, false, Result(5800, 190, new ImportSkipped("Kalender/Termin", "not an email")), null));
        await run;

        Assert.Equal(ImportStage.Done, vm.Stage);
        Assert.Equal(5800, vm.NewCount);
        Assert.Equal(190, vm.AlreadyCount);
        var skipped = Assert.Single(vm.Skipped);
        Assert.Equal("not an email", skipped.Reason);
        Assert.True(vm.HasSkipped);
        Assert.True(vm.ShowResult);
    }

    [Fact]
    public async Task A_failed_run_shows_the_message()
    {
        var (vm, service, _, _) = Create();
        await vm.SetFileAsync(_pst);
        var run = vm.StartAsync();

        service.Run.SetResult(new ImportRunOutcome(false, true, Result(0, 0), "The storage location is not reachable."));
        await run;

        Assert.Equal(ImportStage.Failed, vm.Stage);
        Assert.Equal("The storage location is not reachable.", vm.ErrorText);
    }

    [Fact]
    public async Task The_address_of_an_earlier_import_of_the_same_file_is_preselected()
    {
        var settings = new AppSettings
        {
            Imports = [new ImportEntry { Id = "import-alt-2019", DisplayName = "Alt 2019.pst", PstFilePath = _pst, EmailAddress = "old@example.test" }],
        };
        var (vm, _, _, _) = Create(settings);

        await vm.SetFileAsync(_pst);

        Assert.Equal("old@example.test", vm.SelectedAddress.Address);
    }
}
