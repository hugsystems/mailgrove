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
        HasFailures = Mailgrove.Engine.RunNotice.HasFailures(s.Errors);
        ResultText = HasErrors ? L10n.Plural("Runs.Notes", s.Errors.Count) : L10n.Get("Runs.Success");
        ResultGlyph = HasFailures ? "\uE7BA" : HasErrors ? "\uE946" : "\uE73E"; // warning / info / check
        if (IsSync)
        {
            // A sync: "New" shows the copied messages, the other columns do not apply.
            Duplicates = "–";
            Deleted = "–";
            KindText = L10n.Get("Runs.KindSync") + (s.Target is { Length: > 0 } t ? " → " + t : "");
            if (!HasErrors) ResultText = L10n.Format("Runs.SyncResult", StorageTexts.Plural(s.Packs, "Unit.File"), Formatting.Bytes(s.Bytes));
        }
        else if (IsDedup)
        {
            // Nothing is archived or deleted. The engine counts the hidden emails in "Duplicates", and those that are shown again there as well.
            var undo = s.Kind == RunKinds.DedupUndo;
            Added = "–";
            Deleted = "–";
            if (undo) Duplicates = "–";
            KindText = L10n.Get(undo ? "Runs.KindDedupUndo" : "Runs.KindDedup");
            DedupText = L10n.Plural(undo ? "Runs.DedupShown" : "Runs.DedupHidden", s.Duplicates);
            if (!HasErrors) ResultText = DedupText;
        }
        else
        {
            KindText = s.Kind == "import-pst" ? L10n.Get("Runs.KindImport") : L10n.Get("Runs.KindRun");
        }
    }

    public bool IsSync => Summary.Kind == RunKinds.Sync;
    public bool IsDedup => RunKinds.IsDedup(Summary.Kind);

    /// <summary>A deduplication: "12 duplicates hidden", also when notes take its place in the row. Empty for other runs.</summary>
    public string DedupText { get; } = "";

    /// <summary>"Archive run", "PST import", "Hide duplicates" or "Sync → Office NAS".</summary>
    public string KindText { get; private set; } = "";

    public RunSummary Summary { get; }
    public string Started { get; }
    public string Duration { get; }
    public string Added { get; private set; }
    public string Duplicates { get; private set; }
    public string Deleted { get; private set; }
    /// <summary>The run left errors or notices.</summary>
    public bool HasErrors { get; }
    /// <summary>At least one of them is a real error: the warning sign. Notices alone get the info sign.</summary>
    public bool HasFailures { get; }
    public bool HasOnlyNotices => HasErrors && !HasFailures;
    public string ResultText { get; private set; }
    public string ResultGlyph { get; }
    /// <summary>Accessible name of the row (screen reader, UI Automation).</summary>
    public override string ToString() => $"{KindText}, {Started}, {ResultText}";
}

public sealed partial class RunsViewModel : ObservableObject
{
    private readonly IRunService _run;
    private readonly UiContext _ui = new();

    private readonly ISettingsService? _settings;

    public RunsViewModel(IRunService run, ISettingsService? settings = null)
    {
        _run = run;
        _settings = settings;
        _run.StatusChanged += (_, s) => { if (!s.IsRunning) _ui.Post(() => _ = RefreshAsync()); };
    }

    // ---- filter "GoBD log" (W4/P4): the audit log of GoBD mode, read-only, newest first; details only as a tooltip

    public string FilterRunsText => L10n.Get("Runs.FilterRuns");
    public string FilterAuditText => L10n.Get("Runs.FilterAudit");
    public string AuditEmptyText => L10n.Get("Runs.AuditEmpty");
    public ObservableCollection<AuditRow> AuditLines { get; } = [];
    [ObservableProperty] private bool _showAudit;
    [ObservableProperty] private bool _auditIsEmpty = true;
    public bool ShowRuns => !ShowAudit;
    partial void OnShowAuditChanged(bool value) { OnPropertyChanged(nameof(ShowRuns)); if (value) LoadAudit(); }

    /// <summary>Reads <c>audit.jsonl</c> of the first reachable storage location that has one (the copies are written alike).</summary>
    public void LoadAudit()
    {
        AuditLines.Clear();
        if (_settings is not null)
        {
            try
            {
                var entries = Mailgrove.Engine.Gobd.GobdService.Locations(_settings.Current)
                    .Select(p => Mailgrove.Engine.Gobd.AuditLog.Read(p)).FirstOrDefault(e => e.Count > 0) ?? [];
                foreach (var e in entries.OrderByDescending(e => e.Seq).Take(1000))
                    AuditLines.Add(new AuditRow(L10n.Format("Runs.AuditLine", e.Time.ToLocalTime().ToString("g", Formatting.Culture), AuditEventText(e), e.User, e.Machine),
                                                e.Details is null ? "" : e.Details.ToJsonString()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* an unreachable location shows as empty */ }
        }
        AuditIsEmpty = AuditLines.Count == 0;
    }

    /// <summary>A plain text per event; the event names are stable identifiers (docs/FORMAT.md), so an unknown one shows as it is written.</summary>
    private static string AuditEventText(Mailgrove.Engine.Gobd.AuditEntry entry)
    {
        var name = entry.Event;
        // The same event announces both directions; the details say which one.
        if (name == Mailgrove.Engine.Gobd.AuditEvents.DedupStart && entry.Details?["action"]?.ToString() == "undo") return L10n.Get("Audit.Event.dedupStartUndo");
        var key = "Audit.Event." + name;   // one key per event (the resource test checks every AuditEvents constant)
        var text = L10n.Get(key);
        return text.StartsWith('[') ? name : text;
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
        else if (value.IsDedup)
            Details.Add(value.DedupText);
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
        if (ShowAudit) LoadAudit();
    }
}

/// <summary>One line of the GoBD log: the readable text and the raw details (shown as a tooltip).</summary>
public sealed record AuditRow(string Text, string Tooltip);
