using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public sealed class RunItem
{
    public RunItem(RunSummary s)
    {
        Summary = s;
        Started = s.Started.ToLocalTime().ToString("g", Formatting.Culture);
        var d = s.Finished - s.Started;
        Duration = d.TotalMinutes >= 1 ? $"{d.TotalMinutes:0} min" : $"{d.TotalSeconds:0} s";
        Added = Formatting.Count(s.Added);
        Duplicates = Formatting.Count(s.Duplicates);
        Deleted = Formatting.Count(s.Deleted);
        HasErrors = s.Errors.Count > 0;
        ResultText = HasErrors ? L10n.Plural("Runs.Notes", s.Errors.Count) : L10n.Get("Runs.Success");
        ResultGlyph = HasErrors ? "" : ""; // warning / check
        if (IsSync)
        {
            // A sync: "New" shows the copied messages, the other columns do not apply.
            Duplicates = "–";
            Deleted = "–";
            KindText = L10n.Get("Runs.KindSync") + (s.Target is { Length: > 0 } t ? " → " + t : "");
            if (!HasErrors) ResultText = L10n.Format("Runs.SyncResult", StorageTexts.Plural(s.Packs, "Unit.File"), Formatting.Bytes(s.Bytes));
        }
        else
        {
            KindText = s.Kind == "import-pst" ? L10n.Get("Runs.KindImport") : L10n.Get("Runs.KindRun");
        }
    }

    public bool IsSync => Summary.Kind == "sync";

    /// <summary>"Archive run", "PST import" or "Sync → Office NAS".</summary>
    public string KindText { get; private set; } = "";

    public RunSummary Summary { get; }
    public string Started { get; }
    public string Duration { get; }
    public string Added { get; }
    public string Duplicates { get; private set; }
    public string Deleted { get; private set; }
    public bool HasErrors { get; }
    public string ResultText { get; private set; }
    public string ResultGlyph { get; }
}

public sealed partial class RunsViewModel : ObservableObject
{
    private readonly IRunService _run;
    private readonly UiContext _ui = new();

    public RunsViewModel(IRunService run)
    {
        _run = run;
        _run.StatusChanged += (_, s) => { if (!s.IsRunning) _ui.Post(() => _ = RefreshAsync()); };
    }

    public ObservableCollection<RunItem> Runs { get; } = [];
    public ObservableCollection<string> Details { get; } = [];
    [ObservableProperty] private RunItem? _selected;
    [ObservableProperty] private bool _isEmpty;

    partial void OnSelectedChanged(RunItem? value)
    {
        Details.Clear();
        if (value is null) return;
        Details.Add(L10n.Format("Runs.StartDuration", value.Started, value.Duration));
        if (value.IsSync)
            Details.Add(L10n.Format("Runs.SyncDetail", value.KindText, StorageTexts.Plural(value.Summary.Packs, "Unit.File"), value.Added, Formatting.Bytes(value.Summary.Bytes)));
        else
            Details.Add(L10n.Format("Runs.RunDetail", value.Added, value.Duplicates, value.Deleted));
        foreach (var e in value.Summary.Errors) Details.Add(AccountTexts.RunDetailLine(e));
        if (value.Summary.Errors.Count == 0) Details.Add(L10n.Get("Runs.NoErrors"));
    }

    public async Task RefreshAsync()
    {
        var history = await _run.GetHistoryAsync(CancellationToken.None);
        Runs.Clear();
        foreach (var h in history) Runs.Add(new RunItem(h));
        IsEmpty = Runs.Count == 0;
        Selected = Runs.FirstOrDefault();
    }
}
