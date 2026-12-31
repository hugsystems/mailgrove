using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// Renders every state of the pane off screen (invented data only) for a visual review: states, Office themes, languages, widths and
    /// scalings. Does nothing unless MAILGROVE_PANE_GALLERY names an output folder (MAILGROVE_PANE_GALLERY_ONLY: only these states, comma separated). In parts, so that a run can be split over processes.
    /// </summary>
    [Collection(ProcessWideCollection.Name)]
    public class PaneGalleryTests
    {
        private static readonly string[] States =
        {
            "leer", "tippen", "filter-auswahl", "treffer-vorschau", "treffer-in-outlook", "filter-menue", "kontextmenue", "hover", "auswahl", "fokus-suche", "fokus-liste",
            "fokus-filter", "fokus-anhang", "laden-suche", "laden-vorschau", "keine-treffer", "fehler-index", "fehler-speicherort",
            "fehler-zeit", "fehler-suche-fehlt", "fehler-start", "fehler-antwort", "fehler-vorschau", "fehler-outlook", "lange-texte",
        };

        [Theory]
        [InlineData("hell", 1)] [InlineData("hell", 2)] [InlineData("hell", 3)]
        [InlineData("dunkelgrau", 1)] [InlineData("schwarz", 1)] [InlineData("schwarz", 2)] [InlineData("kontrast", 1)]
        public void Render_the_gallery(string theme, int part)
        {
            var dir = Environment.GetEnvironmentVariable("MAILGROVE_PANE_GALLERY");
            if (string.IsNullOrWhiteSpace(dir)) return;
            Directory.CreateDirectory(dir!);
            Sta.Run(() =>
            {
                if (part == 1) SampleMailbox.WriteInbox(Path.Combine(dir!, "postfach.tsv"));
                if (part == 1) foreach (var state in States) Shoot(dir!, state, theme, "de", 420, 100);
                if (part == 3) foreach (var state in States) Shoot(dir!, state, theme, "en", 420, 100);
                if (part != 2) return;
                foreach (var width in new[] { 300, 1000 })
                    foreach (var state in new[] { "leer", "tippen", "filter-auswahl", "treffer-vorschau", "filter-menue", "fehler-speicherort", "lange-texte" }) Shoot(dir!, state, theme, "de", width, 100);
                foreach (var scale in new[] { 125, 150, 200 })
                    foreach (var state in new[] { "leer", "filter-auswahl", "treffer-vorschau", "lange-texte" }) Shoot(dir!, state, theme, "de", 420, scale);
                foreach (var state in new[] { "leer", "tippen", "filter-auswahl" }) Shoot(dir!, state, theme, "de", 300, 200);
            });
        }

        private sealed class QuietForm : Form { protected override bool ShowWithoutActivation { get { return true; } } }

        private sealed class FixedJump : IOutlookJump
        {
            /// <summary>Null: as in Outlook, only a mail that is not there any more shows the archive preview.</summary>
            public JumpResult? Result;
#pragma warning disable CS0067
            public event Action? CanReturnChanged;
#pragma warning restore CS0067
            public bool CanReturn { get { return false; } }
            public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { }
            public void Show(ArchiveHit hit, Action<JumpResult> done) { done(Result ?? (SampleMailbox.IsInOutlook(hit) ? JumpResult.Selected : JumpResult.NotInOutlook)); }
            public bool ReturnToOrigin() { return false; }
        }

        /// <summary>The hit whose preview is shown: a mail that is only in the archive (Outlook shows the others itself).</summary>
        private const int ArchiveOnly = 4;

        private static List<ArchiveHit> Hits(bool longTexts)
        {
            var hits = SampleMailbox.Hits();
            if (longTexts)
            {
                var h = hits[ArchiveOnly];
                h.From = "Geschäftsführung der Arbeitsgemeinschaft Dachsanierung Süddeutschland Nord <arge@dachsanierung.example>";
                h.Subject = "Rückmeldung zur Größenänderung der Position „Ziegel“, Nachlieferung und Donaudampfschifffahrtsgesellschaftskapitänsmütze im Dachbau";
                h.Folder = "Projekte/Dachsanierung Süddeutschland/Schriftverkehr/Nachträge und Mängelrügen"; h.AccountId = "lang";
                hits[ArchiveOnly - 1].Folder = "Projekte/Dachsanierung Süddeutschland/Schriftverkehr"; hits[ArchiveOnly - 1].AccountId = "lang";
            }
            return hits;
        }

        private static MailPreview Preview(bool longTexts)
        {
            var hit = Hits(longTexts)[ArchiveOnly];
            return new MailPreview
            {
                Sha256 = hit.Sha256, Subject = hit.Subject, From = hit.From, Date = hit.Date,
                To = longTexts ? new[] { "Mailgrove Test <test@mailgrove.example>", "Baustellenleitung Dachsanierung <leitung@dachsanierung.example>", "Jonas Weiß <j.weiss@weiss-zimmerei.example>" } : new[] { "Mailgrove Test <test@mailgrove.example>" },
                Cc = new[] { "Anna Berger <anna.berger@berger-bau.example>" },
                Text = "Guten Tag,\r\n\r\nanbei die Rechnung zum Dachbau, Zahlungsziel 14 Tage. Bitte prüft vorab die Mengen auf Seite 2.\r\n\r\n" +
                       "Enthalten sind:\r\n- Anschluss Dachfenster Nord\r\n- Dämmung Gaube (Nachtrag 4.2)\r\n\r\nViele Grüße\r\nLea Öztürk",
                Attachments = new[] { new PreviewAttachment { Name = longTexts ? "Rechnung 77195 Dachsanierung Süddeutschland mit Aufmaß und Fotodokumentation.pdf" : "Rechnung-77195.pdf", Size = 184 * 1024 }, new PreviewAttachment { Name = "Aufmass.xlsx", Size = 41 * 1024 } },
            };
        }

        private static void Search(ViewHarness h, SearchResponse? response, Exception? error = null)
        {
            var index = h.Client.SearchCount;
            h.View.ShowQuery("Dachbau");
            var call = h.Client.WaitForSearch(index);
            if (error != null) call.Result.SetException(error); else if (response != null) call.Result.SetResult(response); else return;
            ViewHarness.PumpUntil(() => h.View.ShownState.Status == (error != null ? PaneStatus.Error : PaneStatus.Ready), "search answered");
        }

        private static void Shoot(string dir, string state, string theme, string lang, int width, int scale)
        {
            var only = Environment.GetEnvironmentVariable("MAILGROVE_PANE_GALLERY_ONLY");   // a few states by name, for a quick look
            if (!string.IsNullOrWhiteSpace(only) && !only!.Split(',').Contains(state)) return;
            using (Loc.Scope(lang))
            {
                PaneFonts.Scale = scale / 100f;
                try { Render(Path.Combine(dir, state + "_" + theme + "_" + lang + "_" + width + "_" + scale + ".png"), state, theme, width * scale / 100, 780 * scale / 100); }
                finally { PaneFonts.Scale = 1f; }
            }
        }

        private static void Render(string file, string state, string theme, int width, int height)
        {
            var isLong = state == "lange-texte";
            var jump = new FixedJump { Result = state == "fehler-outlook" ? JumpResult.Failed : (JumpResult?)null };
            var h = ViewHarness.Create(ThemeOf(theme), new Size(width, height), jump);
            h.Client.Accounts = new[] { new ArchiveAccount { Id = "bau", Name = "anna.berger@berger-bau.example", Count = 124 }, new ArchiveAccount { Id = "buch", Name = "Buchhaltung", Count = 40 }, new ArchiveAccount { Id = "lang", Name = "Geschäftsführung und Vertragsverwaltung (Postfach)", Count = 12 } };
            using (var form = new QuietForm { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.None, StartPosition = FormStartPosition.Manual, Location = new Point(-12000, -12000), ClientSize = new Size(width, height) })
            {
                form.Controls.Add(h.View);
                form.Show();
                h.View.Model.LoadAccountsOnce();
                var account = ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>().First(c => c.TabIndex == 1);
                var period = ViewHarness.All(h.View).OfType<SearchPaneView.FilterDropdown>().First(c => c.TabIndex == 2);
                var clip = ViewHarness.All(h.View).OfType<SearchPaneView.ChipToggle>().Single();
                ViewHarness.PumpUntil(() => account.Items.Count == 4, "accounts");

                var hits = new SearchResponse { Total = Hits(isLong).Count, ElapsedMs = 12, Hits = Hits(isLong) };
                switch (state)
                {
                    case "leer": break;
                    case "laden-suche": Search(h, null); break;
                    case "keine-treffer": Search(h, new SearchResponse { Total = 0, ElapsedMs = 3 }); break;
                    case "fehler-index": Search(h, null, new ArchiveException(ArchiveErrorKind.IndexMissing, Loc.Addin("Err.IndexMissing"))); break;
                    case "fehler-speicherort": Search(h, null, new ArchiveException(ArchiveErrorKind.ShareUnreachable, Loc.Addin("Err.StorageUnreachable"))); break;
                    case "fehler-zeit": Search(h, null, new ArchiveException(ArchiveErrorKind.Timeout, Loc.AddinFormat("Err.Timeout", 20))); break;
                    case "fehler-suche-fehlt": Search(h, null, new ArchiveException(ArchiveErrorKind.AgentMissing, Loc.Addin("Err.AgentMissing"))); break;
                    case "fehler-start": Search(h, null, new ArchiveException(ArchiveErrorKind.AgentMissing, Loc.AddinFormat("Err.AgentStart", "0x80070005"))); break;
                    case "fehler-antwort": Search(h, null, new ArchiveException(ArchiveErrorKind.Failed, Loc.AddinFormat("Err.BadAnswer", 3) + ".")); break;
                    default:
                        Search(h, hits);
                        var archiveOnly = state == "treffer-vorschau" || state == "fehler-vorschau" || state == "laden-vorschau" || state == "lange-texte";
                        if (archiveOnly) h.View.List.SelectedIndex = ArchiveOnly;
                        else if (state == "treffer-in-outlook" || state == "fehler-outlook") h.View.List.SelectedIndex = 0;
                        h.Scheduler.FireAll();
                        if (archiveOnly)
                        {
                            ViewHarness.PumpUntil(() => h.Client.PreviewCount > 0, "preview requested");
                            var call = h.Client.WaitForPreview(0);
                            if (state == "fehler-vorschau") { call.Result.SetException(new ArchiveException(ArchiveErrorKind.ShareUnreachable, Loc.Addin("Err.StorageUnreachable"))); ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Error, "error"); }
                            else { call.Result.SetResult(Preview(isLong)); ViewHarness.PumpUntil(() => h.View.PreviewView.Status == PreviewStatus.Ready, "preview"); }
                            if (state == "laden-vorschau") { h.View.List.SelectedIndex = ArchiveOnly + 1; h.Scheduler.FireAll(); ViewHarness.PumpUntil(() => h.Client.PreviewCount > 1, "second preview requested"); }
                        }
                        break;
                }
                if (state == "filter-menue")
                {
                    account.SelectedIndex = 2; period.SelectedIndex = 3; clip.Checked = true;
                    var some = SampleMailbox.Hits("buch", true);
                    h.Client.WaitForSearch(3).Result.TrySetResult(new SearchResponse { Total = some.Count, Hits = some });
                    ViewHarness.PumpUntil(() => h.View.ShownState.Status == PaneStatus.Ready, "filtered");
                }
                if (state == "tippen" || state == "filter-auswahl")
                {
                    period.SelectedIndex = 3;   // all sample mails are younger than 12 months
                    h.Client.WaitForSearch(1).Result.TrySetResult(hits);
                    ViewHarness.PumpUntil(() => h.View.ShownState.Status == PaneStatus.Ready, "filtered");
                }
                h.View.List.Parent!.Focus();
                Control focus = state == "fokus-suche" || state == "tippen" ? ViewHarness.All(h.View).OfType<TextBox>().First() : state == "fokus-filter" ? account : state == "fokus-anhang" ? clip : (Control)h.View.List;
                var wantsFocus = state.StartsWith("fokus-", StringComparison.Ordinal) || state == "kontextmenue" || state == "tippen" || state == "filter-auswahl";
                if (wantsFocus) { focus.Focus(); if (focus is TextBox t) t.Select(t.TextLength, 0); }
                else { h.View.ActiveControl = null; form.ActiveControl = null; DropFocus(form); }
                if (state == "auswahl" || state == "kontextmenue") h.View.List.SelectedIndex = 1;
                if (state == "filter-auswahl" || state == "fokus-liste") { h.View.List.SelectedIndex = 0; h.Scheduler.FireAll(); }
                if (state == "hover") { Hover(h.View.List, 2); Hover(period); }
                for (var i = 0; i < 6; i++) ViewHarness.Pump();
                h.View.PerformLayout();
                using (var bmp = new Bitmap(width, height))
                {
                    h.View.DrawToBitmap(bmp, new Rectangle(0, 0, width, height));
                    if (state == "filter-menue") DrawFilterMenu(bmp, h.View, period);
                    if (state == "kontextmenue") DrawContextMenu(bmp, h.View);
                    bmp.Save(file, ImageFormat.Png);
                }
                form.Controls.Remove(h.View);
            }
            h.View.Model.Dispose();
            h.View.Dispose();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
        private static void DropFocus(Form f) { SetFocus(f.Handle); }

        private static PaneTheme ThemeOf(string name)
        {
            switch (name)
            {
                case "hell": return PaneTheme.Light;
                case "dunkelgrau": return PaneTheme.DarkGray;
                case "schwarz": return PaneTheme.DarkTheme;
                default: return PaneTheme.HighContrastFrom(Color.Black, Color.White, Color.FromArgb(0x1A, 0xEB, 0xFF), Color.Black, Color.Yellow);
            }
        }

        private static void Hover(Control c, object? row = null)
        {
            for (var t = c.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField("_hover", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                if (f == null) continue;
                f.SetValue(c, row ?? true);
                c.Invalidate();
                return;
            }
            throw new InvalidOperationException("no hover state in " + c.GetType().Name);
        }

        private static void DrawFilterMenu(Bitmap b, SearchPaneView v, SearchPaneView.FilterDropdown d)
        {
            using (var menu = d.BuildMenu()) DrawMenu(b, menu, v.PointToClient(d.PointToScreen(new Point(0, d.Height))));
        }

        private static void DrawContextMenu(Bitmap b, SearchPaneView v) { DrawMenu(b, v.List.ContextMenuStrip!, v.PointToClient(v.List.PointToScreen(v.List.KeyboardMenuPoint()))); }

        /// <summary>Drawn on its own and copied to its place: a shown menu would open on the real screen.</summary>
        private static void DrawMenu(Bitmap b, ContextMenuStrip menu, Point p)
        {
            menu.CreateControl();
            menu.PerformLayout();
            menu.Size = menu.GetPreferredSize(Size.Empty);
            using (var m = new Bitmap(menu.Width, menu.Height))
            {
                menu.DrawToBitmap(m, new Rectangle(Point.Empty, m.Size));
                using (var g = Graphics.FromImage(b)) g.DrawImageUnscaled(m, Math.Max(0, Math.Min(p.X, b.Width - m.Width)), p.Y);
            }
        }
    }
}
