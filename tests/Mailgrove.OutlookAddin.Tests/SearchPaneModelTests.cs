using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    public class SearchPaneModelTests
    {
        private static readonly DateTime Today = new DateTime(2026, 12, 16, 15, 30, 0);

        private sealed class Rig : IDisposable
        {
            public FakeArchiveClient Client = new FakeArchiveClient();
            public ManualScheduler Scheduler = new ManualScheduler();
            public FakeLog Log = new FakeLog();
            public SearchPaneModel Model;
            public List<PaneState> States = new List<PaneState>();
            public Rig()
            {
                Model = new SearchPaneModel(Client, new ImmediateUi(), Scheduler, () => Today, Log);
                Model.StateChanged += s => { lock (States) States.Add(s); };
            }
            public PaneState Last { get { lock (States) return States[States.Count - 1]; } }
            public void Dispose() { Model.Dispose(); }
        }

        private static SearchResponse Response(int total, params string[] subjects)
        {
            return new SearchResponse
            {
                Total = total, ElapsedMs = 12,
                Hits = subjects.Select(s => new ArchiveHit { Sha256 = s.PadRight(64, '0'), Subject = s, From = "A <a@b.example>" }).ToList(),
            };
        }

        private static void WaitFor(Func<bool> condition, string what)
        {
            var until = Environment.TickCount + 5000;
            while (!condition()) { if (Environment.TickCount > until) throw new TimeoutException(what); Thread.Sleep(5); }
        }

        [Fact]
        public void Typing_waits_for_the_debounce_and_only_the_last_text_is_searched()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("Da", false);
                rig.Model.SetQuery("Dach", false);
                rig.Model.SetQuery("Dachbau", false);
                Assert.Equal(0, rig.Client.SearchCount);
                Assert.Equal(PaneStatus.Busy, rig.Last.Status);
                Assert.Equal(SearchPaneModel.Debounce, rig.Scheduler.LastDelay);

                rig.Scheduler.FireAll();
                var call = rig.Client.WaitForSearch(0);
                Assert.Equal("Dachbau", call.Request.Text);
                Assert.Equal(1, rig.Client.SearchCount);
            }
        }

        [Fact]
        public void Enter_searches_immediately_and_the_result_state_has_count_duration_and_hits()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("Dachbau", true);
                var call = rig.Client.WaitForSearch(0);
                call.Result.SetResult(Response(14, "Eins", "Zwei"));
                WaitFor(() => rig.Last.Status == PaneStatus.Ready, "ready");

                Assert.Equal(2, rig.Last.Hits.Count);
                Assert.Equal(14, rig.Last.Total);
                Assert.Equal("14 results · newest 2 shown", rig.Last.Message);
            }
        }

        [Fact]
        public void Summary_formats_singular_thousands_and_complete_lists()
        {
            Assert.Equal("1 result", SearchPaneModel.Summary(new SearchResponse { Total = 1, ElapsedMs = 3, Hits = new[] { new ArchiveHit() } }));
            Assert.Equal("0 results", SearchPaneModel.Summary(new SearchResponse { Total = 0, ElapsedMs = 0 }));
            Assert.StartsWith("1,234 results", SearchPaneModel.Summary(new SearchResponse { Total = 1234, ElapsedMs = 5 }));
        }

        [Fact]
        public void New_input_cancels_the_running_search_and_a_late_result_is_dropped()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("alt", true);
                var first = rig.Client.WaitForSearch(0);
                rig.Model.SetQuery("neu", true);
                var second = rig.Client.WaitForSearch(1);

                Assert.True(first.Token.IsCancellationRequested);
                Assert.False(second.Token.IsCancellationRequested);

                // the old search finishes anyway (a race the child process may win): it must not show up
                first.Result.TrySetResult(Response(1, "ALT"));
                second.Result.SetResult(Response(1, "NEU"));
                WaitFor(() => rig.Last.Status == PaneStatus.Ready, "ready");
                Assert.Equal("NEU", rig.Last.Hits[0].Subject);
                Assert.DoesNotContain(rig.States, s => s.Hits.Any(h => h.Subject == "ALT"));
            }
        }

        [Fact]
        public void Clearing_the_text_cancels_and_shows_the_hint_without_calling_the_agent()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("x", true);
                var call = rig.Client.WaitForSearch(0);
                rig.Model.SetQuery("   ", true);
                Assert.True(call.Token.IsCancellationRequested);
                Assert.Equal(PaneStatus.Idle, rig.Last.Status);
                Assert.Equal(SearchPaneModel.IdleHint, rig.Last.Message);
                Assert.Equal(1, rig.Client.SearchCount);
            }
        }

        [Fact]
        public void Filters_trigger_a_search_with_account_and_period_start_date()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("Rechnung", true);
                rig.Client.WaitForSearch(0).Result.SetResult(Response(0));
                rig.Model.SetAccount("test-pst");
                rig.Model.SetPeriod(PeriodChoice.Last30Days);
                rig.Client.WaitForSearch(2);
                // each filter change starts its own search on a pool thread, in any order: pick the one that carries both filters
                FakeArchiveClient.Call last;
                lock (rig.Client.Searches) last = rig.Client.Searches.Single(c => c.Request.AccountId == "test-pst" && c.Request.FromDay.HasValue);
                Assert.Equal(new DateTime(2026, 11, 16), last.Request.FromDay);
                Assert.Equal(SearchPaneModel.HitLimit, last.Request.Limit);

                Assert.Equal(new DateTime(2026, 12, 9), Build(PeriodChoice.Last7Days).FromDay);
                Assert.Equal(new DateTime(2025, 12, 16), Build(PeriodChoice.Last12Months).FromDay);
                Assert.Equal(new DateTime(2026, 1, 1), Build(PeriodChoice.ThisYear).FromDay);
                Assert.Null(Build(PeriodChoice.Any).FromDay);
                Assert.Null(Build(PeriodChoice.Any, account: "").AccountId);
            }
        }

        private static SearchRequest Build(PeriodChoice p, string? account = null)
        {
            var model = new SearchPaneModel(new FakeArchiveClient(), new ImmediateUi(), new ManualScheduler(), () => Today, new FakeLog());
            model.SetPeriod(p);
            model.SetAccount(account);
            model.SetQuery("x", false);
            return model.BuildRequest();
        }

        [Fact]
        public void Agent_errors_become_an_error_state_with_the_readable_text()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("x", true);
                rig.Client.WaitForSearch(0).Result.SetException(new ArchiveException(ArchiveErrorKind.IndexMissing, "The search index does not exist yet."));
                WaitFor(() => rig.Last.Status == PaneStatus.Error, "error");
                Assert.Equal("The search index does not exist yet.", rig.Last.Message);
                Assert.Equal(ArchiveErrorKind.IndexMissing, rig.Last.ErrorKind);

                // unexpected exceptions are logged and reported, never thrown at the UI
                rig.Model.SetQuery("y", true);
                rig.Client.WaitForSearch(1).Result.SetException(new InvalidOperationException("kaputt"));
                WaitFor(() => rig.Last.Message.Contains("kaputt"), "failed");
                Assert.Equal(PaneStatus.Error, rig.Last.Status);
                Assert.Contains(rig.Log.Entries, e => e.StartsWith("E Search failed"));
            }
        }

        [Fact]
        public void Info_messages_keep_the_hits()
        {
            using (var rig = new Rig())
            {
                rig.Model.SetQuery("x", true);
                rig.Client.WaitForSearch(0).Result.SetResult(Response(1, "Eins"));
                WaitFor(() => rig.Last.Status == PaneStatus.Ready, "ready");
                rig.Model.ReportInfo("Opening …", false);
                Assert.Single(rig.Last.Hits);
                Assert.Equal("Opening …", rig.Last.Message);
                rig.Model.ReportInfo("The archive is not reachable.", true);
                Assert.Equal(PaneStatus.Error, rig.Last.Status);
                Assert.Single(rig.Last.Hits);
            }
        }

        [Fact]
        public void Accounts_are_loaded_once_and_failures_do_not_break_the_pane()
        {
            var rig = new Rig();
            IReadOnlyList<ArchiveAccount>? got = null;
            rig.Model.AccountsLoaded += a => got = a;
            rig.Client.Accounts = new[] { new ArchiveAccount { Id = "test-pst", Name = "T", Count = 5 } };
            rig.Model.LoadAccountsOnce();
            rig.Model.LoadAccountsOnce();
            WaitFor(() => got != null, "accounts");
            Assert.Equal("test-pst", got![0].Id);

            var failing = new Rig();
            failing.Client.AccountsError = new ArchiveException(ArchiveErrorKind.IndexMissing, "fehlt");
            failing.Model.LoadAccountsOnce();
            WaitFor(() => failing.Log.Entries.Any(e => e.StartsWith("W Account list")), "warning");
            rig.Dispose(); failing.Dispose();
        }

        [Fact]
        public void After_dispose_nothing_is_published()
        {
            var rig = new Rig();
            rig.Model.SetQuery("x", true);
            var call = rig.Client.WaitForSearch(0);
            var before = rig.States.Count;
            rig.Model.Dispose();
            Assert.True(call.Token.IsCancellationRequested);
            rig.Model.SetQuery("y", true);
            Assert.Equal(before, rig.States.Count);
            Assert.Equal(1, rig.Client.SearchCount);
        }
    }

    public class PaneActionsTests
    {
        private static readonly string Sha = new string('c', 64);

        private sealed class Rig
        {
            public FakeArchiveClient Client = new FakeArchiveClient();
            public FakeOpener Opener = new FakeOpener();
            public List<string> Reports = new List<string>();
            public List<string> Apps = new List<string>();
            public string Dir = Path.Combine(Path.GetTempPath(), "mg-pane-" + Guid.NewGuid().ToString("N"));
            public OpenTempFiles Temp;
            public PaneActions Actions;
            public Rig()
            {
                Temp = new OpenTempFiles(Dir);
                Actions = new PaneActions(Client, Opener, Temp, new ImmediateUi(), (m, e) => { lock (Reports) Reports.Add((e ? "!" : "") + m); },
                    (q, id) => Apps.Add(q + "|" + id), new FakeLog());
            }
            public void WaitReport(string startsWith)
            {
                var until = Environment.TickCount + 5000;
                while (true)
                {
                    lock (Reports) if (Reports.Any(r => r.StartsWith(startsWith))) return;
                    if (Environment.TickCount > until) throw new TimeoutException(startsWith + " | " + string.Join(" / ", Reports));
                    Thread.Sleep(5);
                }
            }
        }

        private static ArchiveHit Hit(string format = "msg") { return new ArchiveHit { Sha256 = Sha, Subject = "Dachbau: Nachtrag", Format = format }; }

        [Fact]
        public void Open_extracts_to_the_temp_folder_then_opens_in_outlook_and_reports_the_subject()
        {
            var rig = new Rig();
            rig.Opener.Subject = "Dachbau: Nachtrag Dämmung";
            rig.Actions.Open(Hit());
            rig.WaitReport("Opened:");

            var expected = Path.Combine(rig.Dir, Sha + ".msg");
            Assert.Equal(new[] { Sha + " -> " + expected }, rig.Client.Extracted.ToArray());
            Assert.Equal(new[] { expected + "|msg" }, rig.Opener.Opened.ToArray());
            Assert.Contains("Opened: Dachbau: Nachtrag Dämmung", rig.Reports);
            Assert.StartsWith("Opening", rig.Reports[0]);
        }

        [Fact]
        public void Eml_hits_use_the_eml_extension()
        {
            var rig = new Rig();
            rig.Client.OnExtract = (sha, path) => new ExtractResponse { Path = path, Format = "eml" };
            rig.Actions.Open(Hit("eml"));
            rig.WaitReport("Opened:");
            Assert.EndsWith(".eml|eml", rig.Opener.Opened[0]);
        }

        [Fact]
        public void Archive_errors_are_reported_and_outlook_is_not_touched()
        {
            var rig = new Rig();
            rig.Client.OnExtract = (s, p) => throw new ArchiveException(ArchiveErrorKind.ShareUnreachable, "The archive is not reachable (check the network share).");
            rig.Actions.Open(Hit());
            rig.WaitReport("!The archive is not reachable");
            Assert.Empty(rig.Opener.Opened);
        }

        [Fact]
        public void Outlook_failures_are_reported_without_throwing_and_the_hit_can_be_opened_again()
        {
            var rig = new Rig();
            rig.Opener.Throw = new InvalidOperationException("Outlook ist nicht verbunden.\r\nZweite Zeile");
            rig.Actions.Open(Hit());
            rig.WaitReport("!Outlook could not open the email: Outlook ist nicht verbunden.");
            Assert.DoesNotContain(rig.Reports, r => r.Contains("Zweite Zeile"));

            rig.Opener.Throw = null;
            rig.Actions.Open(Hit());
            rig.WaitReport("Opened:");
        }

        [Fact]
        public void A_hash_that_is_not_hex_is_refused_before_anything_is_written()
        {
            var rig = new Rig();
            rig.Actions.Open(new ArchiveHit { Sha256 = @"..\..\evil", Subject = "x" });
            rig.WaitReport("!The email cannot be opened");
            Assert.Empty(rig.Client.Extracted);
        }

        [Fact]
        public void Show_in_app_hands_over_query_and_message_id_and_save_as_extracts_to_the_chosen_file()
        {
            var rig = new Rig();
            rig.Actions.ShowInApp(new ArchiveHit { MessageId = "<m@x>" }, "from:\"A\"");
            rig.Actions.ShowInApp(new ArchiveHit(), "  ");
            Assert.Equal(new[] { "from:\"A\"|<m@x>", "|" }, rig.Apps.ToArray());

            var target = Path.Combine(rig.Dir, "Mail.msg");
            rig.Actions.SaveAs(Hit(), target);
            rig.WaitReport("Saved: Mail.msg");
            Assert.Equal(new[] { Sha + " -> " + target }, rig.Client.Extracted.ToArray());
        }

        [Fact]
        public void Save_names_drop_forbidden_characters_and_keep_the_extension()
        {
            Assert.Equal("Re_ Plan_ 2024 _final_.msg", SaveNames.Propose(new ArchiveHit { Subject = "Re: Plan/ 2024 \"final\"", Format = "msg" }).Replace("?", "_"));
            Assert.Equal("Mail.eml", SaveNames.Propose(new ArchiveHit { Subject = "  ..  ", Format = "eml" }));
            Assert.True(SaveNames.Propose(new ArchiveHit { Subject = new string('x', 300), Format = "eml" }).Length <= 84);
        }
    }

    public class OpenTempFilesTests
    {
        private static string NewDir() { return Path.Combine(Path.GetTempPath(), "mg-temp-" + Guid.NewGuid().ToString("N")); }

        [Fact]
        public void Only_a_64_digit_lower_case_hash_becomes_part_of_a_file_name()
        {
            var t = new OpenTempFiles(NewDir());
            Assert.Throws<ArgumentException>(() => t.PathFor(@"..\x", "msg"));
            Assert.Throws<ArgumentException>(() => t.PathFor(new string('A', 64), "msg"));
            Assert.Throws<ArgumentException>(() => t.PathFor(null!, "msg"));
            var p = t.PathFor(new string('a', 64), "msg");
            Assert.Equal(t.Directory, Path.GetDirectoryName(p));
            Assert.EndsWith(".msg", p);
            Assert.EndsWith(".eml", t.PathFor(new string('a', 64), "eml"));
        }

        [Fact]
        public void Session_cleanup_removes_tracked_files_and_keeps_locked_ones_for_later()
        {
            var dir = NewDir();
            var t = new OpenTempFiles(dir);
            var a = t.PathFor(new string('a', 64), "msg");
            var b = t.PathFor(new string('b', 64), "msg");
            File.WriteAllText(a, "x"); File.WriteAllText(b, "y");
            using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))   // Outlook still holds b open
            {
                Assert.Equal(1, t.CleanupSession());
                Assert.False(File.Exists(a));
                Assert.True(File.Exists(b));
            }
            Assert.Equal(1, t.CleanupSession());
            Assert.False(File.Exists(b));
            Directory.Delete(dir, true);
        }

        [Fact]
        public void Old_files_and_part_files_are_deleted_young_and_foreign_files_stay()
        {
            var dir = NewDir();
            Directory.CreateDirectory(dir);
            var t = new OpenTempFiles(dir);
            var old = Path.Combine(dir, new string('a', 64) + ".msg");
            var oldPart = Path.Combine(dir, new string('a', 64) + ".eml.123.part");
            var young = Path.Combine(dir, new string('b', 64) + ".msg");
            var foreign = Path.Combine(dir, "notiz.txt");
            foreach (var f in new[] { old, oldPart, young, foreign }) File.WriteAllText(f, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-3));

            Assert.Equal(2, t.DeleteOlderThan(TimeSpan.FromDays(1)));
            Assert.False(File.Exists(old)); Assert.False(File.Exists(oldPart));
            Assert.True(File.Exists(young)); Assert.True(File.Exists(foreign));
            Directory.Delete(dir, true);
            Assert.Equal(0, t.DeleteOlderThan(TimeSpan.Zero));   // folder gone: no exception
        }
    }

    public class ThemeDetectorTests
    {
        private static bool Dark(object? office, object? apps)
        {
            return ThemeDetector.IsDark((path, name) => name == "UI Theme" ? office : name == "AppsUseLightTheme" ? apps : null);
        }

        [Fact]
        public void Office_theme_decides_and_system_setting_is_the_fallback()
        {
            Assert.False(Dark(0, 0));      // Colorful stays light even if Windows is dark
            Assert.False(Dark(5, 0));      // White
            Assert.False(Dark(7, 0));      // Colorful in current versions
            Assert.True(Dark(3, 1));       // Dark Gray
            Assert.True(Dark(4, 1));       // Black
            Assert.True(Dark(6, 0));       // Use system setting + Windows dark
            Assert.False(Dark(6, 1));
            Assert.False(Dark(null, null));
            Assert.True(Dark(null, 0));
        }

        [Fact]
        public void Both_themes_have_enough_contrast_between_text_and_background_and_the_mailgrove_accent()
        {
            foreach (var t in new[] { PaneTheme.Light, PaneTheme.DarkGray, PaneTheme.DarkTheme })
            {
                Assert.True(Contrast(t.Text, t.Back) >= 7, "text/back " + t.Dark);
                Assert.True(Contrast(t.SubText, t.Back) >= 4.5, "subtext/back " + t.Dark);
                Assert.True(Contrast(t.SelectedText, t.Selected) >= 7, "selected " + t.Dark);
                Assert.True(Contrast(t.Error, t.Back) >= 4.5, "error " + t.Dark);
                Assert.True(Contrast(t.Accent, t.Frame) >= 4.5, "accent " + t.Dark);
            }
            Assert.Equal(System.Drawing.Color.FromArgb(0x07, 0x7A, 0x60), PaneTheme.Light.Accent);
            Assert.Equal(System.Drawing.Color.FromArgb(0x37, 0xDF, 0xAC), PaneTheme.DarkTheme.Accent);
        }

        private static double Contrast(System.Drawing.Color a, System.Drawing.Color b)
        {
            var l1 = Lum(a); var l2 = Lum(b);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }

        private static double Lum(System.Drawing.Color c)
        {
            Func<byte, double> f = v => { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); };
            return 0.2126 * f(c.R) + 0.7152 * f(c.G) + 0.0722 * f(c.B);
        }
    }
}
