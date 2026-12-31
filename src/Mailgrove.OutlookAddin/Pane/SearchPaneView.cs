using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// The content of the "Mailgrove" task pane, meant to pass for a part of Outlook: search box (live, debounced), filters (account, period,
    /// with attachment), the hits like Outlook's message list and below a splitter the reading preview of the selected mail. What says Mailgrove:
    /// the logo beside the search box, always at the same place, and the green of the accent. The name stands in the
    /// title of the pane, which Outlook draws. No Outlook object is touched here; everything goes through <see cref="SearchPaneModel"/> and <see cref="IPaneActions"/>.
    /// </summary>
    internal sealed partial class SearchPaneView : UserControl
    {
        private readonly SearchPaneModel _model;
        private readonly IPaneActions _actions;
        private readonly Func<string?> _saveDialog;
        private readonly Func<PaneTheme>? _themeProvider;
        private readonly IThemeWatch? _themeWatch;
        private PaneTheme _theme;
        private readonly Font _baseFont = PaneFonts.Pick(9f, FontStyle.Regular);
        private readonly Font _searchFont = PaneFonts.Pick(10f, FontStyle.Regular);

        private readonly Panel _searchFrame = new Panel();
        private readonly SearchBox _text = new SearchBox();
        private readonly FilterDropdown _account = new FilterDropdown();
        private readonly FilterDropdown _period = new FilterDropdown();
        private readonly ChipToggle _attachments = new ChipToggle();
        private readonly FlowLayoutPanel _chips = new FlowLayoutPanel();
        private readonly Panel _statusRow = new Panel();
        private readonly Label _status = new Label();
        private readonly Label _note = new Label();
        // Original design (v1.0): "Open in Mailgrove" is a quiet accent link at the right end of the status line.
        private readonly LinkLabel _openLink = new LinkLabel();
        private readonly SplitContainer _split = new SplitContainer();
        private readonly HitList _list = new HitList();
        private readonly EmptyState _empty = new EmptyState();
        private readonly PreviewPanel _preview = new PreviewPanel();
        private readonly ContextMenuStrip _menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem _miOpen = new ToolStripMenuItem(Loc.Addin("Menu.Open"));
        private readonly ToolStripMenuItem _miApp = new ToolStripMenuItem(Loc.Addin("Menu.ShowInApp"));
        private readonly ToolStripMenuItem _miSave = new ToolStripMenuItem(Loc.Addin("Menu.SaveAs"));
        private readonly Dictionary<string, string> _accountNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private Rectangle _clearRect;
        private readonly MailgroveMark _mark = new MailgroveMark();
        private bool _suppress;
        private bool _suppressSelection;
        private bool _focusSearchOnShow;
        private bool _splitting;
        private const double DefaultSplitRatio = 0.52;
        private double _splitRatio = DefaultSplitRatio;
        // The ratio is remembered only when the user really drags the splitter (mouse down on it, move, up), never for automatic moves.
        private bool _splitMouseDown;
        private bool _splitDragged;
        private bool _showOpen;
        private string _stateError = "";
        private IReadOnlyList<ArchiveHit> _shown = new ArchiveHit[0];

        /// <param name="saveDialog">Asks for the target file (null = cancelled); replaceable so that tests need no dialog.</param>
        /// <param name="themeProvider">Reads the current Office / Windows theme again when the pane is shown (null: the theme given stays).</param>
        /// <param name="themeWatch">Reports theme changes while the pane is open; belongs to the view, which disposes it.</param>
        public SearchPaneView(SearchPaneModel model, IPaneActions actions, PaneTheme theme, Func<string?>? saveDialog = null, Func<PaneTheme>? themeProvider = null,
            IThemeWatch? themeWatch = null)
        {
            _model = model; _actions = actions; _theme = theme; _saveDialog = saveDialog ?? (() => null); _themeProvider = themeProvider; _themeWatch = themeWatch;
            SuspendLayout();
            DoubleBuffered = true;
            Font = _baseFont;
            MinimumSize = new Size(260, 240);
            // No stacked scroll areas: the pane itself and its containers never scroll. Only the hit list and the preview text scroll, each on its own.
            AutoScroll = false;
            Name = "MailgrovePane";

            // --- the logo, then the search box: field with magnifier, borderless text box, clear symbol (with text) ---
            _searchFrame.TabIndex = 0;
            _searchFrame.Dock = DockStyle.Top;
            _searchFrame.Height = Dpi(48);
            _searchFrame.Paint += PaintSearchFrame;
            _searchFrame.Resize += (s, e) => LayoutSearch();
            _searchFrame.MouseDown += OnSearchFrameMouseDown;
            _searchFrame.MouseMove += (s, e) => _searchFrame.Cursor = _text.TextLength > 0 && _clearRect.Contains(e.Location) ? Cursors.Hand : MarkBounds.Contains(e.Location) ? Cursors.Default : Cursors.IBeam;
            _text.BorderStyle = BorderStyle.None;
            _text.Font = _searchFont;
            _text.Placeholder = AddinTexts.SearchPlaceholder;
            _text.TabIndex = 0;
            _text.AccessibleName = Loc.Addin("Pane.SearchTermName");
            _text.TextChanged += (s, e) => { if (!_suppress) _model.SetQuery(_text.Text, false); _searchFrame.Invalidate(); };
            _text.KeyDown += OnSearchKeyDown;
            _text.Enter += (s, e) => _searchFrame.Invalidate();
            _text.Leave += (s, e) => _searchFrame.Invalidate();
            _searchFrame.Controls.Add(_text);

            // --- filters ---
            _chips.TabIndex = 1;
            // Filters wrap onto a second row when the pane is narrow, instead of being cut off.
            _chips.Dock = DockStyle.Top;
            _chips.FlowDirection = FlowDirection.LeftToRight;
            _chips.WrapContents = true;
            _chips.AutoSize = true;
            _chips.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _chips.Padding = new Padding(Dpi(4), 0, Dpi(4), Dpi(2));   // 4 + 8 inside the filter: the texts line up with the search box
            _account.Height = _period.Height = _attachments.Height = Dpi(28);
            _account.AccessibleName = Loc.Addin("Pane.Account");
            _period.AccessibleName = Loc.Addin("Pane.PeriodName");
            _attachments.AccessibleName = Loc.Addin("Pane.WithAttachment");
            _attachments.Text = Loc.Addin("Pane.WithAttachment");
            _account.Items.Add(new AccountChoice(null, Loc.Addin("Pane.AllAccounts")));
            _account.SelectedIndex = 0;
            _account.TabIndex = 1;
            _account.SelectedIndexChanged += (s, e) =>
            {
                if (_suppress) return;
                _model.SetAccount((_account.SelectedItem as AccountChoice)?.Id);
            };
            foreach (var p in new[]
            {
                new PeriodItem(PeriodChoice.Any, Loc.Addin("Pane.AnyPeriod")), new PeriodItem(PeriodChoice.Last7Days, Loc.Addin("Pane.Last7Days")),
                new PeriodItem(PeriodChoice.Last30Days, Loc.Addin("Pane.Last30Days")), new PeriodItem(PeriodChoice.Last12Months, Loc.Addin("Pane.Last12Months")),
                new PeriodItem(PeriodChoice.ThisYear, Loc.Addin("Pane.ThisYear")),
            }) _period.Items.Add(p);
            _period.SelectedIndex = 0;
            _period.TabIndex = 2;
            _period.SelectedIndexChanged += (s, e) => { if (!_suppress && _period.SelectedItem is PeriodItem p) _model.SetPeriod(p.Value); };
            _attachments.TabIndex = 3;
            _attachments.CheckedChanged += (s, e) => { if (!_suppress) _model.SetAttachmentsOnly(_attachments.Checked); };
            _account.Margin = _period.Margin = new Padding(0, 0, Dpi(4), Dpi(2));
            _attachments.Margin = new Padding(0, 0, 0, Dpi(2));
            _chips.Controls.Add(_account);
            _chips.Controls.Add(_period);
            _chips.Controls.Add(_attachments);
            // Each filter is as wide as its text; when the pane is too narrow for all three they wrap onto a second row.
            _chips.Resize += (s, e) => LayoutChips();
            _account.SelectedIndexChanged += (s, e) => LayoutChips();
            _period.SelectedIndexChanged += (s, e) => LayoutChips();

            // --- status line with the quiet "Open in Mailgrove" link at its right end ---
            _statusRow.Dock = DockStyle.Top;
            _statusRow.TabIndex = 2;
            _statusRow.Height = Dpi(28);
            _statusRow.Padding = new Padding(Dpi(12) - 3, Dpi(2), Dpi(12) - 2, Dpi(4));   // a label starts its text 3 px in, at every scaling
            _statusRow.Paint += (s, e) => { using (var pen = new Pen(_theme.Border)) e.Graphics.DrawLine(pen, 0, _statusRow.Height - 1, _statusRow.Width, _statusRow.Height - 1); };
            _statusRow.Resize += (s, e) => _statusRow.Invalidate();
            _status.Margin = _openLink.Margin = Padding.Empty;
            _status.Padding = Padding.Empty;
            _status.UseMnemonic = false;
            _status.Dock = DockStyle.Fill;
            _status.AutoEllipsis = true;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _statusRow.Controls.Add(_status);
            _openLink.Dock = DockStyle.Right;
            _openLink.AutoSize = true;
            _openLink.TextAlign = ContentAlignment.MiddleRight;
            _openLink.LinkBehavior = LinkBehavior.HoverUnderline;
            _openLink.Text = Loc.Addin("Pane.OpenInApp");
            _openLink.TabIndex = 5;
            _openLink.Visible = false;
            _openLink.LinkClicked += (s, e) => _actions.ShowInApp(new ArchiveHit(), _model.Query);
            _statusRow.Controls.Add(_openLink);

            // Problems that leave the hits on the screen (Outlook could not show a mail, opening failed): the whole text, as many lines as it needs.
            _note.Dock = DockStyle.Top;
            _note.Padding = new Padding(Dpi(12) - 3, Dpi(4), Dpi(12), Dpi(6));
            _note.AutoSize = false;
            _note.UseMnemonic = false;
            _note.Resize += (s, e) => LayoutNote();
            _note.Visible = false;

            // --- list + empty state (top), reading preview (bottom) ---
            _list.Dock = DockStyle.Fill;
            _list.HorizontalScrollbar = false;
            _list.ScrollAlwaysVisible = false;
            _list.TabIndex = 4;
            _list.AccessibleName = Loc.Addin("Pane.ListName");
            _list.View = this;
            _list.DoubleClick += (s, e) => OpenSelected();
            _list.KeyDown += OnListKeyDown;
            _list.SelectedIndexChanged += (s, e) => { if (!_suppressSelection) _model.SelectHit(Selected); };
            _list.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var i = _list.IndexFromPoint(e.Location);
                if (i >= 0) _list.SelectedIndex = i;
            };
            _empty.Dock = DockStyle.Fill;

            _miOpen.Click += (s, e) => OpenSelected();
            _miApp.Click += (s, e) => { var h = Selected; if (h != null) _actions.ShowInApp(h, _model.Query); };
            _miSave.Click += (s, e) => SaveSelected();
            _menu.Items.AddRange(new ToolStripItem[] { _miOpen, _miApp, new ToolStripSeparator(), _miSave });
            _menu.Opening += (s, e) => { if (Selected == null) e.Cancel = true; };
            _list.ContextMenuStrip = _menu;

            _preview.Dock = DockStyle.Fill;
            _preview.TabIndex = 6;
            _preview.BackToList += () => _list.Focus();

            _split.Dock = DockStyle.Fill;
            _split.Orientation = Orientation.Horizontal;
            _split.SplitterWidth = Dpi(6);
            _split.TabIndex = 3;
            _split.TabStop = false;
            _split.Panel1.AutoScroll = false;
            _split.Panel2.AutoScroll = false;
            _split.Panel1.Controls.Add(_list);
            _split.Panel1.Controls.Add(_empty);
            _split.Panel2.Controls.Add(_preview);
            _split.SizeChanged += (s, e) => ApplySplit();
            _split.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && _split.SplitterRectangle.Contains(e.Location)) _splitMouseDown = true; };
            _split.MouseUp += (s, e) => _splitMouseDown = false;
            _split.SplitterMoved += (s, e) =>
            {
                if (_splitting || !_splitMouseDown || _split.Panel2Collapsed || _split.Height <= 0) return;
                _splitRatio = Math.Max(0.2, Math.Min(0.8, (double)_split.SplitterDistance / _split.Height));
                _splitDragged = true;
            };
            _split.Paint += PaintSplitter;
            _split.Panel2Collapsed = true;

            // Dock order: the last control added is laid out first (top), the first one added fills what is left.
            Controls.Add(_split);
            Controls.Add(_note);
            Controls.Add(_statusRow);
            Controls.Add(_chips);
            Controls.Add(_searchFrame);
            ApplyTheme(theme);
            LayoutSearch();
            ResumeLayout(true);

            _model.StateChanged += OnState;
            _model.AccountsLoaded += OnAccounts;
            _model.PreviewChanged += OnPreview;
            OnState(_model.State);
            OnPreview(_model.Preview);
            if (_themeWatch != null) _themeWatch.Changed += OnThemeMayHaveChanged;
        }

        internal HitList List { get { return _list; } }
        internal PaneTheme Theme { get { return _theme; } }
        internal PreviewPanel PreviewView { get { return _preview; } }
        public SearchPaneModel Model { get { return _model; } }
        public int HitCount { get { return _shown.Count; } }
        /// <summary>The state that is on the screen now (the model may already be one step ahead).</summary>
        public PaneState ShownState { get; private set; } = new PaneState();
        public string StatusText { get { return _stateError.Length > 0 ? _stateError : _status.Text; } }
        public string EmptyText { get { return _empty.Visible ? _empty.Title : ""; } }
        public ArchiveHit? Selected { get { var i = _list.SelectedIndex; return i >= 0 && i < _shown.Count ? _shown[i] : null; } }
        public IReadOnlyList<ArchiveHit> Hits { get { return _shown; } }
        public string SearchText { get { return _text.Text; } }
        /// <summary>Display name of an account id (the id itself until the account list has arrived).</summary>
        /// <summary>The small line under a hit: folder and account name (the account is always shown, like in v1.0).</summary>
        internal string WhereText(ArchiveHit hit)
        {
            var account = AccountName(hit.AccountId);
            return hit.Folder.Length == 0 ? account : (account.Length == 0 ? hit.Folder : hit.Folder + "  ·  " + account);
        }

        internal string AccountName(string id) { return _accountNames.TryGetValue(id, out var n) ? n : id; }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplySplit();
            if (_focusSearchOnShow) FocusSearch();
        }

        /// <summary>Puts a query into the box and searches at once (context menu entries, ribbon button).</summary>
        public void ShowQuery(string? query)
        {
            RefreshTheme();
            if (query != null)
            {
                _suppress = true;
                try { _text.Text = query; _text.SelectionStart = _text.TextLength; } finally { _suppress = false; }
                _searchFrame.Invalidate();
                _model.SetQuery(query, true);
            }
            FocusSearch();
        }

        public void FocusSearch()
        {
            if (!IsHandleCreated) { _focusSearchOnShow = true; return; }
            _focusSearchOnShow = false;
            try { _text.Focus(); _text.SelectAll(); } catch (Exception) { }
        }

        /// <summary>Reads the Office / Windows theme again (the user may have switched since the pane was created).</summary>
        public void RefreshTheme()
        {
            if (_themeProvider == null) return;
            try
            {
                var t = _themeProvider();
                if (t != null && !ReferenceEquals(t, _theme)) ApplyTheme(t);
            }
            catch (Exception) { /* keep the current colours */ }
        }

        // Any thread, possibly many times in a row (Office writes several values): one look on the UI thread is enough.
        private int _themeCheckPosted;
        private void OnThemeMayHaveChanged()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated || System.Threading.Interlocked.Exchange(ref _themeCheckPosted, 1) == 1) return;
                BeginInvoke((Action)(() => { System.Threading.Interlocked.Exchange(ref _themeCheckPosted, 0); if (!IsDisposed) RefreshTheme(); }));
            }
            catch (InvalidOperationException) { System.Threading.Interlocked.Exchange(ref _themeCheckPosted, 0); /* window gone: read again when the pane is shown */ }
        }

        public void ApplyTheme(PaneTheme theme)
        {
            _theme = theme;
            BackColor = theme.Frame; ForeColor = theme.FrameText;
            _searchFrame.BackColor = theme.Frame;
            _text.BackColor = theme.Field; _text.ForeColor = theme.FieldText; _text.PlaceholderColor = theme.FieldSubText;
            _chips.BackColor = theme.Frame;
            foreach (var c in new[] { _account, _period }) c.ApplyTheme(theme);
            _attachments.ApplyTheme(theme);
            _statusRow.BackColor = theme.Frame;
            _status.BackColor = theme.Frame; _status.ForeColor = theme.FrameSubText;
            _note.BackColor = theme.Frame; _note.ForeColor = theme.FrameError;
            _openLink.BackColor = theme.Frame; _openLink.LinkColor = theme.Accent; _openLink.ActiveLinkColor = theme.Accent; _openLink.VisitedLinkColor = theme.Accent;
            _empty.ApplyTheme(theme);
            _list.BackColor = theme.Back; _list.ForeColor = theme.Text;
            NativeTheme.Apply(_list, theme.Dark && !theme.HighContrast);
            _split.BackColor = theme.Frame; _split.Panel1.BackColor = theme.Back; _split.Panel2.BackColor = theme.Body;
            _preview.ApplyTheme(theme);
            PaneMenuRenderer.Apply(_menu, theme);
            _statusRow.Invalidate(); _searchFrame.Invalidate(); _list.Invalidate(); _split.Invalidate();
        }

        /// <summary>Scales a design pixel (96 dpi) to the current screen.</summary>
        private int Dpi(int px) { return PaneFonts.Dpi(this, px); }

        private void OnSearchKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { _model.SetQuery(_text.Text, true); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Down && _list.Items.Count > 0) { _list.Focus(); if (_list.SelectedIndex < 0) _list.SelectedIndex = 0; e.Handled = true; }
            else if (e.KeyCode == Keys.Escape && _text.TextLength > 0) { _text.Clear(); e.Handled = e.SuppressKeyPress = true; }
        }

        private void OnListKeyDown(object? sender, KeyEventArgs e)
        {
            // Reached with Tab, nothing picked yet: the first key takes the first hit (the frame already stands there).
            if (_list.SelectedIndex < 0 && _list.Items.Count > 0 && e.Modifiers == Keys.None && (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up || e.KeyCode == Keys.Enter))
            {
                _list.SelectedIndex = 0;
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter || (e.KeyCode == Keys.O && e.Modifiers == Keys.Control)) { OpenSelected(); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Escape && _text.TextLength > 0) { _text.Clear(); FocusSearch(); e.Handled = e.SuppressKeyPress = true; }   // like Outlook: Esc clears the results
        }

        private void OnSearchFrameMouseDown(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _text.TextLength > 0 && _clearRect.Contains(e.Location)) { _text.Clear(); _text.Focus(); return; }
            _text.Focus();
        }

        private void OpenSelected() { var h = Selected; if (h != null) _actions.Open(h); }

        /// <summary>Selects hit <paramref name="index"/> and shows it in the app (what the menu entry "In Mailgrove anzeigen" does).</summary>
        public void ShowHitInApp(int index)
        {
            if (index < 0 || index >= _list.Items.Count) return;
            _list.SelectedIndex = index;
            var h = Selected;
            if (h != null) _actions.ShowInApp(h, _model.Query);
        }

        /// <summary>Selects hit <paramref name="index"/> and opens it (what a double click does).</summary>
        public void OpenHit(int index)
        {
            if (index < 0 || index >= _list.Items.Count) return;
            _list.SelectedIndex = index;
            OpenSelected();
        }

        private void SaveSelected()
        {
            var hit = Selected;
            if (hit == null) return;
            var path = _saveDialog();
            if (!string.IsNullOrEmpty(path)) _actions.SaveAs(hit, path!);
        }

        /// <summary>Proposed file name for the save dialog of the selected hit.</summary>
        public string ProposedFileName { get { var h = Selected; return h == null ? "Mail.eml" : SaveNames.Propose(h); } }

        private void OnAccounts(IReadOnlyList<ArchiveAccount> accounts)
        {
            var keep = (_account.SelectedItem as AccountChoice)?.Id;
            _suppress = true;
            try
            {
                _account.Items.Clear();
                _account.Items.Add(new AccountChoice(null, Loc.Addin("Pane.AllAccounts")));
                _accountNames.Clear();
                foreach (var a in accounts)
                {
                    var name = string.IsNullOrWhiteSpace(a.Name) ? a.Id : a.Name;
                    _accountNames[a.Id] = name;
                    _account.Items.Add(new AccountChoice(a.Id, name));
                }
                var index = 0;
                for (var i = 0; i < _account.Items.Count; i++) if (((AccountChoice)_account.Items[i]).Id == keep) index = i;
                _account.SelectedIndex = index;
            }
            finally { _suppress = false; }
            _list.Invalidate();
        }

        private void OnState(PaneState s)
        {
            if (IsDisposed) return;
            ShownState = s;
            var hitsChanged = !ReferenceEquals(_shown, s.Hits);
            if (hitsChanged)
            {
                _shown = s.Hits;
                _suppressSelection = true;
                _list.BeginUpdate();
                try
                {
                    _list.ResetCaches();
                    _list.Items.Clear();
                    foreach (var h in s.Hits) _list.Items.Add(h);
                }
                finally { _list.EndUpdate(); _suppressSelection = false; }
                // Nothing is selected in a new list: a selection takes Outlook to the mail, and only the user does that. This drops the old one.
                _model.SelectHit(null);
            }
            var noHits = s.Hits.Count == 0;
            _empty.Visible = noHits && s.Status != PaneStatus.Busy;
            _list.Visible = !_empty.Visible;
            if (_empty.Visible)
            {
                _empty.Title = s.Status == PaneStatus.Ready ? Loc.AddinFormat("Pane.NoHits", s.Query) : s.Message;
                _empty.Hint = s.Status == PaneStatus.Idle ? AddinTexts.IdleHint : "";
                _empty.IsError = s.Status == PaneStatus.Error;
                _status.Text = "";   // the message in the empty list says it all
            }
            else _status.Text = s.Status == PaneStatus.Error ? "" : s.Message;
            _stateError = !_empty.Visible && s.Status == PaneStatus.Error ? s.Message : "";
            _showOpen = !string.IsNullOrWhiteSpace(s.Query);
            UpdateLayoutMode();
            _list.Invalidate();
        }

        /// <summary>The problem shown under the status line while the hits stay on the screen ("" when there is none).</summary>
        internal string OutlookNoteText { get { return _note.Visible ? _note.Text : ""; } }

        /// <summary>The preview area below the list is on screen (archive-only mails, not collapsed).</summary>
        internal bool PreviewAreaVisible { get { return !_split.Panel2Collapsed; } }

        /// <summary>The share of the height the list gets while the preview is shown (0.52 until the user drags the splitter).</summary>
        internal double SplitRatio { get { return _splitRatio; } }

        /// <summary>Test hook: moves the splitter like a user drag (the only way the ratio is remembered).</summary>
        internal void DragSplitterTo(int distance)
        {
            _splitMouseDown = true;
            try { _split.SplitterDistance = distance; } finally { _splitMouseDown = false; }
        }

        internal bool OpenInAppVisible { get { return _showOpen; } }
        internal bool OpenLinkVisible { get { return _openLink.Visible; } }
        internal Rectangle ListBounds { get { return _split.Bounds; } }
        internal Rectangle ChipsBounds { get { return _chips.Bounds; } }
        internal int SearchBoxHeight { get { return SearchBoxBounds().Height; } }
        internal int ControlHeight32 { get { return Dpi(32); } }

        /// <summary>
        /// Mails that are in Outlook are shown by Outlook itself (its middle and reading pane): the list gets the whole pane and only a note
        /// line says what happened. The preview area exists only for mails that live in the archive alone, below the list, and can be collapsed.
        /// </summary>
        private void UpdateLayoutMode()
        {
            if (IsDisposed) return;
            var status = _model.Preview.Status;
            // Quiet pane like v1.0: no button rows. Only Outlook failures get a line.
            var outlookNote = status == PreviewStatus.OutlookFailed;
            // With Outlook present every click first asks Outlook: until it has answered (Loading) or when nothing is selected, no preview area.
            // An open preview stays open while the next mail is looked up, so that arrow keys through archived mails do not fold it up and down.
            var archivePreview = status == PreviewStatus.Ready || status == PreviewStatus.Error || (status == PreviewStatus.Loading && !_split.Panel2Collapsed && _shown.Count > 0)
                                 || (_model.Jump == null && (status == PreviewStatus.Loading || status == PreviewStatus.None));
            var note = _stateError.Length > 0 ? _stateError : outlookNote ? Loc.Addin("Pane.OutlookFailed") : "";
            _note.Text = note;
            _note.Visible = note.Length > 0;
            LayoutNote();
            // The preview sits below the list whenever an archive-only mail is selected; open, save and "show in Mailgrove" stay on
            // double-click, Enter and the context menu.
            var showArea = archivePreview;
            if (_split.Panel2Collapsed == showArea)
            {
                // Showing the preview starts from the default share unless the user has dragged the splitter before.
                if (showArea && !_splitDragged) _splitRatio = DefaultSplitRatio;
                try { _splitting = true; _split.Panel2Collapsed = !showArea; }
                finally { _splitting = false; }
                ApplySplit();
                if (showArea) _list.KeepSelectedInView();   // the list just lost half its height
            }
            _openLink.Visible = _showOpen;
        }

        private void OnPreview(PreviewState s)
        {
            if (IsDisposed) return;
            _preview.ShowState(s, HitText.QueryTerms(_model.Query));
            _split.Invalidate();
            UpdateLayoutMode();
        }

        // ---- search box painting and layout ----

        private void LayoutChips()
        {
            var room = Math.Max(Dpi(80), _chips.ClientSize.Width - _chips.Padding.Horizontal);
            var gap = _account.Margin.Right;
            _period.Width = Math.Min(room, _period.PreferredWidth());
            _attachments.Width = Math.Min(room, _attachments.PreferredWidth());
            // Only an account name can be really long: it is cut when the three filters could share a row otherwise, but never below 120 px.
            var need = _account.PreferredWidth();
            var rest = room - _period.Width - _attachments.Width - 2 * gap;
            _account.Width = Math.Min(room, need <= rest ? need : Math.Max(Math.Min(need, Dpi(120)), rest));
        }

        /// <summary>The problem line is as high as its text needs at the current width.</summary>
        private void LayoutNote()
        {
            if (_note.Text.Length == 0 || _note.Width <= 0) return;
            var h = _note.GetPreferredSize(new Size(_note.Width, 0)).Height;   // asks the label itself: it keeps a margin of its own around the text
            if (_note.Height != h) _note.Height = h;
        }

        internal Rectangle SearchBoxBounds()
        {
            var left = Dpi(44);   // 12 margin, 24 logo, 8 gap
            return new Rectangle(left, Dpi(8), Math.Max(10, _searchFrame.Width - left - Dpi(12)), Dpi(32));
        }

        /// <summary>The logo to the left of the search box: 24 px, in line with the texts below, the same place in every state and at every width.</summary>
        internal Rectangle MarkBounds { get { var r = SearchBoxBounds(); var size = Dpi(24); return new Rectangle(Dpi(12), r.Y + (r.Height - size) / 2, size, size); } }
        internal Rectangle MagnifierBounds { get { var r = SearchBoxBounds(); return new Rectangle(r.X + Dpi(8), r.Y, Dpi(20), r.Height); } }
        /// <summary>Where the clear symbol stands while there is text. The room stays free without text, so that the text never moves.</summary>
        internal Rectangle ClearSymbolBounds { get { return _clearRect; } }

        private void LayoutSearch()
        {
            var r = SearchBoxBounds();
            var left = r.X + Dpi(32);
            var clearW = Dpi(28);
            _clearRect = new Rectangle(r.Right - clearW - Dpi(2), r.Y, clearW, r.Height);
            var h = _text.Height;
            _text.SetBounds(left, r.Y + Math.Max(0, (r.Height - h) / 2), Math.Max(20, r.Width - (left - r.X) - clearW - Dpi(6)), h);
            _searchFrame.Invalidate();
        }

        private void PaintSearchFrame(object? sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            var r = SearchBoxBounds();
            var focused = _text.Focused;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = TextPaint.Rounded(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), Dpi(4)))
            {
                using (var back = new SolidBrush(_theme.Field)) g.FillPath(back, path);
                using (var pen = new Pen(focused ? _theme.Accent : _theme.FieldBorder, focused ? Math.Max(2, Dpi(2)) : Math.Max(1, Dpi(1)))) g.DrawPath(pen, path);
            }
            g.SmoothingMode = SmoothingMode.None;
            _mark.Draw(g, MarkBounds, _theme, _theme.FrameText, _theme.Frame);
            PaneIcons.Draw(g, PaneIcons.Search, MagnifierBounds, _theme.FieldSubText, 10f);
            if (_text.TextLength > 0) PaneIcons.Draw(g, PaneIcons.Clear, _clearRect, _theme.FieldSubText, 8f);
        }

        // ---- splitter ----

        private void ApplySplit()
        {
            // The preview is never beside the list: below it, and only when it is shown at all.
            if (_split.Panel2Collapsed) return;
            var extent = _split.Height;
            if (extent < Dpi(320)) return;
            try
            {
                _splitting = true;
                var min = Dpi(120);
                _split.Panel1MinSize = min;
                _split.Panel2MinSize = min;
                var d = (int)Math.Round(extent * _splitRatio);
                _split.SplitterDistance = Math.Max(min, Math.Min(extent - min - _split.SplitterWidth, d));
            }
            catch (InvalidOperationException) { /* too small right now; the next size change tries again */ }
            finally { _splitting = false; }
        }

        private void PaintSplitter(object? sender, PaintEventArgs e)
        {
            var r = _split.SplitterRectangle;
            using (var back = new SolidBrush(_theme.Frame)) e.Graphics.FillRectangle(back, r);
            using (var pen = new Pen(_theme.Border)) e.Graphics.DrawLine(pen, r.X, r.Y, r.Right, r.Y);
        }

        internal static Font PickFont(float size, FontStyle style) { return PaneFonts.Pick(size, style); }

        private sealed class AccountChoice
        {
            public string? Id { get; private set; }
            private readonly string _name;
            public AccountChoice(string? id, string name) { Id = id; _name = name; }
            public override string ToString() { return _name; }
        }

        private sealed class PeriodItem
        {
            public PeriodChoice Value { get; private set; }
            private readonly string _name;
            public PeriodItem(PeriodChoice v, string name) { Value = v; _name = name; }
            public override string ToString() { return _name; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _model.StateChanged -= OnState;
                _model.AccountsLoaded -= OnAccounts;
                _model.PreviewChanged -= OnPreview;
                if (_themeWatch != null) { _themeWatch.Changed -= OnThemeMayHaveChanged; _themeWatch.Dispose(); }
                _menu.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) { _baseFont.Dispose(); _searchFont.Dispose(); _mark.Dispose(); }
        }
    }

    /// <summary>Font and scaling shared by the pane controls. Outlook's message list uses Segoe UI (not the "Variable" cut of Windows 11).</summary>
    internal static class PaneFonts
    {
        [ThreadStatic] private static float _scale;

        /// <summary>
        /// Extra scaling on top of the screen's, 1 in Outlook. Only the renderer of the review images changes it: a task pane always runs with
        /// the system scaling (Windows stretches it on another screen), so a test process cannot get there on its own.
        /// </summary>
        internal static float Scale { get { return _scale <= 0f ? 1f : _scale; } set { _scale = value; } }

        public static Font Pick(float size, FontStyle style)
        {
            try { return new Font("Segoe UI", size * Scale, style); }   // GDI+ takes its default family when the font is missing
            catch (ArgumentException) { return new Font(SystemFonts.MessageBoxFont.FontFamily, size * Scale, style); }
        }

        public static int Dpi(Control c, int px) { return (int)Math.Round(px * Scale * c.DeviceDpi / 96.0); }
    }
}
