using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// The content of the "Mailgrove" task pane, built like the Outlook instant search: search box with the Mailgrove logo (live,
    /// debounced), filter chips (account, period, with attachment), the hit list (sender, date, subject, preview line, folder and
    /// account, attachment symbol) and below a splitter the reading preview of the selected mail. No Outlook object is touched here;
    /// everything goes through <see cref="SearchPaneModel"/> and <see cref="IPaneActions"/>.
    /// </summary>
    internal sealed partial class SearchPaneView : UserControl
    {
        private const int EM_SETCUEBANNER = 0x1501;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, string lParam);

        private readonly SearchPaneModel _model;
        private readonly IPaneActions _actions;
        private readonly Func<string?> _saveDialog;
        private readonly Func<PaneTheme>? _themeProvider;
        private PaneTheme _theme;

        private readonly Panel _searchFrame = new Panel();
        private readonly TextBox _text = new TextBox();
        private readonly FilterDropdown _account = new FilterDropdown();
        private readonly FilterDropdown _period = new FilterDropdown();
        private readonly ChipToggle _attachments = new ChipToggle();
        private readonly TableLayoutPanel _chips = new TableLayoutPanel();
        private readonly Panel _statusRow = new Panel();
        private readonly Label _status = new Label();
        private readonly LinkLabel _openApp = new LinkLabel();
        private readonly LinkLabel _back = new LinkLabel();
        private readonly SplitContainer _split = new SplitContainer();
        private readonly HitList _list = new HitList();
        private readonly EmptyState _empty = new EmptyState();
        private readonly PreviewPanel _preview = new PreviewPanel();
        private readonly ContextMenuStrip _menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem _miOpen = new ToolStripMenuItem(Loc.Addin("Menu.Open"));
        private readonly ToolStripMenuItem _miApp = new ToolStripMenuItem(Loc.Addin("Menu.ShowInApp"));
        private readonly ToolStripMenuItem _miSave = new ToolStripMenuItem(Loc.Addin("Menu.SaveAs"));
        private readonly Dictionary<string, string> _accountNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private Bitmap? _logo;
        private Rectangle _clearRect;
        private bool _suppress;
        private bool _suppressSelection;
        private bool _focusSearchOnShow;
        private bool _splitting;
        private double _splitRatio = 0.52;
        private double _splitRatioSide = 0.46;

        /// <summary>From this width (in 96-dpi pixels) the preview sits to the right of the result list; narrower, below it (U1).</summary>
        public const int SideBySideWidth = 640;
        private IReadOnlyList<ArchiveHit> _shown = new ArchiveHit[0];

        /// <param name="saveDialog">Asks for the target file (null = cancelled); replaceable so that tests need no dialog.</param>
        /// <param name="themeProvider">Reads the current Office / Windows theme again when the pane is shown (null: the theme given stays).</param>
        public SearchPaneView(SearchPaneModel model, IPaneActions actions, PaneTheme theme, Func<string?>? saveDialog = null, Func<PaneTheme>? themeProvider = null)
        {
            _model = model; _actions = actions; _theme = theme; _saveDialog = saveDialog ?? (() => null); _themeProvider = themeProvider;
            SuspendLayout();
            DoubleBuffered = true;
            Font = PaneFonts.Pick(9f, FontStyle.Regular);
            MinimumSize = new Size(260, 240);
            // No stacked scroll areas: the pane itself and its containers never scroll. Only the hit list and the preview text scroll, each on its own.
            AutoScroll = false;
            Name = "MailgrovePane";
            _logo = Branding.Load("mailgrove-32");

            // --- search box: rounded frame with logo, borderless text box, clear symbol ---
            _searchFrame.Dock = DockStyle.Top;
            _searchFrame.Height = Dpi(52);
            _searchFrame.Paint += PaintSearchFrame;
            _searchFrame.Resize += (s, e) => LayoutSearch();
            _searchFrame.MouseDown += OnSearchFrameMouseDown;
            _searchFrame.MouseMove += (s, e) => _searchFrame.Cursor = _text.TextLength > 0 && _clearRect.Contains(e.Location) ? Cursors.Hand : Cursors.IBeam;
            _text.BorderStyle = BorderStyle.None;
            _text.Font = PaneFonts.Pick(10f, FontStyle.Regular);
            _text.TabIndex = 0;
            _text.AccessibleName = Loc.Addin("Pane.SearchTermName");
            _text.TextChanged += (s, e) => { if (!_suppress) _model.SetQuery(_text.Text, false); _searchFrame.Invalidate(); };
            _text.KeyDown += OnSearchKeyDown;
            _text.Enter += (s, e) => _searchFrame.Invalidate();
            _text.Leave += (s, e) => _searchFrame.Invalidate();
            _searchFrame.Controls.Add(_text);

            // --- filter chips ---
            _chips.Dock = DockStyle.Top;
            _chips.ColumnCount = 3;
            _chips.RowCount = 1;
            _chips.Height = Dpi(40);
            _chips.Padding = new Padding(Dpi(12), Dpi(2), Dpi(12), Dpi(8));
            _chips.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            _chips.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            _chips.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Dpi(112)));
            _chips.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _account.Dock = _period.Dock = _attachments.Dock = DockStyle.Fill;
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
            _account.Margin = new Padding(0, 0, Dpi(6), 0);
            _period.Margin = new Padding(0, 0, Dpi(6), 0);
            _attachments.Margin = new Padding(0);
            _chips.Controls.Add(_account, 0, 0);
            _chips.Controls.Add(_period, 1, 0);
            _chips.Controls.Add(_attachments, 2, 0);

            // --- status line ---
            _statusRow.Dock = DockStyle.Top;
            _statusRow.Height = Dpi(24);
            _statusRow.Padding = new Padding(Dpi(14), 2, Dpi(12), 2);
            _status.Dock = DockStyle.Fill;
            _status.AutoEllipsis = true;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.AccessibleName = Loc.Addin("Pane.StatusName");
            _openApp.Text = Loc.Addin("Pane.OpenInApp");
            _openApp.Dock = DockStyle.Right;
            _openApp.AutoSize = true;
            _openApp.TextAlign = ContentAlignment.MiddleRight;
            _openApp.TabIndex = 5;
            _openApp.LinkBehavior = LinkBehavior.HoverUnderline;
            _openApp.LinkClicked += (s, e) => _actions.ShowInApp(new ArchiveHit(), _model.Query);
            // "Back to where I was": after a jump into Outlook's own folders, returns to the folder and mail the user had before.
            _back.Text = Loc.Addin("Pane.BackToOrigin");
            _back.Dock = DockStyle.Right;
            _back.AutoSize = true;
            _back.TextAlign = ContentAlignment.MiddleRight;
            _back.Padding = new Padding(0, 0, Dpi(12), 0);
            _back.TabIndex = 7;
            _back.LinkBehavior = LinkBehavior.HoverUnderline;
            _back.Visible = false;
            _back.LinkClicked += (s, e) => GoBack();
            _statusRow.Controls.Add(_status);
            _statusRow.Controls.Add(_back);
            _statusRow.Controls.Add(_openApp);

            // --- list + empty state (top), reading preview (bottom) ---
            _list.Dock = DockStyle.Fill;
            _list.HorizontalScrollbar = false;
            _list.ScrollAlwaysVisible = false;
            _list.TabIndex = 4;
            _list.AccessibleName = Loc.Addin("Pane.ListName");
            _list.View = this;
            _list.DoubleClick += (s, e) => OpenSelected();
            _list.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = e.SuppressKeyPress = true; } };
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

            _split.Dock = DockStyle.Fill;
            _split.Orientation = Orientation.Horizontal;
            _split.SplitterWidth = Dpi(6);
            _split.TabStop = false;
            _split.Panel1.AutoScroll = false;
            _split.Panel2.AutoScroll = false;
            _split.Panel1.Controls.Add(_list);
            _split.Panel1.Controls.Add(_empty);
            _split.Panel2.Controls.Add(_preview);
            _split.SizeChanged += (s, e) => ApplySplit();
            _split.SplitterMoved += (s, e) =>
            {
                if (_splitting) return;
                var side = _split.Orientation == Orientation.Vertical;
                var extent = side ? _split.Width : _split.Height;
                if (extent <= 0) return;
                var ratio = Math.Max(0.2, Math.Min(0.8, (double)_split.SplitterDistance / extent));
                if (side) _splitRatioSide = ratio; else _splitRatio = ratio;
            };
            _split.Paint += PaintSplitter;

            Controls.Add(_split);
            Controls.Add(_statusRow);
            Controls.Add(_chips);
            Controls.Add(_searchFrame);
            ApplyTheme(theme);
            LayoutSearch();
            ResumeLayout(true);

            _model.StateChanged += OnState;
            _model.AccountsLoaded += OnAccounts;
            _model.PreviewChanged += OnPreview;
            if (_model.Jump != null) _model.Jump.CanReturnChanged += OnCanReturnChanged;
            OnState(_model.State);
            OnPreview(_model.Preview);
        }

        internal HitList List { get { return _list; } }
        internal PaneTheme Theme { get { return _theme; } }
        internal PreviewPanel PreviewView { get { return _preview; } }
        public SearchPaneModel Model { get { return _model; } }
        public int HitCount { get { return _shown.Count; } }
        /// <summary>The state that is on the screen now (the model may already be one step ahead).</summary>
        public PaneState ShownState { get; private set; } = new PaneState();
        public string StatusText { get { return _status.Text; } }
        public string EmptyText { get { return _empty.Visible ? _empty.Title : ""; } }
        public ArchiveHit? Selected { get { var i = _list.SelectedIndex; return i >= 0 && i < _shown.Count ? _shown[i] : null; } }
        public IReadOnlyList<ArchiveHit> Hits { get { return _shown; } }
        public string SearchText { get { return _text.Text; } }
        /// <summary>Display name of an account id (the id itself until the account list has arrived).</summary>
        internal string AccountName(string id) { return _accountNames.TryGetValue(id, out var n) ? n : id; }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetCue();
            ApplySplit();
            if (_focusSearchOnShow) FocusSearch();
        }

        private void SetCue()
        {
            if (_text.IsHandleCreated) SendMessage(_text.Handle, EM_SETCUEBANNER, new IntPtr(1), AddinTexts.SearchPlaceholder);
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

        public void ApplyTheme(PaneTheme theme)
        {
            _theme = theme;
            BackColor = theme.Back; ForeColor = theme.Text;
            _searchFrame.BackColor = theme.Back;
            _text.BackColor = theme.Surface; _text.ForeColor = theme.Text;
            _chips.BackColor = theme.Back;
            foreach (var c in new[] { _account, _period }) c.ApplyTheme(theme);
            _attachments.ApplyTheme(theme);
            _statusRow.BackColor = theme.Back;
            _status.BackColor = theme.Back; _status.ForeColor = theme.SubText;
            _openApp.BackColor = theme.Back; _openApp.LinkColor = theme.Accent; _openApp.ActiveLinkColor = theme.Accent; _openApp.VisitedLinkColor = theme.Accent;
            _empty.ApplyTheme(theme);
            _list.BackColor = theme.Back; _list.ForeColor = theme.Text;
            NativeTheme.Apply(_list, theme.Dark && !theme.HighContrast);
            _split.BackColor = theme.Back; _split.Panel1.BackColor = theme.Back; _split.Panel2.BackColor = theme.Back;
            _preview.ApplyTheme(theme);
            _menu.BackColor = theme.Surface; _menu.ForeColor = theme.Text;
            foreach (ToolStripItem i in _menu.Items) { i.BackColor = theme.Surface; i.ForeColor = theme.Text; }
            _searchFrame.Invalidate(); _list.Invalidate(); _split.Invalidate();
        }

        /// <summary>Scales a design pixel (96 dpi) to the current screen.</summary>
        private int Dpi(int px) { return PaneFonts.Dpi(this, px); }

        private void OnSearchKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { _model.SetQuery(_text.Text, true); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Down && _list.Items.Count > 0) { _list.Focus(); if (_list.SelectedIndex < 0) _list.SelectedIndex = 0; e.Handled = true; }
            else if (e.KeyCode == Keys.Escape && _text.TextLength > 0) { _text.Clear(); e.Handled = e.SuppressKeyPress = true; }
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
                    if (_list.Items.Count > 0) _list.SelectedIndex = 0;
                }
                finally { _list.EndUpdate(); _suppressSelection = false; }
                _model.SelectHit(Selected);
            }
            var noHits = s.Hits.Count == 0;
            _empty.Visible = noHits && s.Status != PaneStatus.Busy;
            _list.Visible = !_empty.Visible;
            if (_empty.Visible)
            {
                _empty.Title = s.Status == PaneStatus.Ready ? Loc.AddinFormat("Pane.NoHits", s.Query) : s.Message;
                _empty.Hint = s.Status == PaneStatus.Idle ? AddinTexts.IdleHint : "";
                _empty.IsError = s.Status == PaneStatus.Error;
                _status.Text = s.Status == PaneStatus.Ready ? s.Message : "";
                _status.ForeColor = _theme.SubText;
            }
            else
            {
                _status.Text = s.Message;
                _status.ForeColor = s.Status == PaneStatus.Error ? _theme.Error : _theme.SubText;
            }
            _openApp.Visible = !string.IsNullOrWhiteSpace(s.Query);
            _list.Invalidate();
        }

        private void OnCanReturnChanged()
        {
            if (IsDisposed) return;
            _back.Visible = _model.Jump != null && _model.Jump.CanReturn;
        }

        /// <summary>"Back to where I was": Outlook returns to the folder and mail the user had before the first jump.</summary>
        internal bool GoBack() { return _model.Jump != null && _model.Jump.ReturnToOrigin(); }

        /// <summary>The "Back to where I was" link is shown (after a jump into Outlook's folders).</summary>
        internal bool BackVisible { get { return _back.Visible; } }

        /// <summary>The preview sits to the right of the list (wide pane) instead of below it.</summary>
        internal bool PreviewIsBeside { get { return _split.Orientation == Orientation.Vertical; } }

        private void OnPreview(PreviewState s)
        {
            if (IsDisposed) return;
            _preview.ShowState(s, HitText.QueryTerms(_model.Query));
        }

        // ---- search box painting and layout ----

        private Rectangle SearchBox()
        {
            return new Rectangle(Dpi(12), Dpi(8), Math.Max(10, _searchFrame.Width - Dpi(24)), Math.Max(10, _searchFrame.Height - Dpi(14)));
        }

        private void LayoutSearch()
        {
            var r = SearchBox();
            var logo = Dpi(20);
            var left = r.X + Dpi(10) + logo + Dpi(8);
            var clearW = Dpi(28);
            _clearRect = new Rectangle(r.Right - clearW - Dpi(2), r.Y, clearW, r.Height);
            var h = _text.Height;
            _text.SetBounds(left, r.Y + Math.Max(0, (r.Height - h) / 2), Math.Max(20, r.Width - (left - r.X) - clearW - Dpi(6)), h);
            _searchFrame.Invalidate();
        }

        private void PaintSearchFrame(object? sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = SearchBox();
            var focused = _text.Focused;
            using (var path = TextPaint.Rounded(r, Dpi(6)))
            {
                using (var back = new SolidBrush(_theme.Surface)) g.FillPath(back, path);
                using (var pen = new Pen(focused ? _theme.Accent : _theme.Border, focused ? 1.5f : 1f)) g.DrawPath(pen, path);
            }
            if (_logo != null)
            {
                var size = Dpi(20);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_logo, new Rectangle(r.X + Dpi(10), r.Y + (r.Height - size) / 2, size, size));
            }
            if (_text.TextLength > 0)
            {
                var c = _clearRect;
                var s = Dpi(4);
                var cx = c.X + c.Width / 2; var cy = c.Y + c.Height / 2;
                using (var pen = new Pen(_theme.SubText, 1.4f))
                {
                    g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                    g.DrawLine(pen, cx - s, cy + s, cx + s, cy - s);
                }
            }
        }

        // ---- splitter ----

        private void ApplySplit()
        {
            // Wide pane (>= 640 px): the preview to the right of the list. Narrower: below it, as before.
            var side = Width >= Dpi(SideBySideWidth);
            if (side != (_split.Orientation == Orientation.Vertical))
            {
                try { _splitting = true; _split.Panel1MinSize = 0; _split.Panel2MinSize = 0; _split.Orientation = side ? Orientation.Vertical : Orientation.Horizontal; }
                finally { _splitting = false; }
            }
            var extent = side ? _split.Width : _split.Height;
            if (extent < (side ? Dpi(SideBySideWidth - 40) : Dpi(320))) return;
            try
            {
                _splitting = true;
                var min = side ? Dpi(240) : Dpi(120);
                _split.Panel1MinSize = min;
                _split.Panel2MinSize = min;
                var d = (int)Math.Round(extent * (side ? _splitRatioSide : _splitRatio));
                _split.SplitterDistance = Math.Max(min, Math.Min(extent - min - _split.SplitterWidth, d));
            }
            catch (InvalidOperationException) { /* too small right now; the next size change tries again */ }
            finally { _splitting = false; }
        }

        private void PaintSplitter(object? sender, PaintEventArgs e)
        {
            var r = _split.SplitterRectangle;
            using (var back = new SolidBrush(_theme.Back)) e.Graphics.FillRectangle(back, r);
            using (var pen = new Pen(_theme.Border))
            {
                if (_split.Orientation == Orientation.Vertical) e.Graphics.DrawLine(pen, r.X + r.Width / 2, r.Y + Dpi(12), r.X + r.Width / 2, r.Bottom - Dpi(12));
                else e.Graphics.DrawLine(pen, r.X + Dpi(12), r.Y + r.Height / 2, r.Right - Dpi(12), r.Y + r.Height / 2);
            }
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
                if (_model.Jump != null) _model.Jump.CanReturnChanged -= OnCanReturnChanged;
                _menu.Dispose();
                _logo?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Fonts and scaling shared by the pane controls: Segoe UI Variable Text where installed (Windows 11), else Segoe UI.</summary>
    internal static class PaneFonts
    {
        private static readonly string Family = FindFamily();

        private static string FindFamily()
        {
            try
            {
                var names = new HashSet<string>(FontFamily.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                if (names.Contains("Segoe UI Variable Text")) return "Segoe UI Variable Text";
                if (names.Contains("Segoe UI")) return "Segoe UI";
            }
            catch (Exception) { }
            return SystemFonts.MessageBoxFont.FontFamily.Name;
        }

        public static Font Pick(float size, FontStyle style)
        {
            try { return new Font(Family, size, style); }
            catch (ArgumentException) { return new Font(SystemFonts.MessageBoxFont.FontFamily, size, style); }
        }

        public static int Dpi(Control c, int px) { return (int)Math.Round(px * c.DeviceDpi / 96.0); }

        public static bool HasIconFont { get { return IconFont.Value; } }
        private static readonly Lazy<bool> IconFont = new Lazy<bool>(() => FontFamily.Families.Any(f => f.Name == "Segoe MDL2 Assets"));
    }
}
