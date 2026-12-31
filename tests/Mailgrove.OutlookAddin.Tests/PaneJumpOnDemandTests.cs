using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// Outlook changes its folder and selection only after the user picked a hit (click, arrow key, Enter). Typing, results that arrive and
    /// filters never do that, and they never fetch a preview either.
    /// </summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneJumpOnDemandTests
    {
        private sealed class CountingJump : IOutlookJump
        {
            public List<string> Shown { get; } = new List<string>();
            public JumpResult Result = JumpResult.Selected;
#pragma warning disable CS0067
            public event Action? CanReturnChanged;
#pragma warning restore CS0067
            public bool CanReturn { get { return false; } }
            public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { }
            public void Show(ArchiveHit hit, Action<JumpResult> done) { Shown.Add(hit.Sha256.Substring(0, 1)); done(Result); }
            public bool ReturnToOrigin() { return false; }
        }

        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, IntPtr l);
        private const int WM_KEYDOWN = 0x0100, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;

        private static void Key(Control c, Keys key) { SendMessage(c.Handle, WM_KEYDOWN, (IntPtr)(int)key, (IntPtr)1); }

        private static void Click(Control c, Point p)
        {
            var at = (IntPtr)((p.Y << 16) | (p.X & 0xFFFF));
            SendMessage(c.Handle, WM_LBUTTONDOWN, (IntPtr)1, at);
            SendMessage(c.Handle, WM_LBUTTONUP, IntPtr.Zero, at);
        }

        private static TextBox Box(ViewHarness h) { return ViewHarness.All(h.View).OfType<TextBox>().First(); }

        /// <summary>The user types: the text box changes, the debounce time passes, the results arrive, and every pause after that passes too.</summary>
        private static void Type(ViewHarness h, string text)
        {
            var index = h.Client.SearchCount;
            Box(h).Text = text;
            h.Scheduler.FireAll();
            Answer(h, index);
        }

        private static void Answer(ViewHarness h, int index)
        {
            var hits = ViewHarness.SampleHits();
            h.Client.WaitForSearch(index).Result.SetResult(new SearchResponse { Total = hits.Count, ElapsedMs = 1, Hits = hits });
            ViewHarness.PumpUntil(() => ReferenceEquals(h.View.Hits, hits), "results " + index);
            Settle(h);
        }

        private static void Settle(ViewHarness h) { for (var i = 0; i < 3; i++) { h.Scheduler.FireAll(); ViewHarness.Pump(); } }

        private static void Run(Action<ViewHarness, CountingJump> check)
        {
            Sta.Run(() =>
            {
                var jump = new CountingJump();
                var h = ViewHarness.Create(PaneTheme.Light, null, jump);
                PaneNativeLookTests.InWindow(h, f => check(h, jump));
            });
        }

        [Fact]
        public void Typing_and_arriving_results_leave_outlook_alone_mark_nothing_and_fetch_no_preview()
        {
            Run((h, jump) =>
            {
                Type(h, "Dach");
                Type(h, "Dachbau");
                Assert.Equal(5, h.View.HitCount);
                Assert.Empty(jump.Shown);
                Assert.Equal(0, h.Client.PreviewCount);
                Assert.Equal(-1, h.View.List.SelectedIndex);
                Assert.False(h.View.PreviewAreaVisible);
            });
        }

        [Fact]
        public void Changing_a_filter_leaves_outlook_alone_even_after_a_hit_was_picked()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                h.View.List.SelectedIndex = 2;
                Settle(h);
                Assert.Equal(new[] { "3" }, jump.Shown);

                ViewHarness.All(h.View).OfType<SearchPaneView.ChipToggle>().Single().Checked = true;
                Answer(h, 1);
                ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>().Last().SelectedIndex = 2;
                Answer(h, 2);
                Assert.Equal(new[] { "3" }, jump.Shown);
                Assert.Null(h.View.Selected);
            });
        }

        [Fact]
        public void A_search_from_the_ribbon_or_the_context_menu_leaves_outlook_alone_too()
        {
            Run((h, jump) =>
            {
                h.View.ShowQuery("from:p.neumann@neumann-elektro.example");
                Answer(h, 0);
                Assert.Empty(jump.Shown);
                Assert.Equal(0, h.Client.PreviewCount);
            });
        }

        [Fact]
        public void Enter_in_the_search_box_searches_at_once_and_does_not_jump_even_when_the_results_are_already_there()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                Key(Box(h), Keys.Enter);
                Answer(h, 1);
                Assert.Empty(jump.Shown);
                Assert.Equal(-1, h.View.List.SelectedIndex);
            });
        }

        [Fact]
        public void Down_goes_from_the_search_box_into_the_list_and_shows_the_first_hit_the_next_down_the_second()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                Box(h).Focus();
                Key(Box(h), Keys.Down);
                Assert.True(h.View.List.Focused);
                Assert.Equal(0, h.View.List.SelectedIndex);
                Settle(h);
                Assert.Equal(new[] { "1" }, jump.Shown);

                Key(h.View.List, Keys.Down);
                Settle(h);
                Assert.Equal(new[] { "1", "2" }, jump.Shown);
            });
        }

        [Fact]
        public void A_click_on_the_first_hit_shows_it_in_outlook()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                var row = h.View.List.GetItemRectangle(0);
                Click(h.View.List, new Point(row.X + 40, row.Y + row.Height / 2));
                Settle(h);
                Assert.Equal(new[] { "1" }, jump.Shown);
            });
        }

        [Theory]
        [InlineData(Keys.Down)] [InlineData(Keys.Up)] [InlineData(Keys.Enter)]
        public void In_a_list_reached_with_tab_the_first_key_picks_the_first_hit(Keys key)
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                h.View.List.Focus();
                Settle(h);
                Assert.Empty(jump.Shown);          // the focus alone is no choice

                Key(h.View.List, key);
                Assert.Equal(0, h.View.List.SelectedIndex);
                Settle(h);
                Assert.Equal(new[] { "1" }, jump.Shown);
                Assert.Empty(h.Opener.Opened);     // Enter opens a mail only once one is selected
            });
        }

        [Fact]
        public void The_focused_list_shows_where_the_keyboard_is_before_a_hit_is_picked()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                int Line()
                {
                    using (var bmp = PaneNativeLookTests.Render(h.View.List))
                    {
                        var row = h.View.List.GetItemRectangle(0);
                        return Enumerable.Range(20, 100).Count(x => bmp.GetPixel(x, row.Y).ToArgb() == PaneTheme.Light.FocusLine.ToArgb());
                    }
                }
                Box(h).Focus();
                ViewHarness.Pump();
                Assert.Equal(0, Line());
                h.View.List.Focus();
                ViewHarness.Pump();
                Assert.Equal(100, Line());
            });
        }

        [Fact]
        public void New_results_cancel_a_jump_that_is_still_waiting_and_close_the_preview_of_the_old_choice()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                jump.Result = JumpResult.NotInOutlook;
                h.View.List.SelectedIndex = 1;
                Settle(h);
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewAreaVisible, "archive preview");

                Box(h).Text = "Dachbau Nord";
                h.Scheduler.FireAll();
                var pending = h.Client.WaitForSearch(1);
                h.View.List.SelectedIndex = 3;     // picked in the old list while the search runs
                var hits = ViewHarness.SampleHits();
                pending.Result.SetResult(new SearchResponse { Total = hits.Count, Hits = hits });
                ViewHarness.PumpUntil(() => ReferenceEquals(h.View.Hits, hits), "new results");
                Settle(h);
                Assert.Equal(new[] { "2" }, jump.Shown);
                Assert.False(h.View.PreviewAreaVisible);
            });
        }

        [Fact]
        public void A_hit_picked_at_the_bottom_stays_in_view_when_the_preview_opens_below_the_list()
        {
            Run((h, jump) =>
            {
                Type(h, "Dachbau");
                jump.Result = JumpResult.NotInOutlook;
                h.View.List.SelectedIndex = 4;
                Settle(h);
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewAreaVisible, "archive preview");
                ViewHarness.Pump();
                var row = h.View.List.GetItemRectangle(4);
                Assert.True(row.Top >= 0 && row.Bottom <= h.View.List.ClientSize.Height, "row " + row + " in " + h.View.List.ClientSize);
            });
        }
    }
}
