using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Microsoft.Win32;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>Office themes, following a theme change while the pane is open, high contrast, and that nothing of it leaks inside Outlook's process.</summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneThemeTests
    {
        private static PaneTheme Detect(object? office, object? windowsLight)
        {
            return ThemeDetector.Detect((path, name) => name == "UI Theme" ? office : name == "AppsUseLightTheme" ? windowsLight : null);
        }

        [Theory]
        [InlineData(0)] [InlineData(5)] [InlineData(7)]
        public void Colorful_and_White_are_light_whatever_Windows_says(int office)
        {
            Assert.Same(PaneTheme.Light, Detect(office, 0));
            Assert.Same(PaneTheme.Light, Detect(office, 1));
        }

        [Fact]
        public void Dark_Gray_and_Black_are_two_themes_and_the_system_setting_follows_Windows()
        {
            Assert.Same(PaneTheme.DarkGray, Detect(3, 1));
            Assert.Same(PaneTheme.DarkTheme, Detect(4, 1));
            foreach (var office in new object?[] { 6, null, 99, "4" })
            {
                Assert.Same(PaneTheme.DarkTheme, Detect(office, 0));
                Assert.Same(PaneTheme.Light, Detect(office, 1));
                Assert.Same(PaneTheme.Light, Detect(office, null));
            }
        }

        private static readonly PaneTheme HighContrastBlack = PaneTheme.HighContrastFrom(Color.Black, Color.White, Color.FromArgb(0x1A, 0xEB, 0xFF), Color.Black, Color.Yellow);

        [Fact]
        public void Every_text_has_at_least_4_5_to_1_on_every_background_it_is_drawn_on()
        {
            var bad = new List<string>();
            foreach (var (name, t) in new[] { ("light", PaneTheme.Light), ("dark gray", PaneTheme.DarkGray), ("black", PaneTheme.DarkTheme), ("high contrast", HighContrastBlack) })
            {
                void Check(string what, Color text, params Color[] backs) { foreach (var b in backs) if (Contrast(text, b) < 4.5) bad.Add(name + " " + what + " " + Contrast(text, b).ToString("0.00")); }
                Check("frame", t.FrameText, t.Frame, t.FrameHover); Check("frame sub", t.FrameSubText, t.Frame); Check("frame error", t.FrameError, t.Frame);
                Check("accent", t.Accent, t.Frame, t.FrameHover); Check("field", t.FieldText, t.Field); Check("placeholder", t.FieldSubText, t.Field);
                Check("list", t.Text, t.Back, t.Hover); Check("list sub", t.SubText, t.Back, t.Hover); Check("error", t.Error, t.Back, t.Body);
                Check("selected", t.SelectedText, t.Selected, t.SelectedActive); Check("selected sub", t.SelectedSubText, t.Selected, t.SelectedActive);
                Check("match", t.HighlightText, t.Highlight); Check("body", t.BodyText, t.Body); Check("body hint", t.SubText, t.Body);
                Check("menu", t.MenuText, t.Menu); Check("menu hover", t.MenuHoverText, t.MenuHover);
                if (Contrast(t.FieldBorder, t.Frame) < 3 && Contrast(t.FieldBorder, t.Field) < 3) bad.Add(name + " field border");
                if (Contrast(t.FocusLine, t.SelectedActive) < 3) bad.Add(name + " focus line " + Contrast(t.FocusLine, t.SelectedActive).ToString("0.00"));
            }
            Assert.Empty(bad);
        }

        [Fact]
        public void Only_the_accent_is_the_green_of_mailgrove_and_everything_else_stays_free_of_it()
        {
            foreach (var t in new[] { PaneTheme.Light, PaneTheme.DarkGray, PaneTheme.DarkTheme })
                foreach (var p in typeof(PaneTheme).GetProperties().Where(p => p.PropertyType == typeof(Color)))
                {
                    var c = (Color)p.GetValue(t)!;
                    Assert.True((c.G > c.R + 8 && c.G > c.B + 8) == (p.Name == nameof(PaneTheme.Accent)), p.Name + " " + c);
                }
        }

        [Fact]
        public void Selection_pointer_and_focus_frame_of_the_list_keep_the_colours_of_outlook()
        {
            string Hex(Color c) { return (c.ToArgb() & 0xFFFFFF).ToString("X6"); }
            string List(PaneTheme t) { return string.Join(" ", new[] { t.Hover, t.Selected, t.SelectedActive, t.FocusLine }.Select(Hex)); }
            Assert.Equal("E6F2FA E1E1E1 CDE6F7 0F6CBD", List(PaneTheme.Light));
            Assert.Equal("C6C6C6 B9B9B9 B9B9B9 262626", List(PaneTheme.DarkGray));
            Assert.Equal("333333 424242 424242 969696", List(PaneTheme.DarkTheme));
        }

        private static double Contrast(Color a, Color b)
        {
            double L(Color c) { double F(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); } return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B); }
            var l1 = L(a); var l2 = L(b);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }

        // ---- following a change ----

        private sealed class FakeWatch : IThemeWatch
        {
            public event Action? Changed;
            public bool Disposed;
            public bool HasListener { get { return Changed != null; } }
            public void Raise() { Changed?.Invoke(); }
            public void Dispose() { Disposed = true; }
        }

        private static SearchPaneView NewView(FakeArchiveClient client, Func<PaneTheme> theme, IThemeWatch watch, IScheduler? scheduler = null, IOutlookJump? jump = null)
        {
            var view = PaneComposition.CreateView(client, new FakeOpener(), new OpenTempFiles(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mg-theme-" + Guid.NewGuid().ToString("N"))),
                new ControlPost(), new FakeLog(), (q, id) => { }, theme(), () => new DateTime(2026, 12, 17), scheduler ?? new ManualScheduler(), theme, jump, watch);
            view.Size = new Size(420, 780);
            return view;
        }

        [Fact]
        public void An_open_pane_follows_the_office_theme_and_lets_go_of_the_watch_when_it_closes()
        {
            Sta.Run(() =>
            {
                var current = PaneTheme.Light;
                var watch = new FakeWatch();
                var view = NewView(new FakeArchiveClient(), () => current, watch);
                var host = new PaneHostControl();
                PaneHostControl.TakePending();
                host.Attach(view);
                host.CreateControl();
                var _ = view.Handle;
                Assert.Same(PaneTheme.Light, view.Theme);

                current = PaneTheme.DarkGray;
                var t = new Thread(() => { for (var i = 0; i < 20; i++) watch.Raise(); });   // the registry reports on a pool thread, several times
                t.Start(); t.Join();
                ViewHarness.PumpUntil(() => ReferenceEquals(view.Theme, PaneTheme.DarkGray), "theme followed");
                Assert.Equal(PaneTheme.DarkGray.Frame.ToArgb(), host.BackColor.ToArgb());
                Assert.Equal(PaneTheme.DarkGray.Back.ToArgb(), view.List.BackColor.ToArgb());

                view.Dispose();
                Assert.True(watch.Disposed);
                Assert.False(watch.HasListener);
                watch.Raise();
                ViewHarness.Pump();
                host.Dispose();
            });
        }

        [Fact]
        public void The_marks_in_the_preview_text_take_the_colours_of_the_new_theme()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                PaneNativeLookTests.Search(h);
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview");
                h.View.ApplyTheme(PaneTheme.DarkTheme);
                var body = ViewHarness.All(h.View).OfType<RichTextBox>().Single();
                body.Select(body.Text.IndexOf("Dachbau", StringComparison.Ordinal), 7);
                Assert.Equal(PaneTheme.DarkTheme.Highlight.ToArgb(), body.SelectionBackColor.ToArgb());
                body.Select(0, 5);
                Assert.Equal(PaneTheme.DarkTheme.Body.ToArgb(), body.SelectionBackColor.ToArgb());
                Assert.Equal(PaneTheme.DarkTheme.BodyText.ToArgb(), body.SelectionColor.ToArgb());
            });
        }

        [Fact]
        public void The_registry_watch_reports_every_change_and_is_silent_after_dispose()
        {
            using (var test = new TestRegistryRoot())
            {
                var changes = 0;
                var watch = new ThemeWatch(test.Path, @"Software\MailgroveTest_does_not_exist");
                watch.Changed += () => Interlocked.Increment(ref changes);
                for (var round = 1; round <= 3; round++)
                {
                    var before = Volatile.Read(ref changes);
                    test.Root.SetValue("UI Theme", round, RegistryValueKind.DWord);
                    Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref changes) > before, 5000), "change " + round + " not reported");
                }
                watch.Dispose();
                watch.Dispose();
                Thread.Sleep(50);
                var after = Volatile.Read(ref changes);
                test.Root.SetValue("UI Theme", 9, RegistryValueKind.DWord);
                Thread.Sleep(200);
                Assert.Equal(after, Volatile.Read(ref changes));
            }
        }

        // ---- leaks: this runs inside Outlook for days ----

        [DllImport("user32.dll")] private static extern int GetGuiResources(IntPtr process, int flags);
        private static (int Gdi, int User, int Handles) Resources()
        {
            for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents(); }
            using (var p = System.Diagnostics.Process.GetCurrentProcess()) return (GetGuiResources(p.Handle, 0), GetGuiResources(p.Handle, 1), p.HandleCount);
        }

        [Fact]
        public void Opening_closing_and_changing_the_theme_again_and_again_loses_no_handles()
        {
            Sta.Run(() =>
            {
                using (var test = new TestRegistryRoot())
                {
                    var themes = new[] { PaneTheme.Light, PaneTheme.DarkGray, PaneTheme.DarkTheme, HighContrastBlack };
                    void Round()
                    {
                        var client = new FakeArchiveClient();
                        var scheduler = new ManualScheduler();
                        var view = NewView(client, () => PaneTheme.Light, new ThemeWatch(test.Path), scheduler, new PaneNativeLookTests.NotInOutlookJump());
                        using (var form = new PaneNativeLookTests.QuietForm { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-12000, -12000), ClientSize = view.Size })
                        {
                            form.Controls.Add(view);
                            form.Show();
                            view.ShowQuery("Dachbau");
                            client.WaitForSearch(0).Result.SetResult(new SearchResponse { Total = 5, Hits = ViewHarness.SampleHits() });
                            ViewHarness.PumpUntil(() => view.HitCount == 5, "hits");
                            view.List.SelectedIndex = 0;
                            scheduler.FireAll();
                            ViewHarness.PumpUntil(() => client.PreviewCount > 0, "preview asked");
                            client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                            ViewHarness.PumpUntil(() => view.PreviewView.Status == PreviewStatus.Ready, "preview");
                            foreach (var t in themes)
                            {
                                view.ApplyTheme(t);
                                using (PaneNativeLookTests.Render(view)) { }
                                using (var menu = ViewHarness.All(view).OfType<SearchPaneView.FilterDropdown>().First().BuildMenu()) menu.CreateControl();
                            }
                            view.Model.Dispose();
                        }
                        Assert.True(view.IsDisposed);
                    }
                    for (var i = 0; i < 4; i++) Round();   // caches of Windows Forms and GDI+ fill once
                    var before = Resources();
                    for (var i = 0; i < 12; i++) Round();
                    var after = Resources();
                    Assert.True(after.Gdi - before.Gdi <= 6, "GDI handles " + before.Gdi + " -> " + after.Gdi);
                    Assert.True(after.User - before.User <= 14, "USER handles " + before.User + " -> " + after.User);
                    Assert.True(after.Handles - before.Handles <= 40, "kernel handles " + before.Handles + " -> " + after.Handles);
                }
            });
        }

        // ---- list, menus, messages ----

        [Fact]
        public void The_sender_is_larger_but_not_bold_and_the_pane_uses_segoe_ui_like_the_message_list()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Assert.False(h.View.List.SenderFont.Bold);
                Assert.True(h.View.List.SenderFont.Size > h.View.List.Font.Size);
                Assert.Equal("Segoe UI", h.View.Font.Name);
                Assert.Equal("Segoe UI", h.View.List.SenderFont.Name);
            });
        }

        [Fact]
        public void The_filter_menu_marks_the_choice_in_use_and_the_menu_key_opens_the_menu_at_the_selected_row()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.DarkTheme);
                PaneNativeLookTests.Search(h);
                var period = ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>().Last();
                period.SelectedIndex = 2;
                using (var menu = period.BuildMenu())
                {
                    Assert.True(menu.ShowCheckMargin);
                    Assert.Equal(new[] { "Last 30 days" }, menu.Items.OfType<ToolStripMenuItem>().Where(i => i.Checked).Select(i => i.Text).ToArray());
                }
                h.View.List.SelectedIndex = 1;
                Assert.True(h.View.List.GetItemRectangle(1).Contains(h.View.List.KeyboardMenuPoint()));
            });
        }

        [Fact]
        public void A_long_error_while_the_hits_stay_is_shown_in_full_and_goes_away_with_the_next_message()
        {
            Sta.Run(() =>
            {
                using (Loc.Scope("de"))
                {
                    var h = ViewHarness.Create(PaneTheme.Light, new Size(300, 780));
                    PaneNativeLookTests.Search(h);
                    PaneNativeLookTests.InWindow(h, f =>
                    {
                        var text = Loc.Addin("Err.StorageUnreachable");
                        h.View.Model.ReportInfo(text, true);
                        ViewHarness.PumpUntil(() => h.View.OutlookNoteText.Length > 0, "note");
                        Assert.Equal(text, h.View.OutlookNoteText);
                        Assert.Equal(text, h.View.StatusText);
                        Assert.Equal(5, h.View.HitCount);
                        var note = ViewHarness.All(h.View).OfType<Label>().Single(l => l.Text == text);
                        var need = TextRenderer.MeasureText(text, note.Font, new Size(note.Width - note.Padding.Horizontal, int.MaxValue), TextFormatFlags.WordBreak).Height;
                        Assert.True(note.Height >= need + note.Padding.Vertical, note.Height + " < " + need);

                        h.View.Model.ReportInfo("ok", false);
                        ViewHarness.PumpUntil(() => h.View.StatusText == "ok", "status");
                        Assert.Equal("", h.View.OutlookNoteText);
                    });
                }
            });
        }

        [Fact]
        public void The_problem_line_is_never_cut_at_any_width()
        {
            Sta.Run(() =>
            {
                foreach (var lang in new[] { "en", "de" })
                    using (Loc.Scope(lang))
                    {
                        var h = ViewHarness.Create(PaneTheme.Light);
                        PaneNativeLookTests.Search(h);
                        var text = Loc.Addin("Pane.OutlookFailed");
                        h.View.Model.ReportInfo(text, true);
                        ViewHarness.PumpUntil(() => h.View.StatusText == text, "note");
                        var note = ViewHarness.All(h.View).OfType<Label>().Single(l => l.Text == text);
                        for (var width = 300; width <= 640; width += 3)
                        {
                            h.View.Width = width;
                            Assert.True(note.Height >= note.GetPreferredSize(new Size(note.Width, 0)).Height, lang + " " + width + ": " + note.Height);
                        }
                    }
            });
        }

        [Fact]
        public void F6_is_left_to_outlook_which_moves_between_its_panes_with_it()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                PaneNativeLookTests.Search(h);
                foreach (var c in new Control[] { h.View.List, ViewHarness.All(h.View).OfType<TextBox>().First() })
                {
                    var e = new KeyEventArgs(Keys.F6);
                    c.GetType().GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, new object[] { e });
                    Assert.False(e.Handled);
                    Assert.False(e.SuppressKeyPress);
                }
            });
        }

        [Fact]
        public void The_preview_header_shows_weekday_date_and_time()
        {
            var d = new DateTime(2026, 12, 17, 8, 12, 0);
            var date = new DateTimeOffset(d, TimeZoneInfo.Local.GetUtcOffset(d));
            Assert.Equal("Thu 12/17/2026 8:12 AM", HitText.FormatHeaderDate(date));
            using (Loc.Scope("de")) Assert.Equal("Do 17.12.2026 08:12", HitText.FormatHeaderDate(date));
        }
    }
}
