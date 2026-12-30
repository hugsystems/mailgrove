using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Tests;

/// <summary>U6 (was U1): the import dialog. It analyses the file, proposes the addresses found in it and puts the import in the queue. No account is created.</summary>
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

    /// <summary>Scripted service: the test decides what the analysis finds; the queue is in memory.</summary>
    internal sealed class ScriptedImport : IImportService
    {
        public PstAnalysis Analysis { get; set; } = new(6000, 1_200_000_000, 12, 100, TimeSpan.FromSeconds(10));
        public Exception? AnalyzeError { get; set; }
        public List<(ImportEntry Entry, PstAnalysis? Analysis, DateOnly? From, DateOnly? To)> Enqueued { get; } = [];
        public ImportQueueSnapshot Queue { get; set; } = new();
        public List<string> Calls { get; } = [];

        public Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct) =>
            AnalyzeError is null ? Task.FromResult(Analysis) : Task.FromException<PstAnalysis>(AnalyzeError);

        /// <summary>Another program holds the queue file: every call fails, as in the real service.</summary>
        public Exception? Locked { get; set; }
        public bool RefuseRunning { get; set; }

        public ImportQueueSnapshot ReadQueue() => Locked is null ? Queue : throw Locked;

        public Task<ImportEnqueueResult> EnqueueAsync(ImportEntry entry, PstAnalysis? analysis, DateOnly? rangeFrom, DateOnly? rangeTo)
        {
            if (Locked is not null) throw Locked;
            var queued = new ImportQueueEntry { ImportId = entry.Id, PstFilePath = entry.PstFilePath, DisplayName = entry.DisplayName };
            if (RefuseRunning) return Task.FromResult(new ImportEnqueueResult(queued, false, RefusedRunning: true));
            Enqueued.Add((entry, analysis, rangeFrom, rangeTo));
            return Task.FromResult(new ImportEnqueueResult(queued, true));
        }

        public void Pause(string importId) { if (Locked is not null) throw Locked; Calls.Add("pause " + importId); }
        public void Resume(string importId) => Calls.Add("resume " + importId);
        public void Cancel(string importId) => Calls.Add("cancel " + importId);
        public void EnsureWorker() => Calls.Add("ensure");
    }

    private static AddressEvidence Evidence(Dictionary<string, int>? sent = null, Dictionary<string, int>? received = null, int receivedItems = 0) =>
        new(sent ?? [], (sent ?? []).Values.Sum(), received ?? [], receivedItems);

    private (ImportViewModel Vm, ScriptedImport Service, StubSettings Settings) Create(AppSettings? settings = null)
    {
        var service = new ScriptedImport();
        var stub = new StubSettings(settings ?? new AppSettings { Accounts = [new AccountSettings { Id = "imap", DisplayName = "imap", Kind = SourceKind.Imap, EmailAddress = "me@example.test" }] });
        return (new ImportViewModel(service, stub), service, stub);
    }

    [Fact]
    public async Task Choosing_a_file_analyses_it_and_shows_mails_size_folders_and_the_estimate()
    {
        var (vm, _, _) = Create();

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
    public async Task An_import_that_runs_with_another_time_range_is_refused_with_a_reason()
    {
        var (vm, service, _) = Create();
        await vm.SetFileAsync(_pst);
        service.RefuseRunning = true;
        await vm.StartAsync();
        Assert.False(vm.Enqueued);
        Assert.Contains("Pause the import", vm.ErrorText);

        service.RefuseRunning = false;
        service.Locked = new IOException("in use");
        _ = vm.StartText;                                                      // read by the dialog all the time: must not throw
        await vm.StartAsync();
        Assert.False(vm.Enqueued);

        service.Locked = null;
        await vm.StartAsync();
        Assert.True(vm.Enqueued);
        Assert.Null(vm.ErrorText);
    }

    [Fact]
    public async Task A_file_without_mails_cannot_be_started()
    {
        var (vm, service, _) = Create();
        service.Analysis = new PstAnalysis(0, 4096, 0, 0, TimeSpan.Zero);

        await vm.SetFileAsync(_pst);

        Assert.False(vm.CanStart);
        Assert.Equal("This file has no emails to import.", vm.ErrorText);
    }

    [Fact]
    public async Task An_unreadable_file_names_the_problem_and_goes_back_to_choosing()
    {
        var (vm, service, _) = Create();
        service.AnalyzeError = new InvalidDataException("not a PST");

        await vm.SetFileAsync(_pst);

        Assert.Equal(ImportStage.Choose, vm.Stage);
        Assert.Contains("not a PST", vm.ErrorText);
    }

    // ---------------------------------------------------------------- the addresses found in the PST

    [Fact]
    public async Task The_address_found_in_the_Sent_folder_is_proposed_and_selected()
    {
        var (vm, service, _) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 120 }) };

        await vm.SetFileAsync(_pst);

        Assert.Equal(["alex.meyer@example.com"], vm.DetectedAddresses);
        Assert.Equal(["alex.meyer@example.com"], vm.SelectedAddresses);
        Assert.Equal("The emails appear in the address view under the ticked addresses. The ones Mailgrove found in the PST are preselected.", vm.AddressHintText);
        Assert.Equal("alex.meyer@example.com", vm.AddressOptions[0].Address);          // found ones first, then the known ones
        Assert.True(vm.AddressOptions[0].Detected);
        Assert.Contains(vm.AddressOptions, o => o.Address == "me@example.test" && !o.IsSelected);
    }

    [Fact]
    public async Task Two_aliases_are_both_selected_and_the_import_gets_both_addresses()
    {
        var (vm, service, settings) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60, ["a.meyer@example.org"] = 40 }) };
        await vm.SetFileAsync(_pst);

        await vm.StartAsync();

        Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], vm.SelectedAddresses);
        var entry = Assert.Single(settings.Current.Imports);
        Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], entry.AllAddresses);
        Assert.DoesNotContain(settings.Current.Accounts, a => a.OneTimeImport);
    }

    [Fact]
    public async Task Nothing_clear_in_the_PST_proposes_nothing_and_the_import_goes_to_other_sources()
    {
        var (vm, service, settings) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence() };
        await vm.SetFileAsync(_pst);

        Assert.Empty(vm.DetectedAddresses);
        Assert.Empty(vm.SelectedAddresses);
        Assert.Equal("Under this address the emails appear in the address view. Without an address they are listed under \"No address\".", vm.AddressHintText);
        Assert.DoesNotContain(vm.AddressOptions, o => o.IsSelected);

        await vm.StartAsync();
        Assert.Empty(Assert.Single(settings.Current.Imports).AllAddresses);
    }

    [Fact]
    public async Task An_address_of_an_existing_account_is_preferred_among_the_found_ones()
    {
        var (vm, service, _) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60, ["me@example.test"] = 40 }) };

        await vm.SetFileAsync(_pst);

        Assert.Equal(["me@example.test", "alex.meyer@example.com"], vm.DetectedAddresses);
        Assert.Equal("me@example.test", vm.AddressOptions[0].Address);
    }

    [Fact]
    public async Task The_user_can_change_the_selection_and_add_an_address()
    {
        var (vm, service, settings) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60 }) };
        await vm.SetFileAsync(_pst);

        vm.AddressOptions.First(o => o.Address == "alex.meyer@example.com").IsSelected = false;
        Assert.True(vm.TryAddAddress("  Chef@Example.com "));
        Assert.False(vm.TryAddAddress("no address"));
        Assert.Contains("no address", vm.ErrorText);
        await vm.StartAsync();

        Assert.Equal(["chef@example.com"], Assert.Single(settings.Current.Imports).AllAddresses);
    }

    [Fact]
    public async Task The_addresses_of_an_earlier_import_of_the_same_file_are_kept()
    {
        var earlier = new ImportEntry { Id = "import-alt", DisplayName = "Alt 2019.pst", PstFilePath = _pst, EmailAddress = "old@example.test", ExtraAddresses = ["old2@example.test"] };
        var (vm, service, _) = Create(new AppSettings { Imports = [earlier] });
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60 }) };

        await vm.SetFileAsync(_pst);

        Assert.Equal(["old@example.test", "old2@example.test"], vm.SelectedAddresses);
    }

    // ---------------------------------------------------------------- into the queue

    [Fact]
    public async Task Start_puts_the_import_in_the_queue_saves_an_entry_and_never_an_account()
    {
        var (vm, service, settings) = Create();
        service.Analysis = service.Analysis with { Evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60 }) };
        await vm.SetFileAsync(_pst);

        await vm.StartAsync();

        Assert.True(vm.Enqueued);
        var entry = Assert.Single(settings.Current.Imports);
        Assert.Equal("Alt 2019.pst", entry.DisplayName);
        Assert.Equal(_pst, entry.PstFilePath);
        Assert.Single(settings.Current.Accounts);                                // only the IMAP account, no PST account
        var queued = Assert.Single(service.Enqueued);
        Assert.Equal(entry.Id, queued.Entry.Id);
        Assert.Equal(6000, queued.Analysis!.MailCount);
        Assert.Null(queued.From);
        Assert.Null(queued.To);
    }

    [Fact]
    public async Task The_button_says_Start_when_the_queue_is_empty_and_Add_to_queue_when_something_is_queued()
    {
        var (vm, service, _) = Create();
        Assert.Equal("Start import", vm.StartText);

        service.Queue = new ImportQueueSnapshot { Entries = [new ImportQueueEntry { ImportId = "x", PstFilePath = "x.pst", DisplayName = "x.pst" }] };
        Assert.Equal("Add to queue", vm.StartText);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_time_range_is_optional_and_goes_to_the_queue_when_given()
    {
        var (vm, service, _) = Create();
        await vm.SetFileAsync(_pst);
        Assert.Null(vm.RangeFrom);
        Assert.Null(vm.RangeProblem);

        vm.RangeFrom = new DateTimeOffset(2011, 11, 18, 0, 0, 0, TimeSpan.Zero);
        vm.RangeTo = new DateTimeOffset(2012, 3, 31, 0, 0, 0, TimeSpan.Zero);
        await vm.StartAsync();

        var queued = Assert.Single(service.Enqueued);
        Assert.Equal(new DateOnly(2011, 11, 18), queued.From);
        Assert.Equal(new DateOnly(2012, 3, 31), queued.To);
    }

    [Fact]
    public async Task A_range_that_ends_before_it_starts_cannot_be_started()
    {
        var (vm, service, _) = Create();
        await vm.SetFileAsync(_pst);

        vm.RangeFrom = new DateTimeOffset(2012, 3, 31, 0, 0, 0, TimeSpan.Zero);
        vm.RangeTo = new DateTimeOffset(2011, 11, 18, 0, 0, 0, TimeSpan.Zero);

        Assert.False(vm.CanStart);
        Assert.Equal("The end of the range is before its start.", vm.RangeProblem);
        await vm.StartAsync();
        Assert.Empty(service.Enqueued);
    }

    [Fact]
    public async Task The_same_file_again_reuses_its_entry_so_that_it_continues_where_it_stopped()
    {
        var (vm, service, settings) = Create();
        await vm.SetFileAsync(_pst);
        await vm.StartAsync();
        var firstId = Assert.Single(settings.Current.Imports).Id;

        var again = new ImportViewModel(service, settings);
        await again.SetFileAsync(_pst);
        await again.StartAsync();

        Assert.Equal(firstId, Assert.Single(settings.Current.Imports).Id);
        Assert.Equal(2, service.Enqueued.Count);
        Assert.All(service.Enqueued, q => Assert.Equal(firstId, q.Entry.Id));
    }
}

/// <summary>U6: the queue view and the status bar line.</summary>
public sealed class U6ImportQueueViewModelTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    private static ImportQueueEntry Entry(string id, ImportQueueState state = ImportQueueState.Waiting, long processed = 0, long total = 100) => new()
    {
        ImportId = id, PstFilePath = id + ".pst", DisplayName = id + ".pst", Address = "alex.meyer@example.com", State = state,
        Processed = processed, TotalMails = total, TotalBytes = 1_000_000,
    };

    [Fact]
    public void The_running_import_comes_first_with_progress_and_the_waiting_ones_follow_in_order()
    {
        var service = new U1ImportViewModelTests.ScriptedImport
        {
            Queue = new ImportQueueSnapshot { Entries = [Entry("one", ImportQueueState.Running, 42), Entry("two"), Entry("three")] },
        };
        var vm = new ImportQueueViewModel(service);

        vm.Refresh();

        Assert.Equal("Import 1 of 3 · 42 %", vm.StatusLine);
        Assert.True(vm.HasItems);
        Assert.Equal(["one.pst", "two.pst", "three.pst"], vm.Items.Select(i => i.Name));
        Assert.Equal(["1", "2", "3"], vm.Items.Select(i => i.PlaceText));
        Assert.Equal(42, vm.Items[0].Percent);
        Assert.Contains("42 of 100 emails", vm.Items[0].DetailText);
        Assert.Equal("Running", vm.Items[0].StateText);
        Assert.Equal("Waiting", vm.Items[1].StateText);
        Assert.Equal("alex.meyer@example.com", vm.Items[1].AddressText);
        // the buttons: the running one is cancelled, a waiting one is removed
        Assert.Equal("Cancel", vm.Items[0].CancelText);
        Assert.Equal("Remove from queue", vm.Items[1].CancelText);
        Assert.Equal("Pause", vm.Items[1].PauseResumeText);
    }

    [Fact]
    public void The_status_line_goes_on_counting_and_disappears_with_an_empty_queue()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { CompletedInBatch = 1, Entries = [Entry("two", ImportQueueState.Running, 5), Entry("three")] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();
        Assert.Equal("Import 2 of 3 · 5 %", vm.StatusLine);

        service.Queue = new ImportQueueSnapshot();
        vm.Refresh();

        Assert.Equal("", vm.StatusLine);
        Assert.False(vm.HasItems);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void Pause_and_resume_and_cancel_call_the_service_and_the_view_follows()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { Entries = [Entry("one"), Entry("two", ImportQueueState.Paused)] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();

        vm.PauseOrResume(vm.Items[0]);
        vm.PauseOrResume(vm.Items[1]);
        vm.Cancel(vm.Items[1]);

        Assert.Equal(["pause one", "resume two", "cancel two"], service.Calls);
        Assert.Equal("Resume", vm.Items[1].PauseResumeText);
    }

    [Fact]
    public void A_queue_that_was_left_over_starts_its_worker_at_the_start_of_the_app()
    {
        var service = new U1ImportViewModelTests.ScriptedImport();
        new ImportQueueViewModel(service).EnsureWorker();
        Assert.Equal(["ensure"], service.Calls);
    }

    [Fact]
    public void Items_keep_their_identity_while_the_progress_changes()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { Entries = [Entry("one", ImportQueueState.Running, 10)] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();
        var item = vm.Items[0];

        service.Queue = new ImportQueueSnapshot { Entries = [Entry("one", ImportQueueState.Running, 60)] };
        vm.Refresh();

        Assert.Same(item, vm.Items[0]);
        Assert.Equal(60, item.Percent);
    }

    // ---------------------------------------------------------------- review of 1.3.0

    public static TheoryData<Exception> LockErrors => new(new IOException("in use"), new UnauthorizedAccessException("denied"));

    [Theory]
    [MemberData(nameof(LockErrors), DisableDiscoveryEnumeration = true)]
    public void A_locked_queue_file_leaves_the_view_as_it_is_and_a_click_says_so(Exception locked)
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { Entries = [Entry("one", ImportQueueState.Running, 10)] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();

        service.Locked = locked;
        vm.Refresh();
        vm.PauseOrResume(vm.Items[0]);
        Assert.Equal("one", Assert.Single(vm.Items).Id);
        Assert.Contains("Another program", vm.ErrorText);

        service.Locked = null;
        vm.PauseOrResume(vm.Items[0]);
        Assert.Equal("", vm.ErrorText);
        Assert.Equal(["pause one"], service.Calls);
    }

    /// <summary>The buttons of a row are bound to the commands of its item, so a row that the list shows again for another import acts on that one.</summary>
    [Fact]
    public void The_commands_of_an_item_act_on_this_import_only()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { Entries = [Entry("one"), Entry("two", ImportQueueState.Paused), Entry("three")] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();
        var second = vm.Items[1];
        service.Queue = new ImportQueueSnapshot { Entries = [Entry("three"), Entry("two", ImportQueueState.Paused)] };
        vm.Refresh();

        second.PauseOrResumeImportCommand.Execute(null);
        vm.Items[0].CancelImportCommand.Execute(null);

        Assert.Equal(["resume two", "cancel three"], service.Calls);
    }

    /// <summary>A list row without a name is read as its type name by a screen reader.</summary>
    [Fact]
    public void The_rows_of_queue_and_runs_have_a_name_for_the_screen_reader()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { Entries = [new ImportQueueEntry { ImportId = "one", PstFilePath = "one.pst", DisplayName = "one.pst" }] } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();
        Assert.Equal("one.pst, Waiting", vm.Items[0].ToString());

        var run = new RunItem(new RunSummary(DateTimeOffset.Now.AddMinutes(-5), DateTimeOffset.Now, 1, 0, 0, []));
        Assert.Equal($"Archive run, {run.Started}, Success", run.ToString());
    }

    [Fact]
    public void A_damaged_queue_is_named_in_the_status_line()
    {
        var service = new U1ImportViewModelTests.ScriptedImport { Queue = new ImportQueueSnapshot { DamagedCopy = "import-queue.damaged-1.json" } };
        var vm = new ImportQueueViewModel(service);
        vm.Refresh();
        Assert.Contains("import-queue.damaged-1.json", vm.StatusLine);
        // The status bar has little room: a short text there, whose click opens the view with the whole notice.
        Assert.True(vm.IsDamaged);
        Assert.Equal("Import queue was damaged", vm.BarText);

        service.Queue = service.Queue with { Entries = [new ImportQueueEntry { ImportId = "one", PstFilePath = "one.pst", DisplayName = "one.pst" }] };
        vm.Refresh();
        Assert.False(vm.IsDamaged);
        Assert.Equal(vm.StatusLine, vm.BarText);
    }
}
