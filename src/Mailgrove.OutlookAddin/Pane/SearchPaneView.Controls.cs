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
        /// Filter chip: a flat pill that follows the pane theme (the system combo box ignores dark colours). Click, Space, Enter or
        /// Alt+Down open a menu with the items; the chosen item is shown. A choice other than the first is tinted green.
        /// </summary>
        internal sealed class FilterDropdown : Control
        {
            private readonly List<object> _items = new List<object>();
            private int _selected = -1;
            private bool _hover;
            private PaneTheme _theme = PaneTheme.Light;

            public FilterDropdown()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                         | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
                TabStop = true;
                Cursor = Cursors.Hand;
                Height = 28;
                AccessibleRole = AccessibleRole.ComboBox;
            }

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
                    SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = theme.Back; ForeColor = theme.Text; Invalidate(); }

            /// <summary>Width the dropdown needs for its current text and the chevron.</summary>
            public int PreferredWidth()
            {
                var text = SelectedItem == null ? "" : SelectedItem.ToString() ?? "";
                var w = TextRenderer.MeasureText(text, Font, new Size(int.MaxValue, Height), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
                return PaneFonts.Dpi(this, 12) * 2 + PaneFonts.Dpi(this, 14) + w + PaneFonts.Dpi(this, 4);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(_theme.Back);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(0, 0, Width - 1, Height - 1);
                var active = _selected > 0;
                using (var path = TextPaint.Rounded(r, Height / 2))
                {
                    using (var fill = new SolidBrush(active ? _theme.Selected : (_hover || Focused ? _theme.Hover : _theme.Surface))) g.FillPath(fill, path);
                    using (var pen = new Pen(Focused || active ? _theme.Accent : _theme.Border, Focused ? 1.6f : 1f)) g.DrawPath(pen, path);
                }
                var pad = PaneFonts.Dpi(this, 12);
                var chevron = PaneFonts.Dpi(this, 14);
                var text = SelectedItem == null ? "" : SelectedItem.ToString();
                TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Math.Max(10, Width - pad - chevron - pad), Height), active && !_theme.HighContrast ? _theme.SelectedText : _theme.Text,
                    TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                var cx = Width - pad - chevron / 2f; var cy = Height / 2f; var s = chevron / 4f;
                using (var pen = new Pen(_theme.SubText, 1.6f)) { g.DrawLine(pen, cx - s, cy - s / 2, cx, cy + s / 2); g.DrawLine(pen, cx, cy + s / 2, cx + s, cy - s / 2); }
            }

            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
            protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
            protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) ShowMenu(); base.OnMouseDown(e); }
            protected override bool IsInputKey(Keys keyData) { return keyData == Keys.Down || keyData == Keys.Up || base.IsInputKey(keyData); }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter || (e.Alt && e.KeyCode == Keys.Down)) { ShowMenu(); e.Handled = true; }
                else if (e.KeyCode == Keys.Down && _selected < _items.Count - 1) { SelectedIndex = _selected + 1; e.Handled = true; }
                else if (e.KeyCode == Keys.Up && _selected > 0) { SelectedIndex = _selected - 1; e.Handled = true; }
                base.OnKeyDown(e);
            }

            private void ShowMenu()
            {
                if (_items.Count == 0) return;
                var menu = new ContextMenuStrip { BackColor = _theme.Surface, ForeColor = _theme.Text, ShowImageMargin = false, Font = Font };
                for (var i = 0; i < _items.Count; i++)
                {
                    var index = i;
                    var item = new ToolStripMenuItem(_items[i].ToString()) { Checked = i == _selected, BackColor = _theme.Surface, ForeColor = _theme.Text };
                    item.Click += (s, e) => SelectedIndex = index;
                    menu.Items.Add(item);
                }
                menu.MinimumSize = new Size(Width, 0);
                menu.Closed += (s, e) => BeginInvoke((Action)menu.Dispose);
                menu.Show(this, new Point(0, Height));
            }
        }

        /// <summary>Filter chip that is switched on or off ("With attachment"). Click, Space or Enter toggle it.</summary>
        internal sealed class ChipToggle : Control
        {
            private bool _checked;
            private bool _hover;
            private PaneTheme _theme = PaneTheme.Light;
            private Font? _icon;

            public ChipToggle()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
                TabStop = true;
                Cursor = Cursors.Hand;
                Height = 28;
                AccessibleRole = AccessibleRole.CheckButton;
            }

            public event EventHandler? CheckedChanged;

            public bool Checked
            {
                get { return _checked; }
                set { if (_checked == value) return; _checked = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
            }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = theme.Back; Invalidate(); }

            /// <summary>Width the chip needs for its icon and the measured text (so a longer translation is never cut off).</summary>
            public int PreferredWidth()
            {
                var text = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, Height), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
                return PaneFonts.Dpi(this, 10) * 2 + PaneFonts.Dpi(this, 16) + PaneFonts.Dpi(this, 2) + text + PaneFonts.Dpi(this, 2);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(_theme.Back);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(0, 0, Width - 1, Height - 1);
                var textColor = _checked ? (_theme.HighContrast ? _theme.SelectedText : _theme.SelectedText) : _theme.Text;
                using (var path = TextPaint.Rounded(r, Height / 2))
                {
                    using (var fill = new SolidBrush(_checked ? _theme.Selected : (_hover || Focused ? _theme.Hover : _theme.Surface))) g.FillPath(fill, path);
                    using (var pen = new Pen(_checked || Focused ? _theme.Accent : _theme.Border, Focused ? 1.6f : 1f)) g.DrawPath(pen, path);
                }
                var pad = PaneFonts.Dpi(this, 10);
                var iconW = PaneFonts.Dpi(this, 16);
                DrawClip(g, new Rectangle(pad, 0, iconW, Height), _checked ? _theme.Accent : _theme.SubText);
                TextRenderer.DrawText(g, Text, Font, new Rectangle(pad + iconW + PaneFonts.Dpi(this, 2), 0, Math.Max(10, Width - pad * 2 - iconW), Height), textColor,
                    TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }

            private void DrawClip(Graphics g, Rectangle r, Color color)
            {
                if (PaneFonts.HasIconFont)
                {
                    _icon = _icon ?? new Font("Segoe MDL2 Assets", 9f);
                    TextRenderer.DrawText(g, "\uE723", _icon, r, color, TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    return;
                }
                HitList.DrawDrawnClip(g, r, color);
            }

            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
            protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
            protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) Checked = !Checked; base.OnMouseDown(e); }
            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { Checked = !Checked; e.Handled = true; }
                base.OnKeyDown(e);
            }
            protected override void Dispose(bool disposing) { if (disposing) _icon?.Dispose(); base.Dispose(disposing); }
        }

        /// <summary>
        /// Owner-drawn result list in the Outlook style: sender (bold) and date, subject, preview line, folder and account; attachment symbol,
        /// rounded selection with a green bar on the left, quiet green highlight of the matched words.
        /// </summary>
        internal sealed class HitList : ListBox
        {
            private Font? _bold, _small, _icon;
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
            }

            internal void ResetCaches() { _snippets.Clear(); _hover = -1; }

            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                _bold?.Dispose(); _small?.Dispose(); _icon?.Dispose();
                _bold = new Font(Font, FontStyle.Bold);
                _small = new Font(Font.FontFamily, Math.Max(7f, Font.Size - 1f));
                _icon = PaneFonts.HasIconFont ? new Font("Segoe MDL2 Assets", Font.Size) : null;
                ItemHeight = Font.Height * 4 + Dpi(3) + Dpi(20);
            }

            private int Dpi(int px) { return PaneFonts.Dpi(this, px); }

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

            protected override void OnMouseMove(MouseEventArgs e)
            {
                var i = IndexFromPoint(e.Location);
                if (i != _hover)
                {
                    var old = _hover; _hover = i;
                    if (old >= 0 && old < Items.Count) Invalidate(GetItemRectangle(old));
                    if (i >= 0 && i < Items.Count) Invalidate(GetItemRectangle(i));
                }
                base.OnMouseMove(e);
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                var old = _hover; _hover = -1;
                if (old >= 0 && old < Items.Count) Invalidate(GetItemRectangle(old));
                base.OnMouseLeave(e);
            }

            protected override void OnDrawItem(DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= Items.Count || View == null) return;
                var theme = View.Theme;
                var hit = (ArchiveHit)Items[e.Index];
                var selected = (e.State & DrawItemState.Selected) != 0;
                var hover = !selected && e.Index == _hover;
                var g = e.Graphics;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(theme.Back)) g.FillRectangle(b, e.Bounds);

                var card = Rectangle.Inflate(e.Bounds, -Dpi(6), -Dpi(2));
                if (selected || hover)
                {
                    using (var path = TextPaint.Rounded(card, Dpi(6)))
                    using (var b = new SolidBrush(selected ? theme.Selected : theme.Hover)) g.FillPath(b, path);
                }
                if (selected)
                {
                    var bar = new Rectangle(card.X, card.Y + Dpi(10), Dpi(3), Math.Max(4, card.Height - Dpi(20)));
                    using (var path = TextPaint.Rounded(bar, 1))
                    using (var b = new SolidBrush(theme.Accent)) g.FillPath(b, path);
                }

                var text = selected ? theme.SelectedText : theme.Text;
                var sub = selected && theme.HighContrast ? theme.SelectedText : theme.SubText;
                var tint = selected ? Blend(theme.Selected, theme.Accent, 0.28f) : theme.Highlight;
                if (theme.HighContrast) tint = Color.Transparent;
                var x = card.X + Dpi(14);
                var right = card.Right - Dpi(10);
                var lineH = Font.Height;
                var gap = Dpi(1);
                var y = card.Y + Dpi(6);
                var small = _small ?? Font;
                var bold = _bold ?? Font;
                var terms = Terms();

                // line 1: sender (bold) .... [clip] date
                var date = hit.Date.HasValue ? HitText.FormatListDate(hit.Date.Value, DateTime.Now) : "";
                var dateW = TextPaint.Width(g, date, small);
                if (date.Length > 0) TextRenderer.DrawText(g, date, small, new Rectangle(right - dateW, y, dateW + 2, lineH), sub,
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                var rightEdge = right - (date.Length > 0 ? dateW + Dpi(6) : 0);
                if (hit.HasAttachments)
                {
                    var clipW = Dpi(14);
                    DrawClip(g, new Rectangle(rightEdge - clipW, y, clipW, lineH), sub);
                    rightEdge -= clipW + Dpi(4);
                }
                var sender = hit.FromDisplay.Length == 0 ? Loc.Addin("Hit.NoSender") : hit.FromDisplay;
                TextPaint.DrawLine(g, sender, bold, new Rectangle(x, y, Math.Max(10, rightEdge - x), lineH), text, tint, HitText.FindTerms(sender, terms));

                // line 2: subject
                y += lineH + gap;
                var subject = hit.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : hit.Subject;
                TextPaint.DrawLine(g, subject, Font, new Rectangle(x, y, right - x, lineH), text, tint, HitText.FindTerms(subject, terms));

                // line 3: preview line (the match context the index delivers), matches highlighted
                y += lineH + gap;
                var snippet = Snippet(hit);
                if (snippet.Text.Length > 0)
                {
                    var marks = new List<TextSpan>(snippet.Marks);
                    marks.AddRange(HitText.FindTerms(snippet.Text, terms));
                    TextPaint.DrawLine(g, snippet.Text, Font, new Rectangle(x, y, right - x, lineH), sub, tint, HitText.Merge(marks));
                }

                // line 4: folder and account, small
                y += lineH + gap;
                var where = View.WhereText(hit);   // folder and account, the account always (like v1.0)
                TextPaint.DrawLine(g, where, small, new Rectangle(x, y, right - x, lineH), sub, tint, null);

                if (!selected && !hover && e.Index + 1 != SelectedIndex)
                    using (var p = new Pen(Color.FromArgb(90, theme.Border))) g.DrawLine(p, x, e.Bounds.Bottom - 1, right, e.Bounds.Bottom - 1);
            }

            private static Color Blend(Color a, Color b, float t)
            {
                return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
            }

            private void DrawClip(Graphics g, Rectangle r, Color color)
            {
                if (_icon != null)
                {
                    TextRenderer.DrawText(g, "\uE723", _icon, r, color, TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    return;
                }
                DrawDrawnClip(g, r, color);
            }

            /// <summary>A small drawn paper clip for machines without the Segoe MDL2 icon font.</summary>
            internal static void DrawDrawnClip(Graphics g, Rectangle r, Color color)
            {
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(color, 1.3f))
                {
                    var x = r.X + r.Width / 2f; var y = r.Y + 3f; var h = r.Height - 6f; var w = Math.Max(4f, r.Width * 0.38f);
                    g.DrawArc(pen, x - w / 2, y, w, w, 180, 180);
                    g.DrawLine(pen, x - w / 2, y + w / 2, x - w / 2, y + h);
                    g.DrawLine(pen, x + w / 2, y + w / 2, x + w / 2, y + h - w / 2);
                    g.DrawArc(pen, x - w / 2 + 1.5f, y + h - w, w - 3f, w, 0, 180);
                }
                g.SmoothingMode = old;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { _bold?.Dispose(); _small?.Dispose(); _icon?.Dispose(); }
                base.Dispose(disposing);
            }
        }

        /// <summary>Centred message with the Mailgrove logo: the empty state ("Type to search your Mailgrove archive"), "no hits", errors.</summary>
        internal sealed class EmptyState : Control
        {
            private PaneTheme _theme = PaneTheme.Light;
            private Bitmap? _logo;
            private string _title = "";
            private string _hint = "";
            private bool _error;
            private bool _showLogo = true;

            public EmptyState()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                TabStop = false;
                AccessibleRole = AccessibleRole.StaticText;
            }

            public string Title { get { return _title; } set { if (_title == value) return; _title = value; AccessibleName = value; Invalidate(); } }
            public string Hint { get { return _hint; } set { if (_hint == value) return; _hint = value; Invalidate(); } }
            public bool IsError { get { return _error; } set { if (_error == value) return; _error = value; Invalidate(); } }
            public bool ShowLogo { get { return _showLogo; } set { if (_showLogo == value) return; _showLogo = value; Invalidate(); } }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = theme.Back; Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(_theme.Back);
                var width = Math.Max(40, Width - PaneFonts.Dpi(this, 48));
                using (var titleFont = PaneFonts.Pick(10.5f, FontStyle.Regular))
                using (var hintFont = PaneFonts.Pick(9f, FontStyle.Regular))
                {
                    var flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.Top;
                    var titleH = _title.Length == 0 ? 0 : TextRenderer.MeasureText(g, _title, titleFont, new Size(width, 0), flags).Height;
                    var hintH = _hint.Length == 0 ? 0 : TextRenderer.MeasureText(g, _hint, hintFont, new Size(width, 0), flags).Height;
                    var logo = _showLogo ? PaneFonts.Dpi(this, 56) : 0;
                    var gap = PaneFonts.Dpi(this, 12);
                    var total = logo + (logo > 0 ? gap : 0) + titleH + (hintH > 0 ? PaneFonts.Dpi(this, 6) + hintH : 0);
                    var y = Math.Max(PaneFonts.Dpi(this, 8), (Height - total) / 2 - PaneFonts.Dpi(this, 8));
                    if (logo > 0)
                    {
                        _logo = _logo ?? Branding.Load("mailgrove-256");
                        if (_logo != null)
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.DrawImage(_logo, new Rectangle((Width - logo) / 2, y, logo, logo));
                        }
                        y += logo + gap;
                    }
                    var x = (Width - width) / 2;
                    if (titleH > 0) { TextRenderer.DrawText(g, _title, titleFont, new Rectangle(x, y, width, titleH), _error ? _theme.Error : _theme.Text, flags); y += titleH + PaneFonts.Dpi(this, 6); }
                    if (hintH > 0) TextRenderer.DrawText(g, _hint, hintFont, new Rectangle(x, y, width, hintH), _theme.SubText, flags);
                }
            }

            protected override void Dispose(bool disposing) { if (disposing) _logo?.Dispose(); base.Dispose(disposing); }
        }

        /// <summary>Header lines of the preview (from, to, date, subject, attachments), in the order and look of Outlook's reading pane.</summary>
        internal sealed class HeaderData
        {
            public string Subject = "";
            public string From = "";
            public string To = "";
            public string Cc = "";
            public DateTimeOffset? Date;
            public List<string> Attachments = new List<string>();
        }

        internal sealed class PreviewHeader : Control
        {
            private PaneTheme _theme = PaneTheme.Light;
            private HeaderData _data = new HeaderData();
            private int _laidOutWidth = -1;

            public PreviewHeader()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                TabStop = false;
                AccessibleRole = AccessibleRole.StaticText;
            }

            public string SubjectText { get { return _data.Subject; } }

            public void ApplyTheme(PaneTheme theme) { _theme = theme; BackColor = theme.Back; Invalidate(); }

            public void SetData(HeaderData data)
            {
                _data = data;
                AccessibleName = Loc.AddinFormat("Pane.HeaderAccessible", data.Subject, data.From);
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
                e.Graphics.Clear(_theme.Back);
                Render(e.Graphics, Width, true);
            }

            private int Render(Graphics g, int width, bool draw)
            {
                var margin = PaneFonts.Dpi(this, 14);
                var w = Math.Max(40, width - margin * 2);
                var wrap = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.Top;
                var one = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.VerticalCenter;
                var y = PaneFonts.Dpi(this, 10);
                using (var subjectFont = PaneFonts.Pick(10.5f, FontStyle.Bold))
                using (var font = PaneFonts.Pick(9f, FontStyle.Regular))
                using (var labelFont = PaneFonts.Pick(9f, FontStyle.Regular))
                {
                    var subject = _data.Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : _data.Subject;
                    var maxSubject = subjectFont.Height * 3;
                    var subjectH = Math.Min(maxSubject, TextRenderer.MeasureText(g, subject, subjectFont, new Size(w, 0), wrap).Height);
                    if (draw) TextRenderer.DrawText(g, subject, subjectFont, new Rectangle(margin, y, w, subjectH), _theme.Text, wrap);
                    y += subjectH + PaneFonts.Dpi(this, 6);

                    // Label column as wide as the longest label in the current language (must not be cut), at least 52 px.
                    var labelW = PaneFonts.Dpi(this, 52);
                    foreach (var key in new[] { "Pane.From", "Pane.To", "Pane.Cc", "Pane.Date", "Pane.Attachments" })
                        labelW = Math.Max(labelW, TextRenderer.MeasureText(g, Loc.Addin(key), labelFont).Width + PaneFonts.Dpi(this, 8));
                    labelW = Math.Min(labelW, w / 3);
                    var rowH = font.Height + PaneFonts.Dpi(this, 2);
                    Action<string, string> row = (label, value) =>
                    {
                        if (value.Length == 0) return;
                        if (draw)
                        {
                            TextRenderer.DrawText(g, label, labelFont, new Rectangle(margin, y, labelW, rowH), _theme.SubText, one);
                            TextRenderer.DrawText(g, value, font, new Rectangle(margin + labelW, y, w - labelW, rowH), _theme.Text, one);
                        }
                        y += rowH;
                    };
                    row(Loc.Addin("Pane.From"), _data.From);
                    row(Loc.Addin("Pane.To"), _data.To);
                    row(Loc.Addin("Pane.Cc"), _data.Cc);
                    row(Loc.Addin("Pane.Date"), _data.Date.HasValue ? HitText.FormatListDate(_data.Date.Value, DateTime.Now) : "");

                    if (_data.Attachments.Count > 0)
                    {
                        var list = string.Join("  ·  ", _data.Attachments);
                        var listH = Math.Min(font.Height * 2, TextRenderer.MeasureText(g, list, font, new Size(w - labelW, 0), wrap).Height);
                        if (draw)
                        {
                            TextRenderer.DrawText(g, Loc.Addin("Pane.Attachments"), labelFont, new Rectangle(margin, y, labelW, rowH), _theme.SubText, one);
                            TextRenderer.DrawText(g, list, font, new Rectangle(margin + labelW, y, w - labelW, listH), _theme.Text, wrap);
                        }
                        y += Math.Max(rowH, listH);
                    }
                    y += PaneFonts.Dpi(this, 10);
                }
                if (draw) using (var pen = new Pen(_theme.Border)) g.DrawLine(pen, margin, y - 1, width - margin, y - 1);
                return y;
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
            private readonly EmptyState _message = new EmptyState();
            private PreviewStatus _status = PreviewStatus.None;

            public PreviewPanel()
            {
                Name = "MailgrovePreview";
                _message.ShowLogo = false;
                _message.Dock = DockStyle.Fill;
                _bodyHost.Dock = DockStyle.Fill;
                _bodyHost.Padding = new Padding(PaneFonts.Dpi(this, 14), PaneFonts.Dpi(this, 8), PaneFonts.Dpi(this, 10), PaneFonts.Dpi(this, 6));
                _body.Dock = DockStyle.Fill;
                _body.ReadOnly = true;
                _body.BorderStyle = BorderStyle.None;
                _body.DetectUrls = false;          // nothing in a mail becomes clickable here
                _body.WordWrap = true;
                _body.ScrollBars = RichTextBoxScrollBars.Vertical;
                _body.HideSelection = false;
                _body.Font = PaneFonts.Pick(9.5f, FontStyle.Regular);
                _body.AccessibleName = Loc.Addin("Pane.BodyName");
                _body.TabIndex = 0;
                _bodyHost.Controls.Add(_body);
                Controls.Add(_bodyHost);
                Controls.Add(_message);
                _header.Dock = DockStyle.Top;
                Controls.Add(_header);
                SetNone();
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
                _theme = theme;
                BackColor = theme.Back;
                _header.ApplyTheme(theme);
                _bodyHost.BackColor = theme.Back;
                _body.BackColor = theme.Back; _body.ForeColor = theme.Text;
                NativeTheme.Apply(_body, theme.Dark && !theme.HighContrast);
                _message.ApplyTheme(theme);
            }

            public void ShowState(PreviewState s, IList<string> terms)
            {
                _status = s.Status;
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
                {
                    if (a.Inline) continue;
                    var size = HitText.FormatSize(a.Size);
                    data.Attachments.Add(a.Name + (size.Length == 0 ? "" : " (" + size + ")"));
                }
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
                    _body.SelectionBackColor = _theme.Back;
                    _body.Text = text.Length == 0 ? Loc.Addin("Pane.NoText") : text;
                    if (text.Length > 0)
                    {
                        var spans = HitText.FindTerms(_body.Text, terms);
                        for (var i = 0; i < spans.Count && i < 300; i++)
                        {
                            _body.Select(spans[i].Start, spans[i].Length);
                            _body.SelectionBackColor = _theme.Highlight;
                        }
                    }
                    _body.Select(0, 0);
                    _body.ScrollToCaret();
                }
                finally { _body.ResumeLayout(); }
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
