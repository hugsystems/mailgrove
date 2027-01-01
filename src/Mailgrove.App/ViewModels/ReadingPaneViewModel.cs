using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.App.Services;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

public sealed partial class ReadingPaneViewModel : ObservableObject
{
    private readonly IArchiveStore _store;
    private readonly IMessageParser _parser;
    private readonly IOutlookLauncher _launcher;
    private readonly ISearchIndex? _index;
    private CancellationTokenSource? _cts;
    private MessageListItem? _current;

    public ReadingPaneViewModel(IArchiveStore store, IMessageParser parser, IOutlookLauncher launcher, ISearchIndex? index = null)
    {
        _store = store; _parser = parser; _launcher = launcher; _index = index;
    }

    public ObservableCollection<AttachmentItem> Attachments { get; } = [];

    /// <summary>Search words of the current result list; the reading pane highlights them in the mail text.</summary>
    public IReadOnlyList<string> HighlightTerms { get; set; } = [];

    [ObservableProperty] private bool _hasMessage;
    [ObservableProperty] private string _subject = "";
    /// <summary>Subject with <see cref="SnippetMarkers"/> around the search words (same highlight as in the hit list).</summary>
    [ObservableProperty] private string _subjectMarkup = "";
    [ObservableProperty] private string _from = "";
    [ObservableProperty] private string _to = "";
    [ObservableProperty] private string _dateText = "";
    /// <summary>What the email was flagged with in Outlook ("Follow up · due 15 January 2027"); empty: not flagged.</summary>
    [ObservableProperty] private string _flagText = "";
    /// <summary>The categories of the email in Outlook, separated by commas; empty: none.</summary>
    [ObservableProperty] private string _categoriesText = "";
    [ObservableProperty] private string _html = "";
    /// <summary>Incremented per render so the view reloads even when the HTML is identical.</summary>
    [ObservableProperty] private int _renderVersion;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private bool _noticeIsError;
    [ObservableProperty] private bool _hasAttachments;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowRemoteBlockedInfo))] private int _blockedRequests;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowRemoteBlockedInfo))] private bool _remoteContentAllowed;

    /// <summary>No WebView2 runtime (or it failed to start): the pane shows <see cref="PlainText"/> instead of the HTML view (C-01).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowRemoteBlockedInfo))] private bool _textOnly;
    [ObservableProperty] private string _textOnlyNotice = "";
    /// <summary>Plain text of the current mail for the text-only view. Never markup, so nothing in it can load or run.</summary>
    [ObservableProperty] private string _plainText = "";

    /// <summary>Largest text the fallback view shows; longer mails are cut (the original stays exportable).</summary>
    public const int PlainTextLimit = 1_000_000;

    /// <summary>Switches to the text-only view. Called by the view when WebView2 is missing or cannot start.</summary>
    public async Task EnterTextOnlyAsync(string notice)
    {
        TextOnlyNotice = notice;
        TextOnly = true;
        BlockedRequests = 0;
        if (_current is not null) await LoadAsync(_current);   // a mail is already selected: render its text now
    }

    public bool ShowRemoteBlockedInfo => BlockedRequests > 0 && !RemoteContentAllowed && !TextOnly;
    public MessageListItem? Current => _current;

    public async Task LoadAsync(MessageListItem? item)
    {
        _cts?.Cancel();
        _current = item;
        Notice = null;
        ErrorText = null;
        BlockedRequests = 0;
        RemoteContentAllowed = false;
        if (item is null)
        {
            HasMessage = false; Attachments.Clear(); HasAttachments = false; Html = "";
            RenderVersion++;
            return;
        }
        var cts = _cts = new CancellationTokenSource();
        IsLoading = true;
        try { await RenderAsync(item, false, cts.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) { ErrorText = L10n.Format("Reading.ShowFailed", ex.Message); HasMessage = true; } }
        finally { if (!cts.IsCancellationRequested) IsLoading = false; }
    }

    private async Task RenderAsync(MessageListItem item, bool allowRemote, CancellationToken ct)
    {
        var e = item.Message.Envelope;
        ParsedMessage parsed;
        RenderedHtml rendered;
        await using (var s1 = await _store.OpenAsync(item.Sha256, ct))
            parsed = await Task.Run(() => _parser.Parse(s1, e.Format, e), ct);
        await using (var s2 = await _store.OpenAsync(item.Sha256, ct))
            rendered = await Task.Run(() => _parser.RenderSafeHtml(s2, e.Format, allowRemote), ct);
        MailMarks marks;
        await using (var s3 = await _store.OpenAsync(item.Sha256, ct))
            marks = await Task.Run(() => ShownMarks.ReadAsync(item.Sha256, () => s3, e.Format, _parser, _index is null ? null : () => _index, ct, ownsIndex: false), ct);
        ct.ThrowIfCancellationRequested();

        FlagText = MarksText.Flag(marks);
        CategoriesText = string.Join(", ", marks.Categories);
        Subject = string.IsNullOrWhiteSpace(e.Subject) ? L10n.Get("Common.NoSubject") : e.Subject;
        SubjectMarkup = TextHighlighter.Mark(Subject, HighlightTerms);
        From = e.From;
        To = string.Join(", ", e.To);
        DateText = Formatting.LongDate(e.Date);
        Attachments.Clear();
        for (var i = 0; i < parsed.Attachments.Count; i++)
            if (!parsed.Attachments[i].IsInline) Attachments.Add(new AttachmentItem(parsed.Attachments[i], i));
        HasAttachments = Attachments.Count > 0;
        HasMessage = true;
        // The renderer reports what it removed; the InfoBar shows it. (Not shown once the user loaded the content.)
        BlockedRequests = rendered.BlockedRemoteCount;
        Html = rendered.Html;
        PlainText = TextOnly ? BuildPlainText(parsed, rendered.Html) : "";
        RenderVersion++;
    }

    /// <summary>Text body if the mail has one, otherwise the sanitized HTML converted to text; limited to <see cref="PlainTextLimit"/>.</summary>
    internal static string BuildPlainText(ParsedMessage parsed, string safeHtml)
    {
        var text = !string.IsNullOrWhiteSpace(parsed.TextBody) ? parsed.TextBody : HtmlToText(safeHtml);
        return text.Length > PlainTextLimit ? text[..PlainTextLimit] : text;
    }

    private static readonly System.Text.RegularExpressions.Regex DropBlocks =
        new(@"<(script|style|head|title)\b[^>]*>.*?</\1\s*>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly System.Text.RegularExpressions.Regex LineBreaks =
        new(@"<\s*(br|/p|/div|/tr|/li|/h[1-6]|/table|/blockquote)\b[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly System.Text.RegularExpressions.Regex Tags =
        new(@"<[^>]*>", System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly System.Text.RegularExpressions.Regex BlankRuns =
        new(@"(\r?\n[ \t]*){3,}", System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>Very small HTML-to-text: drops script/style blocks, turns block ends into line breaks, removes tags, decodes entities.</summary>
    internal static string HtmlToText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        try
        {
            var t = DropBlocks.Replace(html, "");
            t = LineBreaks.Replace(t, "\n");
            t = Tags.Replace(t, "");
            t = System.Net.WebUtility.HtmlDecode(t);
            t = BlankRuns.Replace(t.Replace("\r\n", "\n"), "\n\n");
            return t.Trim();
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return ""; }
    }

    /// <summary>"Laden": re-render with remote content allowed (explicit user action).</summary>
    public async Task LoadRemoteContentAsync()
    {
        if (_current is null) return;
        RemoteContentAllowed = true;
        var cts = _cts = new CancellationTokenSource();
        try { await RenderAsync(_current, true, cts.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorText = ex.Message; }
    }

    public async Task OpenInOutlookAsync()
    {
        if (_current is null) return;
        try
        {
            await _launcher.OpenAsync(_current.Sha256, CancellationToken.None);
            SetNotice(_launcher.IsClassicOutlookAvailable
                ? L10n.Get("Reading.OpenedInOutlook")
                : L10n.Get("Reading.NoClassic"), false);
        }
        catch (Exception ex) { SetNotice(L10n.Format("Reading.OpenFailed", ex.Message), true); }
    }

    public string SuggestedExportName
    {
        get
        {
            if (_current is null) return "mail";
            var name = string.Concat(_current.Subject.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (name.Length == 0) name = "mail";
            return name.Length > 80 ? name[..80] : name;
        }
    }

    public MessageFormat CurrentFormat => _current?.Message.Envelope.Format ?? MessageFormat.Eml;

    /// <summary>Copies the original .eml/.msg bytes to <paramref name="destination"/>.</summary>
    public async Task ExportRawAsync(Stream destination)
    {
        if (_current is null) return;
        try
        {
            await using var src = await _store.OpenAsync(_current.Sha256, CancellationToken.None);
            await src.CopyToAsync(destination);
            SetNotice(L10n.Get("Reading.Exported"), false);
        }
        catch (Exception ex) { SetNotice(L10n.Format("Reading.ExportFailed", ex.Message), true); }
    }

    public async Task SaveAttachmentAsync(AttachmentItem item, Stream destination)
    {
        if (_current is null) return;
        try
        {
            await using var raw = await _store.OpenAsync(_current.Sha256, CancellationToken.None);
            await _parser.ExtractAttachmentAsync(raw, CurrentFormat, item.Index, destination, CancellationToken.None);
            SetNotice(L10n.Format("Reading.AttachmentSaved", item.FileName), false);
        }
        catch (Exception ex) { SetNotice(L10n.Format("Reading.SaveFailed", ex.Message), true); }
    }

    private void SetNotice(string text, bool isError) { Notice = text; NoticeIsError = isError; }
}

/// <summary>Decision logic for "is a WebView2 runtime installed" without touching the registry or WebView2 (testable).</summary>
public static class WebViewRuntimeCheck
{
    /// <summary>Registry key below <c>SOFTWARE\[WOW6432Node\]Microsoft\EdgeUpdate\Clients</c> of the Evergreen WebView2 runtime.</summary>
    public const string ClientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    /// <summary>True for a real version string. Empty, missing and the "0.0.0.0" placeholder of an uninstalled runtime are not.</summary>
    public static bool IsInstalledVersion(string? pv) =>
        !string.IsNullOrWhiteSpace(pv) && pv.Trim() != "0.0.0.0" && Version.TryParse(pv.Trim(), out _);

    /// <summary>Installed when any registry hive or the WebView2 API reports a real version.</summary>
    public static bool IsAvailable(IEnumerable<string?> registryVersions, Func<string?> apiVersion)
    {
        if (registryVersions.Any(IsInstalledVersion)) return true;
        try { return IsInstalledVersion(apiVersion()); }
        catch { return false; }   // WebView2RuntimeNotFoundException, COMException, ...
    }
}
