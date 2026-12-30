using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    internal enum PaneStatus { Idle, Busy, Ready, Error }

    /// <summary>What the view shows. A new instance per change, never mutated, so the view may keep it.</summary>
    internal sealed class PaneState
    {
        public PaneStatus Status { get; set; }
        public string Query { get; set; } = "";
        public IReadOnlyList<ArchiveHit> Hits { get; set; } = new ArchiveHit[0];
        public long Total { get; set; }
        /// <summary>Time the agent measured for the search itself.</summary>
        public long ElapsedMs { get; set; }
        /// <summary>German text for the status line (count and duration, hint, or the error).</summary>
        public string Message { get; set; } = "";
        public ArchiveErrorKind? ErrorKind { get; set; }
    }

    /// <summary>
    /// InOutlook: the mail is selected in Outlook (verified); Outlook's own reading pane shows it (U1).
    /// InOutlookWindow: it could not be selected in the current view, so it was opened in its own Outlook window.
    /// OutlookFailed: Outlook could not show it at all.
    /// </summary>
    internal enum PreviewStatus { None, Loading, Ready, Error, InOutlook, InOutlookWindow, OutlookFailed }

    /// <summary>What the reading preview shows (new instance per change).</summary>
    internal sealed class PreviewState
    {
        public PreviewStatus Status { get; set; }
        public ArchiveHit? Hit { get; set; }
        public MailPreview? Preview { get; set; }
        /// <summary>German text for the error state.</summary>
        public string Message { get; set; } = "";
        public ArchiveErrorKind? ErrorKind { get; set; }
    }

    internal enum PeriodChoice { Any, Last7Days, Last30Days, Last12Months, ThisYear }

    internal interface IScheduler
    {
        /// <summary>Runs <paramref name="action"/> once after the delay on any thread; disposing cancels it.</summary>
        IDisposable Schedule(TimeSpan delay, Action action);
    }

    internal interface IUiPost { void Post(Action action); }

    internal sealed class TimerScheduler : IScheduler
    {
        public IDisposable Schedule(TimeSpan delay, Action action)
        {
            Timer? timer = null;
            timer = new Timer(_ => { try { action(); } finally { timer?.Dispose(); } }, null, delay, Timeout.InfiniteTimeSpan);
            return timer;
        }
    }

    internal sealed class SynchronizationContextPost : IUiPost
    {
        private readonly SynchronizationContext _context;
        public SynchronizationContextPost(SynchronizationContext context) { _context = context; }
        public void Post(Action action) { _context.Post(_ => action(), null); }
    }

    /// <summary>
    /// The logic of the search pane, without any control: debounce, cancellation of the running search on new input, filters,
    /// result state. The search itself runs in a child process (<see cref="IArchiveClient"/>) on a pool thread; the state
    /// goes back to the UI thread through <see cref="IUiPost"/>. Nothing here touches Outlook.
    /// </summary>
    internal sealed class SearchPaneModel : IDisposable
    {
        /// <summary>Typing pause before a search starts (brief A1: 250 to 300 ms).</summary>
        public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);
        /// <summary>Pause after a selection change before the preview is fetched (arrow keys through the list must not start a process per row).</summary>
        public static readonly TimeSpan PreviewDelay = TimeSpan.FromMilliseconds(150);
        public const int HitLimit = 200;
        private const int PreviewCacheSize = 12;

        private readonly IArchiveClient _client;
        private readonly IUiPost _ui;
        private readonly IScheduler _scheduler;
        private readonly Func<DateTime> _today;
        private readonly IAddinLog _log;
        private readonly IOutlookJump? _jump;
        private readonly object _gate = new object();
        private IDisposable? _pending;
        private CancellationTokenSource? _running;
        private int _generation;
        private bool _disposed;
        private bool _accountsRequested;

        /// <param name="jump">Selects a hit in Outlook when the mail still exists there (null: the pane always shows the archive preview).</param>
        public SearchPaneModel(IArchiveClient client, IUiPost ui, IScheduler scheduler, Func<DateTime> today, IAddinLog log, IOutlookJump? jump = null)
        {
            _client = client; _ui = ui; _scheduler = scheduler; _today = today; _log = log; _jump = jump;
            State = new PaneState { Status = PaneStatus.Idle, Message = IdleHint };
        }

        public static string IdleHint { get { return AddinTexts.IdleTitle; } }

        /// <summary>The door to Outlook's explorer (null without Outlook, e.g. in tests).</summary>
        public IOutlookJump? Jump { get { return _jump; } }

        /// <summary>Raised on the UI thread.</summary>
        public event Action<PaneState>? StateChanged;
        /// <summary>Raised on the UI thread when the reading preview changes (loading, ready, error, none).</summary>
        public event Action<PreviewState>? PreviewChanged;
        /// <summary>Raised on the UI thread when the account list has arrived.</summary>
        public event Action<IReadOnlyList<ArchiveAccount>>? AccountsLoaded;

        public PaneState State { get; private set; }
        public string Query { get; private set; } = "";
        public string? AccountId { get; private set; }
        public PeriodChoice Period { get; private set; }
        public bool AttachmentsOnly { get; private set; }
        public PreviewState Preview { get; private set; } = new PreviewState();

        /// <summary>Typing: search after the debounce time. <paramref name="immediate"/> (Enter, button, link): at once.</summary>
        public void SetQuery(string? text, bool immediate)
        {
            Query = text ?? "";
            Trigger(immediate);
        }

        public void SetAccount(string? accountId) { AccountId = string.IsNullOrEmpty(accountId) ? null : accountId; Trigger(true); }

        public void SetPeriod(PeriodChoice period) { Period = period; Trigger(true); }

        /// <summary>Filter chip "With attachment": adds <c>has:attachment</c> to the query the agent gets.</summary>
        public void SetAttachmentsOnly(bool on) { AttachmentsOnly = on; Trigger(true); }

        public void Refresh() { Trigger(true); }

        private void Trigger(bool immediate)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _pending?.Dispose();
                _pending = null;
                CancelRunning();
                _generation++;
                var generation = _generation;
                if (string.IsNullOrWhiteSpace(Query))
                {
                    Publish(new PaneState { Status = PaneStatus.Idle, Query = Query, Message = IdleHint });
                    return;
                }
                Publish(new PaneState { Status = PaneStatus.Busy, Query = Query, Message = Loc.Addin("Pane.Searching"), Hits = State.Hits, Total = State.Total });
                var request = BuildRequest();
                if (immediate) Start(request, generation);
                else _pending = _scheduler.Schedule(Debounce, () => { lock (_gate) { if (generation == _generation && !_disposed) Start(request, generation); } });
            }
        }

        internal SearchRequest BuildRequest()
        {
            var today = _today().Date;
            DateTime? from = null;
            switch (Period)
            {
                case PeriodChoice.Last7Days: from = today.AddDays(-7); break;
                case PeriodChoice.Last30Days: from = today.AddDays(-30); break;
                case PeriodChoice.Last12Months: from = today.AddYears(-1); break;
                case PeriodChoice.ThisYear: from = new DateTime(today.Year, 1, 1); break;
            }
            var text = Query.Trim() + (AttachmentsOnly ? " has:attachment" : "");
            return new SearchRequest { Text = text, AccountId = AccountId, FromDay = from, Limit = HitLimit };
        }

        private void CancelRunning()
        {
            var running = _running;
            _running = null;
            if (running != null) { try { running.Cancel(); } catch (Exception) { } }
        }

        // Called with _gate held.
        private void Start(SearchRequest request, int generation)
        {
            var cts = new CancellationTokenSource();
            _running = cts;
            var query = request.Text;
            var started = DateTime.UtcNow;
            Task.Run(async () =>
            {
                PaneState result;
                try
                {
                    var response = await _client.SearchAsync(request, cts.Token).ConfigureAwait(false);
                    result = new PaneState
                    {
                        Status = PaneStatus.Ready, Query = query, Hits = response.Hits, Total = response.Total, ElapsedMs = response.ElapsedMs,
                        Message = Summary(response, (long)(DateTime.UtcNow - started).TotalMilliseconds),
                    };
                }
                catch (OperationCanceledException) { return; }
                catch (ArchiveException ex)
                {
                    result = new PaneState { Status = PaneStatus.Error, Query = query, Message = ex.Message, ErrorKind = ex.Kind };
                }
                catch (Exception ex)
                {
                    _log.Error("Search failed", ex);
                    result = new PaneState { Status = PaneStatus.Error, Query = query, Message = Loc.AddinFormat("Pane.SearchFailed", ex.Message), ErrorKind = ArchiveErrorKind.Failed };
                }
                lock (_gate)
                {
                    if (generation != _generation || cts.IsCancellationRequested || _disposed) return;   // a newer search owns the screen
                    if (ReferenceEquals(_running, cts)) _running = null;
                    Publish(result);
                }
            });
        }

        internal static string Summary(SearchResponse r, long roundTripMs)
        {
            var count = r.Total == 1 ? Loc.Addin("Pane.OneHit") : Loc.AddinFormat("Pane.Hits", r.Total.ToString("N0", Loc.Culture));
            var text = count + " · " + (r.ElapsedMs > 0 ? r.ElapsedMs : roundTripMs).ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms";
            if (r.Total > r.Hits.Count) text += " · " + Loc.AddinFormat("Pane.Newest", r.Hits.Count);
            if (!string.IsNullOrEmpty(r.Note)) text += " · " + r.Note;
            return text;
        }

        /// <summary>Shows a message (opening a mail, a problem while opening) without touching the hits.</summary>
        public void ReportInfo(string message, bool error)
        {
            lock (_gate)
            {
                if (_disposed) return;
                var s = State;
                Publish(new PaneState
                {
                    Status = error ? PaneStatus.Error : s.Status == PaneStatus.Busy ? PaneStatus.Ready : s.Status, Query = s.Query, Hits = s.Hits, Total = s.Total,
                    ElapsedMs = s.ElapsedMs, Message = message, ErrorKind = error ? ArchiveErrorKind.Failed : (ArchiveErrorKind?)null,
                });
            }
        }

        /// <summary>Loads the account list once (for the account filter). Failures only leave the filter with "All accounts".</summary>
        public void LoadAccountsOnce()
        {
            lock (_gate)
            {
                if (_accountsRequested || _disposed) return;
                _accountsRequested = true;
            }
            Task.Run(async () =>
            {
                try
                {
                    using (var cts = new CancellationTokenSource(AgentArchiveClient.SearchTimeout))
                    {
                        var accounts = await _client.AccountsAsync(cts.Token).ConfigureAwait(false);
                        _jump?.SetAccounts(accounts);
                        _ui.Post(() => { if (!_disposed) AccountsLoaded?.Invoke(accounts); });
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn("Account list not loaded: " + ex.Message);
                    lock (_gate) _accountsRequested = false;   // try again the next time the pane is opened
                }
            });
        }

        // ---- reading preview of the selected hit ----
        private readonly Dictionary<string, MailPreview> _previewCache = new Dictionary<string, MailPreview>(StringComparer.Ordinal);
        private IDisposable? _previewPending;
        private CancellationTokenSource? _previewRunning;
        private int _previewGeneration;

        /// <summary>The selection changed (null = nothing selected): load that mail's preview after a short pause, cancelling the previous one.</summary>
        public void SelectHit(ArchiveHit? hit)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _previewPending?.Dispose(); _previewPending = null;
                var running = _previewRunning; _previewRunning = null;
                if (running != null) { try { running.Cancel(); } catch (Exception) { } }
                var generation = ++_previewGeneration;
                if (hit == null || string.IsNullOrEmpty(hit.Sha256)) { PublishPreview(new PreviewState { Status = PreviewStatus.None }); return; }
                if (_jump == null) _log.Info("Preview: no Outlook jump in this pane, showing the archive preview.");
                if (_jump != null)
                {
                    // Outlook first: a mail that is still in Outlook is selected there (Outlook's reading pane shows it), otherwise the archive preview.
                    // Outlook objects belong to the UI thread; the pause keeps arrow keys through the list from jumping on every row.
                    PublishPreview(new PreviewState { Status = PreviewStatus.Loading, Hit = hit });
                    _previewPending = _scheduler.Schedule(PreviewDelay, () => { lock (_gate) { if (generation != _previewGeneration || _disposed) return; } _ui.Post(() => JumpOrPreview(hit, generation)); });
                    return;
                }
                if (_previewCache.TryGetValue(hit.Sha256, out var cached))
                {
                    PublishPreview(new PreviewState { Status = PreviewStatus.Ready, Hit = hit, Preview = cached });
                    return;
                }
                PublishPreview(new PreviewState { Status = PreviewStatus.Loading, Hit = hit });
                _previewPending = _scheduler.Schedule(PreviewDelay, () => { lock (_gate) { if (generation == _previewGeneration && !_disposed) StartPreview(hit, generation); } });
            }
        }

        /// <summary>UI thread. Selects the hit in Outlook if it is there, else shows (or loads) the archive preview.</summary>
        private void JumpOrPreview(ArchiveHit hit, int generation)
        {
            try { if (_jump != null) { _jump.Show(hit, result => OnJumpDone(hit, generation, result)); return; } }
            catch (Exception ex) { _log.Warn("Jump failed: " + ex.GetType().Name); }
            OnJumpDone(hit, generation, JumpResult.NotInOutlook);
        }

        /// <summary>UI thread, possibly a moment after <see cref="JumpOrPreview"/> (Outlook needs time to switch folders). Only a verified selection says "in Outlook".</summary>
        private void OnJumpDone(ArchiveHit hit, int generation, JumpResult result)
        {
            lock (_gate)
            {
                if (generation != _previewGeneration || _disposed) return;
                if (result == JumpResult.Selected) { PublishPreview(new PreviewState { Status = PreviewStatus.InOutlook, Hit = hit }); return; }
                if (result == JumpResult.OpenedWindow) { PublishPreview(new PreviewState { Status = PreviewStatus.InOutlookWindow, Hit = hit }); return; }
                if (result == JumpResult.Failed) { PublishPreview(new PreviewState { Status = PreviewStatus.OutlookFailed, Hit = hit }); return; }
                if (_previewCache.TryGetValue(hit.Sha256, out var cached)) { PublishPreview(new PreviewState { Status = PreviewStatus.Ready, Hit = hit, Preview = cached }); return; }
                StartPreview(hit, generation);
            }
        }

        // Called with _gate held.
        private void StartPreview(ArchiveHit hit, int generation)
        {
            var cts = new CancellationTokenSource();
            _previewRunning = cts;
            Task.Run(async () =>
            {
                PreviewState result;
                try
                {
                    var preview = await _client.PreviewAsync(hit.Sha256, cts.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_previewCache.Count >= PreviewCacheSize) _previewCache.Clear();
                        _previewCache[hit.Sha256] = preview;
                    }
                    result = new PreviewState { Status = PreviewStatus.Ready, Hit = hit, Preview = preview };
                }
                catch (OperationCanceledException) { return; }
                catch (ArchiveException ex) { result = new PreviewState { Status = PreviewStatus.Error, Hit = hit, Message = ex.Message, ErrorKind = ex.Kind }; }
                catch (Exception ex)
                {
                    _log.Error("Preview failed", ex);
                    result = new PreviewState { Status = PreviewStatus.Error, Hit = hit, Message = Loc.AddinFormat("Pane.PreviewFailed", ex.Message), ErrorKind = ArchiveErrorKind.Failed };
                }
                lock (_gate)
                {
                    if (generation != _previewGeneration || cts.IsCancellationRequested || _disposed) return;
                    if (ReferenceEquals(_previewRunning, cts)) _previewRunning = null;
                    PublishPreview(result);
                }
            });
        }

        private void PublishPreview(PreviewState state)
        {
            Preview = state;
            _ui.Post(() => { if (!_disposed) PreviewChanged?.Invoke(state); });
        }

        private void Publish(PaneState state)
        {
            State = state;
            _ui.Post(() => { if (!_disposed) StateChanged?.Invoke(state); });   // posts keep their order: the last state wins
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _pending?.Dispose();
                CancelRunning();
                _previewPending?.Dispose();
                var preview = _previewRunning; _previewRunning = null;
                if (preview != null) { try { preview.Cancel(); } catch (Exception) { } }
            }
        }
    }
}
