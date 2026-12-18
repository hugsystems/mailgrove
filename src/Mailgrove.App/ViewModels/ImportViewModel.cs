using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.App.ViewModels;

public enum ImportStage { Choose, Analyzing, Ready, Running, Paused, Cancelled, Done, Failed }

/// <summary>One entry of the address dropdown: a known address, or "Other" (no address: the import is listed under "Other sources").</summary>
public sealed record AddressChoice(string? Address, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// The import dialog (U1): choose a PST file and the address it belongs to, look at the analysis (mails, size, folders, estimated
/// duration), watch the progress (done/total, MB, elapsed and remaining time, pause, cancel) and read the result (new, already in the
/// archive, skipped with reason). It is no account: the import becomes an entry in the settings, and nothing runs again by itself.
/// Pause and cancel both stop the run; starting the same file again continues where it stopped.
/// </summary>
public sealed partial class ImportViewModel : ObservableObject
{
    private readonly IImportService _service;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _runCts;
    private DateTimeOffset _startedAt;
    private TimeSpan _elapsedBefore;
    private bool _pauseRequested;
    private long _lastTotal;

    public ImportViewModel(IImportService service, ISettingsService settings, TimeProvider? clock = null)
    {
        _service = service;
        _settings = settings;
        _clock = clock ?? TimeProvider.System;
        Addresses.Add(new AddressChoice(null, L10n.Get("Import.AddressOther")));
        foreach (var a in AddressGroups.KnownAddresses(settings.Current)) Addresses.Add(new AddressChoice(a, a));
        _selectedAddress = Addresses[Addresses.Count > 1 ? 1 : 0];
    }

    public ObservableCollection<AddressChoice> Addresses { get; } = [];
    public ObservableCollection<ImportSkipped> Skipped { get; } = [];

    [ObservableProperty] private ImportStage _stage = ImportStage.Choose;
    [ObservableProperty] private AddressChoice _selectedAddress;
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private PstAnalysis? _analysis;
    [ObservableProperty] private ImportEstimate? _estimate;
    [ObservableProperty] private string? _errorText;

    // progress
    [ObservableProperty] private long _done;
    [ObservableProperty] private long _total;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string _remainingText = "";

    // result
    [ObservableProperty] private long _newCount;
    [ObservableProperty] private long _alreadyCount;
    public bool HasSkipped => Skipped.Count > 0;

    public string AnalysisMails => Analysis is null ? "" : Counted("Import.Mails", Analysis.MailCount);
    public string AnalysisSize => Analysis is null ? "" : ImportTexts.Size(Analysis.TotalBytes);
    public string AnalysisFolders => Analysis is null ? "" : Counted("Import.Folders", Analysis.FolderCount);

    /// <summary>"12,480 emails": singular or plural text with the number grouped.</summary>
    private static string Counted(string key, long n) => string.Format(Loc.Culture, L10n.Get(n == 1 ? key + ".One" : key + ".Other"), n.ToString("N0", Loc.Culture));
    public string AnalysisEstimate => L10n.Format("Import.EstimateLine", ImportTexts.Estimate(Estimate));
    public bool HasMails => Analysis is { MailCount: > 0 };

    partial void OnAnalysisChanged(PstAnalysis? value)
    {
        Estimate = value is null ? null : ImportEstimate.From(value);
        OnPropertyChanged(nameof(AnalysisMails)); OnPropertyChanged(nameof(AnalysisSize)); OnPropertyChanged(nameof(AnalysisFolders)); OnPropertyChanged(nameof(HasMails));
    }

    partial void OnEstimateChanged(ImportEstimate? value) => OnPropertyChanged(nameof(AnalysisEstimate));

    // ---- what the buttons offer

    public bool CanStart => Stage is ImportStage.Ready or ImportStage.Paused or ImportStage.Cancelled && HasMails;
    public bool CanPause => Stage == ImportStage.Running;
    public bool CanCancel => Stage is ImportStage.Running or ImportStage.Paused;
    public bool IsBusy => Stage is ImportStage.Analyzing or ImportStage.Running;
    public bool ShowAnalysis => Stage is ImportStage.Ready or ImportStage.Paused or ImportStage.Cancelled;
    public bool ShowProgress => Stage is ImportStage.Running or ImportStage.Paused;
    public bool ShowResult => Stage is ImportStage.Done or ImportStage.Failed or ImportStage.Cancelled;

    /// <summary>"Start import", or "Continue" after a pause or cancel (same file: it continues where it stopped).</summary>
    public string StartText => Stage is ImportStage.Paused or ImportStage.Cancelled ? L10n.Get("Import.Continue") : L10n.Get("Import.Start");

    partial void OnStageChanged(ImportStage value)
    {
        foreach (var n in new[] { nameof(CanStart), nameof(CanPause), nameof(CanCancel), nameof(IsBusy), nameof(ShowAnalysis), nameof(ShowProgress), nameof(ShowResult), nameof(StartText), nameof(StatusText) })
            OnPropertyChanged(n);
    }

    /// <summary>One line under the title: what is going on.</summary>
    public string StatusText => Stage switch
    {
        ImportStage.Analyzing => L10n.Get("Import.Analyzing"),
        ImportStage.Running => L10n.Get("Import.Running"),
        ImportStage.Paused => L10n.Get("Import.Paused"),
        ImportStage.Cancelled => L10n.Get("Import.CancelledText"),
        ImportStage.Done => L10n.Get("Import.DoneText"),
        ImportStage.Failed => L10n.Get("Import.FailedText"),
        _ => "",
    };

    // ---- 1. file and address, 2. analysis

    /// <summary>Takes the file and looks at it (read only). Without mails nothing can be started.</summary>
    public async Task SetFileAsync(string path, CancellationToken ct = default)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        ErrorText = null;
        Analysis = null;
        Stage = ImportStage.Analyzing;
        // The address of an earlier import of the same file is preselected.
        var known = _settings.Current.Imports.FirstOrDefault(i => string.Equals(i.PstFilePath, path, StringComparison.OrdinalIgnoreCase));
        if (known?.EmailAddress is { } a) SelectedAddress = Addresses.FirstOrDefault(x => x.Address == a) ?? AddAddress(a);
        try
        {
            Analysis = await _service.AnalyzeAsync(path, ct);
            Stage = ImportStage.Ready;
            if (!HasMails) ErrorText = L10n.Get("Import.NoMails");
        }
        catch (OperationCanceledException) { Stage = ImportStage.Choose; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FileNotFoundException)
        {
            Stage = ImportStage.Choose;
            ErrorText = L10n.Format("Import.AnalyzeFailed", ex.Message);
        }
        OnPropertyChanged(nameof(CanStart));
    }

    private AddressChoice AddAddress(string address)
    {
        var choice = new AddressChoice(address, address);
        Addresses.Add(choice);
        return choice;
    }

    /// <summary>The address typed in the dropdown ("Other…" or a new one). Not an address: false and an error text.</summary>
    public bool TrySetCustomAddress(string text)
    {
        var normalized = AddressGroups.Normalize(text);
        if (normalized is null) { ErrorText = L10n.Format("Import.BadAddress", text.Trim()); return false; }
        ErrorText = null;
        SelectedAddress = Addresses.FirstOrDefault(a => a.Address == normalized) ?? AddAddress(normalized);
        return true;
    }

    // ---- 3. run

    /// <summary>Saves the import entry (so the file is known to the tree and the agent), then runs. Also "Continue" after a pause or cancel.</summary>
    public async Task StartAsync()
    {
        if (!CanStart) return;
        ErrorText = null;
        var settings = _settings.Current;
        try
        {
            var change = ConfigurationEdits.AddImport(settings, Path, SelectedAddress.Address);
            if (!ReferenceEquals(change.Settings, settings)) await _settings.SaveAsync(change.Settings, CancellationToken.None);
        }
        catch (ConfigurationException ex) { ErrorText = ex.Message; return; }

        _runCts = new CancellationTokenSource();
        _pauseRequested = false;
        _startedAt = _clock.GetUtcNow();
        _firstReport = null;
        Stage = ImportStage.Running;
        var progress = new Progress<RunProgress>(Report);
        ImportRunOutcome outcome;
        try { outcome = await _service.RunAsync(Path, SelectedAddress.Address, progress, _runCts.Token); }
        catch (OperationCanceledException) { outcome = new ImportRunOutcome(true, false, new ImportResult(0, 0, []), null); }
        catch (Exception ex) { outcome = new ImportRunOutcome(false, true, new ImportResult(0, 0, []), ex.Message); }
        finally { _runCts.Dispose(); _runCts = null; }
        _elapsedBefore += _clock.GetUtcNow() - _startedAt;
        await FinishAsync(outcome);
    }

    private async Task FinishAsync(ImportRunOutcome o)
    {
        NewCount += o.Result.New;
        AlreadyCount += o.Result.AlreadyInArchive;
        Skipped.Clear();
        foreach (var s in o.Result.Skipped) Skipped.Add(s);
        OnPropertyChanged(nameof(HasSkipped));
        if (o.Failed) { ErrorText = o.Message ?? ""; Stage = ImportStage.Failed; }
        else if (o.Cancelled) Stage = _pauseRequested ? ImportStage.Paused : ImportStage.Cancelled;
        else { Percent = 100; Stage = ImportStage.Done; }
        try { await _settings.LoadAsync(CancellationToken.None); } catch (Exception) { /* the agent saved the entry; the next page load reads it */ }
    }

    private void Report(RunProgress p)
    {
        // The start point first: whoever sees the new Done (the view, a test) must find the time of the first report already set.
        _firstReport ??= (p.Processed, _clock.GetUtcNow());
        Total = p.Total ?? Analysis?.MailCount ?? 0;
        _lastTotal = Total;
        Done = p.Processed;
        Percent = Total > 0 ? Math.Clamp(100.0 * Done / Total, 0, 100) : 0;
        Tick();
    }

    /// <summary>Recomputes elapsed and remaining time and the texts (also called by a timer in the view once a second).</summary>
    public void Tick()
    {
        if (Stage != ImportStage.Running) return;
        var elapsed = _elapsedBefore + (_clock.GetUtcNow() - _startedAt);
        ElapsedText = L10n.Format("Import.Elapsed", ImportTexts.Clock(elapsed));
        ProgressText = L10n.Format("Import.ProgressOf", Done.ToString("N0", Loc.Culture), _lastTotal.ToString("N0", Loc.Culture));
        // MB is an approximation: the share of mails done times the file size (the run reports mails, not bytes).
        var bytes = Analysis is { MailCount: > 0 } a ? (long)(a.TotalBytes * Math.Min(1.0, (double)Done / a.MailCount)) : 0;
        SizeText = Analysis is null ? "" : L10n.Format("Import.SizeOf", ImportTexts.Size(bytes), ImportTexts.Size(Analysis.TotalBytes));
        // Remaining time from the speed of this start (mails done since the first report), not from the sample.
        RemainingText = _firstReport is { } first && Done > first.Done && _lastTotal > Done && _clock.GetUtcNow() > first.At
            ? L10n.Format("Import.Remaining", ImportTexts.Clock(TimeSpan.FromSeconds((_clock.GetUtcNow() - first.At).TotalSeconds * (_lastTotal - Done) / (Done - first.Done))))
            : L10n.Get("Import.RemainingUnknown");
    }

    private (long Done, DateTimeOffset At)? _firstReport;

    /// <summary>"Pause": stops the run; "Continue" starts the same file again, which resumes where it stopped.</summary>
    public void Pause()
    {
        if (!CanPause) return;
        _pauseRequested = true;
        _service.Cancel();
    }

    /// <summary>"Cancel": stops the run. What was archived stays; starting the same file again continues.</summary>
    public void Cancel()
    {
        if (!CanCancel) return;
        _pauseRequested = false;
        if (Stage == ImportStage.Paused) { Stage = ImportStage.Cancelled; return; }
        _service.Cancel();
    }
}
