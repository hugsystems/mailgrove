using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public sealed partial class ArchiveViewModel : ObservableObject
{
    public const int PageSize = 100;
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private readonly ISearchIndex _index;
    private readonly Services.ISettingsService _settings;
    private readonly UiContext _ui = new();
    private CancellationTokenSource? _searchCts;

    public ArchiveViewModel(ISearchIndex index, ReadingPaneViewModel reader, Services.ISettingsService settings)
    {
        _index = index;
        _settings = settings;
        Reader = reader;
        _selectedFolder = AllAccounts;
    }

    public ReadingPaneViewModel Reader { get; }
    public ObservableCollection<FolderItem> FolderRoots { get; } = [];
    /// <summary>The "All accounts" node. SelectedFolder is never null, so tree selection and list scope always agree.</summary>
    public FolderItem AllAccounts { get; } = new() { Name = L10n.Get("Archive.AllAccounts"), AccountId = null, Glyph = "\uE774" };
    private Dictionary<string, string> _accountNames = new();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _fromFilter = "";
    [ObservableProperty] private DateTimeOffset? _dateFrom;
    [ObservableProperty] private DateTimeOffset? _dateTo;
    [ObservableProperty] private bool _onlyAttachments;
    [ObservableProperty] private FolderItem _selectedFolder = null!;
    [ObservableProperty] private IncrementalCollection<MessageListItem>? _results;
    [ObservableProperty] private string _resultSummary = "";
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private MessageListItem? _selectedMessage;

    partial void OnSearchTextChanged(string value) => ScheduleSearch(true);
    partial void OnFromFilterChanged(string value) => ScheduleSearch(true);
    partial void OnDateFromChanged(DateTimeOffset? value) => ScheduleSearch(false);
    partial void OnDateToChanged(DateTimeOffset? value) => ScheduleSearch(false);
    partial void OnOnlyAttachmentsChanged(bool value) => ScheduleSearch(false);
    partial void OnSelectedFolderChanged(FolderItem value)
    {
        UnknownAccount = null;   // picking a folder replaces an account filter that came from a link
        OnPropertyChanged(nameof(SearchPlaceholder));
        ScheduleSearch(false);
    }

    /// <summary>
    /// Account id from a link that matches no archive account. It is searched anyway (0 hits) and named in the summary line;
    /// it is never ignored silently. Cleared when a folder is selected.
    /// </summary>
    [ObservableProperty] private string? _unknownAccount;
    private Func<MessageListItem, bool>? _pendingSelect;

    /// <summary>
    /// Applies a search link (from Outlook, the jump list or a second start): free text, sender and subject go into the search box
    /// as terms, the account becomes the account filter, other filters are reset, and the search runs at once.
    /// With a messageId, the hit with that Message-ID is selected if it is among the loaded hits.
    /// </summary>
    public async Task ApplyLinkAsync(Mailgrove.Links.SearchLink link)
    {
        ClearFilters();
        UnknownAccount = null;   // a folder change below clears it too, but SelectedFolder may stay the same
        var account = link.Account?.Trim();
        if (string.IsNullOrEmpty(account)) SelectedFolder = AllAccounts;
        else if (FindAccountRoot(account) is { } root) SelectedFolder = root;
        else { SelectedFolder = AllAccounts; UnknownAccount = account; }   // after the folder: selecting a folder clears it
        _pendingSelect = string.IsNullOrWhiteSpace(link.MessageId) ? null : HasMessageId(link.MessageId!);
        SearchText = Mailgrove.Links.SearchLinks.ToSearchText(link);
        await SearchNowAsync();
    }

    /// <summary>Searches for <paramref name="text"/> and selects the hit with this content hash (quick search: "open in the app").</summary>
    public async Task ShowMessageAsync(string searchText, string sha256)
    {
        ClearFilters();
        UnknownAccount = null;
        SelectedFolder = AllAccounts;
        _pendingSelect = m => string.Equals(m.Sha256, sha256, StringComparison.OrdinalIgnoreCase);
        SearchText = searchText;
        await SearchNowAsync();
    }

    private FolderItem? FindAccountRoot(string account) =>
        FolderRoots.FirstOrDefault(f => f.IsAccountRoot && string.Equals(f.AccountId, account, StringComparison.OrdinalIgnoreCase))
        ?? FolderRoots.FirstOrDefault(f => f.IsGroup && f.MemberAccountIds.Any(m => string.Equals(m, account, StringComparison.OrdinalIgnoreCase)))
        ?? FolderRoots.FirstOrDefault(f => f.IsAccountRoot && string.Equals(f.Name, account, StringComparison.OrdinalIgnoreCase));

    private static Func<MessageListItem, bool> HasMessageId(string id)
    {
        static string Bare(string s) => s.Trim().Trim('<', '>').Trim();
        var wanted = Bare(id);
        return m => m.Message.Envelope.MessageIdHeader is { } h && string.Equals(Bare(h), wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Placeholder of the search box: names the scope that is actually searched.</summary>
    public string SearchPlaceholder => SelectedFolder.AccountId is null
        ? L10n.Get("Archive.SearchAll")
        : L10n.Format("Archive.SearchIn", SelectedFolder.IsAccountRoot ? SelectedFolder.Name : _accountNames.GetValueOrDefault(SelectedFolder.AccountId!, L10n.Get("Archive.Account")) + " / " + SelectedFolder.FolderPath);
    partial void OnSelectedMessageChanged(MessageListItem? value) => _ = Reader.LoadAsync(value);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            // The index only knows account ids; the display names live in the settings.
            var tree = Engine.FolderTreeNames.Apply(await ReadTreeAsync(ct), _settings.Current);
            FolderRoots.Clear();
            // "All accounts" = number of distinct mails (what the unfiltered list shows); a mail in two accounts counts once.
            // Adding up the account counts would count it twice.
            long total;
            try { total = (await _index.SearchAsync(new SearchQuery { Take = 0 }, ct)).TotalCount; }
            catch (Exception ex) when (ex is not OperationCanceledException) { total = tree.Sum(n => n.MessageCount); }
            _accountNames = tree.ToDictionary(n => n.AccountId, n => n.AccountName);
            // hits of grouped accounts name their own account, not the group
            foreach (var a in _settings.Current.Accounts) _accountNames.TryAdd(a.Id, a.DisplayName);
            AllAccounts.CountText = Formatting.Count(total);
            FolderRoots.Add(AllAccounts);
            foreach (var n in tree)
            {
                var item = FolderItem.FromNode(n, true);
                if (item.IsGroup)
                    item.MembersText = L10n.Format("Archive.Members", item.MemberAccountIds.Count) + " " + string.Join(", ", item.MemberAccountIds.Select(id => _accountNames.GetValueOrDefault(id, id)));
                FolderRoots.Add(item);
            }
            SelectedFolder = AllAccounts;
        }
        catch (Exception ex) { ErrorText = L10n.Format("Archive.TreeFailed", ex.Message); }
        await SearchNowAsync();
    }

    /// <summary>Builds the query from search box, filters and the selected folder.</summary>
    public SearchQuery BuildQuery(int skip = 0)
    {
        var text = SearchText.Trim();
        var from = FromFilter.Trim();
        if (from.Length > 0) text = (text + " from:" + (from.Contains(' ') ? $"\"{from}\"" : from)).Trim();
        return new SearchQuery
        {
            Text = text,
            AccountId = UnknownAccount ?? (SelectedFolder.GroupId is null ? SelectedFolder.AccountId : null),
            AccountGroupId = UnknownAccount is null ? SelectedFolder.GroupId : null,
            FolderPath = string.IsNullOrEmpty(SelectedFolder.FolderPath) ? null : SelectedFolder.FolderPath,
            From = DateFrom?.Date is { } f ? new DateTimeOffset(f, TimeZoneInfo.Local.GetUtcOffset(f)) : null,
            To = DateTo?.Date is { } t ? new DateTimeOffset(t.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(t)) : null,
            HasAttachments = OnlyAttachments ? true : null,
            Sort = SearchSort.DateDesc,
            Skip = skip,
            Take = PageSize,
        };
    }

    /// <summary>Debounced (typing) or immediate (filters) search.</summary>
    private void ScheduleSearch(bool debounce)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _ = RunSearchAsync(debounce ? Debounce : TimeSpan.Zero, cts);
    }

    public Task SearchNowAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        return RunSearchAsync(TimeSpan.Zero, cts);
    }

    private async Task RunSearchAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            _ui.Post(() => IsSearching = true);
            var query = BuildQuery();
            var terms = QueryTerms.Extract(query.Text);
            var showLocation = query.AccountId is null; // all accounts or a group: show account and folder per hit
            var unknownAccount = UnknownAccount;
            var scope = ScopeText(query);
            MessageListItem Item(SearchHit h) =>
                new(h, terms, _accountNames.GetValueOrDefault(h.Message.Envelope.AccountId), showLocation);
            var result = await _index.SearchAsync(query, ct);
            ct.ThrowIfCancellationRequested();
            var items = new IncrementalCollection<MessageListItem>(result.TotalCount, async (skip, token) =>
            {
                var page = await _index.SearchAsync(BuildQueryFrom(query, skip), token);
                return page.Hits.Select(Item).ToList();
            }, ct);
            items.AddRange(result.Hits.Select(Item));
            _ui.Post(() =>
            {
                if (ct.IsCancellationRequested) return;
                Reader.HighlightTerms = terms;
                Results = items;
                ResultSummary = L10n.Plural("Archive.Results", result.TotalCount) + " · " + result.Elapsed.TotalMilliseconds.ToString("0", Mailgrove.Localization.Loc.Culture) + " ms"
                    + (scope is null ? "" : " · " + scope)
                    + (unknownAccount is null ? "" : " · " + L10n.Format("Archive.UnknownAccount", unknownAccount));
                ErrorText = null;
                var pending = _pendingSelect;
                _pendingSelect = null;
                SelectedMessage = pending is null ? null : items.FirstOrDefault(pending);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _ui.Post(() => { if (!ct.IsCancellationRequested) ErrorText = L10n.Format("Archive.SearchFailed", ex.Message); });
        }
        finally
        {
            if (!ct.IsCancellationRequested) _ui.Post(() => IsSearching = false);
        }
    }

    /// <summary>
    /// Names what narrows the hit count besides the text (folder, date, attachment filter), so that "7 results" in a folder
    /// is not mistaken for the archive-wide count (the agent and the Outlook pane search everything). Null = no narrowing.
    /// </summary>
    internal string? ScopeText(SearchQuery query)
    {
        var parts = new List<string>();
        if ((query.AccountId is not null || query.AccountGroupId is not null) && UnknownAccount is null)
            parts.Add(L10n.Format("Archive.OnlyIn", SelectedFolder.IsGroup ? L10n.Format("Archive.ScopeGroup", SelectedFolder.Name) : SelectedFolder.IsAccountRoot ? L10n.Format("Archive.ScopeAccount", SelectedFolder.Name) : L10n.Format("Archive.ScopeFolder", SelectedFolder.FolderPath)));
        if (query.From is not null || query.To is not null) parts.Add("Zeitraum gefiltert");
        if (query.HasAttachments == true) parts.Add(L10n.Get("Archive.OnlyWithAttachment"));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static SearchQuery BuildQueryFrom(SearchQuery q, int skip) => q with { Skip = skip };

    /// <summary>
    /// Folder tree: with an index that can group accounts (<see cref="IAccountGrouping"/>, package A2) the assignment from the settings is handed
    /// over first and the grouped tree is read (accounts of one group appear as one account); otherwise the plain tree.
    /// </summary>
    private async Task<IReadOnlyList<FolderNode>> ReadTreeAsync(CancellationToken ct)
    {
        if (_index is IAccountGrouping grouping)
        {
            await grouping.SetAccountGroupsAsync(AccountGroups.Mappings(_settings.Current), ct);
            return await grouping.GetGroupedFolderTreeAsync(ct);
        }
        return await _index.GetFolderTreeAsync(ct);
    }

    /// <summary>The index can group accounts at all (without it the menu entries are disabled with a hint).</summary>
    public bool GroupingAvailable => _index is IAccountGrouping;

    public static string GroupingUnavailableText => L10n.Get("Archive.GroupingUnavailable");

    /// <summary>"Merge with another account…": the accounts or groups the chosen node can be put together with.</summary>
    public IReadOnlyList<FolderItem> MergeCandidates(FolderItem source) =>
        FolderRoots.Where(f => f.AccountId is not null && f.IsAccountRoot && !ReferenceEquals(f, source) && f.AccountId != source.AccountId).ToList();

    /// <summary>Puts <paramref name="source"/> and <paramref name="other"/> (accounts or groups) into one group and reloads the tree.</summary>
    public async Task MergeAsync(FolderItem source, FolderItem other, string? groupName = null)
    {
        var ids = MembersOf(source).Concat(MembersOf(other)).Distinct().ToList();
        var merged = AccountGroups.Merge(_settings.Current, ids, groupName);
        if (ReferenceEquals(merged, _settings.Current)) return;
        await _settings.SaveAsync(merged, CancellationToken.None);
        await InitializeAsync();
    }

    /// <summary>"Dissolve group": every account is on its own again (nothing is deleted or re-archived; the mails stay where they are).</summary>
    public async Task DissolveAsync(FolderItem group)
    {
        var settings = _settings.Current;
        foreach (var id in MembersOf(group)) settings = AccountGroups.Unmerge(settings, id);
        if (ReferenceEquals(settings, _settings.Current)) return;
        await _settings.SaveAsync(settings, CancellationToken.None);
        await InitializeAsync();
    }

    private static IEnumerable<string> MembersOf(FolderItem f) => f.IsGroup ? f.MemberAccountIds : f.AccountId is { } id ? [id] : [];

    public void ClearFilters()
    {
        FromFilter = "";
        DateFrom = null;
        DateTo = null;
        OnlyAttachments = false;
    }
}
