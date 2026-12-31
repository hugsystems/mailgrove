using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mailgrove.Localization;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// The invented mails behind the review images: one list for both sides. What is still in Outlook stands in the rebuilt inbox of a montage,
    /// and every mail of it that matches the search stands in the pane too, so that no mail seems to be missing on either side.
    /// </summary>
    internal static class SampleMailbox
    {
        public const string Query = "Dachbau";
        private const string S = "\uE000", E = "\uE001";

        internal sealed class Mail
        {
            public char Id;
            public DateTimeOffset Date;
            public string From = "", Subject = "", Line = "", Folder = "Posteingang", Account = "bau";
            public bool Clip, Unread, InOutlook;
            public bool Matches { get { return (Subject + " " + Line).IndexOf(Query, StringComparison.Ordinal) >= 0; } }
        }

        private static DateTimeOffset At(int days, int hour, int minute)
        {
            var d = DateTime.Today.AddDays(-days).AddHours(hour).AddMinutes(minute);
            return new DateTimeOffset(d, TimeZoneInfo.Local.GetUtcOffset(d));
        }

        /// <summary>Newest first.</summary>
        public static List<Mail> All()
        {
            const string anna = "Anna Berger <anna.berger@berger-bau.example>", petra = "Petra Neumann <p.neumann@neumann-elektro.example>",
                lea = "Dr. Lea Öztürk <lea.oeztuerk@praxis-oeztuerk.example>", jonas = "Jonas Weiß <j.weiss@weiss-zimmerei.example>";
            return new List<Mail>
            {
                new Mail { Id = 'a', Date = At(0, 9, 41), From = jonas, Subject = "Lieferschein Holzfaserplatten", Line = "Die Platten kommen morgen gegen 7 Uhr.", Clip = true, Unread = true, InOutlook = true },
                new Mail { Id = '1', Date = At(0, 8, 57), From = anna, Subject = "Dachbau: Abstimmung Gerüst", Line = "Können wir das Gerüst noch bis Freitag stehen lassen?", InOutlook = true },
                new Mail { Id = '2', Date = At(0, 8, 12), From = petra, Subject = "Dachbau: Abnahmeprotokoll", Line = "Guten Morgen, anbei das Protokoll zur Abnahme.", Clip = true, InOutlook = true },
                new Mail { Id = '3', Date = At(1, 16, 40), From = anna, Subject = "Dachbau: Nachtrag Dämmung", Line = "Die Position 4.2 wird um 120 m² erweitert.", InOutlook = true },
                new Mail { Id = 'b', Date = At(1, 15, 20), From = lea, Subject = "Rückfrage zur Rechnung", Line = "Auf Seite 2 fehlt die Angabe zur Menge.", Unread = true, InOutlook = true },
                new Mail { Id = '4', Date = At(7, 9, 5), From = "kaufmann@example.test", Subject = "Termin am Montag", Line = "Kurze Erinnerung an den Termin zum Dachbau.", InOutlook = true },
                // gone from Outlook, only in the archive
                new Mail { Id = '5', Date = At(40, 11, 30), From = lea, Subject = "Rechnung Nr. 77195 zum Dachbau", Line = "Anbei die Rechnung zum Dachbau, Zahlungsziel 14 Tage.", Folder = "Rechnungen", Account = "buch", Clip = true },
                new Mail { Id = '6', Date = At(75, 14, 0), From = jonas, Subject = "Dachbau: Statik der Gaube", Line = "Die Statik ist geprüft und liegt bei.", Folder = "Projekte/Dachbau", Clip = true },
                new Mail { Id = '7', Date = At(120, 10, 0), From = petra, Subject = "Zählerschrank Dachbau", Line = "Der Zählerschrank für den Dachbau kommt am Freitag.", Folder = "Projekte/Dachbau" },
                new Mail { Id = '8', Date = At(210, 10, 0), From = anna, Subject = "Angebot Dachbau", Line = "Anbei unser Angebot, gültig bis Monatsende.", Folder = "Projekte/Dachbau" },
            };
        }

        /// <summary>What the archive answers for the search.</summary>
        public static List<ArchiveHit> Hits(string? account = null, bool onlyWithAttachment = false)
        {
            return All().Where(m => m.Matches && (account == null || m.Account == account) && (!onlyWithAttachment || m.Clip)).Select(m => new ArchiveHit
            {
                Sha256 = new string(m.Id, 64), Date = m.Date, From = m.From, Subject = m.Subject, Snippet = m.Line.Replace(Query, S + Query + E), Folder = m.Folder,
                HasAttachments = m.Clip, AccountId = m.Account, Format = "msg",
            }).ToList();
        }

        public static bool IsInOutlook(ArchiveHit hit) { return All().Any(m => m.InOutlook && m.Id == hit.Sha256[0]); }

        /// <summary>The Outlook side for the montage script: id, sender, subject, list date, header date, first line, attachment, unread.</summary>
        public static void WriteInbox(string file)
        {
            using (Loc.Scope("de"))
                File.WriteAllLines(file, All().Where(m => m.InOutlook).Select(m => string.Join("\t", m.Id, new ArchiveHit { From = m.From }.FromDisplay, m.Subject,
                    HitText.FormatListDate(m.Date, DateTime.Now), HitText.FormatHeaderDate(m.Date), m.Line, m.Clip ? "1" : "0", m.Unread ? "1" : "0", (DateTime.Today - m.Date.LocalDateTime.Date).Days)), new UTF8Encoding(false));
        }
    }
}
