using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    internal static class Sta
    {
        public static void Run(Action action)
        {
            Exception? error = null;
            var t = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (error != null) throw new Exception("STA thread failed: " + error.Message, error);
        }
    }

    // Public shapes of the Outlook / Office objects the add-in talks to late-bound (dynamic cannot see non-public types).
    public class FakeCtpPane
    {
        public bool Closed { get; set; }
        private bool _visible;
        public bool Visible { get { if (Closed) throw new System.Runtime.InteropServices.COMException("Window closed"); return _visible; } set { _visible = value; } }
        public int DockPosition { get; set; }
        public int Width { get; set; }
    }

    public class FakeCtpFactory
    {
        public List<FakeCtpPane> Panes { get; } = new List<FakeCtpPane>();
        public List<string> Requests { get; } = new List<string>();
        public bool CreateHost { get; set; } = true;
        public object CreateCTP(string progId, string title, object window)
        {
            Requests.Add(progId + "|" + title);
            if (CreateHost) new PaneHostControl();   // Outlook instantiates the ActiveX control by ProgID
            var p = new FakeCtpPane();
            Panes.Add(p);
            return p;
        }
    }

    public class FakeExplorerWindow { }

    /// <summary>What Outlook really hands out: a new object on every ActiveExplorer() call, the same window handle behind it.</summary>
    public class FakeExplorerWrapper : CtpPaneService.IOleWindow
    {
        private readonly IntPtr _hwnd;
        public FakeExplorerWrapper(IntPtr hwnd) { _hwnd = hwnd; }
        public int GetWindow(out IntPtr hwnd) { hwnd = _hwnd; return 0; }
        public int ContextSensitiveHelp(bool enterMode) { return 0; }
    }

    public class FakeOutlookApp
    {
        public FakeExplorerWindow Explorer { get; set; } = new FakeExplorerWindow();
        /// <summary>Set: every call returns a fresh wrapper of this window handle (like Outlook); null: the same object.</summary>
        public IntPtr? FreshWrapperFor { get; set; }
        public object? ActiveExplorer() { return FreshWrapperFor is { } h ? new FakeExplorerWrapper(h) : Explorer; }
    }

    public class ControlPostTests
    {
        [Fact]
        public void Invoke_and_post_run_on_the_thread_that_created_it_even_when_called_from_another_thread()
        {
            ControlPost? post = null;
            var uiThread = 0;
            var postedOn = new List<int>();
            var ready = new ManualResetEvent(false);
            var stop = new ManualResetEvent(false);
            var t = new Thread(() =>
            {
                post = new ControlPost();
                uiThread = Environment.CurrentManagedThreadId;
                ready.Set();
                while (!stop.WaitOne(5)) Application.DoEvents();   // the "Outlook message loop"
                post.Dispose();
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            Assert.True(ready.WaitOne(5000));

            var got = post!.Invoke(() => Environment.CurrentManagedThreadId);
            Assert.Equal(uiThread, got);
            Assert.NotEqual(Environment.CurrentManagedThreadId, got);

            post.Post(() => { lock (postedOn) postedOn.Add(Environment.CurrentManagedThreadId); });
            var until = Environment.TickCount + 5000;
            while (Environment.TickCount < until) { lock (postedOn) if (postedOn.Count > 0) break; Thread.Sleep(5); }
            lock (postedOn) Assert.Equal(new[] { uiThread }, postedOn.ToArray());
            stop.Set();
            t.Join();
        }
    }

    public class CtpPaneServiceTests
    {
        private static SearchPaneView NewView(FakeArchiveClient? client = null)
        {
            return PaneComposition.CreateView(client ?? new FakeArchiveClient(), new FakeOpener(), new OpenTempFiles(Path.Combine(Path.GetTempPath(), "mg-ctp-" + Guid.NewGuid().ToString("N"))),
                new ImmediateUi(), new FakeLog(), (q, id) => { }, PaneTheme.Light, () => new DateTime(2026, 12, 16), new ManualScheduler());
        }

        [Fact]
        public void Creates_one_pane_per_explorer_docked_right_and_reuses_it()
        {
            Sta.Run(() =>
            {
                var factory = new FakeCtpFactory();
                var app = new FakeOutlookApp();
                var client = new FakeArchiveClient();
                var log = new FakeLog();
                var service = new CtpPaneService(() => app, () => NewView(client), log, new FakePaneSettings());
                service.SetFactory(factory);

                Assert.True(service.ShowPane("from:\"Anna Berger\""));
                Assert.Equal(new[] { Mailgrove.OutlookAddin.AddinIds.PaneProgId + "|Mailgrove" }, factory.Requests.ToArray());
                var pane = factory.Panes.Single();
                Assert.True(pane.Visible);
                Assert.Equal(CtpPaneService.DockRight, pane.DockPosition);
                Assert.Equal(CtpPaneService.DefaultWidth, pane.Width);
                Assert.Equal("from:\"Anna Berger\"", service.ActiveView!.SearchText);
                Assert.Equal(1, client.WaitForSearch(0).Request.Text == "from:\"Anna Berger\"" ? 1 : 0);

                pane.Visible = false;
                Assert.True(service.ShowPane("Rechnung"));
                Assert.Single(factory.Panes);               // same window: same pane, shown again
                Assert.True(pane.Visible);
                Assert.Equal("Rechnung", service.ActiveView!.SearchText);

                // a second Explorer window gets its own pane
                app.Explorer = new FakeExplorerWindow();
                Assert.True(service.ShowPane(null));
                Assert.Equal(2, factory.Panes.Count);
                Assert.Equal(2, service.PaneCount);
                service.Dispose();
            });
        }

        [Fact]
        public void A_second_click_closes_the_pane_even_when_outlook_hands_out_a_new_explorer_object_each_time()
        {
            Sta.Run(() =>
            {
                var factory = new FakeCtpFactory();
                var app = new FakeOutlookApp { FreshWrapperFor = new IntPtr(0x1234) };
                var service = new CtpPaneService(() => app, () => NewView(), new FakeLog(), new FakePaneSettings());
                service.SetFactory(factory);

                Assert.True(service.TogglePane());              // first click: opens
                Assert.False(service.TogglePane());             // second click: closes the same pane
                Assert.Single(factory.Panes);
                Assert.False(factory.Panes[0].Visible);
                Assert.True(service.TogglePane());              // third click: the same pane again, never a second one
                Assert.Single(factory.Panes);
                Assert.Equal(1, service.PaneCount);

                app.FreshWrapperFor = new IntPtr(0x5678);       // another Explorer window gets its own pane
                Assert.True(service.TogglePane());
                Assert.Equal(2, factory.Panes.Count);
                service.Dispose();
            });
        }

        [Fact]
        public void Without_factory_or_explorer_the_search_opens_in_a_window_of_its_own_and_is_reused()
        {
            Sta.Run(() =>
            {
                var log = new FakeLog();
                var created = 0;
                var noFactory = new CtpPaneService(() => new FakeOutlookApp(), () => { created++; return NewView(); }, log, new FakePaneSettings()) { ShowWindowsOnScreen = false };
                Assert.True(noFactory.ShowPane("x"));
                Assert.Equal("x", noFactory.CurrentView!.SearchText);
                Assert.True(noFactory.ShowPane("y"));
                Assert.Equal(1, created);                       // same window, new text
                Assert.Equal("y", noFactory.CurrentView!.SearchText);
                Assert.Null(noFactory.ActiveView);              // nothing docked
                Assert.Contains(log.Entries, e => e.Contains("factory not delivered"));

                var noApp = new CtpPaneService(() => null, () => NewView(), log, new FakePaneSettings()) { ShowWindowsOnScreen = false };
                noApp.SetFactory(new FakeCtpFactory());
                Assert.True(noApp.ShowPane("z"));
                Assert.Equal("z", noApp.CurrentView!.SearchText);
                noFactory.Dispose(); noApp.Dispose();
                Assert.Null(noFactory.CurrentView);
            });
        }

        [Fact]
        public void A_closed_window_is_noticed_and_the_pane_is_created_again()
        {
            Sta.Run(() =>
            {
                var factory = new FakeCtpFactory();
                var app = new FakeOutlookApp();
                var service = new CtpPaneService(() => app, () => NewView(), new FakeLog(), new FakePaneSettings());
                service.SetFactory(factory);
                Assert.True(service.ShowPane("a"));
                factory.Panes[0].Closed = true;
                Assert.True(service.ShowPane("b"));
                Assert.Equal(2, factory.Panes.Count);
                Assert.Equal(1, service.PaneCount);
                service.Dispose();
            });
        }

        [Fact]
        public void Failures_while_creating_the_pane_are_logged_and_the_window_takes_over()
        {
            Sta.Run(() =>
            {
                var log = new FakeLog();
                var service = new CtpPaneService(() => new FakeOutlookApp(), () => NewView(), log, new FakePaneSettings()) { ShowWindowsOnScreen = false };
                service.SetFactory(new object());          // no CreateCTP: the late binding fails
                Assert.True(service.ShowPane("x"));
                Assert.Contains(log.Entries, e => e.StartsWith("E Opening the task pane failed"));
                Assert.Equal("x", service.CurrentView!.SearchText);

                var noHost = new FakeCtpFactory { CreateHost = false };
                var s2 = new CtpPaneService(() => new FakeOutlookApp(), () => NewView(), log, new FakePaneSettings()) { ShowWindowsOnScreen = false };
                s2.SetFactory(noHost);
                Assert.True(s2.ShowPane("x"));
                Assert.Contains(log.Entries, e => e.Contains("host control was not found"));
                service.Dispose(); s2.Dispose();
            });
        }

        [Fact]
        public void The_activex_host_class_is_a_com_visible_control_with_the_registered_ids()
        {
            var t = typeof(PaneHostControl);
            Assert.True(System.Runtime.InteropServices.Marshal.IsTypeVisibleFromCom(t));
            Assert.Equal(new Guid(Mailgrove.OutlookAddin.AddinIds.PaneClsid), t.GUID);
            Assert.True(typeof(Control).IsAssignableFrom(t));
            Assert.NotNull(t.GetConstructor(Type.EmptyTypes));
        }
    }

    [Collection(ProcessWideCollection.Name)]
    public class SearchPaneViewTests
    {
        private sealed class Harness
        {
            public FakeArchiveClient Client = new FakeArchiveClient();
            public FakeOpener Opener = new FakeOpener();
            public List<string> Apps = new List<string>();
            public ManualScheduler Scheduler = new ManualScheduler();
            public SearchPaneView View = null!;
            public string? SavePath;
            public static Harness Create(PaneTheme theme, Func<DateTime>? now = null)
            {
                var h = new Harness();
                var temp = new OpenTempFiles(Path.Combine(Path.GetTempPath(), "mg-view-" + Guid.NewGuid().ToString("N")));
                var ui = new ControlPost();   // like in Outlook: results come back to the thread that owns the controls
                var model = new SearchPaneModel(h.Client, ui, h.Scheduler, now ?? (() => new DateTime(2026, 12, 16)), new FakeLog());
                var actions = new PaneActions(h.Client, h.Opener, temp, ui, (m, e) => model.ReportInfo(m, e), (q, id) => h.Apps.Add(q + "|" + id), new FakeLog());
                h.View = new SearchPaneView(model, actions, theme, () => h.SavePath);
                h.View.Size = new Size(380, 640);
                h.View.CreateControl();
                return h;
            }
        }

        private static void Pump() { Application.DoEvents(); Thread.Sleep(5); }

        private static List<ArchiveHit> SampleHits()
        {
            var d = new DateTimeOffset(2025, 7, 28, 10, 0, 0, TimeSpan.Zero);
            return new List<ArchiveHit>
            {
                new ArchiveHit { Sha256 = new string('1', 64), Date = d, AccountId = "test-pst", Folder = "Projekte/Dachbau", From = "Petra Neumann <p.neumann@neumann-elektro.example>", Subject = "Dachbau: Abnahmeprotokoll", HasAttachments = true, Format = "msg" },
                new ArchiveHit { Sha256 = new string('2', 64), Date = d.AddDays(-338), AccountId = "test-pst", Folder = "Projekte/Dachbau", From = "Anna Berger <anna.berger@berger-bau.example>", Subject = "Dachbau: Nachtrag Dämmung", Format = "msg" },
                new ArchiveHit { Sha256 = new string('3', 64), Date = d.AddDays(-700), AccountId = "test-pst", Folder = "Rechnungen", From = "Dr. Lea Öztürk <lea.oeztuerk@praxis-oeztuerk.example>", Subject = "Rechnung Nr. 77195 vom 26.05.2023 – Größenänderung der Position „Ziegel“ und Nachlieferung", HasAttachments = true, Format = "msg" },
                new ArchiveHit { Sha256 = new string('4', 64), Date = d.AddDays(-900), AccountId = "test-pst", Folder = "Posteingang", From = "kaufmann@example.test", Subject = "Termin am 04.08.2022", Format = "eml" },
            };
        }

        private static void Fill(Harness h, string query)
        {
            h.View.ShowQuery(query);
            var hits = SampleHits();
            h.Client.WaitForSearch(0).Result.SetResult(new SearchResponse { Total = 14, ElapsedMs = 12, Hits = hits });
            var until = Environment.TickCount + 5000;
            while (h.View.HitCount != hits.Count && Environment.TickCount < until) Pump();
        }

        [Fact]
        public void Typing_enter_and_filters_drive_the_model_and_the_list_shows_the_hits()
        {
            Sta.Run(() =>
            {
                var h = Harness.Create(PaneTheme.Light);
                Fill(h, "Dachbau");
                Assert.Equal(4, h.View.HitCount);
                Assert.Equal(-1, h.View.List.SelectedIndex);   // only the user picks a hit (PaneJumpOnDemandTests)
                Assert.Equal("14 results · newest 4 shown", h.View.StatusText);
                Assert.Equal("", h.View.EmptyText);
                Assert.True(h.View.List.Visible);
            });
        }

        [Fact]
        public void No_hits_error_and_idle_states_show_a_readable_message_instead_of_an_empty_list()
        {
            Sta.Run(() =>
            {
                var h = Harness.Create(PaneTheme.Light);
                Assert.Equal(SearchPaneModel.IdleHint, h.View.EmptyText);

                h.View.ShowQuery("zzz");
                h.Client.WaitForSearch(0).Result.SetResult(new SearchResponse { Total = 0, ElapsedMs = 2 });
                var until = Environment.TickCount + 5000;
                while (!h.View.EmptyText.StartsWith("No results") && Environment.TickCount < until) Pump();
                Assert.Equal("No results for \"zzz\".", h.View.EmptyText);
                Assert.False(h.View.List.Visible);

                h.View.ShowQuery("kaputt");
                h.Client.WaitForSearch(1).Result.SetException(new ArchiveException(ArchiveErrorKind.IndexMissing, "The search index does not exist yet."));
                until = Environment.TickCount + 5000;
                while (h.View.EmptyText != "The search index does not exist yet." && Environment.TickCount < until) Pump();
                Assert.Equal("The search index does not exist yet.", h.View.EmptyText);
            });
        }

        [Fact]
        public void Double_click_enter_and_menu_open_the_selected_mail_show_in_app_and_save_as()
        {
            Sta.Run(() =>
            {
                var h = Harness.Create(PaneTheme.Light);
                Fill(h, "Dachbau");
                h.View.List.SelectedIndex = 1;

                h.View.OpenHit(1);
                var until = Environment.TickCount + 5000;
                while (h.Opener.Opened.Count == 0 && Environment.TickCount < until) Pump();
                Assert.EndsWith(new string('2', 64) + ".msg|msg", h.Opener.Opened.Single());

                var menu = h.View.List.ContextMenuStrip!;
                Assert.Equal(new[] { "Open", "Show in Mailgrove", "Save as file…" }, menu.Items.OfType<ToolStripMenuItem>().Select(i => i.Text).ToArray());
                menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Show in Mailgrove").PerformClick();
                Assert.Equal(new[] { "Dachbau|" }, h.Apps.ToArray());   // no Message-ID in the sample hit

                h.SavePath = Path.Combine(Path.GetTempPath(), "mg-view-save.msg");
                menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Save as file…").PerformClick();
                until = Environment.TickCount + 5000;
                while (h.Client.Extracted.Count < 2 && Environment.TickCount < until) Pump();
                Assert.EndsWith("-> " + h.SavePath, h.Client.Extracted.Last());
                Assert.Equal("Dachbau_ Nachtrag Dämmung.msg", h.View.ProposedFileName);
            });
        }

        [Fact]
        public void Filters_in_the_ui_reach_the_model_and_accounts_fill_the_account_box()
        {
            Sta.Run(() =>
            {
                var h = Harness.Create(PaneTheme.Light);
                h.View.ShowQuery("x");
                h.Client.WaitForSearch(0).Result.SetResult(new SearchResponse());
                var combos = AllControls(h.View).OfType<SearchPaneView.FilterDropdown>().ToList();
                var account = combos.Single(c => c.AccessibleName == "Account");
                var period = combos.Single(c => c.AccessibleName == "Time period");
                Assert.Equal(new[] { "Any time", "Last 7 days", "Last 30 days", "Last 12 months", "This year" }, period.Items.Cast<object>().Select(o => o.ToString()).ToArray());

                period.SelectedIndex = 2;
                Assert.Equal(PeriodChoice.Last30Days, h.View.Model.Period);
                Assert.Equal(new DateTime(2026, 11, 16), h.Client.WaitForSearch(1).Request.FromDay);

                h.Client.Accounts = new[] { new ArchiveAccount { Id = "test-pst", Name = "Mailgrove-Test (PST)", Count = 124 } };
                h.View.Model.LoadAccountsOnce();
                var until = Environment.TickCount + 5000;
                while (account.Items.Count < 2 && Environment.TickCount < until) Pump();
                Assert.Equal(new[] { "All accounts", "Mailgrove-Test (PST)" }, account.Items.Cast<object>().Select(o => o.ToString()).ToArray());
                account.SelectedIndex = 1;
                Assert.Equal("test-pst", h.View.Model.AccountId);
            });
        }

        private static IEnumerable<Control> AllControls(Control root)
        {
            foreach (Control c in root.Controls) { yield return c; foreach (var d in AllControls(c)) yield return d; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Rendered_pane_is_readable_in_light_and_dark_and_uses_the_selection_colour(bool dark)
        {
            Sta.Run(() =>
            {
                var theme = dark ? PaneTheme.DarkTheme : PaneTheme.Light;
                var h = Harness.Create(theme);
                Fill(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.View.PerformLayout();

                // Native text boxes only paint into DrawToBitmap once their window was shown: host the pane in a form far off screen.
                using (var form = new Form { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-10000, -10000), ClientSize = h.View.Size })
                {
                    form.Controls.Add(h.View);
                    form.Show();
                    for (var i = 0; i < 10; i++) Pump();
                    h.View.PerformLayout();
                    RenderAndCheck(h, theme, dark);
                    form.Controls.Remove(h.View);
                }
            });
        }

        private static void RenderAndCheck(Harness h, PaneTheme theme, bool dark)
        {
            {
                using (var bmp = new Bitmap(h.View.Width, h.View.Height))
                {
                    h.View.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    var dir = Environment.GetEnvironmentVariable("MAILGROVE_PANE_SHOTS") ?? Path.Combine(Path.GetTempPath(), "mailgrove-pane-shots");
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, dark ? "pane-dark.png" : "pane-light.png");
                    bmp.Save(file, ImageFormat.Png);

                    var colors = new HashSet<int>();
                    var selectionPixels = 0;
                    for (var y = 0; y < bmp.Height; y++)
                        for (var x = 0; x < bmp.Width; x++)
                        {
                            var c = bmp.GetPixel(x, y);
                            colors.Add(c.ToArgb());
                            if (c.R == theme.Selected.R && c.G == theme.Selected.G && c.B == theme.Selected.B) selectionPixels++;
                        }
                    Assert.True(colors.Count > 12, "the pane must show text, not a flat area");
                    Assert.True(selectionPixels > 1000, "the selected row must be filled with the selection colour");
                    var back = bmp.GetPixel(bmp.Width - 3, bmp.Height - 3);
                    Assert.Equal(theme.Back.ToArgb(), back.ToArgb());
                }
            }
        }
    }
}
