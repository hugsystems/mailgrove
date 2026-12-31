using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>The pane has to pass for a part of classic Outlook: signals, layout, keyboard and screen reader follow Outlook's message list.</summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneNativeLookTests
    {
        internal static void Search(ViewHarness h, string query = "Dachbau")
        {
            var index = h.Client.SearchCount;
            h.View.ShowQuery(query);
            var hits = ViewHarness.SampleHits();
            h.Client.WaitForSearch(index).Result.SetResult(new SearchResponse { Total = hits.Count, ElapsedMs = 9, Hits = hits });
            ViewHarness.PumpUntil(() => h.View.ShownState.Status == PaneStatus.Ready && h.View.HitCount == hits.Count, "hits");
        }

        /// <summary>Runs <paramref name="check"/> with the pane in a window far off screen (native controls paint and take the focus only then).</summary>
        internal static void InWindow(ViewHarness h, Action<Form> check)
        {
            using (var form = new QuietForm { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.None, StartPosition = FormStartPosition.Manual, Location = new Point(-12000, -12000), ClientSize = h.View.Size })
            {
                form.Controls.Add(h.View);
                form.Show();
                for (var i = 0; i < 5; i++) ViewHarness.Pump();
                check(form);
                form.Controls.Remove(h.View);
            }
        }

        internal sealed class QuietForm : Form { protected override bool ShowWithoutActivation { get { return true; } } }

        internal static Bitmap Render(Control c)
        {
            var bmp = new Bitmap(c.Width, c.Height);
            c.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            return bmp;
        }

        private static void Press(Control c, Keys keys)
        {
            c.GetType().GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, new object[] { new KeyEventArgs(keys) });
        }

        // ---- signals that mean something else in Outlook ----

        [Fact]
        public void The_selected_hit_has_no_coloured_bar_at_the_left_edge_because_that_marks_unread_mail_in_outlook()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h);
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                InWindow(h, f =>
                {
                    using (var bmp = Render(h.View.List))
                    {
                        var row = h.View.List.GetItemRectangle(0);
                        var fill = bmp.GetPixel(row.Width / 2, row.Bottom - 4).ToArgb();
                        for (var x = 2; x < 10; x++) Assert.Equal(fill, bmp.GetPixel(x, row.Y + row.Height / 2).ToArgb());
                    }
                });
            });
        }

        // ---- layout ----

        [Fact]
        public void Filters_are_as_wide_as_their_text_even_in_a_wide_pane()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light, new Size(1000, 780));
                ViewHarness.Pump();
                foreach (var f in ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>())
                    Assert.True(f.Width <= f.PreferredWidth(), f.AccessibleName + ": " + f.Width + " > " + f.PreferredWidth());
            });
        }

        [Fact]
        public void The_placeholder_is_painted_by_the_pane_itself_and_goes_away_with_the_first_character()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                InWindow(h, f =>
                {
                    var box = ViewHarness.All(h.View).OfType<TextBox>().First();
                    int Ink() { using (var b = Render(box)) { var n = 0; for (var y = 0; y < b.Height; y++) for (var x = 30; x < b.Width; x++) if (b.GetPixel(x, y).GetBrightness() < 0.7f) n++; return n; } }
                    Assert.True(Ink() > 40, "no placeholder in the empty search box");
                    box.Text = "i";
                    Assert.Equal(0, Ink());
                });
            });
        }

        [Fact]
        public void The_preview_area_stays_open_while_the_next_archive_only_mail_is_loading()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light, null, new NotInOutlookJump());
                Search(h);
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.Client.PreviewCount > 0, "first preview requested");
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewAreaVisible, "preview shown");

                h.View.List.SelectedIndex = 1;
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Loading, "loading");
                Assert.True(h.View.PreviewAreaVisible);

                // the header already belongs to the new mail while its text is on the way, above the message
                var panel = h.View.PreviewView;
                var header = panel.Controls.OfType<SearchPaneView.PreviewHeader>().Single();
                var message = panel.Controls.OfType<SearchPaneView.EmptyState>().Single();
                Assert.Equal(h.View.Hits[1].Subject, panel.SubjectText);
                Assert.True(header.Height > 20, "header " + header.Bounds);
                Assert.True(message.Top >= header.Bottom, "message " + message.Bounds + " over header " + header.Bounds);
            });
        }

        [Fact]
        public void A_long_subject_uses_all_three_lines_and_ends_with_an_ellipsis_only_when_it_is_cut()
        {
            using (var bmp = new Bitmap(10, 10))
            using (var g = Graphics.FromImage(bmp))
            using (var font = PaneFonts.Pick(13f, FontStyle.Regular))
            {
                const string text = "Rückmeldung zur Größenänderung der Position, Nachlieferung und Donaudampfschifffahrtsgesellschaftskapitänsmütze im Dachbau Nord mit allen Nachträgen";
                foreach (var width in new[] { 276, 396 })
                {
                    var lines = TextPaint.Wrap(g, text, font, width, 3);
                    Assert.Equal(3, lines.Count);
                    Assert.All(lines, l => Assert.True(TextPaint.Width(g, l, font) <= width, l));
                    Assert.EndsWith("…", lines[2]);
                    Assert.DoesNotContain("…", lines[0] + lines[1]);
                }
                Assert.Equal(new[] { "Kurzer Betreff" }, TextPaint.Wrap(g, "Kurzer Betreff", font, 396, 3).ToArray());
                var all = TextPaint.Wrap(g, text, font, 900, 3);
                Assert.Equal(text, string.Join(" ", all));
            }
        }

        internal sealed class NotInOutlookJump : IOutlookJump
        {
#pragma warning disable CS0067
            public event Action? CanReturnChanged;
#pragma warning restore CS0067
            public bool CanReturn { get { return false; } }
            public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { }
            public void Show(ArchiveHit hit, Action<JumpResult> done) { done(JumpResult.NotInOutlook); }
            public bool ReturnToOrigin() { return false; }
        }

        // ---- keyboard ----

        [Fact]
        public void Tab_goes_from_the_search_box_over_the_filters_and_the_link_to_the_list_and_the_preview()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h);
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                InWindow(h, f =>
                {
                    // real Tab keys, the way Windows Forms handles them (the preview area is open: this pane has no Outlook behind it)
                    ViewHarness.PumpUntil(() => h.View.PreviewAreaVisible, "preview area");
                    h.Scheduler.FireAll();
                    h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                    ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview");
                    var key = typeof(Control).GetMethod("ProcessDialogKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var stops = new List<Control>();
                    ViewHarness.All(h.View).OfType<TextBox>().First().Focus();
                    for (var i = 0; i < 7; i++)
                    {
                        var now = ViewHarness.All(h.View).Single(c => c.Focused);
                        stops.Add(now);
                        key.Invoke(now, new object[] { Keys.Tab });
                    }
                    Assert.Equal(new[] { "SearchBox", "FilterDropdown", "FilterDropdown", "ChipToggle", "LinkLabel", "HitList", "RichTextBox" },
                        stops.Select(c => c is TextBox ? "SearchBox" : c.GetType().Name).ToArray());
                    Assert.Equal(new[] { "Account", "Time period" }, stops.OfType<SearchPaneView.FilterDropdown>().Select(d => d.AccessibleName).ToArray());
                });
            });
        }

        [Fact]
        public void Escape_in_the_list_clears_the_search_like_in_outlook()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h);
                InWindow(h, f => { Press(h.View.List, Keys.Escape); Assert.Equal("", h.View.SearchText); });
            });
        }

        [Fact]
        public void Ctrl_O_opens_the_selected_hit_like_in_outlook()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h);
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                Press(h.View.List, Keys.Control | Keys.O);
                ViewHarness.PumpUntil(() => h.Opener.Opened.Count == 1, "opened");
            });
        }

        // ---- screen reader ----

        [Fact]
        public void Filters_tell_a_screen_reader_their_value_and_state()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                var period = ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>().Single(d => d.AccessibleName == "Time period");
                Assert.Equal("Any time", period.AccessibilityObject.Value);
                period.SelectedIndex = 1;
                Assert.Equal("Last 7 days", period.AccessibilityObject.Value);
                Assert.True((period.AccessibilityObject.State & AccessibleStates.HasPopup) != 0);

                var clip = ViewHarness.All(h.View).OfType<SearchPaneView.ChipToggle>().Single();
                Assert.True((clip.AccessibilityObject.State & AccessibleStates.Checked) == 0);
                clip.AccessibilityObject.DoDefaultAction();
                Assert.True(clip.Checked);
                Assert.True((clip.AccessibilityObject.State & AccessibleStates.Checked) != 0);
            });
        }

        [Fact]
        public void The_status_line_is_read_with_its_text_and_a_hit_with_sender_subject_date_and_attachment()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h);
                var status = ViewHarness.All(h.View).OfType<Label>().Single(l => !(l is LinkLabel) && l.Text.StartsWith("5 results", StringComparison.Ordinal));
                Assert.StartsWith("5 results", status.AccessibilityObject.Name);

                var first = h.View.List.GetItemText(h.View.List.Items[0]);
                Assert.StartsWith("Petra Neumann, Dachbau: Abnahmeprotokoll, ", first);
                Assert.EndsWith(", With attachment", first);
            });
        }

        // ---- texts ----

        [Fact]
        public void Add_in_texts_use_one_word_for_email_and_one_form_of_the_ellipsis()
        {
            var bad = new List<string>();
            foreach (var lang in new[] { "en", "de" })
                foreach (System.Collections.DictionaryEntry e in Loc.Resources(true).GetResourceSet(CultureInfo.GetCultureInfo(lang), true, lang == "en")!)
                {
                    var key = (string)e.Key; var text = (string)e.Value!;
                    if (key.StartsWith("Identity.", StringComparison.Ordinal)) continue;   // shown by the app, which has its own style
                    if (text.Contains(" …") && !text.StartsWith("[…", StringComparison.Ordinal)) bad.Add(lang + " " + key + ": space before the ellipsis");
                    if (lang == "de" && Regex.IsMatch(text, @"(?<!E-)\bMails?\b")) bad.Add("de " + key + ": Mail instead of E-Mail");
                    if (Regex.IsMatch(text, "Suchteil|search part")) bad.Add(lang + " " + key + ": search part");
                }
            Assert.Empty(bad);
            using (Loc.Scope("de")) Assert.Equal("(kein Betreff)", Loc.Addin("Hit.NoSubject"));   // same words as the app
        }
    }
}
