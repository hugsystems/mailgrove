using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.App.ViewModels;

public enum ImportStage { Choose, Analyzing, Ready, Queued }

/// <summary>One address the import can be assigned to: found in the PST, known from an account or an import, or typed by the user.</summary>
public sealed partial class AddressOption(string address, bool selected, bool detected) : ObservableObject
{
    public string Address { get; } = address;
    public bool Detected { get; set; } = detected;
    [ObservableProperty] private bool _isSelected = selected;
    public override string ToString() => Address;
}

/// <summary>
/// The import dialog (U6): choose a PST file, look at the analysis (mails, size, folders, estimated duration) and the addresses Mailgrove found
/// in it, confirm the address(es) and put the import in the queue. The dialog closes then; the import runs in the background (see
/// <see cref="ImportQueueViewModel"/>). It is no account: the import becomes an entry in the settings, and nothing runs again by itself.
/// The same file again continues where it stopped.
/// </summary>
public sealed partial class ImportViewModel : ObservableObject
{
    private readonly IImportService _service;
    private readonly ISettingsService _settings;

    public ImportViewModel(IImportService service, ISettingsService settings)
    {
        _service = service;
        _settings = settings;
        foreach (var a in AddressGroups.KnownAddresses(settings.Current)) AddressOptions.Add(new AddressOption(a, false, false));
    }

    public ObservableCollection<AddressOption> AddressOptions { get; } = [];

    [ObservableProperty] private ImportStage _stage = ImportStage.Choose;
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private PstAnalysis? _analysis;
    [ObservableProperty] private ImportEstimate? _estimate;
    [ObservableProperty] private string? _errorText;

    /// <summary>"Only a time range": both days inclusive, empty = the whole file. Collapsed in the dialog.</summary>
    [ObservableProperty] private DateTimeOffset? _rangeFrom;
    [ObservableProperty] private DateTimeOffset? _rangeTo;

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

    public bool CanStart => Stage == ImportStage.Ready && HasMails && RangeProblem is null;
    public bool IsBusy => Stage == ImportStage.Analyzing;
    public bool ShowAnalysis => Stage == ImportStage.Ready && HasMails;

    /// <summary>"Start import" when nothing else is queued, "Add to queue" when another import is running or waiting.</summary>
    public string StartText
    {
        get
        {
            try { return _service.ReadQueue().Entries.Count == 0 ? L10n.Get("Import.Start") : L10n.Get("Import.AddToQueue"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return L10n.Get("Import.AddToQueue"); }   // locked right now
        }
    }

    partial void OnStageChanged(ImportStage value)
    {
        foreach (var n in new[] { nameof(CanStart), nameof(IsBusy), nameof(ShowAnalysis), nameof(StartText) }) OnPropertyChanged(n);
    }

    partial void OnRangeFromChanged(DateTimeOffset? value) { OnPropertyChanged(nameof(RangeProblem)); OnPropertyChanged(nameof(CanStart)); }
    partial void OnRangeToChanged(DateTimeOffset? value) { OnPropertyChanged(nameof(RangeProblem)); OnPropertyChanged(nameof(CanStart)); }

    /// <summary>The range is wrong when it ends before it starts.</summary>
    public string? RangeProblem => RangeFrom is { } f && RangeTo is { } t && t.Date < f.Date ? L10n.Get("Import.RangeBad") : null;
    public DateOnly? RangeFromDay => RangeFrom is { } f ? DateOnly.FromDateTime(f.Date) : null;
    public DateOnly? RangeToDay => RangeTo is { } t ? DateOnly.FromDateTime(t.Date) : null;

    // ---- 1. file, 2. analysis and the addresses found

    /// <summary>The addresses Mailgrove found in the PST, best first (empty when nothing was clear).</summary>
    public IReadOnlyList<string> DetectedAddresses { get; private set; } = [];

    /// <summary>One line over the address list: what was found, or what happens without an address.</summary>
    public string AddressHintText => DetectedAddresses.Count > 0 ? L10n.Get("Import.AddressFound") : L10n.Get("Import.AddressHint");

    /// <summary>Takes the file and looks at it (read only). Without mails nothing can be started. The addresses it points to are proposed and selected.</summary>
    public async Task SetFileAsync(string path, CancellationToken ct = default)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        ErrorText = null;
        Analysis = null;
        Stage = ImportStage.Analyzing;
        try
        {
            Analysis = await _service.AnalyzeAsync(path, ct);
            ProposeAddresses(path);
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

    /// <summary>
    /// The addresses of an earlier import of the same file are kept. Otherwise the ones found in the mails are selected, an address that an
    /// account or import already uses first. Nothing found: nothing selected (the import goes to "Other sources").
    /// </summary>
    private void ProposeAddresses(string path)
    {
        var settings = _settings.Current;
        var known = AddressGroups.KnownAddresses(settings);
        var earlier = settings.Imports.FirstOrDefault(i => string.Equals(i.PstFilePath, path, StringComparison.OrdinalIgnoreCase));
        DetectedAddresses = AddressDetection.Propose(Analysis?.Evidence, known);
        var chosen = earlier is { } e && e.AllAddresses.Count > 0 ? e.AllAddresses : DetectedAddresses;

        foreach (var o in AddressOptions.ToList()) if (o.Detected) AddressOptions.Remove(o);
        foreach (var o in AddressOptions) o.IsSelected = chosen.Contains(o.Address);
        // detected ones first, then the known ones
        var index = 0;
        foreach (var a in DetectedAddresses)
        {
            var existing = AddressOptions.FirstOrDefault(o => o.Address == a);
            if (existing is not null) { existing.Detected = true; AddressOptions.Move(AddressOptions.IndexOf(existing), index++); continue; }
            AddressOptions.Insert(index++, new AddressOption(a, chosen.Contains(a), true));
        }
        foreach (var a in chosen.Where(a => AddressOptions.All(o => o.Address != a))) AddressOptions.Add(new AddressOption(a, true, false));
        // the chosen ones come first, in their own order (the first is the main address of the import)
        index = 0;
        foreach (var a in chosen)
            if (AddressOptions.FirstOrDefault(o => o.Address == a) is { } o) AddressOptions.Move(AddressOptions.IndexOf(o), index++);
        OnPropertyChanged(nameof(AddressHintText));
        OnPropertyChanged(nameof(DetectedAddresses));
    }

    public IReadOnlyList<string> SelectedAddresses => AddressOptions.Where(o => o.IsSelected).Select(o => o.Address).ToList();

    /// <summary>An address typed in the dialog ("add address"): added and selected. Not an address: false and an error text.</summary>
    public bool TryAddAddress(string text)
    {
        var normalized = AddressGroups.Normalize(text);
        if (normalized is null) { ErrorText = L10n.Format("Import.BadAddress", text.Trim()); return false; }
        ErrorText = null;
        var existing = AddressOptions.FirstOrDefault(o => o.Address == normalized);
        if (existing is null) AddressOptions.Add(new AddressOption(normalized, true, false));
        else existing.IsSelected = true;
        return true;
    }

    // ---- 3. into the queue

    /// <summary>True once the import is in the queue; the dialog closes then.</summary>
    public bool Enqueued => Stage == ImportStage.Queued;

    /// <summary>Saves the import entry (so the file is known to the tree and the agent) and puts it at the end of the queue. The same file again continues where it stopped.</summary>
    public async Task StartAsync()
    {
        if (!CanStart) return;
        ErrorText = null;
        var settings = _settings.Current;
        ImportEntry entry;
        try
        {
            var change = ConfigurationEdits.AddImport(settings, Path, AddressGroups.JoinList(SelectedAddresses));
            var updated = change.Settings;
            // Nothing selected on a file that had an address: the user took it away, so the import loses it (AddImport keeps the old one when none is given).
            if (SelectedAddresses.Count == 0)
            {
                var id = updated.Imports.First(i => string.Equals(i.PstFilePath, System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase)).Id;
                updated = ConfigurationEdits.SetImportAddress(updated, id, null).Settings;
            }
            if (!ReferenceEquals(updated, settings)) await _settings.SaveAsync(updated, CancellationToken.None);
            entry = updated.Imports.First(i => string.Equals(i.PstFilePath, System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase));
        }
        catch (ConfigurationException ex) { ErrorText = ex.Message; return; }

        try
        {
            if ((await _service.EnqueueAsync(entry, Analysis, RangeFromDay, RangeToDay)).RefusedRunning) { ErrorText = L10n.Get("Import.RunningOtherRange"); return; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorText = L10n.Get("Queue.Locked"); return; }
        Stage = ImportStage.Queued;
    }
}
