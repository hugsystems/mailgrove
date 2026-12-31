using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    internal sealed partial class SearchPaneView
    {
        /// <summary>
        /// The search text box. It paints its placeholder itself: the cue banner of Windows needs the version 6 common controls, which a host
        /// process does not always provide (the box then stays empty).
        /// </summary>
        internal sealed class SearchBox : TextBox
        {
            private const int WM_PAINT = 0x000F;
            private const int WM_PRINTCLIENT = 0x0318;
            private string _placeholder = "";
            private Color _placeholderColor = SystemColors.GrayText;
            private bool _wasEmpty = true;

            public string Placeholder { get { return _placeholder; } set { _placeholder = value; Invalidate(); } }
            public Color PlaceholderColor { get { return _placeholderColor; } set { _placeholderColor = value; Invalidate(); } }

            protected override void OnTextChanged(EventArgs e)
            {
                var empty = TextLength == 0;
                if (empty != _wasEmpty) { _wasEmpty = empty; Invalidate(); }
                base.OnTextChanged(e);
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if ((m.Msg != WM_PAINT && m.Msg != WM_PRINTCLIENT) || TextLength > 0 || _placeholder.Length == 0) return;
                try
                {
                    using (var g = m.Msg == WM_PAINT ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(m.WParam))
                        TextRenderer.DrawText(g, _placeholder, Font, ClientRectangle, _placeholderColor, BackColor,
                            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                }
                catch (Exception) { /* cosmetic only */ }
            }
        }

        /// <summary>
        /// What the filters share: plain text on the frame like "All / Unread" and "By Date" above Outlook's message list. No box; a grey fill
        /// under the pointer, the accent colour and a line below while the filter is in use, a thin frame for the keyboard focus.
        /// </summary>
        internal abstract class FilterControl : Control
        {
            protected const TextFormatFlags OneLine = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter;
            private bool _hover;
            protected PaneTheme Theme = PaneTheme.Light;

            protected FilterControl()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                         | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
                TabStop = true;
                Height = 28;
            }

            protected int Dpi(int px) { return PaneFonts.Dpi(this, px); }
            /// <summary>The filter restricts the search.</summary>
            protected abstract bool InUse { get; }
            protected abstract string Caption { get; }
            /// <summary>Symbol box before and after the text (0: none).</summary>
            protected abstract int LeadWidth { get; }
            protected abstract int TailWidth { get; }
            protected abstract void PaintSymbols(Graphics g, Rectangle lead, Rectangle tail, Color color);

            public void ApplyTheme(PaneTheme theme) { Theme = theme; BackColor = theme.Frame; ForeColor = theme.FrameText; Invalidate(); }

            /// <summary>Width the filter needs for its symbols and the measured text (so a longer translation is never cut off).</summary>
            public int PreferredWidth()
            {
                return Dpi(8) * 2 + LeadWidth + TailWidth + TextRenderer.MeasureText(Caption, Font, new Size(int.MaxValue, Height), OneLine).Width + Dpi(2);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(Theme.Frame);
                var inner = new Rectangle(0, 0, Width - 1, Height - 1);
                if (_hover)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = TextPaint.Rounded(inner, Dpi(4)))
                    using (var fill = new SolidBrush(Theme.FrameHover)) g.FillPath(fill, path);
                    if (Theme.HighContrast) using (var path = TextPaint.Rounded(inner, Dpi(4))) using (var pen = new Pen(Theme.FrameText)) g.DrawPath(pen, path);
                    g.SmoothingMode = SmoothingMode.None;
                }
                var color = InUse ? Theme.Accent : Theme.FrameText;
                var pad = Dpi(8);
                var text = new Rectangle(pad + LeadWidth, 0, Math.Max(10, Width - 2 * pad - LeadWidth - TailWidth), Height);
                TextRenderer.DrawText(g, Caption, Font, text, color, OneLine | TextFormatFlags.EndEllipsis);
                PaintSymbols(g, new Rectangle(pad, 0, LeadWidth, Height), new Rectangle(Width - pad - TailWidth, 0, TailWidth, Height), color);
                if (InUse)
                    using (var line = new SolidBrush(Theme.Accent)) g.FillRectangle(line, pad, Height - Dpi(2) - Dpi(1), Width - 2 * pad, Dpi(2));
                if (Focused)
                    using (var pen = new Pen(Theme.FrameText, Math.Max(1, Dpi(1)))) g.DrawRectangle(pen, inner);
            }

            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
            protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        }

        /// <summary>
        /// Filter with a list of choices ("All accounts", "Any time"). Click, Space, Enter or Alt+Down open the menu, Up and Down change the
        /// choice. The first choice means "no restriction".
        /// </summary>
        internal sealed class FilterDropdown : FilterControl
        {
            private readonly List<object> _items = new List<object>();
            private int _selected = -1;
            private bool _open;

            public FilterDropdown() { AccessibleRole = AccessibleRole.ComboBox; }

            public IList<object> Items { get { return _items; } }
            public event EventHandler? SelectedIndexChanged;
            public object? SelectedItem { get { return _selected >= 0 && _selected < _items.Count ? _items[_selected] : null; } }

            public int SelectedIndex
            {
                get { return _selected; }
                set
                {
                    if (value < -1 || value >= _items.Count) throw new ArgumentOutOfRangeException(nameof(value));
                    if (value == _selected) return;
                    _selected = value;
                    Invalidate();
                    if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
                    SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            protected override bool InUse { get { return _selected > 0; } }
            protected override string Caption { get { return SelectedItem == null ? "" : SelectedItem.ToString() ?? ""; } }
            protected override int LeadWidth { get { return 0; } }
            protected override int TailWidth { get { return Dpi(14); } }

            protected override void PaintSymbols(Graphics g, Rectangle lead, Rectangle tail, Color color)
            {
                PaneIcons.Draw(g, PaneIcons.Chevron, tail, color, 6.75f);
            }

            protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) ShowMenu(); base.OnMouseDown(e); }
            protected override bool IsInputKey(Keys keyData) { return keyData == Keys.Down || keyData == Keys.Up || base.IsInputKey(keyData); }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter || (e.Alt && e.KeyCode == Keys.Down)) { ShowMenu(); e.Handled = true; }
                else if (e.KeyCode == Keys.Down && _selected < _items.Count - 1) { SelectedIndex = _selected + 1; e.Handled = true; }
                else if (e.KeyCode == Keys.Up && _selected > 0) { SelectedIndex = _selected - 1; e.Handled = true; }
                base.OnKeyDown(e);
            }

            /// <summary>The menu with all choices, the one in use with a check mark (the caller disposes it).</summary>
            internal ContextMenuStrip BuildMenu()
            {
                var menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, Font = Font };
                PaneMenuRenderer.Apply(menu, Theme);
                for (var i = 0; i < _items.Count; i++)
                {
                    var index = i;
                    var item = new ToolStripMenuItem((_items[i].ToString() ?? "").Replace("&", "&&")) { Checked = i == _selected };
                    item.Click += (s, e) => SelectedIndex = index;
                    menu.Items.Add(item);
                }
                return menu;
            }

            private void ShowMenu()
            {
                if (_items.Count == 0) return;
                var menu = BuildMenu();
                _open = true;
                menu.Closed += (s, e) =>
                {
                    _open = false;
                    try { if (IsHandleCreated) BeginInvoke((Action)menu.Dispose); else menu.Dispose(); }   // after the click of the item has run
                    catch (InvalidOperationException) { menu.Dispose(); }
                };
                menu.Show(this, new Point(0, Height));
                if (_selected >= 0) menu.Items[_selected].Select();
            }

            protected override AccessibleObject CreateAccessibilityInstance() { return new Accessible(this); }

            private sealed class Accessible : ControlAccessibleObject
            {
                private readonly FilterDropdown _owner;
                public Accessible(FilterDropdown owner) : base(owner) { _owner = owner; }
                public override string? Value { get { return _owner.Caption; } set { } }
                public override AccessibleStates State { get { return base.State | AccessibleStates.HasPopup | (_owner._open ? AccessibleStates.Expanded : AccessibleStates.Collapsed); } }
                public override string DefaultAction { get { return Loc.Addin("Menu.Open"); } }
                public override void DoDefaultAction() { _owner.ShowMenu(); }
            }
        }

        /// <summary>Filter that is switched on or off ("With attachment"). Click, Space or Enter toggle it.</summary>
        internal sealed class ChipToggle : FilterControl
        {
            private bool _checked;

            public ChipToggle() { AccessibleRole = AccessibleRole.CheckButton; }

            public event EventHandler? CheckedChanged;

            public bool Checked
            {
                get { return _checked; }
                set
                {
                    if (_checked == value) return;
                    _checked = value;
                    Invalidate();
                    if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
                    CheckedChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            protected override bool InUse { get { return _checked; } }
            protected override string Caption { get { return Text; } }
            protected override int LeadWidth { get { return Dpi(16); } }
            protected override int TailWidth { get { return 0; } }

            protected override void PaintSymbols(Graphics g, Rectangle lead, Rectangle tail, Color color)
            {
                PaneIcons.Draw(g, PaneIcons.Clip, new Rectangle(lead.X - Dpi(3), lead.Y, Dpi(16), lead.Height), color, 9f);
            }

            protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) Checked = !Checked; base.OnMouseDown(e); }
            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { Checked = !Checked; e.Handled = true; }
                base.OnKeyDown(e);
            }

            protected override AccessibleObject CreateAccessibilityInstance() { return new Accessible(this); }

            private sealed class Accessible : ControlAccessibleObject
            {
                private readonly ChipToggle _owner;
                public Accessible(ChipToggle owner) : base(owner) { _owner = owner; }
                public override AccessibleStates State { get { return base.State | (_owner._checked ? AccessibleStates.Checked : AccessibleStates.None); } }
                public override string DefaultAction { get { return Loc.Addin(_owner._checked ? "Pane.FilterOff" : "Pane.FilterOn"); } }
                public override void DoDefaultAction() { _owner.Checked = !_owner._checked; }
            }
        }

        /// <summary>
        /// The hits, drawn like Outlook's compact message list: sender in a larger size with the paper clip on the right, subject with the date
        /// on the right, preview line, then folder and account. Never bold and no bar on the left: both mean "unread" in Outlook. Rows go from
        /// edge to edge with a thin line between them.
        /// </summary>
        internal sealed class HitList : ListBox
        {
            private const int WM_CONTEXTMENU = 0x007B;
            private Font? _sender, _icon;
            private int _hover = -1;
            private readonly Dictionary<ArchiveHit, SnippetLine> _snippets = new Dictionary<ArchiveHit, SnippetLine>();
            private string? _termsFor;
            private List<string> _terms = new List<string>();
            internal SearchPaneView? View { get; set; }

            public HitList()
            {
                DrawMode = DrawMode.OwnerDrawFixed;
                BorderStyle = BorderStyle.None;
                IntegralHeight = false;
                DoubleBuffered = true;
                SetStyle(ControlStyles.ResizeRedraw, true);
                FormattingEnabled = true;   // the item text is what a screen reader reads (see OnFormat)
            }

            internal void ResetCaches() { _snippets.Clear(); _hover = -1; }

            /// <summary>The font of the sender line (tests).</summary>
            internal Font SenderFont { get { return _sender ?? Font; } }

            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                _sender?.Dispose(); _icon?.Dispose();
                _sender = PaneFonts.Pick(11f, FontStyle.Regular);
                _icon = PaneIcons.CreateFont(9f);
                ItemHeight = Math.Min(255, Dpi(6) + _sender.Height + Font.Height * 3 + Dpi(2) + Dpi(7));   // 255: the most a list box takes
            }

            private int Dpi(int px) { return PaneFonts.Dpi(this, px); }

            /// <summary>Sender, subject, date and attachment as one text: the name of the row for screen readers.</summary>
            protected override void OnFormat(ListControlConvertEventArgs e)
            {
                if (e.ListItem is ArchiveHit hit)
                {
                    var text = (hit.FromDisplay.Length == 0 ? Loc.Addin("Hit.NoSender") : hit.FromDisplay) + ", " + (hit.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : hit.Subject);
                    if (hit.Date.HasValue) text += ", " + HitText.FormatHeaderDate(hit.Date.Value);
                    e.Value = hit.HasAttachments ? text + ", " + Loc.Addin("Pane.WithAttachment") : text;
                }
                base.OnFormat(e);
            }

            private List<string> Terms()
            {
                var q = View?.Model.Query ?? "";
                if (!string.Equals(q, _termsFor, StringComparison.Ordinal)) { _termsFor = q; _terms = HitText.QueryTerms(q); }
                return _terms;
            }

            private SnippetLine Snippet(ArchiveHit hit)
            {
                if (!_snippets.TryGetValue(hit, out var s))
                {
                    s = HitText.ParseSnippet(hit.Snippet);
                    // The index answers with the matching column: a subject hit repeats the subject. That line adds nothing.
                    if (string.Equals(s.Text.Trim('…', ' '), hit.Subject.Trim(), StringComparison.OrdinalIgnoreCase)) s = SnippetLine.Empty;
                    _snippets[hit] = s;
                }
                return s;
            }

            private void InvalidateRow(int index) { if (index >= 0 && index < Items.Count) Invalidate(GetItemRectangle(index)); }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                var i = IndexFromPoint(e.Location);
                if (i != _hover) { var old = _hover; _hover = i; InvalidateRow(old); InvalidateRow(i); }
                base.OnMouseMove(e);
            }

            protected override void OnMouseLeave(EventArgs e) { var old = _hover; _hover = -1; InvalidateRow(old); base.OnMouseLeave(e); }
            /// <summary>The row with the focus frame: the selected one, or the first while nothing is picked yet (the first key takes it).</summary>
            private int FocusRow { get { return Math.Max(0, SelectedIndex); } }
            protected override void OnGotFocus(EventArgs e) { InvalidateRow(FocusRow); base.OnGotFocus(e); }
            protected override void OnLostFocus(EventArgs e) { InvalidateRow(FocusRow); base.OnLostFocus(e); }
            protected override void OnSelectedIndexChanged(EventArgs e) { InvalidateRow(0); base.OnSelectedIndexChanged(e); }   // the frame leaves the first row

            /// <summary>Scrolls just far enough to show the whole selected row.</summary>
            internal void KeepSelectedInView()
            {
                if (SelectedIndex < 0 || ItemHeight <= 0) return;
                var rows = Math.Max(1, ClientSize.Height / ItemHeight);
                if (SelectedIndex >= TopIndex + rows) TopIndex = SelectedIndex - rows + 1;
            }

            /// <summary>Where the menu opens for the context menu key and Shift+F10: at the selected row, not in the middle of the list.</summary>
            internal Point KeyboardMenuPoint()
            {
                if (SelectedIndex < 0) return new Point(Dpi(12), Dpi(12));
                var row = GetItemRectangle(SelectedIndex);
                return new Point(Dpi(12), Math.Max(0, Math.Min(ClientSize.Height - 1, row.Y + row.Height / 2)));
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_CONTEXTMENU && unchecked((int)m.LParam.ToInt64()) == -1)   // -1: from the keyboard
                {
                    if (SelectedIndex >= 0 && ContextMenuStrip != null) ContextMenuStrip.Show(this, KeyboardMenuPoint());
                    return;
                }
                base.WndProc(ref m);
            }

            protected override void OnDrawItem(DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= Items.Count || View == null) return;
                var theme = View.Theme;
                var hit = (ArchiveHit)Items[e.Index];
                var selected = (e.State & DrawItemState.Selected) != 0;
                var g = e.Graphics;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                var row = e.Bounds;
                var fill = selected ? (Focused ? theme.SelectedActive : theme.Selected) : e.Index == _hover ? theme.Hover : theme.Back;
                using (var b = new SolidBrush(fill)) g.FillRectangle(b, row);
                using (var p = new Pen(theme.Border)) g.DrawLine(p, row.X, row.Bottom - 1, row.Right, row.Bottom - 1);
                if (Focused && e.Index == FocusRow)
                {
                    var w = Math.Max(1, Dpi(1));
                    using (var p = new Pen(selected || !theme.HighContrast ? theme.FocusLine : theme.Text, w)) g.DrawRectangle(p, row.X + w / 2, row.Y + w / 2, row.Width - w, row.Height - 1 - w);
                }
                else if (theme.HighContrast && !selected && e.Index == _hover)
                    using (var p = new Pen(theme.Selected)) g.DrawRectangle(p, row.X, row.Y, row.Width - 1, row.Height - 2);   // no tints there: a frame instead

                var text = selected ? theme.SelectedText : theme.Text;
                var sub = selected ? theme.SelectedSubText : theme.SubText;
                var inverted = theme.HighContrast && selected;   // the row itself has the highlight colour there
                var x = row.X + Dpi(12);
                var right = row.Right - Dpi(12);
                var lineH = Font.Height;
                var y = row.Y + Dpi(6);
                var terms = Terms();
                Action<string, Font, int, int, Color, IList<TextSpan>?> line = (value, font, width, height, color, marks) =>
                    TextPaint.DrawLine(g, value, font, new Rectangle(x, y, Math.Max(10, width), height), color, theme.Highlight, inverted ? null : marks, theme.HighlightText);

                // line 1: sender .... clip
                var senderFont = SenderFont;
                var clipW = hit.HasAttachments ? Dpi(16) : 0;
                if (hit.HasAttachments) PaneIcons.Draw(g, PaneIcons.Clip, new Rectangle(right - clipW + Dpi(2), y, clipW, senderFont.Height), sub, _icon);
                var sender = hit.FromDisplay.Length == 0 ? Loc.Addin("Hit.NoSender") : hit.FromDisplay;
                line(sender, senderFont, right - clipW - (clipW > 0 ? Dpi(4) : 0) - x, senderFont.Height, text, HitText.FindTerms(sender, terms));

                // line 2: subject .... date
                y += senderFont.Height + Dpi(1);
                var date = hit.Date.HasValue ? HitText.FormatListDate(hit.Date.Value, DateTime.Now) : "";
                var dateW = date.Length == 0 ? 0 : TextPaint.Width(g, date, Font);
                if (dateW > 0) TextRenderer.DrawText(g, date, Font, new Rectangle(right - dateW, y, dateW + 2, lineH), text,
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                var subject = hit.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : hit.Subject;
                line(subject, Font, right - dateW - (dateW > 0 ? Dpi(8) : 0) - x, lineH, text, HitText.FindTerms(subject, terms));

                // line 3: preview line (the match context the index delivers); without one the place of the mail moves up
                y += lineH + Dpi(1);
                var snippet = Snippet(hit);
                if (snippet.Text.Length > 0)
                {
                    var marks = new List<TextSpan>(snippet.Marks);
                    marks.AddRange(HitText.FindTerms(snippet.Text, terms));
                    line(snippet.Text, Font, right - x, lineH, sub, HitText.Merge(marks));
                    y += lineH;
                }

                // line 4: folder and account (always, like v1.0)
                line(View.WhereText(hit), Font, right - x, lineH, sub, null);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { _sender?.Dispose(); _icon?.Dispose(); _sender = null; _icon = null; }
                base.Dispose(disposing);
            }
        }

        /// <summary>A short message at the top of an empty list or preview ("Type to search …", "no hits", errors), like Outlook's "We didn't find anything".</summary>
        internal sealed class EmptyState : Control
        {
            private PaneTheme _theme = PaneTheme.Light;
            private string _title = "";
            private string _hint = "";
            private bool _error;

            public EmptyState()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                TabStop = false;
                AccessibleRole = AccessibleRole.StaticText;
            }

            /// <summary>On the background of the mail text instead of the list.</summary>
            public bool OnBody { get; set; }
            public string Title { get { return _title; } set { if (_title == value) return; _title = value; AccessibleName = value; Announce(); Invalidate(); } }
            public string Hint { get { return _hint; } set { if (_hint == value) return; _hint = value; AccessibleDescription = value; Invalidate(); } }
            public bool IsError { get { return _error; } set { if (_error == value) return; _error = value; Invalidate(); } }

            private void Announce() { if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, -1); }

            private Color Back { get { return OnBody ? _theme.Body : _theme.Back; } }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = Back; Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(Back);
                var width = Math.Max(40, Math.Min(Width - PaneFonts.Dpi(this, 24), PaneFonts.Dpi(this, 420)));
                using (var titleFont = PaneFonts.Pick(11f, FontStyle.Regular))
                {
                    var flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.Top;
                    var titleH = _title.Length == 0 ? 0 : TextRenderer.MeasureText(g, _title, titleFont, new Size(width, 0), flags).Height;
                    var hintH = _hint.Length == 0 ? 0 : TextRenderer.MeasureText(g, _hint, Font, new Size(width, 0), flags).Height;
                    var y = PaneFonts.Dpi(this, 32);
                    var x = (Width - width) / 2;
                    if (titleH > 0) { TextRenderer.DrawText(g, _title, titleFont, new Rectangle(x, y, width, titleH), _error ? _theme.Error : OnBody ? _theme.BodyText : _theme.Text, flags); y += titleH + PaneFonts.Dpi(this, 8); }
                    if (hintH > 0) TextRenderer.DrawText(g, _hint, Font, new Rectangle(x, y, width, hintH), _theme.SubText, flags);
                }
            }
        }

        /// <summary>Header lines of the preview, in the order and look of Outlook's reading pane.</summary>
        internal sealed class HeaderData
        {
            public string Subject = "";
            public string From = "";
            public string To = "";
            public string Cc = "";
            public DateTimeOffset? Date;
            /// <summary>Name and size.</summary>
            public List<KeyValuePair<string, string>> Attachments = new List<KeyValuePair<string, string>>();
        }

        /// <summary>Subject, sender, recipients with the date on the right, attachments: the header of Outlook's reading pane without its buttons and picture.</summary>
        internal sealed class PreviewHeader : Control
        {
            private const int MaxAttachmentLines = 3;
            private PaneTheme _theme = PaneTheme.Light;
            private HeaderData _data = new HeaderData();
            private int _laidOutWidth = -1;

            public PreviewHeader()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                TabStop = false;
                AccessibleRole = AccessibleRole.StaticText;
            }

            public string SubjectText { get { return _data.Subject; } }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = theme.Frame; Invalidate(); }

            public void SetData(HeaderData data)
            {
                _data = data;
                AccessibleName = Loc.AddinFormat("Pane.HeaderAccessible", data.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : data.Subject, data.From);
                var more = new List<string>();
                if (data.Date.HasValue) more.Add(HitText.FormatHeaderDate(data.Date.Value));
                if (data.To.Length > 0) more.Add(Loc.Addin("Pane.To") + " " + data.To);
                if (data.Cc.Length > 0) more.Add(Loc.Addin("Pane.Cc") + " " + data.Cc);
                if (data.Attachments.Count > 0) more.Add(Loc.Addin("Pane.Attachments") + ": " + string.Join("; ", data.Attachments.Select(a => a.Key)));
                AccessibleDescription = string.Join(", ", more);
                Relayout();
                Invalidate();
            }

            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if (Width != _laidOutWidth) { Relayout(); Invalidate(); }
            }

            private void Relayout()
            {
                if (Width <= 0) return;
                _laidOutWidth = Width;
                using (var g = CreateGraphics()) Height = Render(g, Width, false);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(_theme.Frame);
                Render(e.Graphics, Width, true);
            }

            private int Render(Graphics g, int width, bool draw)
            {
                var margin = PaneFonts.Dpi(this, 12);
                var gap = PaneFonts.Dpi(this, 8);
                var w = Math.Max(40, width - margin * 2);
                var one = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.Left | TextFormatFlags.VerticalCenter;
                var y = PaneFonts.Dpi(this, 10);
                using (var subjectFont = PaneFonts.Pick(13f, FontStyle.Regular))
                using (var senderFont = PaneFonts.Pick(11f, FontStyle.Regular))
                using (var icon = PaneIcons.CreateFont(9f))
                {
                    var rowH = Font.Height + PaneFonts.Dpi(this, 2);
                    var subject = _data.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : _data.Subject;
                    foreach (var line in TextPaint.Wrap(g, subject, subjectFont, w, 3))
                    {
                        if (draw) TextRenderer.DrawText(g, line, subjectFont, new Rectangle(margin, y, w, subjectFont.Height), _theme.FrameText, one);
                        y += subjectFont.Height;
                    }
                    y += PaneFonts.Dpi(this, 6);

                    // The date stands at the right end of the "To" line, or of the sender while the recipients are not known yet.
                    var date = _data.Date.HasValue ? HitText.FormatHeaderDate(_data.Date.Value) : "";
                    var dateW = date.Length == 0 ? 0 : TextPaint.Width(g, date, Font);
                    var besideDate = w - (dateW > 0 ? dateW + gap : 0);
                    var hasTo = _data.To.Length > 0;
                    if (draw) TextRenderer.DrawText(g, _data.From.Length == 0 ? Loc.Addin("Hit.NoSender") : _data.From, senderFont, new Rectangle(margin, y, hasTo ? w : besideDate, senderFont.Height), _theme.FrameText, one | TextFormatFlags.EndEllipsis);
                    var dateRow = new Rectangle(margin + w - dateW, hasTo ? y + senderFont.Height + PaneFonts.Dpi(this, 2) : y, dateW + 2, hasTo ? rowH : senderFont.Height);
                    if (draw && dateW > 0) TextRenderer.DrawText(g, date, Font, dateRow, _theme.FrameSubText, one);
                    y += senderFont.Height + PaneFonts.Dpi(this, 2);
                    if (hasTo)
                    {
                        if (draw) Recipients(g, "Pane.To", _data.To, new Rectangle(margin, y, besideDate, rowH), one);
                        y += rowH;
                    }
                    if (_data.Cc.Length > 0)
                    {
                        if (draw) Recipients(g, "Pane.Cc", _data.Cc, new Rectangle(margin, y, w, rowH), one);
                        y += rowH;
                    }

                    if (_data.Attachments.Count > 0)
                    {
                        y += PaneFonts.Dpi(this, 4);
                        var clipW = PaneFonts.Dpi(this, 20);
                        if (draw) PaneIcons.Draw(g, PaneIcons.Clip, new Rectangle(margin - PaneFonts.Dpi(this, 2), y, clipW - PaneFonts.Dpi(this, 4), rowH), _theme.FrameSubText, icon);
                        foreach (var text in AttachmentLines(g, w - clipW))
                        {
                            if (draw) TextRenderer.DrawText(g, text, Font, new Rectangle(margin + clipW, y, w - clipW, rowH), _theme.FrameText, one);
                            y += rowH;
                        }
                    }
                    y += PaneFonts.Dpi(this, 8);
                }
                if (draw) using (var pen = new Pen(_theme.Border)) g.DrawLine(pen, 0, y - 1, width, y - 1);
                return y;
            }

            private void Recipients(Graphics g, string labelKey, string value, Rectangle r, TextFormatFlags flags)
            {
                if (value.Length == 0) return;
                var label = Loc.Addin(labelKey);
                var labelW = TextPaint.Width(g, label, Font) + PaneFonts.Dpi(this, 6);
                TextRenderer.DrawText(g, label, Font, r, _theme.FrameSubText, flags);
                TextRenderer.DrawText(g, value, Font, new Rectangle(r.X + labelW, r.Y, Math.Max(10, r.Width - labelW), r.Height), _theme.FrameText, flags | TextFormatFlags.EndEllipsis);
            }

            /// <summary>All on one line when they fit, else one per line: a long name is shortened, never its size; the rest is counted.</summary>
            private List<string> AttachmentLines(Graphics g, int width)
            {
                var all = _data.Attachments;
                Func<KeyValuePair<string, string>, string> size = a => a.Value.Length == 0 ? "" : " (" + a.Value + ")";
                var joined = string.Join("    ", all.Select(a => a.Key + size(a)));
                if (TextPaint.Width(g, joined, Font) <= width) return new List<string> { joined };
                var shown = all.Count <= MaxAttachmentLines ? all.Count : MaxAttachmentLines - 1;
                var lines = all.Take(shown).Select(a => TextPaint.Fit(g, a.Key, Font, Math.Max(20, width - TextPaint.Width(g, size(a), Font))) + size(a)).ToList();
                if (shown < all.Count) lines.Add(Loc.AddinFormat("Pane.MoreAttachments", all.Count - shown));
                return lines;
            }
        }

        /// <summary>
        /// The reading preview: header, attachment list and text of the selected mail. The text sits in a read-only RichTextBox: plain
        /// text only (no HTML, no scripts, no links that open, no remote content), follows the dark theme and high contrast.
        /// </summary>
        internal sealed class PreviewPanel : Panel
        {
            public const int MaxShownChars = 60000;
            private PaneTheme _theme = PaneTheme.Light;
            private readonly PreviewHeader _header = new PreviewHeader();
            private readonly Panel _bodyHost = new Panel();
            private readonly RichTextBox _body = new RichTextBox();
            private readonly Font _bodyFont = PaneFonts.Pick(9.5f, FontStyle.Regular);
            private readonly EmptyState _message = new EmptyState { OnBody = true };
            private PreviewStatus _status = PreviewStatus.None;
            private PreviewState _state = new PreviewState();
            private IList<string> _terms = new string[0];

            /// <summary>Esc in the text: the pane puts the focus back into the list.</summary>
            public event Action? BackToList;

            public PreviewPanel()
            {
                Name = "MailgrovePreview";
                _bodyHost.Padding = new Padding(PaneFonts.Dpi(this, 12), PaneFonts.Dpi(this, 8), PaneFonts.Dpi(this, 2), PaneFonts.Dpi(this, 4));
                _body.Dock = DockStyle.Fill;
                _body.ReadOnly = true;
                _body.BorderStyle = BorderStyle.None;
                _body.DetectUrls = false;          // nothing in a mail becomes clickable here
                _body.WordWrap = true;
                _body.ScrollBars = RichTextBoxScrollBars.Vertical;
                _body.HideSelection = false;
                _body.Font = _bodyFont;
                _body.AccessibleName = Loc.Addin("Pane.BodyName");
                _body.TabIndex = 0;
                _body.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { e.Handled = e.SuppressKeyPress = true; BackToList?.Invoke(); } };
                _bodyHost.Controls.Add(_body);
                Controls.Add(_bodyHost);
                Controls.Add(_message);
                Controls.Add(_header);
                SetNone();
            }

            /// <summary>
            /// Header on top, text or message below. Not docked: Windows Forms sorts its children by their window order, which changes when a hidden
            /// part gets its window later, and the message then lay over the header.
            /// </summary>
            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                var top = 0;
                if (_header.Visible) { _header.SetBounds(0, 0, ClientSize.Width, _header.Height); top = _header.Height; }
                var rest = new Rectangle(0, top, ClientSize.Width, Math.Max(0, ClientSize.Height - top));
                _bodyHost.Bounds = rest;
                _message.Bounds = rest;
            }

            public PreviewStatus Status { get { return _status; } }
            public string SubjectText { get { return _header.Visible ? _header.SubjectText : ""; } }
            public string BodyText { get { return _bodyHost.Visible ? _body.Text : ""; } }
            public string MessageText { get { return _message.Visible ? _message.Title : ""; } }
            public bool MessageIsError { get { return _message.Visible && _message.IsError; } }
            /// <summary>The message of the current state whether or not the panel is on screen (the pane's own note line shows the Outlook states).</summary>
            internal string StateMessage { get { return _message.Title; } }

            public void ApplyTheme(PaneTheme theme)
            {
                var changed = !ReferenceEquals(theme, _theme);
                _theme = theme;
                BackColor = theme.Body;
                _header.ApplyTheme(theme);
                _bodyHost.BackColor = theme.Body;
                _body.BackColor = theme.Body; _body.ForeColor = theme.BodyText;
                NativeTheme.Apply(_body, theme.Body.GetBrightness() < 0.5f && !theme.HighContrast);
                _message.ApplyTheme(theme);
                // The marks inside the text carry the colours of the old theme.
                if (changed && _status == PreviewStatus.Ready && _state.Preview != null) SetBody(_state.Preview, _terms);
            }

            public void ShowState(PreviewState s, IList<string> terms)
            {
                _status = s.Status;
                _state = s; _terms = terms;
                switch (s.Status)
                {
                    case PreviewStatus.Ready when s.Preview != null:
                        _header.SetData(FromPreview(s.Preview));
                        _header.Visible = true;
                        SetBody(s.Preview, terms);
                        _bodyHost.Visible = true; _message.Visible = false;
                        break;
                    case PreviewStatus.Loading:
                        ShowMessage(s.Hit, Loc.Addin("Pane.PreviewLoading"), false);
                        break;
                    case PreviewStatus.Error:
                        ShowMessage(s.Hit, s.Message, true);
                        break;
                    case PreviewStatus.InOutlook:
                    case PreviewStatus.InOutlookWindow:
                        // Outlook shows the mail itself; the preview area is collapsed and says nothing.
                        ShowMessage(s.Hit, "", false);
                        break;
                    case PreviewStatus.OutlookFailed:
                        ShowMessage(s.Hit, Loc.Addin("Pane.OutlookFailed"), true);
                        break;
                    default:
                        SetNone();
                        break;
                }
            }

            private void SetNone()
            {
                _status = PreviewStatus.None;
                _header.Visible = false; _bodyHost.Visible = false;
                _message.Title = Loc.Addin("Pane.SelectToPreview");
                _message.IsError = false;
                _message.Visible = true;
            }

            private void ShowMessage(ArchiveHit? hit, string text, bool error)
            {
                if (hit != null)
                {
                    _header.SetData(new HeaderData { Subject = hit.Subject, From = hit.FromDisplay, Date = hit.Date });
                    _header.Visible = true;
                }
                else _header.Visible = false;
                _bodyHost.Visible = false;
                _message.Title = text;
                _message.IsError = error;
                _message.Visible = true;
            }

            private static HeaderData FromPreview(MailPreview p)
            {
                var data = new HeaderData
                {
                    Subject = p.Subject, From = DisplayAddress(p.From), To = string.Join("; ", p.To.Select(DisplayAddress)),
                    Cc = string.Join("; ", p.Cc.Select(DisplayAddress)), Date = p.Date,
                };
                foreach (var a in p.Attachments)
                    if (!a.Inline) data.Attachments.Add(new KeyValuePair<string, string>(a.Name, HitText.FormatSize(a.Size)));
                return data;
            }

            /// <summary>"Anna Berger &lt;anna@x&gt;" is shown as "Anna Berger", the address stays in the tool tip of the full header (here: the name only, like Outlook's list).</summary>
            private static string DisplayAddress(string s)
            {
                s = (s ?? "").Trim();
                var lt = s.IndexOf('<');
                return lt > 0 && s.EndsWith(">", StringComparison.Ordinal) ? s.Substring(0, lt).Trim().Trim('"') + " <" + s.Substring(lt + 1, s.Length - lt - 2) + ">" : s;
            }

            private void SetBody(MailPreview p, IList<string> terms)
            {
                var text = Normalize(p.Text, p.TextTruncated);
                _body.SuspendLayout();
                try
                {
                    _body.Clear();
                    _body.SelectionBackColor = _theme.Body;
                    _body.SelectionColor = _theme.BodyText;
                    _body.Text = text.Length == 0 ? Loc.Addin("Pane.NoText") : text;
                    if (text.Length > 0)
                    {
                        var spans = HitText.FindTerms(_body.Text, terms);
                        for (var i = 0; i < spans.Count && i < 300; i++)
                        {
                            _body.Select(spans[i].Start, spans[i].Length);
                            _body.SelectionBackColor = _theme.Highlight;
                            _body.SelectionColor = _theme.HighlightText;
                        }
                    }
                    _body.Select(0, 0);
                    _body.ScrollToCaret();
                }
                finally { _body.ResumeLayout(); }
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) _bodyFont.Dispose();
            }

            /// <summary>Plain text for the box: line breaks unified, control characters out, runs of blank lines collapsed, very long text cut.</summary>
            internal static string Normalize(string? text, bool alreadyCut)
            {
                if (string.IsNullOrEmpty(text)) return "";
                var sb = new StringBuilder(Math.Min(text!.Length, MaxShownChars + 64));
                var blank = 0;
                var lineStart = 0;
                for (var i = 0; i < text.Length && sb.Length < MaxShownChars; i++)
                {
                    var c = text[i];
                    if (c == '\r') continue;
                    if (c == '\n')
                    {
                        var onlySpace = true;
                        for (var k = lineStart; k < sb.Length; k++) if (sb[k] != ' ' && sb[k] != '\t') { onlySpace = false; break; }
                        if (onlySpace) sb.Length = lineStart;
                        blank = onlySpace ? blank + 1 : 0;
                        if (blank <= 1) sb.Append('\n');   // at most one empty line in a row
                        lineStart = sb.Length;
                        continue;
                    }
                    if (c == '\t') { sb.Append("    "); continue; }
                    if (char.IsControl(c) || c == '\u200B' || c == '\uFEFF') continue;
                    sb.Append(c);
                }
                var result = sb.ToString().Trim('\n', ' ');
                if (alreadyCut || sb.Length >= MaxShownChars) result += "\n\n" + Loc.Addin("Pane.PreviewCut");
                return result;
            }
        }
    }
}
