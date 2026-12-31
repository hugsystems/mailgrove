using System.Text.Json;
using Mailgrove.App.Services;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Real;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;
using AppRunStatus = Mailgrove.App.Services.RunStatus;
using EngineRunStatus = Mailgrove.Engine.RunStatus;

namespace Mailgrove.App.Tests;

/// <summary>
/// "mailgrove dedup" runs on the command line, but the window shows it: as a row of the runs list and as the running phase. It archives nothing, so it
/// is never the last archive run, and its progress counts bytes, not emails.
/// </summary>
[Collection("run-lock")]
public class DedupRunDisplayTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);

    private static AppSettings Settings(string dir) => new() { LocalDataDir = dir };

    private static string UniqueLockName() => $@"Local\Mailgrove.Test.{Guid.NewGuid():N}";

    private static RunHistoryEntry Archive(int day, long added) =>
        new(T0.AddDays(day), T0.AddDays(day).AddMinutes(5), RunState.Succeeded, added, 2, 0, 0, [], true);

    private static RunHistoryEntry Dedup(int minute, string kind = "dedup", long hidden = 1234, params string[] errors) =>
        new(T0.AddDays(5).AddMinutes(minute), T0.AddDays(5).AddMinutes(minute).AddSeconds(30), errors.Length == 0 ? RunState.Succeeded : RunState.Failed, 0, hidden, 0, 0, errors, false, kind);

    private static RunSummary Summary(string kind, long hidden, params string[] errors) => new(T0, T0.AddMinutes(3), 0, hidden, 0, errors, Kind: kind);

    private static void WriteStatus(string dir, EngineRunStatus status) =>
        File.WriteAllText(Path.Combine(dir, "status.json"), JsonSerializer.Serialize(status, SettingsService.JsonOptions));

    /// <summary>A run service with a fixed status and history.</summary>
    private sealed class FixedRun(AppRunStatus status, params RunSummary[] history) : IRunService
    {
        public AppRunStatus Status => status;
        public event EventHandler<AppRunStatus>? StatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public void Cancel() { }
        public Task<IReadOnlyList<RunSummary>> GetHistoryAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RunSummary>>(history);
    }

    private static MainViewModel StatusBar(IRunService run)
    {
        var settings = new StubSettings(new AppSettings());
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var vm = new MainViewModel(run, new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService());
        vm.StopStorageChecks();
        return vm;
    }

    private static MainViewModel Running(string kind, string? step, long processed, long? total) =>
        StatusBar(new FixedRun(new AppRunStatus(true, new RunProgress("", kind, processed, total, step), null, true, null)));

    // ---- runs list

    [Theory]
    [InlineData("en", "dedup", "Hide duplicates", "1,234 duplicates hidden")]
    [InlineData("de", "dedup", "Duplikate ausblenden", "1.234 Duplikate ausgeblendet")]
    [InlineData("en", "dedup-undo", "Show duplicates again", "1,234 duplicates shown again")]
    [InlineData("de", "dedup-undo", "Duplikate wieder einblenden", "1.234 Duplikate wieder eingeblendet")]
    public void A_deduplication_is_no_archive_run_in_the_list(string language, string kind, string name, string result)
    {
        using var _ = Loc.Scope(language);
        var item = new RunItem(Summary(kind, 1234));

        Assert.Equal(name, item.KindText);
        Assert.Equal(result, item.ResultText);
        Assert.False(item.HasErrors);
        Assert.Equal("–", item.Added);        // it archives nothing and deletes nothing: not "0", and never the hidden ones
        Assert.Equal("–", item.Deleted);
        Assert.Equal($"{name}, {item.Started}, {result}", item.ToString());
    }

    [Fact]
    public void The_column_duplicates_counts_the_hidden_ones_but_not_those_that_are_shown_again()
    {
        Assert.Equal("1,234", new RunItem(Summary("dedup", 1234)).Duplicates);
        Assert.Equal("–", new RunItem(Summary("dedup-undo", 1234)).Duplicates);
    }

    [Fact]
    public void One_duplicate_is_singular()
    {
        Assert.Equal("1 duplicate hidden", new RunItem(Summary("dedup", 1)).ResultText);
        using var _ = Loc.Scope("de");
        Assert.Equal("1 Duplikat ausgeblendet", new RunItem(Summary("dedup", 1)).ResultText);
        Assert.Equal("1 Duplikat wieder eingeblendet", new RunItem(Summary("dedup-undo", 1)).ResultText);
    }

    [Theory]
    [InlineData("dedup", "1,234 duplicates hidden")]
    [InlineData("dedup-undo", "1,234 duplicates shown again")]
    public async Task The_details_say_what_happened_and_nothing_about_new_or_deleted_mails(string kind, string expected)
    {
        var vm = new RunsViewModel(new FixedRun(new AppRunStatus(false, null, null, true, null), Summary(kind, 1234)));
        await vm.RefreshAsync();
        Assert.Contains(expected, vm.Details);
        Assert.DoesNotContain(vm.Details, d => d.Contains("archived", StringComparison.OrdinalIgnoreCase) || d.Contains("deleted", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A note replaces the result in the row, as for every run; how many were hidden is still in the details.</summary>
    [Fact]
    public async Task A_deduplication_with_a_note_still_says_how_many_are_hidden()
    {
        var vm = new RunsViewModel(new FixedRun(new AppRunStatus(false, null, null, true, null), Summary("dedup", 7, "2 duplicates stay visible.")));
        await vm.RefreshAsync();
        Assert.Equal("1 note", vm.Runs[0].ResultText);
        Assert.Contains("7 duplicates hidden", vm.Details);
        Assert.Contains(vm.Details, d => d.Contains("2 duplicates stay visible."));
    }

    // ---- last archive run

    [Theory]
    [InlineData("dedup")]
    [InlineData("dedup-undo")]
    public async Task A_deduplication_does_not_replace_the_last_archive_run(string kind)
    {
        using var dir = new TempFolder();
        var history = new RunHistory(dir.Path);
        await history.AppendAsync(Archive(0, 7));
        await history.AppendAsync(Dedup(0, kind, 1234, "2 duplicates stay visible."));

        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());

        Assert.Equal(7, svc.Status.LastRun!.Added);
        Assert.Empty(svc.Status.LastRun.Errors);
        Assert.Equal([kind, "run"], (await svc.GetHistoryAsync(default)).Select(r => r.Kind).ToArray());   // the list shows both
        Assert.Contains("7 new", StatusBar(svc).StatusText);
    }

    [Fact]
    public async Task The_last_archive_run_is_found_behind_many_deduplications()
    {
        using var dir = new TempFolder();
        var history = new RunHistory(dir.Path);
        await history.AppendAsync(Archive(0, 7));
        for (var i = 0; i < 40; i++) await history.AppendAsync(Dedup(i, i % 2 == 0 ? "dedup" : "dedup-undo"));

        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());

        Assert.Equal(7, svc.Status.LastRun?.Added);
    }

    [Fact]
    public async Task Only_a_deduplication_so_far_means_no_run_yet()
    {
        using var dir = new TempFolder();
        await new RunHistory(dir.Path).AppendAsync(Dedup(0));
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        Assert.Null(svc.Status.LastRun);
        Assert.Contains("No run yet", StatusBar(svc).StatusText);
    }

    /// <summary>One that starts and ends between two looks at status.json: the runs list has to learn about it although the last archive run is the same.</summary>
    [Fact]
    public async Task A_short_deduplication_refreshes_the_runs_list()
    {
        using var dir = new TempFolder();
        var history = new RunHistory(dir.Path);
        await history.AppendAsync(Archive(0, 7));
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), UniqueLockName());
        var raised = new TaskCompletionSource();
        svc.StatusChanged += (_, _) => raised.TrySetResult();
        await history.AppendAsync(Dedup(0));
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(7, svc.Status.LastRun!.Added);
    }

    // ---- progress

    [Theory]
    [InlineData("en", "dedup", "compare", "Finding duplicates: 38 %")]
    [InlineData("de", "dedup", "compare", "Duplikate werden gesucht: 38 %")]
    [InlineData("en", "dedup", "apply", "Hiding duplicates: 38 %")]
    [InlineData("de", "dedup", "apply", "Duplikate werden ausgeblendet: 38 %")]
    [InlineData("en", "dedup-undo", "undo", "Showing duplicates again: 38 %")]
    [InlineData("de", "dedup-undo", "undo", "Duplikate werden wieder eingeblendet: 38 %")]
    public void The_progress_is_a_share_not_a_number_of_mails(string language, string kind, string step, string expected)
    {
        using var _ = Loc.Scope(language);
        var vm = Running(kind, step, 3_800_000_000, 10_000_000_000);   // bytes
        Assert.Equal(expected, vm.ProgressText);
        Assert.False(vm.IsProgressIndeterminate);
        Assert.Equal(38, vm.ProgressValue, 3);
    }

    /// <summary>Reading the journal has no total: status.json then holds the number of entries and 0. Before the first report it holds no step.</summary>
    [Theory]
    [InlineData("dedup", "read", 5000L, 0L, "Finding duplicates")]
    [InlineData("dedup", null, 0L, null, "Finding duplicates")]
    [InlineData("dedup", "compare", 0L, 0L, "Finding duplicates")]
    [InlineData("dedup-undo", "read", 5000L, 0L, "Showing duplicates again")]
    [InlineData("dedup-undo", null, 0L, null, "Showing duplicates again")]
    public void Without_a_total_there_is_no_number(string kind, string? step, long processed, long? total, string expected)
    {
        var vm = Running(kind, step, processed, total);
        Assert.Equal(expected, vm.ProgressText);
        Assert.True(vm.IsProgressIndeterminate);
    }

    /// <summary>The way from status.json, as the engine writes it, to the status bar.</summary>
    [Fact]
    public void A_running_deduplication_in_status_json_reaches_the_status_bar()
    {
        using var dir = new TempFolder();
        var lockName = UniqueLockName();
        using var holder = SingleInstance.TryAcquire(lockName);
        Assert.NotNull(holder);
        WriteStatus(dir.Path, new EngineRunStatus { State = RunState.Running, Phase = "dedup", CurrentItem = "apply", Processed = 500, Total = 1000 });
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), lockName);
        Assert.Equal("Hiding duplicates: 50 %", StatusBar(svc).ProgressText);
    }

    /// <summary>The next step can begin with the same numbers as the one before; the text still has to change.</summary>
    [Fact]
    public async Task The_next_step_with_the_same_numbers_is_reported()
    {
        using var dir = new TempFolder();
        var lockName = UniqueLockName();
        using var holder = SingleInstance.TryAcquire(lockName);
        Assert.NotNull(holder);
        var status = new EngineRunStatus { State = RunState.Running, Phase = "dedup", CurrentItem = "compare", Processed = 0, Total = 1000 };
        WriteStatus(dir.Path, status);
        using var svc = new RealRunService(new StubSettings(Settings(dir.Path)), lockName);
        var next = new TaskCompletionSource();
        svc.StatusChanged += (_, s) => { if (s.Progress?.CurrentItem == "apply") next.TrySetResult(); };
        Mailgrove.Contracts.AtomicFile.WriteAllText(dir.File("status.json"), JsonSerializer.Serialize(status with { CurrentItem = "apply" }, SettingsService.JsonOptions));
        await next.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
