using System;
using System.Collections.Generic;
using System.Linq;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// U1: a click on a hit selects the mail in Outlook (so Outlook's reading pane shows it) when it still exists there, otherwise the
    /// pane shows the archive preview. Decided with a fake Outlook; the COM side is not live-tested here (see docs/outlook-addin.md).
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
            public bool SelectResult { get; set; } = true;
            public Exception? Throw { get; set; }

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
            public bool Select(OutlookItemRef item) { Calls.Add("select:" + item.EntryId); if (Throw != null) throw Throw; return SelectResult; }
            public bool GoTo(OutlookPlace place) { Calls.Add("goto:" + place.FolderEntryId); return true; }
        }

        private static ArchiveAccount Acc(string id, string kind, string? address, string? storeId = null) =>
            new ArchiveAccount { Id = id, Name = id, Kind = kind, Address = address, StoreId = storeId };

        private static ArchiveHit Hit(string account, string source, string itemId = "", string? messageId = null, string folder = "Posteingang") =>
            new ArchiveHit { Sha256 = "a", AccountId = account, Source = source, ItemId = itemId, MessageId = messageId, Folder = folder, Subject = "S" };

        private static OutlookItemRef Ref(string id) => new OutlookItemRef { EntryId = id, StoreId = "STORE", FolderEntryId = "F" };

        private static (OutlookJump Jump, FakeExplorer Explorer) Create(params ArchiveAccount[] accounts)
        {
            var explorer = new FakeExplorer();
            var jump = new OutlookJump(explorer, new FakeLog());
            jump.SetAccounts(accounts);
            return (jump, explorer);
        }

        [Fact]
        public void An_Outlook_mail_that_still_exists_is_selected_in_Outlook()
        {
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");

            var result = jump.TryShow(Hit("ost", "outlook", "E1"));

            Assert.Equal(JumpResult.Selected, result);
            Assert.Contains("select:E1", explorer.Calls);
        }

        [Fact]
        public void An_Outlook_mail_that_is_gone_shows_the_archive_preview()
        {
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));

            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("ost", "outlook", "GONE")));

            Assert.DoesNotContain(explorer.Calls, c => c.StartsWith("select:"));
            Assert.False(jump.CanReturn);                                  // nothing happened in Outlook: nothing to return from
        }

        [Fact]
        public void An_IMAP_mail_is_looked_up_by_Message_ID_in_the_Outlook_store_of_the_same_address()
        {
            var (jump, explorer) = Create(
                Acc("imap", "imap", "Me@Example.test"),
                Acc("other", "outlook", "someone@example.test", "OTHERSTORE"),
                Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByMessageId["STORE|<m1@x>"] = Ref("E9");

            var result = jump.TryShow(Hit("imap", "imap", "1:5", "<m1@x>", "INBOX/Rechnungen"));

            Assert.Equal(JumpResult.Selected, result);
            Assert.Contains("msgid:STORE:INBOX/Rechnungen:<m1@x>", explorer.Calls);
            Assert.DoesNotContain(explorer.Calls, c => c.Contains("OTHERSTORE"));   // another address is never searched
        }

        [Fact]
        public void An_IMAP_mail_without_Message_ID_or_without_a_matching_store_shows_the_archive_preview()
        {
            var (noId, e1) = Create(Acc("imap", "imap", "me@example.test"), Acc("ost", "outlook", "me@example.test", "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, noId.TryShow(Hit("imap", "imap", "1:5", null)));
            Assert.Empty(e1.Calls);

            var (noStore, e2) = Create(Acc("imap", "imap", "me@example.test"), Acc("ost", "outlook", "other@example.test", "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, noStore.TryShow(Hit("imap", "imap", "1:5", "<m@x>")));
            Assert.Empty(e2.Calls);

            var (noAddress, e3) = Create(Acc("imap", "imap", null), Acc("ost", "outlook", null, "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, noAddress.TryShow(Hit("imap", "imap", "1:5", "<m@x>")));   // no address: no guessing
            Assert.Empty(e3.Calls);
        }

        [Fact]
        public void A_PST_file_source_is_archive_only()
        {
            var (jump, explorer) = Create(Acc("pst", "pst", "me@example.test"), Acc("ost", "outlook", "me@example.test", "STORE"));

            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("pst", "pst", "3:4", "<m@x>")));
            Assert.Empty(explorer.Calls);
        }

        [Fact]
        public void An_Outlook_account_without_a_store_id_cannot_be_found_and_Outlook_not_available_means_archive()
        {
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", null));
            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("ost", "outlook", "E1")));
            Assert.Empty(explorer.Calls);

            var (jump2, explorer2) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer2.IsAvailable = false;
            explorer2.ByEntryId["STORE|E1"] = Ref("E1");
            Assert.Equal(JumpResult.NotInOutlook, jump2.TryShow(Hit("ost", "outlook", "E1")));
            Assert.Empty(explorer2.Calls);
        }

        [Fact]
        public void An_unknown_account_or_an_error_in_Outlook_falls_back_to_the_archive_preview()
        {
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("unknown", "outlook", "E1")));

            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.Throw = new InvalidOperationException("Outlook is busy");
            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("ost", "outlook", "E1")));   // never throws into the pane
            explorer.Throw = null;
            explorer.SelectResult = false;
            Assert.Equal(JumpResult.NotInOutlook, jump.TryShow(Hit("ost", "outlook", "E1")));
        }

        [Fact]
        public void The_place_before_the_first_jump_is_remembered_and_the_button_returns_to_it()
        {
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");
            explorer.ByEntryId["STORE|E2"] = Ref("E2");
            var changes = 0;
            jump.CanReturnChanged += () => changes++;

            jump.TryShow(Hit("ost", "outlook", "E1"));
            explorer.Place = new OutlookPlace { FolderEntryId = "moved", FolderStoreId = "s", ItemEntryId = "x", ItemStoreId = "s" };   // where the first jump left Outlook
            jump.TryShow(Hit("ost", "outlook", "E2"));                       // arrow key: the second jump must not replace the origin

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
            var (jump, explorer) = Create(Acc("ost", "outlook", "me@example.test", "STORE"));
            explorer.ByEntryId["STORE|E1"] = Ref("E1");

            jump.TryShow(Hit("ost", "outlook", "E1"));
            jump.ReturnToOrigin();
            explorer.Place = new OutlookPlace { FolderEntryId = "f2", FolderStoreId = "s", ItemEntryId = "i2", ItemStoreId = "s" };
            jump.TryShow(Hit("ost", "outlook", "E1"));
            jump.ReturnToOrigin();

            Assert.Equal(1, explorer.Calls.Count(c => c == "goto:f0"));
            Assert.Equal(1, explorer.Calls.Count(c => c == "goto:f2"));
        }

    }

    /// <summary>U1: the pane uses the jump: selected in Outlook, or the archive preview; preview beside the list when wide; "Back to where I was".</summary>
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
            public JumpResult TryShow(ArchiveHit hit)
            {
                Shown.Add(hit.Sha256);
                if (Result == JumpResult.Selected && !CanReturn) { CanReturn = true; CanReturnChanged?.Invoke(); }
                return Result;
            }
            public bool ReturnToOrigin() { Returns++; CanReturn = false; CanReturnChanged?.Invoke(); return true; }
        }

        private static ArchiveHit H(string sha) => new ArchiveHit { Sha256 = sha, AccountId = "a", Subject = "S" };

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

        [Fact]
        public void A_wide_pane_shows_the_preview_beside_the_list_and_a_narrow_one_below_it()
        {
            Sta.Run(() =>
            {
                var wide = ViewHarness.Create(PaneTheme.Light, new System.Drawing.Size(1100, 700));
                ViewHarness.Pump();
                Assert.True(wide.View.PreviewIsBeside);

                var narrow = ViewHarness.Create(PaneTheme.Light, new System.Drawing.Size(300, 780));
                ViewHarness.Pump();
                Assert.False(narrow.View.PreviewIsBeside);

                // resizing across the threshold flips it
                narrow.View.Size = new System.Drawing.Size(1100, 700);
                ViewHarness.Pump();
                Assert.True(narrow.View.PreviewIsBeside);
                narrow.View.Size = new System.Drawing.Size(300, 780);
                ViewHarness.Pump();
                Assert.False(narrow.View.PreviewIsBeside);
            });
        }

        [Fact]
        public void The_back_link_appears_after_a_jump_and_returns_the_user_to_where_they_were()
        {
            Sta.Run(() =>
            {
                var jump = new ScriptedJump();
                var h = ViewHarness.Create(PaneTheme.Light, null, jump);
                Assert.False(h.View.BackVisible);

                h.View.ShowQuery("Dachbau");
                var hits = ViewHarness.SampleHits();
                h.Client.WaitForSearch(0).Result.SetResult(new SearchResponse { Total = 5, ElapsedMs = 1, Hits = hits });
                ViewHarness.PumpUntil(() => h.View.HitCount == hits.Count, "hits");
                h.Scheduler.FireAll();
                ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.InOutlook, "selected in Outlook");

                Assert.Equal("Selected in Outlook. Outlook's reading pane shows this email.", h.View.PreviewView.MessageText);
                Assert.True(h.View.BackVisible);
                Assert.True(h.View.GoBack());
                Assert.Equal(1, jump.Returns);
                Assert.False(h.View.BackVisible);
            });
        }
    }
}
