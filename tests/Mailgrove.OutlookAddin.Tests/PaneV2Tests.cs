using Mailgrove.Localization;
using System;
using System.Collections.Generic;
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
    public class HitTextTests
    {
        private const string S = "\uE000", E = "\uE001";

        [Fact]
        public void Snippet_markers_become_match_spans_and_whitespace_is_collapsed()
        {
            var line = HitText.ParseSnippet("…Termin  zur " + S + "Abnahme" + E + " des\r\nDachs " + S + "Dachbau" + E + "…");
            Assert.Equal("…Termin zur Abnahme des Dachs Dachbau…", line.Text);
            Assert.Equal(2, line.Marks.Count);
            Assert.Equal("Abnahme", line.Text.Substring(line.Marks[0].Start, line.Marks[0].Length));
            Assert.Equal("Dachbau", line.Text.Substring(line.Marks[1].Start, line.Marks[1].Length));
            Assert.Same(SnippetLine.Empty, HitText.ParseSnippet(""));
            Assert.Same(SnippetLine.Empty, HitText.ParseSnippet(null));
        }

        [Fact]
        public void Snippet_is_cut_at_the_limit_with_an_ellipsis_and_marks_beyond_it_are_dropped()
        {
            var raw = new string('a', 100) + " " + S + "Treffer" + E + " " + new string('b', 50) + " " + S + "spät" + E;
            var line = HitText.ParseSnippet(raw, 120);
            Assert.True(line.Text.Length <= 121);
            Assert.EndsWith("…", line.Text);
            Assert.All(line.Marks, m => Assert.True(m.End <= line.Text.Length));
            Assert.Single(line.Marks);
        }

        [Fact]
        public void Unclosed_marker_ends_at_the_end_of_the_text()
        {
            var line = HitText.ParseSnippet("vorher " + S + "offen");
            Assert.Equal("vorher offen", line.Text);
            Assert.Equal("offen", line.Text.Substring(line.Marks.Single().Start, line.Marks.Single().Length));
        }

        [Fact]
        public void Query_terms_drop_operators_and_keywords_but_keep_phrases_and_values()
        {
            Assert.Equal(new[] { "Anna Berger", "Dachbau", "Rechnung" }, HitText.QueryTerms("from:\"Anna Berger\" Dachbau has:attachment AND -Rechnung* a").ToArray());
            Assert.Empty(HitText.QueryTerms("  "));
            Assert.Empty(HitText.QueryTerms(null));
        }

        [Fact]
        public void Terms_are_found_case_insensitively_and_overlaps_merge()
        {
            var spans = HitText.FindTerms("Dachbau: Nachtrag Dämmung dachbaudach", new[] { "dachbau", "bau", "dämmung" });
            Assert.Equal(new[] { "Dachbau", "Dämmung", "dachbau" }, spans.Select(s => "Dachbau: Nachtrag Dämmung dachbaudach".Substring(s.Start, s.Length)).Take(3).ToArray());
        }

        [Fact]
        public void List_dates_follow_the_outlook_style()
        {
            var now = new DateTime(2026, 12, 17, 10, 0, 0);
            DateTimeOffset At(DateTime d) { return new DateTimeOffset(d, TimeZoneInfo.Local.GetUtcOffset(d)); }
            // Outlook's list ("best fit"): today the time, this week weekday and time, last week weekday and day, older the short date (2026-12-17 is a Thursday)
            Assert.Equal("8:15 AM", HitText.FormatListDate(At(new DateTime(2026, 12, 17, 8, 15, 0)), now));
            Assert.Equal("Wed 11:00 PM", HitText.FormatListDate(At(new DateTime(2026, 12, 16, 23, 0, 0)), now));
            Assert.Equal("Mon 10:00 AM", HitText.FormatListDate(At(new DateTime(2026, 12, 14, 10, 0, 0)), now));
            Assert.Equal("Thu 12/10", HitText.FormatListDate(At(new DateTime(2026, 12, 10, 10, 0, 0)), now));
            Assert.Equal("12/4/2026", HitText.FormatListDate(At(new DateTime(2026, 12, 4, 10, 0, 0)), now));
            Assert.Equal("12/18/2026", HitText.FormatListDate(At(new DateTime(2026, 12, 18, 10, 0, 0)), now));   // a wrong clock: never "today"
            Assert.Equal("8/4/2022", HitText.FormatListDate(At(new DateTime(2022, 8, 4, 10, 0, 0)), now));
            using (Mailgrove.Localization.Loc.Scope("de"))
            {
                Assert.Equal("08:15", HitText.FormatListDate(At(new DateTime(2026, 12, 17, 8, 15, 0)), now));
                Assert.Equal("Mi 23:00", HitText.FormatListDate(At(new DateTime(2026, 12, 16, 23, 0, 0)), now));
                Assert.Equal("Mo 10:00", HitText.FormatListDate(At(new DateTime(2026, 12, 14, 10, 0, 0)), now));
                Assert.Equal("Do 10.12.", HitText.FormatListDate(At(new DateTime(2026, 12, 10, 10, 0, 0)), now));
                Assert.Equal("04.12.2026", HitText.FormatListDate(At(new DateTime(2026, 12, 4, 10, 0, 0)), now));
            }
        }

        [Fact]
        public void Sizes_are_short_and_follow_the_language()
        {
            Assert.Equal("", HitText.FormatSize(0));
            Assert.Equal("512 B", HitText.FormatSize(512));
            Assert.Equal("120 KB", HitText.FormatSize(120 * 1024));
            Assert.Equal("2.5 MB", HitText.FormatSize((long)(2.5 * 1024 * 1024)));
            using (Loc.Scope("de")) Assert.Equal("2,5 MB", HitText.FormatSize((long)(2.5 * 1024 * 1024)));
        }
    }

    public class FilePaneSettingsTests
    {
        private static string Temp() { return Path.Combine(Path.GetTempPath(), "mg-pane-" + Guid.NewGuid().ToString("N"), "outlook-pane.txt"); }

        [Fact]
        public void Width_defaults_is_clamped_and_survives_a_new_instance()
        {
            var path = Temp();
            try
            {
                Assert.Equal(FilePaneSettings.DefaultWidth, new FilePaneSettings(path).Width);
                var s = new FilePaneSettings(path) { Width = 512 };
                Assert.Equal(512, new FilePaneSettings(path).Width);
                s.Width = 50; Assert.Equal(FilePaneSettings.MinWidth, new FilePaneSettings(path).Width);
                s.Width = 99999; Assert.Equal(FilePaneSettings.MaxWidth, new FilePaneSettings(path).Width);
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
        }

        [Fact]
        public void A_width_stored_by_an_older_version_is_ignored_and_the_default_is_420()
        {
            var path = Temp();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                File.WriteAllText(path, "width=864\n");                       // what the side-by-side layout had stored
                Assert.Equal(420, FilePaneSettings.DefaultWidth);
                Assert.Equal(420, new FilePaneSettings(path).Width);
                new FilePaneSettings(path) { Width = 500 };
                Assert.Equal(500, new FilePaneSettings(path).Width);          // new values are kept as before
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
        }

        [Fact]
        public void A_damaged_file_means_the_default_and_never_throws()
        {
            var path = Temp();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                File.WriteAllText(path, "width=viel\n\0\0");
                Assert.Equal(FilePaneSettings.DefaultWidth, new FilePaneSettings(path).Width);
                new FilePaneSettings(Path.Combine(path, "unmoeglich", "x.txt")) { Width = 400 };   // a file where a folder should be: swallowed
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
        }
    }

    public class PreviewModelTests
    {
        private sealed class Rig : IDisposable
        {
            public FakeArchiveClient Client = new FakeArchiveClient();
            public ManualScheduler Scheduler = new ManualScheduler();
            public SearchPaneModel Model;
            public List<PreviewState> States = new List<PreviewState>();
            public Rig()
            {
                Model = new SearchPaneModel(Client, new ImmediateUi(), Scheduler, () => new DateTime(2026, 12, 17), new FakeLog());
                Model.PreviewChanged += s => { lock (States) States.Add(s); };
            }
            public PreviewState Last { get { lock (States) return States[States.Count - 1]; } }
            public void Dispose() { Model.Dispose(); }
        }

        private static ArchiveHit Hit(char c) { return new ArchiveHit { Sha256 = new string(c, 64), Subject = "Betreff " + c, From = "Anna <a@b.example>" }; }
        private static MailPreview Mail(string subject) { return new MailPreview { Subject = subject, Text = "Text " + subject }; }
        private static void WaitFor(Func<bool> condition, string what)
        {
            var until = Environment.TickCount + 5000;
            while (!condition()) { if (Environment.TickCount > until) throw new TimeoutException(what); Thread.Sleep(5); }
        }

        [Fact]
        public void A_selection_is_loaded_after_the_short_pause_and_shown_as_ready()
        {
            using (var rig = new Rig())
            {
                rig.Model.SelectHit(Hit('1'));
                Assert.Equal(PreviewStatus.Loading, rig.Last.Status);
                Assert.Equal(SearchPaneModel.PreviewDelay, rig.Scheduler.LastDelay);
                Assert.Equal(0, rig.Client.PreviewCount);

                rig.Scheduler.FireAll();
                var call = rig.Client.WaitForPreview(0);
                Assert.Equal(new string('1', 64), call.Sha);
                call.Result.SetResult(Mail("Eins"));
                WaitFor(() => rig.Last.Status == PreviewStatus.Ready, "ready");
                Assert.Equal("Eins", rig.Last.Preview!.Subject);
            }
        }

        [Fact]
        public void Moving_through_the_list_starts_only_one_preview_and_a_late_one_is_dropped()
        {
            using (var rig = new Rig())
            {
                rig.Model.SelectHit(Hit('1'));
                rig.Model.SelectHit(Hit('2'));
                rig.Model.SelectHit(Hit('3'));
                rig.Scheduler.FireAll();
                var third = rig.Client.WaitForPreview(0);
                Thread.Sleep(60);
                Assert.Equal(1, rig.Client.PreviewCount);                  // the two earlier pauses were cancelled
                Assert.Equal(new string('3', 64), third.Sha);

                rig.Model.SelectHit(Hit('4'));
                Assert.True(third.Token.IsCancellationRequested);
                third.Result.TrySetResult(Mail("Drei"));                    // arrives anyway
                rig.Scheduler.FireAll();
                var fourth = rig.Client.WaitForPreview(1);
                fourth.Result.SetResult(Mail("Vier"));
                WaitFor(() => rig.Last.Status == PreviewStatus.Ready, "ready");
                Assert.Equal("Vier", rig.Last.Preview!.Subject);
                Assert.DoesNotContain(rig.States, s => s.Preview != null && s.Preview.Subject == "Drei");
            }
        }

        [Fact]
        public void A_loaded_mail_comes_from_the_cache_the_second_time_and_none_clears_the_preview()
        {
            using (var rig = new Rig())
            {
                rig.Model.SelectHit(Hit('1'));
                rig.Scheduler.FireAll();
                rig.Client.WaitForPreview(0).Result.SetResult(Mail("Eins"));
                WaitFor(() => rig.Last.Status == PreviewStatus.Ready, "ready");

                rig.Model.SelectHit(Hit('2'));
                rig.Model.SelectHit(Hit('1'));
                Assert.Equal(PreviewStatus.Ready, rig.Last.Status);          // at once, no new agent call
                rig.Scheduler.FireAll();
                Thread.Sleep(60);
                Assert.Equal(1, rig.Client.PreviewCount);

                rig.Model.SelectHit(null);
                Assert.Equal(PreviewStatus.None, rig.Last.Status);
            }
        }

        [Fact]
        public void Errors_become_a_readable_state_with_their_kind()
        {
            using (var rig = new Rig())
            {
                rig.Model.SelectHit(Hit('1'));
                rig.Scheduler.FireAll();
                rig.Client.WaitForPreview(0).Result.SetException(new ArchiveException(ArchiveErrorKind.ShareUnreachable, "The archive is not reachable."));
                WaitFor(() => rig.Last.Status == PreviewStatus.Error, "error");
                Assert.Equal("The archive is not reachable.", rig.Last.Message);
                Assert.Equal(ArchiveErrorKind.ShareUnreachable, rig.Last.ErrorKind);
            }
        }

        [Fact]
        public void The_attachment_chip_adds_has_attachment_to_the_query_and_searches_at_once()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("Dachbau", true);
                rig.Client.WaitForSearch(0);
                rig.Model.SetAttachmentsOnly(true);
                Assert.Equal("Dachbau has:attachment", rig.Client.WaitForSearch(1).Request.Text);
                rig.Model.SetAttachmentsOnly(false);
                Assert.Equal("Dachbau", rig.Client.WaitForSearch(2).Request.Text);
            }
        }
    }

    /// <summary>The pane with a real control tree, test data and the Outlook-like UI thread post.</summary>
    internal sealed class ViewHarness
    {
        public FakeArchiveClient Client = new FakeArchiveClient();
        public FakeOpener Opener = new FakeOpener();
        public ManualScheduler Scheduler = new ManualScheduler();
        public SearchPaneView View = null!;

        public static ViewHarness Create(PaneTheme theme, Size? size = null, IOutlookJump? jump = null)
        {
            var h = new ViewHarness();
            var temp = new OpenTempFiles(Path.Combine(Path.GetTempPath(), "mg-v2-" + Guid.NewGuid().ToString("N")));
            var ui = new ControlPost();
            var model = new SearchPaneModel(h.Client, ui, h.Scheduler, () => new DateTime(2026, 12, 17, 10, 0, 0), new FakeLog(), jump);
            var actions = new PaneActions(h.Client, h.Opener, temp, ui, (m, e) => model.ReportInfo(m, e), (q, id) => { }, new FakeLog());
            h.View = new SearchPaneView(model, actions, theme, () => null);
            h.View.Size = size ?? new Size(420, 780);
            h.View.CreateControl();
            return h;
        }

        public static void Pump() { Application.DoEvents(); Thread.Sleep(5); }
        public static void PumpUntil(Func<bool> condition, string what)
        {
            var until = Environment.TickCount + 5000;
            while (!condition()) { if (Environment.TickCount > until) throw new TimeoutException(what); Pump(); }
        }

        public static IEnumerable<Control> All(Control root)
        {
            foreach (Control c in root.Controls) { yield return c; foreach (var d in All(c)) yield return d; }
        }

        private const string S = "\uE000", E = "\uE001";

        /// <summary>Invented archive content (no real mails): senders, subjects and snippets.</summary>
        public static List<ArchiveHit> SampleHits()
        {
            var now = new DateTimeOffset(2026, 12, 17, 8, 12, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 17)));
            return new List<ArchiveHit>
            {
                new ArchiveHit { Sha256 = new string('1', 64), Date = now, AccountId = "test-pst", Folder = "Projekte/Dachbau", From = "Petra Neumann <p.neumann@neumann-elektro.example>", Subject = "Dachbau: Abnahmeprotokoll", HasAttachments = true, Format = "msg",
                    Snippet = "…Termin zur " + S + "Abnahme" + E + " des Dachs am Donnerstag, Protokoll im Anhang. Bitte die Mängelliste prüfen und…" },
                new ArchiveHit { Sha256 = new string('2', 64), Date = now.AddDays(-1), AccountId = "test-pst", Folder = "Projekte/Dachbau", From = "Anna Berger <anna.berger@berger-bau.example>", Subject = "Dachbau: Nachtrag Dämmung", Format = "msg",
                    Snippet = "Die Position " + S + "Dachbau" + E + " 4.2 (Dämmung) wird um 120 m² erweitert; der Nachtrag liegt bei." },
                new ArchiveHit { Sha256 = new string('3', 64), Date = now.AddDays(-40), AccountId = "test-pst", Folder = "Rechnungen", From = "Dr. Lea Öztürk <lea.oeztuerk@praxis-oeztuerk.example>", Subject = "Rechnung Nr. 77195 – Größenänderung der Position „Ziegel“ und Nachlieferung", HasAttachments = true, Format = "msg",
                    Snippet = "…Rechnung zum " + S + "Dachbau" + E + " Praxis Öztürk, Zahlungsziel 14 Tage…" },
                new ArchiveHit { Sha256 = new string('4', 64), Date = now.AddDays(-420), AccountId = "test-pst", Folder = "Posteingang", From = "kaufmann@example.test", Subject = "Termin am 04.08.2025", Format = "eml",
                    Snippet = "Kurze Erinnerung an den Termin; Unterlagen zum " + S + "Dachbau" + E + " bitte mitbringen." },
                new ArchiveHit { Sha256 = new string('5', 64), Date = now.AddDays(-800), AccountId = "test-pst", Folder = "Projekte/Garage", From = "Jonas Weiß <j.weiss@weiss-zimmerei.example>", Subject = "Angebot Carport", HasAttachments = true, Format = "msg", Snippet = "" },
            };
        }

        public static MailPreview SamplePreview()
        {
            return new MailPreview
            {
                Sha256 = new string('1', 64), Subject = "Dachbau: Abnahmeprotokoll", From = "Petra Neumann <p.neumann@neumann-elektro.example>",
                To = new[] { "Mailgrove Test <test@mailgrove.example>" }, Cc = new[] { "Anna Berger <anna.berger@berger-bau.example>" },
                Date = new DateTimeOffset(2026, 12, 17, 8, 12, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 17))),
                Text = "Guten Morgen,\r\n\r\nanbei das Protokoll zur Abnahme des Dachs am Donnerstag. Bitte prüft vorab die Mängelliste auf Seite 2.\r\n\r\n" +
                       "Offen sind noch:\r\n- Anschluss Dachfenster Nord\r\n- Dämmung Gaube (Nachtrag Dachbau 4.2)\r\n\r\nViele Grüße\r\nPetra Neumann\r\nNeumann Elektro GmbH",
                Attachments = new[] { new PreviewAttachment { Name = "Abnahmeprotokoll.pdf", ContentType = "application/pdf", Size = 184 * 1024 }, new PreviewAttachment { Name = "Maengelliste.xlsx", ContentType = "application/vnd.ms-excel", Size = 41 * 1024 } },
            };
        }
    }

    public class PaneV2ViewTests
    {
        private static void Search(ViewHarness h, string query)
        {
            var index = h.Client.SearchCount;   // the search starts on a pool thread: count before, then wait for exactly the next one
            h.View.ShowQuery(query);
            var hits = ViewHarness.SampleHits();
            h.Client.WaitForSearch(index).Result.SetResult(new SearchResponse { Total = 5, ElapsedMs = 9, Hits = hits });
            ViewHarness.PumpUntil(() => h.View.HitCount == hits.Count, "hits");
        }

        [Fact]
        public void Selecting_a_hit_loads_its_preview_header_text_and_attachments_below_the_list()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Assert.Equal("Select an email to see its preview.", h.View.PreviewView.MessageText);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                Assert.Equal(PreviewStatus.Loading, h.View.Model.Preview.Status);
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Loading, "loading shown");
                Assert.Equal("Loading preview…", h.View.PreviewView.MessageText);

                h.Scheduler.FireAll();
                var call = h.Client.WaitForPreview(0);
                Assert.Equal(new string('1', 64), call.Sha);
                call.Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview ready");
                Assert.Equal("Dachbau: Abnahmeprotokoll", h.View.PreviewView.SubjectText);
                Assert.Contains("Mängelliste auf Seite 2", h.View.PreviewView.BodyText);
                Assert.Equal("", h.View.PreviewView.MessageText);

                // arrow key to the next hit: new preview after the pause
                h.View.List.SelectedIndex = 1;
                h.Scheduler.FireAll();
                Assert.Equal(new string('2', 64), h.Client.WaitForPreview(1).Sha);
            });
        }

        [Fact]
        public void A_failing_preview_shows_the_error_text_and_keeps_the_list()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                h.Client.WaitForPreview(0).Result.SetException(new ArchiveException(ArchiveErrorKind.ShareUnreachable, "The archive is not reachable."));
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Error, "error");
                Assert.Equal("The archive is not reachable.", h.View.PreviewView.MessageText);
                Assert.True(h.View.PreviewView.MessageIsError);
                Assert.Equal(5, h.View.HitCount);
            });
        }

        [Fact]
        public void The_attachment_chip_and_the_clear_symbol_drive_the_search()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h, "Dachbau");
                var chip = ViewHarness.All(h.View).OfType<SearchPaneView.ChipToggle>().Single();
                Assert.Equal("With attachment", chip.AccessibleName);
                chip.Checked = true;
                Assert.Equal("Dachbau has:attachment", h.Client.WaitForSearch(1).Request.Text);
                Assert.True(h.View.Model.AttachmentsOnly);
            });
        }

        [Fact]
        public void The_pane_has_the_Mailgrove_search_box_with_placeholder_chips_list_splitter_and_preview()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                var all = ViewHarness.All(h.View).ToList();
                Assert.Equal(2, all.OfType<SearchPaneView.FilterDropdown>().Count());
                Assert.Single(all.OfType<SplitContainer>());
                Assert.Contains(all, c => c is SearchPaneView.PreviewPanel);
                Assert.Equal("Search Mailgrove", AddinTexts.SearchPlaceholder);
                Assert.Equal("Type to search your Mailgrove archive", h.View.EmptyText);
            });
        }

        [Fact]
        public void Preview_text_is_normalized_cut_and_never_clickable()
        {
            Assert.Equal("a\n\nb", SearchPaneView.PreviewPanel.Normalize("a\r\n\r\n\r\n\r\n\r\nb  \r\n", false));
            var cut = SearchPaneView.PreviewPanel.Normalize(new string('x', SearchPaneView.PreviewPanel.MaxShownChars + 500), false);
            Assert.EndsWith("the result to open the whole email.]", cut);
            Assert.Equal("a b", SearchPaneView.PreviewPanel.Normalize("a\u0001\u200B b", false).Replace("  ", " ").Trim());
            Sta.Run(() =>
            {
                var panel = new SearchPaneView.PreviewPanel();
                var rtb = ViewHarness.All(panel).OfType<RichTextBox>().Single();
                Assert.True(rtb.ReadOnly);
                Assert.False(rtb.DetectUrls);
            });
        }

        [Fact]
        public void High_contrast_uses_the_system_colours_and_the_normal_themes_use_the_green_of_mailgrove()
        {
            Assert.Equal(Color.FromArgb(0x07, 0x7A, 0x60).ToArgb(), PaneTheme.Light.Accent.ToArgb());
            Assert.Equal(Color.FromArgb(0x37, 0xDF, 0xAC).ToArgb(), PaneTheme.DarkTheme.Accent.ToArgb());
            var hc = PaneTheme.FromSystemColors();
            Assert.True(hc.HighContrast);
            Assert.Equal(SystemColors.Window.ToArgb(), hc.Back.ToArgb());
            Assert.Equal(SystemColors.WindowText.ToArgb(), hc.Text.ToArgb());
            Assert.Equal(SystemColors.HotTrack.ToArgb(), hc.Accent.ToArgb());
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(hc);
                Search(h, "Dachbau");   // renders without throwing in the high-contrast palette
                h.View.List.Invalidate();
                h.View.ApplyTheme(PaneTheme.DarkTheme);
                Assert.Equal(PaneTheme.DarkTheme.Back.ToArgb(), h.View.BackColor.ToArgb());
            });
        }
    }

    /// <summary>Offscreen screenshots of the pane (invented test data only), light and dark: empty state and hit list with preview.</summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneScreenshotTests
    {
        private static string ShotDir()
        {
            var dir = Environment.GetEnvironmentVariable("MAILGROVE_PANE_SHOTS") ?? Path.Combine(Path.GetTempPath(), "mailgrove-pane-shots");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Shoot(ViewHarness h, string name)
        {
            // Native text boxes only paint into DrawToBitmap once their window was shown: host the pane in a form far off screen.
            using (var form = new Form { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-10000, -10000), ClientSize = h.View.Size })
            {
                form.Controls.Add(h.View);
                form.Show();
                for (var i = 0; i < 12; i++) ViewHarness.Pump();
                h.View.PerformLayout();
                using (var bmp = new Bitmap(h.View.Width, h.View.Height))
                {
                    h.View.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    bmp.Save(Path.Combine(ShotDir(), name + ".png"), ImageFormat.Png);
                    var colors = new HashSet<int>();
                    for (var y = 0; y < bmp.Height; y += 3) for (var x = 0; x < bmp.Width; x += 3) colors.Add(bmp.GetPixel(x, y).ToArgb());
                    Assert.True(colors.Count > 12, name + ": the pane must show content, not a flat area");
                }
                form.Controls.Remove(h.View);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Empty_state_and_hit_list_with_preview(bool dark)
        {
            Sta.Run(() =>
            {
                var theme = dark ? PaneTheme.DarkTheme : PaneTheme.Light;
                var suffix = dark ? "dunkel" : "hell";

                var empty = ViewHarness.Create(theme);
                Shoot(empty, "bereich-leer-" + suffix);
                Assert.Equal("Type to search your Mailgrove archive", empty.View.EmptyText);

                var h = ViewHarness.Create(theme);
                h.Client.Accounts = new[] { new ArchiveAccount { Id = "test-pst", Name = "Mailgrove-Test (PST)", Count = 124 } };
                h.View.Model.LoadAccountsOnce();
                h.View.ShowQuery("Dachbau");
                h.Client.WaitForSearch(0).Result.SetResult(new SearchResponse { Total = 5, ElapsedMs = 9, Hits = ViewHarness.SampleHits() });
                ViewHarness.PumpUntil(() => h.View.HitCount == 5, "hits");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview");
                Shoot(h, "bereich-treffer-vorschau-" + suffix);
                Assert.Contains("Abnahme", h.View.PreviewView.BodyText);
            });
        }
    }
}
