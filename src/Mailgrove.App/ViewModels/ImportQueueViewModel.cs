using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.ViewModels;

/// <summary>One import in the queue view: name, address, state, progress, and what its buttons do.</summary>
public sealed partial class ImportQueueItem : ObservableObject
{
    /// <param name="pauseOrResume">With <paramref name="cancel"/>: what the two buttons do with this import. They are commands of the item and not
    /// handlers of the row: the list shows its rows again for other imports, and a handler left on a row would then act on the wrong one.</param>
    public ImportQueueItem(string id, Action<ImportQueueItem>? pauseOrResume = null, Action<ImportQueueItem>? cancel = null)
    {
        Id = id;
        PauseOrResumeImportCommand = new RelayCommand(() => pauseOrResume?.Invoke(this));
        CancelImportCommand = new RelayCommand(() => cancel?.Invoke(this));
    }

    public string Id { get; }
    public IRelayCommand PauseOrResumeImportCommand { get; }
    public IRelayCommand CancelImportCommand { get; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _addressText = "";
    [ObservableProperty] private ImportQueueState _state;
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _detailText = "";
    [ObservableProperty] private string _placeText = "";

    public bool IsRunning => State == ImportQueueState.Running;
    /// <summary>The progress bar shows for the running import only (a plain number, so that a template can bind it as the opacity).</summary>
    public double BarOpacity => IsRunning ? 1 : 0;
    public bool IsPaused => State == ImportQueueState.Paused;
    /// <summary>Pause is offered for a running or waiting import, Resume for a paused one.</summary>
    public string PauseResumeText => IsPaused ? L10n.Get("Queue.Resume") : L10n.Get("Queue.Pause");
    /// <summary>The import that runs is cancelled; one that waits (or is paused) is taken out of the queue.</summary>
    public string CancelText => IsRunning ? L10n.Get("Queue.Cancel") : L10n.Get("Queue.Remove");

    /// <summary>Accessible name of the row (screen reader, UI Automation).</summary>
    public override string ToString() => string.Join(", ", new[] { Name, StateText, DetailText }.Where(x => x.Length > 0));

    partial void OnStateChanged(ImportQueueState value)
    {
        OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(BarOpacity)); OnPropertyChanged(nameof(IsPaused)); OnPropertyChanged(nameof(PauseResumeText)); OnPropertyChanged(nameof(CancelText));
    }
}

/// <summary>
/// The queue view and the status bar line of the import queue (U6): the import that runs (done of total, size, time left), the waiting ones in
/// order, each with Pause/Resume and Cancel or Remove. <see cref="Refresh"/> reads the queue file (called about once a second by the shell).
/// </summary>
public sealed partial class ImportQueueViewModel : ObservableObject
{
    private readonly IImportService _service;
    private readonly TimeProvider _clock;

    public ImportQueueViewModel(IImportService service, TimeProvider? clock = null)
    {
        _service = service;
        _clock = clock ?? TimeProvider.System;
    }

    public ObservableCollection<ImportQueueItem> Items { get; } = [];

    /// <summary>"Import 1 of 3 · 42 %"; empty when the queue is empty.</summary>
    [ObservableProperty] private string _statusLine = "";
    [ObservableProperty] private bool _hasItems;
    /// <summary>The queue file was damaged and nothing is queued since: <see cref="StatusLine"/> holds the whole notice.</summary>
    [ObservableProperty] private bool _isDamaged;
    /// <summary>What the status bar shows: the status line, or a short form of the notice about a damaged queue (its click opens the view with all of it).</summary>
    [ObservableProperty] private string _barText = "";
    /// <summary>Why the last click changed nothing (the queue file is locked by another program); empty otherwise.</summary>
    [ObservableProperty] private string _errorText = "";

    public void Refresh()
    {
        ImportQueueSnapshot snapshot;
        try { snapshot = _service.ReadQueue(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }   // locked right now: the view stays as it is until the next look
        var now = _clock.GetUtcNow();
        var wanted = snapshot.Entries.Select(e => e.ImportId).ToList();
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Items[i].Id)) Items.RemoveAt(i);
        for (var place = 0; place < snapshot.Entries.Count; place++)
        {
            var e = snapshot.Entries[place];
            var item = Items.FirstOrDefault(x => x.Id == e.ImportId);
            if (item is null)
            {
                item = new ImportQueueItem(e.ImportId, PauseOrResume, Cancel);
                Items.Insert(Math.Min(place, Items.Count), item);
            }
            else if (Items.IndexOf(item) != place) Items.Move(Items.IndexOf(item), place);

            item.Name = e.DisplayName;
            item.AddressText = string.IsNullOrWhiteSpace(e.Address) ? L10n.Get("Archive.OtherSourcesAddress") : e.Address!;
            item.State = e.State;
            item.StateText = ImportQueueTexts.StateText(e.State);
            item.Percent = ImportQueueTexts.Percent(e);
            item.DetailText = ImportQueueTexts.DetailLine(e, now);
            item.PlaceText = (place + 1).ToString(Mailgrove.Localization.Loc.Culture);
        }
        HasItems = snapshot.Entries.Count > 0;
        IsDamaged = !HasItems && snapshot.DamagedCopy is not null;
        StatusLine = ImportQueueTexts.StatusLine(snapshot) ?? "";
        BarText = IsDamaged ? L10n.Get("Queue.DamagedShort") : StatusLine;
    }

    /// <summary>Starts the worker when a queue was left over (closed app, reboot) and none runs.</summary>
    public void EnsureWorker() => _service.EnsureWorker();

    public void PauseOrResume(ImportQueueItem item) => Change(() => { if (item.IsPaused) _service.Resume(item.Id); else _service.Pause(item.Id); });

    public void Cancel(ImportQueueItem item) => Change(() => _service.Cancel(item.Id));

    private void Change(Action change)
    {
        try { change(); ErrorText = ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorText = L10n.Get("Queue.Locked"); }
        Refresh();
    }
}
