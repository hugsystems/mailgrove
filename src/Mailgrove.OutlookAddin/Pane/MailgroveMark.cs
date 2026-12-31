using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// The Mailgrove logo as the pane shows it. In colour it is the embedded picture, scaled once per size and kept. High contrast allows
    /// system colours only: there the shapes of the logo are filled with the one text colour. Belongs to its owner, which disposes it.
    /// </summary>
    internal sealed class MailgroveMark : IDisposable
    {
        private Bitmap? _scaled;
        private bool _missing;

        public void Draw(Graphics g, Rectangle r, PaneTheme theme, Color text, Color back)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            if (theme.HighContrast) { DrawShapes(g, r, text, back); return; }
            var picture = Scaled(r.Size);
            if (picture != null) g.DrawImage(picture, r);   // the target size in pixels: "unscaled" would follow the dpi values of picture and screen
        }

        private Bitmap? Scaled(Size size)
        {
            if (_missing || (_scaled != null && _scaled.Size == size)) return _scaled;
            _scaled?.Dispose();
            _scaled = null;
            try
            {
                using (var source = Branding.Load("mailgrove-256"))
                {
                    if (source == null) { _missing = true; return null; }
                    _scaled = new Bitmap(size.Width, size.Height);
                    using (var g = Graphics.FromImage(_scaled))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(source, new Rectangle(Point.Empty, size));
                    }
                }
            }
            catch (Exception)   // runs while Outlook paints: a pane without the logo is better than an error there
            {
                _scaled?.Dispose();
                _scaled = null;
                _missing = true;
            }
            return _scaled;
        }

        // The outlines of docs/branding/export/mailgrove.svg (48 x 48): three leaves, then the two folds of the envelope. Each point list is a
        // chain of quadratic curves (control point, end point); a control point equal to the start makes a straight line.
        private static readonly float[][] Shapes =
        {
            new float[] { 24, 33, 6, 18, 23, 2, 24, 1, 25, 2, 42, 18, 24, 33 },
            new float[] { 24, 35, 21, 9, 44, 8, 47, 8, 46, 12, 45, 32, 24, 35 },
            new float[] { 26, 34, 24, 8, 4, 8, 1, 8, 2, 12, 4, 32, 26, 34 },
            new float[] { 3, 22, 3, 22, 37, 44, 37, 44, 11, 44, 3, 44, 3, 36, 3, 36, 3, 22 },
            new float[] { 45, 22, 45, 22, 12, 44, 12, 44, 37, 44, 45, 44, 45, 36, 45, 36, 45, 22 },
        };

        private static void DrawShapes(Graphics g, Rectangle r, Color text, Color back)
        {
            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(r.X, r.Y);
                g.ScaleTransform(r.Width / 48f, r.Height / 48f);
                using (var fill = new SolidBrush(text))
                using (var gap = new Pen(back, 5f) { LineJoin = LineJoin.Round })   // the shapes overlap: a gap keeps them apart in one colour
                    foreach (var shape in Shapes)
                        using (var path = PathOf(shape)) { g.DrawPath(gap, path); g.FillPath(fill, path); }
            }
            finally { g.Restore(state); }
        }

        private static GraphicsPath PathOf(float[] p)
        {
            var path = new GraphicsPath();
            float x = p[0], y = p[1];
            for (var i = 2; i + 3 < p.Length; i += 4)
            {
                float cx = p[i], cy = p[i + 1], ex = p[i + 2], ey = p[i + 3];
                path.AddBezier(x, y, x + (cx - x) * 2 / 3, y + (cy - y) * 2 / 3, ex + (cx - ex) * 2 / 3, ey + (cy - ey) * 2 / 3, ex, ey);
                x = ex; y = ey;
            }
            path.CloseFigure();
            return path;
        }

        public void Dispose() { _scaled?.Dispose(); _scaled = null; _missing = true; }
    }
}
