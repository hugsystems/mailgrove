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

    private readonly ICredentialStore? _credentials;

    public ArchiveViewModel(ISearchIndex index, ReadingPaneViewModel reader, Services.ISettingsService settings, ICredentialStore? credentials = null)
    {
        _index = index;
        _settings = settings;
        _credentials = credentials;
        Reader = reader;
        _selectedFolder = AllAccounts;
        _isAddressView = IsAddressSetting(settings.Current);
    }

    private static bool IsAddressSetting(AppSettings s) => string.Equals(s.Ui.ArchiveView, "addresses", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder tree shows one node per e-mail address (true) or one node per account/source (false). The choice is remembered in the settings
    /// (<c>ui.archiveView</c>). In the address view the same mail from two sources is listed and counted once; the archive is not changed.
    /// </summary>
    public bool IsAddressView
    {
        get => _isAddressView;
        private set { if (SetProperty(ref _isAddressView, value)) { OnPropertyChanged(nameof(IsSourcesView)); OnPropertyChanged(nameof(ViewSummary)); } }
    }
    private bool _isAddressView;

    public bool IsSourcesView => !IsAddressView;

    /// <summary>The switch above the tree: "Sources" or "Addresses". Saves the choice and builds the tree again.</summary>
    public async Task SetAddressViewAsync(bool addresses)
    {
        var current = _settings.Current;
        var value = addresses ? "addresses" : "sources";
        if (!string.Equals(current.Ui.ArchiveView, value, StringComparison.OrdinalIgnoreCase))
            await _settings.SaveAsync(current with { Ui = current.Ui with { ArchiveView = value } }, CancellationToken.None);
        IsAddressView = addresses;
        SelectedFolder = AllAccounts;
        await InitializeAsync();
    }

    public string ViewSummary => IsAddressView ? L10n.Get("Archive.ViewAddresses") : L10n.Get("Archive.ViewSources");

    private string? UserNameOf(AccountSettings a) =>
        a.Kind == SourceKind.Imap && !string.IsNullOrWhiteSpace(a.CredentialTarget) ? _credentials?.Read(a.CredentialTarget!)?.User : null;

    public ReadingPaneViewModel Reader { get; }
    public ObservableCollection<FolderItem> FolderRoots { get; } = [];
    /// <summary>The "All accounts" node. SelectedFolder is never null, so tree selection and list scope always agree.</summary>
    /// <summary>Number of different emails in the archive (what "All accounts" shows); 0 until the tree was read.</summary>
    public long TotalMails { get; private set; }

    public FolderItem AllAccounts { get; } = new() { Name = L10n.Get("Archive.AllAccounts"), AccountId = null, Glyph = "\uE774" };
    private Dictionary<string, string> _accountNames = new();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private FolderItem _selectedFolder = null!;
    [ObservableProperty] private IncrementalCollection<MessageListItem>? _results;
    [ObservableProperty] private string _resultSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowNoResults))] private bool _isSearching;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowNoResults))] private string? _errorText;
    [ObservableProperty] private MessageListItem? _selectedMessage;

    partial void OnSearchTextChanged(string value) => ScheduleSearch(true);
    private bool _revertingContainer;

    partial void OnSelectedFolderChanged(FolderItem value)
    {
        // "Imports" only holds the imports: it is no scope, so the selection goes back.
        if (value.IsContainer && !_revertingContainer && _previousFolder is { } back)
        {
            _revertingContainer = true;
            try { SelectedFolder = back; } finally { _revertingContainer = false; }
            return;
        }
        if (!value.IsContainer) _previousFolder = value;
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

    private FolderItem? _previousFolder;   // set in InitializeAsync; the "All accounts" node until then

    /// <summary>Top-level nodes, and the imports inside the "Imports" container.</summary>
    private IEnumerable<FolderItem> AllRoots => FolderRoots.SelectMany(f => f.IsContainer ? f.Children : f.IsAddress ? f.Children.Prepend(f) : [f]);

    private FolderItem? FindAccountRoot(string account) =>
        AllRoots.FirstOrDefault(f => f.IsAccountRoot && string.Equals(f.AccountId, account, StringComparison.OrdinalIgnoreCase))
        ?? AllRoots.FirstOrDefault(f => f.IsGroup && f.MemberAccountIds.Any(m => string.Equals(m, account, StringComparison.OrdinalIgnoreCase)))
        ?? AllRoots.FirstOrDefault(f => f.IsAccountRoot && string.Equals(f.Name, account, StringComparison.OrdinalIgnoreCase));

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
            var settings = _settings.Current;
            IsAddressView = IsAddressSetting(settings);
            _previousFolder ??= AllAccounts;
            var tree = Engine.FolderTreeNames.Apply(await ReadTreeAsync(ct), settings);
            FolderRoots.Clear();
            // "All accounts" = number of distinct mails (what the unfiltered list shows); a mail in two accounts counts once.
            // Adding up the account counts would count it twice. In the address view a mail from two sources counts once as well.
            long total;
            try { total = (await _index.SearchAsync(new SearchQuery { Take = 0, CollapseDuplicates = IsAddressView }, ct)).TotalCount; }
            catch (Exception ex) when (ex is not OperationCanceledException) { total = tree.Sum(n => n.MessageCount); }
            _accountNames = tree.ToDictionary(n => n.AccountId, n => n.AccountName);
            // hits of grouped accounts name their own account, not the group
            foreach (var a in settings.Accounts) _accountNames.TryAdd(a.Id, a.DisplayName);
            foreach (var i in settings.Imports) _accountNames.TryAdd(i.Id, Engine.FolderTreeNames.ImportName(i));
            AllAccounts.CountText = Formatting.Count(total);
            TotalMails = total;
            FolderRoots.Add(AllAccounts);
            var roots = new List<FolderItem>();
            foreach (var n in tree)
            {
                var item = FolderItem.FromNode(n, true);
                if (item.IsGroup && item.MemberAccountIds.Count > 1)
                    item.MembersText = L10n.Format("Archive.Members", item.MemberAccountIds.Count) + " " + string.Join(", ", item.MemberAccountIds.Select(id => _accountNames.GetValueOrDefault(id, id)));
                roots.Add(item);
            }
            if (IsAddressView)
            {
                // "Other sources" (no address) goes last.
                foreach (var r in roots.Where(r => r.GroupId != AddressGroups.OtherId)) FolderRoots.Add(r);
                foreach (var r in roots.Where(r => r.GroupId == AddressGroups.OtherId)) FolderRoots.Add(r);
            }
            else
            {
                // Sources view: the imports (PST files imported once) sit together under "Imports", not among the accounts.
                var importIds = settings.Imports.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var r in roots.Where(r => r.AccountId is null || !importIds.Contains(r.AccountId))) FolderRoots.Add(r);
                var imports = roots.Where(r => r.AccountId is not null && importIds.Contains(r.AccountId)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (imports.Count > 0)
                {
                    var container = new FolderItem { Name = L10n.Get("Archive.Imports"), Glyph = "\uE8B7", IsContainer = true, CountText = Formatting.Count(imports.Sum(i => ParseCount(i))) };
                    foreach (var i in imports) container.Children.Add(i);
                    FolderRoots.Add(container);
                }
            }
            _previousFolder = AllAccounts;
            SelectedFolder = AllAccounts;
        }
        catch (Exception ex) { ErrorText = L10n.Format("Archive.TreeFailed", ex.Message); }
        await SearchNowAsync();
    }

    private static long ParseCount(FolderItem f) => long.TryParse(new string(f.CountText.Where(char.IsDigit).ToArray()), out var n) ? n : 0;

    /// <summary>Builds the query from search box, filters and the selected folder.</summary>
    public SearchQuery BuildQuery(int skip = 0)
    {
        // Every filter (sender, dates, attachment, folder ...) is an operator in the text: the advanced search panel writes them there.
        return new SearchQuery
        {
            Text = SearchText.Trim(),
            AccountId = UnknownAccount ?? (SelectedFolder.GroupId is null ? SelectedFolder.AccountId : null),
            AccountGroupId = UnknownAccount is null ? SelectedFolder.GroupId : null,
            FolderPath = string.IsNullOrEmpty(SelectedFolder.FolderPath) ? null : SelectedFolder.FolderPath,
            CollapseDuplicates = IsAddressView,
            Sort = SearchSort.DateDesc,
            Skip = skip,
            Take = PageSize,
        };
    }

    /// <summary>Debounced (typing) or immediate (filters) search.</summary>
    private void ScheduleSearch(bool debounce) => _ = RunSearchAsync(debounce ? Debounce : TimeSpan.Zero, NextSearch());

    public Task SearchNowAsync() => RunSearchAsync(TimeSpan.Zero, NextSearch());

    /// <summary>Cancels the search under way. Its "nothing found" hint goes at once: it says nothing about the new search.</summary>
    private CancellationTokenSource NextSearch()
    {
        _searchCts?.Cancel();
        _ui.Post(() => NoResults = null);
        return _searchCts = new CancellationTokenSource();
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
            var hint = NoResultsHintFor(query, unknownAccount, scope);
            MessageListItem Item(SearchHit h) =>
                new(h, terms, _accountNames.GetValueOrDefault(h.Message.Envelope.AccountId), showLocation);
            var result = await _index.SearchAsync(query, ct);
            var archiveChanged = Engine.ArchiveChangeNotice.Read(_settings.Current.LocalDataDir) is not null;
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
                    + (archiveChanged ? " · " + L10n.Get("Archive.MaybeOldArchive") : "")
                    + (unknownAccount is null ? "" : " · " + L10n.Format("Archive.UnknownAccount", unknownAccount));
                ErrorText = SearchOperators.InvalidDates(query.Text) is { Count: > 0 } bad ? Mailgrove.Localization.Loc.Format("Search.BadDate", bad[0]) : null;
                NoResults = result.TotalCount == 0 ? hint : null;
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
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    // ---- Hint in the results list when a search finds nothing

    /// <summary>What the button of the hint does. AllAccounts keeps the text of the search box, ResetFilters keeps only its words.</summary>
    private enum Widen { Nothing, AllAccounts, ResetFilters }

    private sealed record NoResultsHint(string Text, Widen Widen);

    private NoResultsHint? _noResults;
    private NoResultsHint? NoResults
    {
        get => _noResults;
        set
        {
            if (!SetProperty(ref _noResults, value)) return;
            OnPropertyChanged(nameof(NoResultsText));
            OnPropertyChanged(nameof(NoResultsAction));
            OnPropertyChanged(nameof(ShowNoResults));   // last: the page announces the texts above
        }
    }

    /// <summary>A finished search found nothing. Not while a search runs and not next to an error (a failed search, a date that is no date).</summary>
    public bool ShowNoResults => NoResults is not null && !IsSearching && string.IsNullOrEmpty(ErrorText);

    public string NoResultsTitle => L10n.Get("Archive.NoResults");
    /// <summary>What narrows the search, or advice for the words when nothing does.</summary>
    public string NoResultsText => NoResults?.Text ?? "";
    /// <summary>Label of the button that widens the search; empty when nothing narrows it.</summary>
    public string NoResultsAction => NoResults?.Widen switch
    {
        Widen.AllAccounts => L10n.Get("Archive.NoResultsAllAccounts"),
        Widen.ResetFilters => L10n.Get("Archive.NoResultsReset"),
        _ => "",
    };
    /// <summary>The hint as one sentence for the screen reader.</summary>
    public string NoResultsAnnouncement => NoResults is null ? "" : NoResultsTitle + ". " + NoResultsText;

    /// <summary>The hint for a query in case it finds nothing. Null when nothing was searched for: an empty list then means an empty archive.</summary>
    private static NoResultsHint? NoResultsHintFor(SearchQuery query, string? unknownAccount, string? scope)
    {
        var fields = AdvancedSearchFields.Parse(query.Text);
        if (unknownAccount is not null) return new(L10n.Format("Archive.UnknownAccount", unknownAccount) + ".", Widen.AllAccounts);
        if (fields.IsEmpty) return null;
        var hasFilters = !(fields with { Words = "", ExactPhrase = false }).IsEmpty;
        if (hasFilters) return new(scope is null ? L10n.Get("Archive.NoResultsFilters") : L10n.Format("Archive.NoResultsFiltersScope", scope), Widen.ResetFilters);
        return scope is null ? new(L10n.Get("Archive.NoResultsWords"), Widen.Nothing) : new(L10n.Format("Archive.NoResultsScope", scope), Widen.AllAccounts);
    }

    /// <summary>The button of the hint: searches all accounts again, without the filters if there were any. The words always stay.</summary>
    public async Task WidenSearchAsync()
    {
        if (NoResults is not { Widen: not Widen.Nothing } hint) return;
        UnknownAccount = null;   // a folder change clears it too, but SelectedFolder may stay the same
        SelectedFolder = AllAccounts;
        if (hint.Widen == Widen.ResetFilters)
        {
            var fields = ReadFields();
            SearchText = new AdvancedSearchFields { Words = fields.Words, ExactPhrase = fields.ExactPhrase }.ToQueryText();
        }
        await SearchNowAsync();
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
            var settings = _settings.Current;
            // Sources: only the manual groups. Addresses: one group per address (manual groups still win).
            var mappings = IsAddressView
                ? AddressGroups.Mappings(settings, Mailgrove.Localization.Loc.Get("Addr.OtherSources"), UserNameOf)
                : AccountGroups.Mappings(settings);
            await grouping.SetAccountGroupsAsync(mappings, ct);
            if (!IsAddressView) return await grouping.GetGroupedFolderTreeAsync(false, ct);

            // U6: an address holds all its sources, each with its own folders: the IMAP account, the Outlook store and every import. The index
            // only supplies the counts of the addresses; the folders are the plain per-source trees (nothing is merged into the IMAP folders).
            var hasManualGroup = settings.Accounts.Any(a => !string.IsNullOrWhiteSpace(a.AccountGroupId)) || settings.Imports.Any(i => !string.IsNullOrWhiteSpace(i.AccountGroupId));
            var roots = hasManualGroup ? await grouping.GetGroupedFolderTreeAsync(true, ct) : await grouping.GetGroupTotalsAsync(true, ct);
            var plain = Engine.FolderTreeNames.Apply(await _index.GetFolderTreeAsync(ct), settings).ToDictionary(n => n.AccountId, StringComparer.Ordinal);
            var importIds = settings.Imports.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            return roots.Select(r =>
            {
                if (!r.AccountId.StartsWith("addr:", StringComparison.Ordinal)) return r;
                var sources = (r.MemberAccountIds ?? []).Where(plain.ContainsKey).Select(id => plain[id])
                    .OrderBy(n => importIds.Contains(n.AccountId) ? 1 : 0).ThenBy(n => n.AccountName, StringComparer.OrdinalIgnoreCase).ToList();
                return r with { Children = sources };
            }).ToList();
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

    /// <summary>A link or a new start begins with a clean search box (the filters are operators in its text).</summary>
    public void ClearFilters() => SearchText = "";

    // ---- U6: advanced search. The panel and the search box say the same thing: the fields are written into the box as operators.

    /// <summary>The search box read back into the fields of the panel.</summary>
    public AdvancedSearchFields ReadFields() => AdvancedSearchFields.Parse(SearchText);

    /// <summary>Writes the fields as text into the search box (the search starts) and, if given, narrows the search to that account, address or import.</summary>
    public void ApplyFields(AdvancedSearchFields fields, FolderItem? scope)
    {
        if (scope is not null && !ReferenceEquals(scope, SelectedFolder)) SelectedFolder = scope;
        SearchText = fields.ToQueryText();
    }

    /// <summary>
    /// The nodes the panel offers as "Account / address": all accounts, then every address, account and import of the tree. An import or
    /// account below an address is indented by the caller (<see cref="ScopeDepth"/>).
    /// </summary>
    public IReadOnlyList<FolderItem> ScopeChoices()
    {
        var result = new List<FolderItem> { AllAccounts };
        foreach (var root in FolderRoots.Where(r => !ReferenceEquals(r, AllAccounts)))
        {
            if (!root.IsContainer) result.Add(root);
            foreach (var child in root.Children.Where(c => c.IsAccountRoot)) result.Add(child);
        }
        return result;
    }

    /// <summary>0 for a top-level node, 1 for an account or import below an address or the "Imports" node.</summary>
    public int ScopeDepth(FolderItem node) => FolderRoots.Contains(node) ? 0 : 1;

    /// <summary>Folder paths below a node (the account, address or import), for the folder suggestions of the panel.</summary>
    public IReadOnlyList<string> FolderSuggestions(FolderItem scope)
    {
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(FolderItem n) { foreach (var c in n.Children) { if (c.FolderPath.Length > 0) paths.Add(c.FolderPath); Walk(c); } }
        if (ReferenceEquals(scope, AllAccounts)) { foreach (var r in FolderRoots) Walk(r); }
        else Walk(scope);
        return paths.ToList();
    }
}
