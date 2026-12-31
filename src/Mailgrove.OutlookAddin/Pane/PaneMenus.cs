using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// Context menus in the colours of the pane: flat, a filled row under the pointer, a check mark for the item in use. Every part is drawn
    /// here: the professional renderer of Windows Forms falls back to its own light gutter in several display modes.
    /// </summary>
    internal sealed class PaneMenuRenderer : ToolStripRenderer
    {
        private readonly PaneTheme _theme;

        public PaneMenuRenderer(PaneTheme theme) { _theme = theme; }

        public static void Apply(ContextMenuStrip menu, PaneTheme theme)
        {
            menu.Renderer = new PaneMenuRenderer(theme);
            menu.BackColor = theme.Menu;
            menu.ForeColor = theme.MenuText;
        }

        private static void Fill(Graphics g, Color color, Rectangle r) { using (var b = new SolidBrush(color)) g.FillRectangle(b, r); }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { Fill(e.Graphics, _theme.Menu, e.AffectedBounds); }
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { Fill(e.Graphics, _theme.Menu, e.AffectedBounds); }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(_theme.MenuBorder)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Fill(e.Graphics, e.Item.Selected && e.Item.Enabled ? _theme.MenuHover : _theme.Menu, new Rectangle(2, 0, e.Item.Width - 3, e.Item.Height));
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.Height / 2;
            using (var pen = new Pen(_theme.Border)) e.Graphics.DrawLine(pen, 2, y, e.Item.Width - 2, y);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? _theme.MenuHoverText : _theme.MenuText;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            PaneIcons.Draw(e.Graphics, PaneIcons.Check, e.ImageRectangle, e.Item.Selected ? _theme.MenuHoverText : _theme.MenuText, 9f);
        }
    }

    /// <summary>Symbols of the pane in one weight: glyphs of the Windows icon font, drawn lines where the font is missing.</summary>
    internal static class PaneIcons
    {
        public const string Search = "\uE721";
        public const string Clear = "\uE711";
        public const string Chevron = "\uE70D";
        public const string Clip = "\uE723";
        public const string Check = "\uE73E";

        private static readonly Lazy<bool> HasFont = new Lazy<bool>(() => FontFamily.Families.Any(f => f.Name == "Segoe MDL2 Assets"));

        /// <summary>A new font for the glyphs (the caller owns it), null when the icon font is not installed.</summary>
        public static Font? CreateFont(float points) { return HasFont.Value ? new Font("Segoe MDL2 Assets", points * PaneFonts.Scale) : null; }

        public static void Draw(Graphics g, string glyph, Rectangle r, Color color, float points)
        {
            using (var font = CreateFont(points)) Draw(g, glyph, r, color, font);
        }

        /// <summary>Draws one symbol centred in <paramref name="r"/>.</summary>
        public static void Draw(Graphics g, string glyph, Rectangle r, Color color, Font? font)
        {
            if (font != null)
            {
                TextRenderer.DrawText(g, glyph, font, r, color, TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }
            var old = g.SmoothingMode;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var s = Math.Min(r.Width, r.Height) * 0.3f;
            var cx = r.X + r.Width / 2f; var cy = r.Y + r.Height / 2f;
            using (var pen = new Pen(color, Math.Max(1.2f, s / 3f)))
            {
                switch (glyph)
                {
                    case Search: g.DrawEllipse(pen, cx - s * 0.3f, cy - s, s * 1.3f, s * 1.3f); g.DrawLine(pen, cx - s, cy + s, cx - s * 0.1f, cy + s * 0.1f); break;
                    case Clear: g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s); g.DrawLine(pen, cx - s, cy + s, cx + s, cy - s); break;
                    case Chevron: g.DrawLines(pen, new[] { new PointF(cx - s, cy - s / 2), new PointF(cx, cy + s / 2), new PointF(cx + s, cy - s / 2) }); break;
                    case Check: g.DrawLines(pen, new[] { new PointF(cx - s, cy), new PointF(cx - s * 0.2f, cy + s * 0.8f), new PointF(cx + s, cy - s * 0.8f) }); break;
                    case Clip:
                        g.DrawArc(pen, cx - s / 2, cy - s, s, s, 180, 180);
                        g.DrawLine(pen, cx - s / 2, cy - s / 2, cx - s / 2, cy + s * 0.6f);
                        g.DrawLine(pen, cx + s / 2, cy - s / 2, cx + s / 2, cy + s * 0.6f);
                        g.DrawArc(pen, cx - s / 2, cy + s * 0.1f, s, s, 0, 180);
                        break;
                }
            }
            g.SmoothingMode = old;
        }
    }
}
