using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>The pane looks like Outlook and still says whose it is: the logo beside the search box, in every state, without covering anything.</summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneBrandTests
    {
        private static readonly PaneTheme HighContrast = PaneTheme.HighContrastFrom(Color.Black, Color.White, Color.FromArgb(0x1A, 0xEB, 0xFF), Color.Black, Color.Yellow);

        private static TextBox Box(ViewHarness h) { return ViewHarness.All(h.View).OfType<TextBox>().First(); }

        /// <summary>The logo is drawn where <see cref="SearchPaneView.MarkBounds"/> says: its greens fill most of that square.</summary>
        private static void AssertLogo(ViewHarness h, string state)
        {
            using (var bmp = PaneNativeLookTests.Render(h.View))
            {
                var r = h.View.MarkBounds;
                var green = 0;
                for (var y = r.Top; y < r.Bottom; y++) for (var x = r.Left; x < r.Right; x++) { var c = bmp.GetPixel(x, y); if (c.G > c.R + 40 && c.B > 60) green++; }
                Assert.True(green > r.Width * r.Height / 2, state + ": " + green + " green pixels in the logo");
            }
        }

        [Theory]
        [InlineData(300)] [InlineData(420)] [InlineData(1000)]
        public void The_logo_stands_at_the_same_place_empty_with_hits_without_hits_and_after_an_error(int width)
        {
            Sta.Run(() =>
            {
                foreach (var theme in new[] { PaneTheme.Light, PaneTheme.DarkGray, PaneTheme.DarkTheme })
                {
                    var h = ViewHarness.Create(theme, new Size(width, 780));
                    PaneNativeLookTests.InWindow(h, f =>
                    {
                        var place = h.View.MarkBounds;
                        AssertLogo(h, "empty");
                        PaneNativeLookTests.Search(h);
                        AssertLogo(h, "hits");
                        h.View.ShowQuery("zzz");
                        h.Client.WaitForSearch(1).Result.SetResult(new SearchResponse());
                        ViewHarness.PumpUntil(() => h.View.EmptyText.Length > 0, "no hits");
                        AssertLogo(h, "no hits");
                        h.View.ShowQuery("yyy");
                        h.Client.WaitForSearch(2).Result.SetException(new ArchiveException(ArchiveErrorKind.IndexMissing, "x"));
                        ViewHarness.PumpUntil(() => h.View.EmptyText == "x", "error");
                        AssertLogo(h, "error");
                        Assert.Equal(place, h.View.MarkBounds);
                    });
                }
            });
        }

        [Fact]
        public void An_empty_pane_and_an_error_show_only_their_message_without_a_second_logo()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light, new Size(420, 780), new PaneNativeLookTests.NotInOutlookJump());   // as in Outlook: no preview area yet
                var message = ViewHarness.All(h.View).OfType<SearchPaneView.EmptyState>().First(m => !m.OnBody);
                PaneNativeLookTests.InWindow(h, f =>
                {
                    void AssertNoPicture(string state)
                    {
                        using (var bmp = PaneNativeLookTests.Render(message))
                            for (var y = 0; y < bmp.Height; y++)
                                for (var x = 0; x < bmp.Width; x++) { var c = bmp.GetPixel(x, y); Assert.False(c.G > c.R + 90 && c.B > 60 && c.B < 200, state + ": green at " + x + "," + y + " " + c); }
                    }
                    AssertNoPicture("empty");
                    AssertLogo(h, "empty");
                    h.View.ShowQuery("yyy");
                    h.Client.WaitForSearch(0).Result.SetException(new ArchiveException(ArchiveErrorKind.IndexMissing, "x"));
                    ViewHarness.PumpUntil(() => h.View.EmptyText == "x", "error");
                    AssertNoPicture("error");
                    AssertLogo(h, "error");
                });
            });
        }

        /// <summary>From left to right: logo, then the box with magnifier, text and clear symbol. Widths as the user sees them, at each scaling.</summary>
        [Theory]
        [InlineData(300, 100)] [InlineData(420, 100)] [InlineData(300, 200)] [InlineData(420, 200)]
        public void Logo_magnifier_text_and_clear_symbol_never_overlap_and_the_placeholder_fits(int width, int scale)
        {
            Sta.Run(() =>
            {
                PaneFonts.Scale = scale / 100f;
                try
                {
                    foreach (var lang in new[] { "en", "de" })
                        using (Loc.Scope(lang))
                        {
                            var h = ViewHarness.Create(PaneTheme.Light, new Size(width * scale / 100, 780 * scale / 100));
                            var text = Box(h);
                            var box = h.View.SearchBoxBounds();
                            Assert.True(h.View.MarkBounds.Left >= 12 * scale / 100);
                            Assert.True(h.View.MarkBounds.Right < box.Left, "logo " + h.View.MarkBounds + " box " + box);
                            Assert.True(box.Left < h.View.MagnifierBounds.Left);
                            Assert.True(h.View.MagnifierBounds.Right <= text.Left, "magnifier " + h.View.MagnifierBounds + " text " + text.Bounds);
                            Assert.True(text.Right <= h.View.ClearSymbolBounds.Left);
                            Assert.True(h.View.ClearSymbolBounds.Right < box.Right);
                            Assert.True(box.Right <= (width - 12) * scale / 100);
                            Assert.True(text.Top >= box.Top && text.Bottom <= box.Bottom);
                            var needed = TextRenderer.MeasureText(AddinTexts.SearchPlaceholder, text.Font).Width;
                            Assert.True(needed <= text.Width, lang + " placeholder is cut: " + needed + " in " + text.Width);
                        }
                }
                finally { PaneFonts.Scale = 1f; }
            });
        }

        [Fact]
        public void The_magnifier_always_stands_on_the_left_and_the_clear_symbol_comes_and_goes_with_the_text()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                PaneNativeLookTests.InWindow(h, f =>
                {
                    string Ink(Rectangle r)
                    {
                        using (var bmp = PaneNativeLookTests.Render(h.View))
                        {
                            var ink = new List<string>();
                            for (var y = r.Top + 6; y < r.Bottom - 6; y++) for (var x = r.Left + 2; x < r.Right - 4; x++) if (bmp.GetPixel(x, y).GetBrightness() < 0.75f) ink.Add((x - r.Left) + "," + (y - r.Top));
                            return string.Join(" ", ink);
                        }
                    }
                    var magnifier = Ink(h.View.MagnifierBounds);
                    Assert.NotEqual("", magnifier);
                    Assert.Equal("", Ink(h.View.ClearSymbolBounds));
                    Box(h).Text = "D";
                    Assert.Equal(magnifier, Ink(h.View.MagnifierBounds));
                    Assert.NotEqual("", Ink(h.View.ClearSymbolBounds));
                    Box(h).Text = "";
                    Assert.Equal("", Ink(h.View.ClearSymbolBounds));
                });
            });
        }

        [Theory]
        [InlineData(96)] [InlineData(144)] [InlineData(192)]
        public void The_logo_fills_exactly_its_square_whatever_dpi_the_screen_reports(int dpi)
        {
            using (var mark = new MailgroveMark())
            using (var bmp = new Bitmap(100, 100))
            {
                bmp.SetResolution(dpi, dpi);
                using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); mark.Draw(g, new Rectangle(30, 30, 40, 40), PaneTheme.Light, Color.Black, Color.White); }
                var painted = Rectangle.Empty;
                for (var y = 0; y < 100; y++)
                    for (var x = 0; x < 100; x++)
                        if (bmp.GetPixel(x, y).GetBrightness() < 0.9f) painted = painted.IsEmpty ? new Rectangle(x, y, 1, 1) : Rectangle.Union(painted, new Rectangle(x, y, 1, 1));
                Assert.True(new Rectangle(30, 30, 40, 40).Contains(painted), painted.ToString());
                Assert.True(painted.Width > 34 && painted.Height > 34, painted.ToString());
            }
        }

        [Fact]
        public void In_high_contrast_the_logo_is_drawn_in_the_text_colour_only()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(HighContrast);
                PaneNativeLookTests.InWindow(h, f =>
                {
                    using (var bmp = PaneNativeLookTests.Render(h.View))
                    {
                        var r = h.View.MarkBounds;
                        var text = 0; var back = 0;
                        for (var y = r.Top; y < r.Bottom; y++)
                            for (var x = r.Left; x < r.Right; x++)
                            {
                                var c = bmp.GetPixel(x, y);
                                Assert.True(c.R == c.G && c.G == c.B, x + "," + y + " " + c);      // white on black and the steps between
                                if (c.R > 200) text++; else if (c.R < 50) back++;
                            }
                        Assert.InRange(text, r.Width * r.Height / 4, r.Width * r.Height * 9 / 10);
                        Assert.True(back > 20, "the leaves and the envelope must stay apart");
                    }
                });
            });
        }
    }
}
