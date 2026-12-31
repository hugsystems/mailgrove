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
    /// <summary>
    /// A click on a hit shows the mail in Outlook (W4 P1): switch the folder for real (wait for it, never block), select and verify; when the
    /// view cannot select the mail, open it in its own window; never claim success falsely. Decided with a fake Outlook; the COM side is
    /// not live-tested here (see docs/outlook-addin.md for the manual test).
    /// </summary>
    public class OutlookJumpTests
    {
        private sealed class FakeExplorer : IOutlookExplorer
        {
            public bool IsAvailable { get; set; } = true;
            public Dictionary<string, OutlookItemRef> ByEntryId { get; } = new Dictionary<string, OutlookItemRef>();
            public Dictionary<string, OutlookItemRef> ByMessageId { get; } = new Dictionary<string, OutlookItemRef>();
            public OutlookPlace? Place { get; set; } = new OutlookPlace { FolderEntryId = "f0", FolderStoreId = "s0", ItemEntryId = "i0", ItemStoreId = "s0" };
            public List<string> Calls { get; } = new List<string>();

            /// <summary>The folder the explorer shows now ("f0" = the old, filtered one).</summary>
            public string CurrentFolder { get; set; } = "f0";
            public bool SwitchResult { get; set; } = true;
            /// <summary>Outlook needs this many polls before the new folder is current.</summary>
            public int SwitchDelayPolls { get; set; }
            /// <summary>The view refuses this many selection attempts (filter, view still being built); -1: always.</summary>
            public int SelectableAfterAttempts { get; set; }
            /// <summary>What the explorer reports as selected after a select (null: the mail that was asked for).</summary>
            public string? SelectedOverride { get; set; }
            public bool WindowResult { get; set; } = true;
            public Exception? ThrowOnSelect { get; set; }

            private string? _switchTarget;
            private int _switchPolls;
            private int _attempts;
            private string? _selected;

            public OutlookItemRef? FindByEntryId(string entryId, string storeId)
            {
                Calls.Add("entry:" + storeId + ":" + entryId);
                return ByEntryId.TryGetValue(storeId + "|" + entryId, out var r) ? r : null;
            }

            public OutlookItemRef? FindByMessageId(string storeId, string folderPath, string messageId)
            {
                Calls.Add("msgid:" + storeId + ":" + folderPath + ":" + messageId);
                return ByMessageId.TryGetValue(storeId + "|" + messageId, out var r) ? r : null;
            }

            public OutlookPlace? CurrentPlace() { Calls.Add("place"); return Place; }

            public bool IsFolderCurrent(OutlookItemRef item)
            {
                if (_switchTarget != null && _switchPolls-- <= 0) { CurrentFolder = _switchTarget; _switchTarget = null; }
                return CurrentFolder == item.FolderEntryId;
            }

            public bool SwitchFolder(OutlookItemRef item)
            {
                Calls.Add("switch:" + item.FolderEntryId);
                if (!SwitchResult) return false;
                _switchTarget = item.FolderEntryId; _switchPolls = SwitchDelayPolls;
                return true;
            }

            public bool TrySelect(OutlookItemRef item)
            {
                Calls.Add("select:" + item.EntryId + "@" + CurrentFolder);
                if (ThrowOnSelect != null) throw ThrowOnSelect;
                _attempts++;
                if (SelectableAfterAttempts < 0 || _attempts <= SelectableAfterAttempts) return false;
                _selected = SelectedOverride ?? item.EntryId;
                return true;
            }

            public string? SelectedEntryId() { Calls.Add("selected?"); return _selected; }
            public bool OpenInWindow(OutlookItemRef item) { Calls.Add("window:" + item.EntryId); return WindowResult; }
            public bool GoTo(OutlookPlace place) { Calls.Add("goto:" + place.FolderEntryId); return true; }
        }

        /// <summary>Runs the polls by hand: nothing happens until the test says so.</summary>
        private sealed class ManualDelay : IUiDelay
        {
            private Action? _next;
            public int Scheduled { get; private set; }
            public bool HasPending { get { return _next != null; } }
            public IDisposable After(TimeSpan delay, Action action)
            {
                Scheduled++;
                Assert.Equal(OutlookJump.PollInterval, delay);
                _next = action;
                return new Cancel(this, action);
            }
            public void RunNext() { var a = _next; _next = null; a?.Invoke(); }
            public void RunAll() { var guard = 0; while (_next != null && guard++ < 100) RunNext(); }
            private sealed class Cancel : IDisposable
            {
                private readonly ManualDelay _owner; private readonly Action _action;
                public Cancel(ManualDelay owner, Action action) { _owner = owner; _action = action; }
                public void Dispose() { if (ReferenceEquals(_owner._next, _action)) _owner._next = null; }
            }
        }

        private static ArchiveAccount Acc(string id, string kind, string? address, string? storeId = null) =>
            new ArchiveAccount { Id = id, Name = id, Kind = kind, Address = address, StoreId = storeId };

        private static ArchiveHit Hit(string account, string source, string itemId = "", string? messageId = null, string folder = "Posteingang") =>
            new ArchiveHit { Sha256 = "a", AccountId = account, Source = source, ItemId = itemId, MessageId = messageId, Folder = folder, Subject = "S" };

        private static OutlookItemRef Ref(string id) => new OutlookItemRef { EntryId = id, StoreId = "STORE", FolderEntryId = "F" };

        private static (OutlookJump Jump, FakeExplorer Explorer, ManualDelay Delay) Create(params ArchiveAccount[] accounts)
        {
            var explorer = new FakeExplorer();
            var delay = new ManualDelay();
            var jump = new OutlookJump(explorer, new FakeLog(), delay);
            jump.SetAccounts(accounts);
            return (jump, explorer, delay);
        }

        /// <summary>Shows a hit and runs all polls; the result must arrive.</summary>
        private static JumpResult Show(OutlookJump jump, ManualDelay delay, ArchiveHit hit)
        {
            JumpResult? result = null;
            jump.Show(hit, r => { Assert.Null(result); result = r; });
            delay.RunAll();
            Assert.NotNull(result);
            return result!.Value;
        }

        // ---- the decision: where is the mail ----

        [Fact]
        public void An_Outlook_mail_that_still_exists_is_selected_in_Outlook_and_verified()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");

            Assert.Equal(JumpResult.Selected, Show(jump, delay, Hit("ost", "outlook", "E1")));

            Assert.Contains("select:E1@F", explorer.Calls);
            Assert.Contains("selected?", explorer.Calls);                    // the selection was read back
            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("window:"));
        }

        [Fact]
        public void An_Outlook_mail_that_is_gone_shows_the_archive_preview()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));

            Assert.Equal(JumpResult.NotInOutlook, Show(jump, delay, Hit("ost", "outlook", "GONE")));

            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("select:") || c.StartsWith("switch:") || c.StartsWith("window:"));
            Assert.False(jump.CanReturn);                                  // nothing happened in Outlook: nothing to return from
        }

        [Fact]
        public void An_IMAP_mail_is_looked_up_by_Message_ID_in_the_Outlook_store_of_the_same_address()
        {
            var (jump, explorer, delay) = Create(
                Acc("imap", "imap", "Me@Example.test"),
                Acc("other", "outlook", "someone@example.test", "OTHERSTORE"),
                Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByMessageId["STORE|<m1@x>"] = Ref("E9");

            var result = Show(jump, delay, Hit("imap", "imap", "1:5", "<m1@x>", "INBOX/Rechnungen"));

            Assert.Equal(JumpResult.Selected, result);
            Assert.Contains("msgid:STORE:INBOX/Rechnungen:<m1@x>", explorer.Calls);
            Assert.DoesNotContain(explorer.Calls, c => c.Contains("OTHERSTORE"));   // another address is never searched
        }

        [Fact]
        public void An_IMAP_mail_without_Message_ID_or_without_a_matching_store_shows_the_archive_preview()
        {
            var (noId, e1, d1) = Create(Acc("imap", "imap", "me@example.test"), Acc("ost", "outlook", "me@example.test", "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, Show(noId, d1, Hit("imap", "imap", "1:5", null)));
            Assert.Empty(e1.Calls);

            var (noStore, e2, d2) = Create(Acc("imap", "imap", "me@example.test"), Acc("ost", "outlook", "other@example.test", "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, Show(noStore, d2, Hit("imap", "imap", "1:5", "<m@x>")));
            Assert.Empty(e2.Calls);

            var (noAddress, e3, d3) = Create(Acc("imap", "imap", null), Acc("ost", "outlook", null, "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, Show(noAddress, d3, Hit("imap", "imap", "1:5", "<m@x>")));   // no address: no guessing
            Assert.Empty(e3.Calls);
        }

        [Fact]
        public void A_PST_file_source_is_archive_only()
        {
            var (jump, explorer, delay) = Create(Acc("pst", "pst", "me@example.test"), Acc("ost", "outlook", "me@example.test", "STORE"));

            Assert.Equal(JumpResult.NotInOutlook, Show(jump, delay, Hit("pst", "pst", "3:4", "<m@x>")));
            Assert.Empty(explorer.Calls);
        }

        [Fact]
        public void An_Outlook_account_without_a_store_id_cannot_be_found_and_Outlook_not_available_means_archive()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", null));
            Assert.Equal(JumpResult.NotInOutlook, Show(jump, delay, Hit("ost", "outlook", "E1")));
            Assert.Empty(explorer.Calls);

            var (jump2, explorer2, delay2) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer2.IsAvailable = false;
            explorer2.ByEntryId["STORE|E1"] = Ref("E1");
            Assert.Equal(JumpResult.NotInOutlook, Show(jump2, delay2, Hit("ost", "outlook", "E1")));
            Assert.Empty(explorer2.Calls);
        }

        [Fact]
        public void An_unknown_account_shows_the_archive_preview()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            Assert.Equal(JumpResult.NotInOutlook, Show(jump, delay, Hit("unknown", "outlook", "E1")));
        }

        // ---- W4 P1: really switch the folder, verify, fall back honestly ----

        [Fact]
        public void The_folder_is_switched_for_real_and_the_selection_waits_for_it_without_blocking()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SwitchDelayPolls = 3;                                   // Outlook needs three polls to show the new folder
            JumpResult? result = null;

            jump.Show(Hit("ost", "outlook", "E1"), r => result = r);

            Assert.Null(result);                                             // returned at once, nothing selected yet
            Assert.Contains("switch:F", explorer.Calls);
            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("select:"));
            Assert.True(delay.HasPending);
            delay.RunNext(); delay.RunNext();
            Assert.Null(result);
            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("select:"));   // never selected in the old (filtered) folder
            delay.RunAll();
            Assert.Equal(JumpResult.Selected, result);
            Assert.Equal(1, explorer.Calls.Count(c => c.StartsWith("select:")));
            Assert.Contains("select:E1@F", explorer.Calls);                  // selected in the new folder
        }

        [Fact]
        public void A_view_that_is_still_being_built_is_retried_and_then_selected()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SelectableAfterAttempts = 2;

            Assert.Equal(JumpResult.Selected, Show(jump, delay, Hit("ost", "outlook", "E1")));

            Assert.Equal(3, explorer.Calls.Count(c => c.StartsWith("select:")));
            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("window:"));
        }

        [Fact]
        public void A_mail_the_filtered_view_cannot_select_opens_in_its_own_window_not_as_selected()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SelectableAfterAttempts = -1;                           // list filter active: the mail is never in the view

            var result = Show(jump, delay, Hit("ost", "outlook", "E1"));

            Assert.Equal(JumpResult.OpenedWindow, result);                   // honest: not "Selected"
            Assert.Contains("window:E1", explorer.Calls);
            Assert.Equal(OutlookJump.MaxPolls, explorer.Calls.Count(c => c.StartsWith("select:")));   // tried for ~1.5 s, then gave up
            Assert.Equal(OutlookJump.MaxPolls - 1, delay.Scheduled);
            Assert.True(jump.CanReturn);                                     // the explorer was switched: the user can go back
        }

        [Fact]
        public void A_selection_that_does_not_match_is_never_reported_as_shown_in_Outlook()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SelectedOverride = "SOMETHING-ELSE";                    // AddToSelection "worked" but another item is selected

            var result = Show(jump, delay, Hit("ost", "outlook", "E1"));

            Assert.Equal(JumpResult.OpenedWindow, result);
            Assert.NotEqual(JumpResult.Selected, result);
        }

        [Fact]
        public void When_even_the_window_fails_the_result_says_so()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SelectableAfterAttempts = -1;
            explorer.WindowResult = false;

            Assert.Equal(JumpResult.Failed, Show(jump, delay, Hit("ost", "outlook", "E1")));
        }

        [Fact]
        public void Outlook_that_refuses_the_folder_switch_goes_straight_to_the_window()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.SwitchResult = false;

            Assert.Equal(JumpResult.OpenedWindow, Show(jump, delay, Hit("ost", "outlook", "E1")));
            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("select:"));
        }

        [Fact]
        public void An_error_inside_Outlook_never_escapes_and_ends_in_the_window_or_failure()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.ThrowOnSelect = new InvalidOperationException("Outlook is busy");

            Assert.Equal(JumpResult.OpenedWindow, Show(jump, delay, Hit("ost", "outlook", "E1")));
            explorer.WindowResult = false;
            Assert.Equal(JumpResult.Failed, Show(jump, delay, Hit("ost", "outlook", "E1")));
        }

        [Fact]
        public void A_newer_jump_replaces_the_one_that_is_still_waiting()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.ByEntryId["STORE|E2"] = Ref("E2");
            explorer.SwitchDelayPolls = 2;
            var results = new List<string>();

            jump.Show(Hit("ost", "outlook", "E1"), r => results.Add("E1:" + r));
            jump.Show(Hit("ost", "outlook", "E2"), r => results.Add("E2:" + r));
            delay.RunAll();

            Assert.Equal(new[] { "E2:Selected" }, results);                 // the first one never reports: the pane has moved on
        }

        // ---- back to where I was ----

        [Fact]
        public void The_place_before_the_first_jump_is_remembered_and_the_button_returns_to_it()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.ByEntryId["STORE|E2"] = Ref("E2");
            var changes = 0;
            jump.CanReturnChanged += () => changes++;

            Show(jump, delay, Hit("ost", "outlook", "E1"));
            explorer.Place = new OutlookPlace { FolderEntryId = "moved", FolderStoreId = "s", ItemEntryId = "x", ItemStoreId = "s" };   // where the first jump left Outlook
            Show(jump, delay, Hit("ost", "outlook", "E2"));                  // arrow key: the second jump must not replace the origin

            Assert.True(jump.CanReturn);
            Assert.Equal(1, explorer.Calls.Count(c => c == "place"));
            Assert.True(jump.ReturnToOrigin());
            Assert.Contains("goto:f0", explorer.Calls);
            Assert.False(jump.CanReturn);
            Assert.Equal(2, changes);                                         // shown, then hidden
            Assert.False(jump.ReturnToOrigin());                              // nothing left to return to
        }

        [Fact]
        public void After_a_return_the_next_jump_remembers_the_new_place()
        {
            var (jump, explorer, delay) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");

            Show(jump, delay, Hit("ost", "outlook", "E1"));
            jump.ReturnToOrigin();
            explorer.Place = new OutlookPlace { FolderEntryId = "f2", FolderStoreId = "s", ItemEntryId = "i2", ItemStoreId = "s" };
            Show(jump, delay, Hit("ost", "outlook", "E1"));
            jump.ReturnToOrigin();

            Assert.Equal(1, explorer.Calls.Count(c => c == "goto:f0"));
            Assert.Equal(1, explorer.Calls.Count(c => c == "goto:f2"));
        }
    }

    /// <summary>The pane uses the jump: verified in Outlook, own window, failure, or the archive preview; layout modes (W4 P1).</summary>
    public class OutlookJumpPaneTests
    {
        private sealed class ScriptedJump : IOutlookJump
        {
            public JumpResult Result { get; set; } = JumpResult.Selected;
            public List<string> Shown { get; } = new List<string>();
            public bool CanReturn { get; private set; }
            public int Returns { get; private set; }
            public event Action? CanReturnChanged;
            public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { }
            public void Show(ArchiveHit hit, Action<JumpResult> done)
            {
                Shown.Add(hit.Sha256);
                if (Result == JumpResult.Selected && !CanReturn) { CanReturn = true; CanReturnChanged?.Invoke(); }
                done(Result);
            }
            public bool ReturnToOrigin() { Returns++; CanReturn = false; CanReturnChanged?.Invoke(); return true; }
        }

        private static ArchiveHit H(string sha) => new ArchiveHit { Sha256 = sha, AccountId = "a", Subject = "S" };

        private static void Search(ViewHarness h, string query, List<ArchiveHit>? hits = null)
        {
            var index = h.Client.SearchCount;
            h.View.ShowQuery(query);
            hits = hits ?? ViewHarness.SampleHits();
            h.Client.WaitForSearch(index).Result.SetResult(new SearchResponse { Total = hits.Count, ElapsedMs = 1, Hits = hits });
            ViewHarness.PumpUntil(() => h.View.HitCount == hits.Count, "hits");
        }

        [Fact]
        public void A_selected_hit_is_selected_in_Outlook_and_no_archive_preview_is_loaded()
        {
            var client = new FakeArchiveClient();
            var scheduler = new ManualScheduler();
            var jump = new ScriptedJump();
            using (var model = new SearchPaneModel(client, new ImmediateUi(), scheduler, () => new DateTime(2026, 12, 17), new FakeLog(), jump))
            {
                model.SelectHit(H("1"));
                Assert.Equal(PreviewStatus.Loading, model.Preview.Status);
                scheduler.FireAll();

                Assert.Equal(new[] { "1" }, jump.Shown);
                Assert.Equal(PreviewStatus.InOutlook, model.Preview.Status);
                Assert.Equal(0, client.PreviewCount);
            }
        }

        [Fact]
        public void A_mail_in_its_own_window_and_a_failure_are_reported_as_what_they_are()
        {
            foreach (var (result, expected) in new[] { (JumpResult.OpenedWindow, PreviewStatus.InOutlookWindow), (JumpResult.Failed, PreviewStatus.OutlookFailed) })
            {
                var client = new FakeArchiveClient();
                var scheduler = new ManualScheduler();
                var jump = new ScriptedJump { Result = result };
                using (var model = new SearchPaneModel(client, new ImmediateUi(), scheduler, () => new DateTime(2026, 12, 17), new FakeLog(), jump))
                {
                    model.SelectHit(H("1"));
                    scheduler.FireAll();

                    Assert.Equal(expected, model.Preview.Status);
                    Assert.NotEqual(PreviewStatus.InOutlook, model.Preview.Status);
                    Assert.Equal(0, client.PreviewCount);
                }
            }
        }

        [Fact]
        public void A_hit_that_is_not_in_Outlook_shows_the_archive_preview_as_before()
        {
            var client = new FakeArchiveClient();
            var scheduler = new ManualScheduler();
            var jump = new ScriptedJump { Result = JumpResult.NotInOutlook };
            using (var model = new SearchPaneModel(client, new ImmediateUi(), scheduler, () => new DateTime(2026, 12, 17), new FakeLog(), jump))
            {
                model.SelectHit(H("1"));
                scheduler.FireAll();

                Assert.Equal("1", client.WaitForPreview(0).Sha);
                client.Previews[0].Result.SetResult(new MailPreview { Sha256 = "1", Subject = "S", Text = "t" });
                for (var i = 0; i < 200 && model.Preview.Status != PreviewStatus.Ready; i++) System.Threading.Thread.Sleep(10);
                Assert.Equal(PreviewStatus.Ready, model.Preview.Status);
            }
        }

        [Fact]
        public void Arrow_keys_through_the_list_jump_only_for_the_row_the_user_stops_on()
        {
            var client = new FakeArchiveClient();
            var scheduler = new ManualScheduler();
            var jump = new ScriptedJump();
            using (var model = new SearchPaneModel(client, new ImmediateUi(), scheduler, () => new DateTime(2026, 12, 17), new FakeLog(), jump))
            {
                model.SelectHit(H("1")); model.SelectHit(H("2")); model.SelectHit(H("3"));
                scheduler.FireAll();

                Assert.Equal(new[] { "3" }, jump.Shown);
            }
        }

        [Fact]
        public void Without_a_jump_the_pane_behaves_as_before()
        {
            var client = new FakeArchiveClient();
            var scheduler = new ManualScheduler();
            using (var model = new SearchPaneModel(client, new ImmediateUi(), scheduler, () => new DateTime(2026, 12, 17), new FakeLog()))
            {
                model.SelectHit(H("1"));
                scheduler.FireAll();
                Assert.Equal("1", client.WaitForPreview(0).Sha);
            }
        }

        // ---- layout ----

        [Fact]
        public void For_mails_in_Outlook_there_is_no_preview_area_and_the_list_has_the_full_pane_width()
        {
            Sta.Run(() =>
            {
                foreach (var width in new[] { 420, 1100 })      // wide panes never put a preview beside the list any more
                {
                    var jump = new ScriptedJump();
                    var h = ViewHarness.Create(PaneTheme.Light, new Size(width, 780), jump);
                    Search(h, "Dachbau");
                    h.View.List.SelectedIndex = 0;   // the user picks the first hit
                    h.Scheduler.FireAll();
                    ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.InOutlook, "selected in Outlook");

                    Assert.False(h.View.PreviewAreaVisible);
                    Assert.Equal(h.View.ClientSize.Width, h.View.ListBounds.Width);
                    Assert.Equal("", h.View.OutlookNoteText);                     // quiet pane: no "selected in Outlook" line
                }
            });
        }

        [Fact]
        public void The_note_line_says_honestly_when_the_mail_was_opened_in_its_own_window_or_could_not_be_shown()
        {
            Sta.Run(() =>
            {
                var jump = new ScriptedJump { Result = JumpResult.OpenedWindow };
                var h = ViewHarness.Create(PaneTheme.Light, null, jump);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.InOutlookWindow, "own window");
                Assert.Equal("", h.View.OutlookNoteText);                         // the own window speaks for itself
                Assert.False(h.View.PreviewAreaVisible);

                jump.Result = JumpResult.Failed;
                h.View.List.SelectedIndex = 1;
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.OutlookFailed, "failed");
                Assert.Equal("Outlook couldn't show this email. Double-click to open the archived copy.", h.View.OutlookNoteText);
            });
        }

        [Fact]
        public void An_archive_only_mail_shows_the_preview_below_the_list_without_extra_buttons()
        {
            Sta.Run(() =>
            {
                foreach (var width in new[] { 420, 1100 })
                {
                    var jump = new ScriptedJump { Result = JumpResult.NotInOutlook };
                    var h = ViewHarness.Create(PaneTheme.Light, new Size(width, 780), jump);
                    Search(h, "Dachbau");
                    h.View.List.SelectedIndex = 0;   // the user picks the first hit
                    h.Scheduler.FireAll();
                    ViewHarness.PumpUntil(() => h.Client.PreviewCount > 0, "archive preview requested");
                    h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                    ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview ready");
                    ViewHarness.Pump();

                    Assert.True(h.View.PreviewAreaVisible);
                    Assert.Equal("", h.View.OutlookNoteText);
                    var listBottom = h.View.List.PointToScreen(Point.Empty).Y + h.View.List.Height;
                    var previewTop = h.View.PreviewView.PointToScreen(Point.Empty).Y;
                    Assert.True(previewTop >= listBottom, "preview must be below the list, not beside it");
                    Assert.Equal(h.View.List.Width, h.View.ClientSize.Width);
                }
            });
        }

        [Fact]
        public void Open_in_Mailgrove_is_a_link_on_the_status_line_and_there_is_no_button_row()
        {
            Sta.Run(() =>
            {
                var jump = new ScriptedJump();
                var h = ViewHarness.Create(PaneTheme.Light, new Size(420, 780), jump);
                Assert.False(h.View.OpenLinkVisible);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.InOutlook, "selected in Outlook");
                ViewHarness.Pump();

                Assert.True(h.View.OpenLinkVisible);
                Assert.DoesNotContain(ViewHarness.All(h.View).OfType<System.Windows.Forms.Button>(), b => b.Visible);
            });
        }

        [Fact]
        public void The_search_box_has_at_least_the_standard_control_height()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Assert.True(h.View.SearchBoxHeight >= h.View.ControlHeight32, "search box height " + h.View.SearchBoxHeight);
            });
        }

        [Fact]
        public void Filters_wrap_onto_a_second_row_in_a_narrow_pane_instead_of_being_cut_off()
        {
            Sta.Run(() =>
            {
                var wide = ViewHarness.Create(PaneTheme.Light, new Size(900, 780));
                ViewHarness.Pump();
                var narrow = ViewHarness.Create(PaneTheme.Light, new Size(320, 780));
                ViewHarness.Pump();

                Assert.True(narrow.View.ChipsBounds.Height > wide.View.ChipsBounds.Height, "chips of the narrow pane must use a second row");
                foreach (var chip in ViewHarness.All(narrow.View).Where(c => c is SearchPaneView.FilterDropdown || c is SearchPaneView.ChipToggle))
                    Assert.True(chip.Right <= narrow.View.ClientSize.Width, chip.AccessibleName + " is cut off");
            });
        }

        [Fact]
        public void The_account_line_of_a_hit_is_always_shown_like_in_v1_0()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light);
                Search(h, "Dachbau");                                              // all sample hits: one account
                Assert.All(h.View.Hits, hit => Assert.False(string.IsNullOrEmpty(h.View.AccountName(hit.AccountId))));
                Assert.EndsWith(h.View.AccountName(h.View.Hits[0].AccountId), h.View.WhereText(h.View.Hits[0]));
            });
        }

        [Fact]
        public void The_preview_keeps_its_share_of_the_height_when_it_is_shown_and_hidden_again()
        {
            Sta.Run(() =>
            {
                var jump = new ScriptedJump { Result = JumpResult.NotInOutlook };
                var h = ViewHarness.Create(PaneTheme.Light, new Size(420, 780), jump);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                for (var round = 0; round < 3; round++)
                {
                    var index = h.Client.PreviewCount - 1;
                    ViewHarness.PumpUntil(() => h.Client.PreviewCount > round, "archive preview requested");
                    h.Client.WaitForPreview(round).Result.SetResult(ViewHarness.SamplePreview());
                    ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview ready");
                    ViewHarness.Pump();
                    Assert.True(h.View.PreviewAreaVisible);
                    Assert.Equal(0.52, h.View.SplitRatio);
                    var shareOfList = (double)h.View.ListBounds.Height;
                    Assert.InRange(h.View.List.Height / shareOfList, 0.40, 0.60);

                    jump.Result = JumpResult.Selected;                              // next mail is in Outlook: preview hides
                    h.View.List.SelectedIndex = (h.View.List.SelectedIndex + 1) % h.View.HitCount;
                    h.Scheduler.FireAll();
                    ViewHarness.PumpUntil(() => !h.View.PreviewAreaVisible, "preview hidden");
                    jump.Result = JumpResult.NotInOutlook;
                    h.View.List.SelectedIndex = (h.View.List.SelectedIndex + 1) % h.View.HitCount;
                    h.Scheduler.FireAll();
                }
            });
        }

        [Fact]
        public void A_real_drag_of_the_splitter_is_remembered_but_automatic_moves_are_not()
        {
            Sta.Run(() =>
            {
                var jump = new ScriptedJump { Result = JumpResult.NotInOutlook };
                var h = ViewHarness.Create(PaneTheme.Light, new Size(420, 780), jump);
                Search(h, "Dachbau");
                h.View.List.SelectedIndex = 0;   // the user picks the first hit
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.Client.PreviewCount > 0, "archive preview requested");
                h.Client.WaitForPreview(0).Result.SetResult(ViewHarness.SamplePreview());
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview ready");
                ViewHarness.Pump();
                Assert.Equal(0.52, h.View.SplitRatio);

                h.View.Height = 700; ViewHarness.Pump();                            // an automatic resize must not change the ratio
                Assert.Equal(0.52, h.View.SplitRatio);

                h.View.DragSplitterTo(h.View.ListBounds.Height * 7 / 10);
                Assert.InRange(h.View.SplitRatio, 0.65, 0.75);
            });
        }

        [Fact]
        public void The_attachment_chip_is_wide_enough_for_its_text()
        {
            Sta.Run(() =>
            {
                foreach (var width in new[] { 420, 1100 })
                {
                    var h = ViewHarness.Create(PaneTheme.Light, new Size(width, 780));
                    ViewHarness.Pump();
                    var chip = ViewHarness.All(h.View).OfType<SearchPaneView.ChipToggle>().Single();
                    Assert.True(chip.Width >= chip.PreferredWidth(), "chip " + chip.Width + " < needed " + chip.PreferredWidth());
                }
            });
        }
    }
}
