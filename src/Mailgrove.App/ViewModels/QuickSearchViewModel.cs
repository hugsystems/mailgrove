using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>
/// The small quick search window: live hits (the first 8) from the existing search index while typing.
/// Enter opens the hit in the main app, Ctrl+Enter opens it in Outlook, Esc closes (the window handles the keys).
/// </summary>
public sealed partial class QuickSearchViewModel : ObservableObject
{
    public const int MaxHits = 8;
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);

    private readonly ISearchIndex _index;
    private readonly IOutlookLauncher _launcher;
    private readonly TimeProvider _time;
    private readonly UiContext _ui = new();
    private CancellationTokenSource? _cts;

    public QuickSearchViewModel(ISearchIndex index, IOutlookLauncher launcher, TimeProvider? time = null)
    {
        _index = index; _launcher = launcher; _time = time ?? TimeProvider.System;
    }

    public ObservableCollection<MessageListItem> Hits { get; } = [];

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private int _selectedIndex = -1;
    /// <summary>"No results", an error, or a note about further hits. Empty when there is nothing to say.</summary>
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _isSearching;

    /// <summary>The query whose hits are shown (what the main app has to search for to show the same list).</summary>
    public string ShownQuery { get; private set; } = "";

    public bool HasHits => Hits.Count > 0;
    public MessageListItem? Selected => SelectedIndex >= 0 && SelectedIndex < Hits.Count ? Hits[SelectedIndex] : null;

    partial void OnQueryChanged(string value) => _ = SearchAsync(value, Debounce);
    partial void OnSelectedIndexChanged(int value) => OnPropertyChanged(nameof(Selected));

    /// <summary>Empties the window state before it is shown again.</summary>
    public void Reset()
    {
        _cts?.Cancel();
        Query = "";           // OnQueryChanged -> search for "" clears the hits
        ClearHits();
        StatusText = ""; StatusIsError = false; IsSearching = false;
    }

    /// <summary>Runs the search now (tests, or Enter before the debounce has fired).</summary>
    public Task SearchNowAsync() => SearchAsync(Query, TimeSpan.Zero);

    private void ClearHits()
    {
        Hits.Clear();
        SelectedIndex = -1;
        ShownQuery = "";
        OnPropertyChanged(nameof(HasHits));
    }

    private async Task SearchAsync(string text, TimeSpan delay)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var ct = cts.Token;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            ClearHits();
            StatusText = ""; StatusIsError = false; IsSearching = false;
            return;
        }
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _time, ct);
            _ui.Post(() => IsSearching = true);
            var result = await _index.SearchAsync(new SearchQuery { Text = trimmed, Sort = SearchSort.DateDesc, Skip = 0, Take = MaxHits }, ct);
            ct.ThrowIfCancellationRequested();
            var terms = QueryTerms.Extract(trimmed);
            var items = result.Hits.Take(MaxHits).Select(h => new MessageListItem(h, terms, null, false)).ToList();
            _ui.Post(() =>
            {
                if (ct.IsCancellationRequested) return;
                Hits.Clear();
                foreach (var i in items) Hits.Add(i);
                ShownQuery = trimmed;
                SelectedIndex = items.Count > 0 ? 0 : -1;
                var badDate = SearchOperators.InvalidDates(trimmed);
                StatusIsError = badDate.Count > 0;
                StatusText = badDate.Count > 0 ? Mailgrove.Localization.Loc.Format("Search.BadDate", badDate[0]) : items.Count == 0 ? L10n.Get("Quick.NoResults")
                    : result.TotalCount > items.Count ? L10n.Plural("Quick.MoreResults", result.TotalCount - items.Count) : "";
                OnPropertyChanged(nameof(HasHits));
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _ui.Post(() =>
            {
                if (ct.IsCancellationRequested) return;
                ClearHits();
                StatusIsError = true;
                StatusText = L10n.Format("Archive.SearchFailed", ex.Message);
            });
        }
        finally
        {
            if (!ct.IsCancellationRequested) _ui.Post(() => IsSearching = false);
        }
    }

    /// <summary>Arrow keys: moves the selection, stops at both ends.</summary>
    public void MoveSelection(int delta)
    {
        if (Hits.Count == 0) return;
        SelectedIndex = Math.Clamp((SelectedIndex < 0 ? (delta > 0 ? -1 : Hits.Count) : SelectedIndex) + delta, 0, Hits.Count - 1);
    }

    /// <summary>Ctrl+Enter: opens the selected mail in Outlook (or the default app if classic Outlook is missing). False if nothing happened.</summary>
    public async Task<bool> OpenSelectedInOutlookAsync()
    {
        if (Selected is not { } item) return false;
        try
        {
            await _launcher.OpenAsync(item.Sha256, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusIsError = true;
            StatusText = L10n.Format("Reading.OpenFailed", ex.Message);
            return false;
        }
    }
}
