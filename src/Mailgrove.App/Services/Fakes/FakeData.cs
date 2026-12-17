// L10N-DATA-FILE: demo data (see the comment below): the sample mail is deliberately German.
using Mailgrove.App.Helpers;
// L10N-DATA: this file is demo data. The sample mail is deliberately German (umlauts, German month names, "Anhang") because it is mail content
// that the search and the highlighting are tested with; it is not UI text and does not follow the UI language.
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.App.Services.Fakes;

/// <summary>One generated fake mail incl. body. Only used by the fake services.</summary>
public sealed record FakeMail(ArchivedMessage Message, string Body, IReadOnlyList<ParsedAttachment> Attachments, bool HasRemoteImage);

/// <summary>Deterministic German sample data: 3 accounts, folder tree, ~5000 mails.</summary>
public static class FakeData
{
    public const string LimaId = "lima-info";
    public const string OutlookId = "outlook-pst";
    public const string Pst2019Id = "pst-2019";
    public const int MailCount = 5000;

    public static readonly IReadOnlyList<(string Id, string Name, SourceKind Kind, string[] Folders)> Accounts =
    [
        (LimaId, "Example Mail", SourceKind.Imap,
            ["Posteingang", "Posteingang/Rechnungen", "Posteingang/Kunden", "Gesendet", "Archiv"]),
        (OutlookId, L10n.Get("Demo.OutlookPst"), SourceKind.OutlookStore,
            ["Posteingang", "Gesendet", "Projekte", "Projekte/Dachbau", "Projekte/Gartenhaus"]),
        (Pst2019Id, L10n.Get("Demo.Pst2019"), SourceKind.PstFile,
            ["Posteingang", "Gesendet", "Privat", "Privat/Familie"]),
    ];

    /// <summary>Reference time of the fake data: all dates are relative to it, so "today" always looks right.</summary>
    public static readonly DateTimeOffset Reference = TruncateToMinute(DateTimeOffset.Now);

    /// <summary>Date of the most recent fake mail.</summary>
    public static DateTimeOffset NewestMailDate { get; } = Reference.AddMinutes(-95);

    /// <summary>The last fake archive run happened right after the newest mail arrived (so the status bar is consistent with the list).</summary>
    public static DateTimeOffset LastRunStarted { get; } = NewestMailDate.AddMinutes(2);
    public static DateTimeOffset LastRunFinished { get; } = NewestMailDate.AddMinutes(9);

    /// <summary>The owner's own address. Only reserved example domains (*.example) appear in the fake data.</summary>
    public const string OwnAddress = "info@example.example";

    private static DateTimeOffset TruncateToMinute(DateTimeOffset d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0, d.Offset);

    // Fictitious counterparts (no real companies). Index is referenced by the templates below.
    private static readonly (string Display, bool Person)[] Counterparts =
    [
        ("Max Mustermann <max.mustermann@beispiel.example>", true),          // 0
        ("Anna Berger <anna.berger@berger-bau.example>", true),              // 1
        ("Stadtwerke Musterstadt <service@stadtwerke-musterstadt.example>", false), // 2
        ("Mobilfunk Musterland <rechnung@mobilfunk-musterland.example>", false),    // 3
        ("Dachdecker Schulz <info@dachdecker-schulz.example>", false),       // 4
        ("Lisa Wagner <lisa.wagner@mail.example>", true),                    // 5
        ("Versicherung Nord <post@versicherung-nord.example>", false),       // 6
        ("Thomas Keller <t.keller@keller-gmbh.example>", true),              // 7
        ("Versandhaus Beispiel <bestellung@versandhaus-beispiel.example>", false),  // 8
        ("Hausverwaltung Roth <verwaltung@roth-immo.example>", false),       // 9
        ("Sabine Hoffmann <sabine.hoffmann@post.example>", true),            // 10
        ("Finanzamt Musterstadt <poststelle@fa-musterstadt.example>", false),// 11
        ("Klaus Neumann <klaus.neumann@neumann-elektro.example>", true),     // 12
        ("Newsletter Baumarkt Beispiel <news@baumarkt-beispiel.example>", false),   // 13
        ("Julia Schmidt <julia.schmidt@schmidt-design.example>", true),      // 14
        ("Bahnreisen Beispiel <buchung@bahnreisen-beispiel.example>", false),// 15
    ];

    /// <summary>
    /// One mail topic. Subject, sender, text and attachments belong together: the text mentions an attachment only if the
    /// mail has one (and names it), newsletters come from the newsletter sender only, invoices carry an invoice file, etc.
    /// Placeholders: {n} number, {m} month name, {y} year, {d} date, {t} time.
    /// </summary>
    private sealed record Template(string Subject, int[] From, string Topic, string[] Paragraphs, string[]? Attach = null,
        string[]? SentParagraphs = null, bool Remote = false);

    private static readonly Template[] Templates =
    [
        new("Rechnung {m}", [2, 3], "invoice",
            ["Ihre Rechnung für {m} {y} (Rechnungsnummer {n}) liegt vor. Der Betrag wird zum Fälligkeitstermin per Lastschrift eingezogen.",
             "Bei Fragen zur Abrechnung erreichen Sie uns telefonisch von Montag bis Freitag."], ["rechnung-{n}.pdf"]),
        new("Angebot Dachbau", [4, 1], "dach",
            ["vielen Dank für Ihre Anfrage zur Dachsanierung. Das Angebot umfasst Gerüst, Dämmung und Neueindeckung.",
             "Der Termin für die Arbeiten ist für die kommende Woche vorgesehen. Wir bitten um kurze Rückmeldung, ob der Vorschlag für Sie passt."],
            ["angebot-dachbau.pdf"]),
        new("Terminbestätigung", [4, 12, 9], "general",
            ["hiermit bestätigen wir den Termin am {d} um {t} Uhr.", "Falls der Termin nicht passt, geben Sie uns bitte bis zwei Tage vorher Bescheid."]),
        new("Ihre Bestellung ist unterwegs", [8], "general",
            ["Ihre Bestellung {n} wurde versendet. Die Lieferung erfolgt voraussichtlich innerhalb von drei bis fünf Werktagen.",
             "Sie können den Status jederzeit in Ihrem Kundenkonto verfolgen."], Remote: true),
        new("Mahnung Nr. {n}", [6, 2, 3], "invoice",
            ["zu unserer Forderung Nr. {n} haben wir bisher keinen Zahlungseingang festgestellt.",
             "Bitte überweisen Sie den offenen Betrag bis zum Monatsende auf das bekannte Konto."], ["mahnung-{n}.pdf"]),
        new("Jahresabrechnung Strom {y}", [2], "invoice",
            ["die Abrechnung enthält alle Verbrauchswerte des vergangenen Jahres sowie die Abschlagszahlungen.",
             "Ein Guthaben wird in den nächsten Tagen auf Ihr Konto überwiesen."], ["abrechnung-strom-{y}.pdf"]),
        new("Re: Rückfrage zum Angebot", [4, 7, 12], "customer",
            ["vielen Dank für Ihre Rückfrage. Die Position Dämmung ist im Angebot enthalten, die Entsorgung des Altmaterials berechnen wir separat.",
             "Wenn Sie einverstanden sind, setzen wir den Termin fest."],
            null,
            ["vielen Dank für das Angebot. Wir haben noch eine Frage zur Position Dämmung: Ist die Entsorgung des Altmaterials enthalten?",
             "Bitte geben Sie uns kurz Bescheid, dann entscheiden wir bis Ende der Woche."]),
        new("Fwd: Unterlagen Gartenhaus", [1, 5, 0], "garten",
            ["ich leite dir die Unterlagen zum Gartenhaus weiter. Die Maße stehen in der Skizze, die Details im Aufmaß."],
            ["skizze-gartenhaus.png", "aufmass-gartenhaus.pdf"],
            ["wir leiten euch die Unterlagen zum Gartenhaus weiter. Die Maße stehen in der Skizze, die Details im Aufmaß."]),
        new("Einladung Familienfeier", [5, 0, 10], "family",
            ["wir feiern am {d} um {t} Uhr und würden uns freuen, wenn ihr dabei seid.", "Gebt uns bitte Bescheid, mit wie vielen Personen ihr kommt."], null,
            ["vielen Dank für die Einladung, wir kommen gern. Wir sind zu dritt und bringen einen Kuchen mit."]),
        new("Vertragsänderung zum {m}", [6], "general",
            ["wir haben den Vertrag zum nächstmöglichen Zeitpunkt für Sie angepasst. Die neuen Konditionen gelten ab dem {m}.",
             "Bitte prüfen Sie den Nachtrag und senden Sie uns eine kurze Bestätigung."], ["vertrag-nachtrag-{n}.pdf"]),
        new("Steuerbescheid {y}", [11], "general",
            ["der Bescheid für das Steuerjahr {y} wurde erlassen. Einspruch ist innerhalb eines Monats nach Bekanntgabe möglich."], ["steuerbescheid-{y}.pdf"]),
        new("Aufmaß Dachfläche", [4, 1], "dach",
            ["wir haben die Dachfläche aufgemessen. Die Ergebnisse je Dachseite finden Sie in der Tabelle.",
             "Auf dieser Grundlage erstellen wir die Materialliste."], ["aufmass-dachflaeche.xlsx"]),
        new("Lieferschein {n}", [8, 7], "invoice",
            ["die Ware wurde heute ausgeliefert. Bitte prüfen Sie die Lieferung auf Vollständigkeit und Transportschäden."], ["lieferschein-{n}.pdf"]),
        new("Newsletter {m}", [13], "newsletter",
            ["im {m} warten Aktionen für Haus und Garten: Gartenhäuser, Werkzeug und Farben zu Sonderpreisen.",
             "Die Aktionen gelten, solange der Vorrat reicht. Viel Freude beim Stöbern!"], Remote: true),
        new("Fahrkarte Hamburg – München", [15], "general",
            ["Ihre Buchung ist bestätigt. Hinfahrt am {d}, Abfahrt {t} Uhr. Die Fahrkarte erhalten Sie als PDF."], ["fahrkarte-{n}.pdf"]),
        new("Wartungstermin Heizung", [12, 9], "general",
            ["die jährliche Wartung Ihrer Heizungsanlage ist am {d} ab {t} Uhr vorgesehen. Bitte sorgen Sie dafür, dass der Heizungsraum zugänglich ist."]),
        new("Kostenvoranschlag Elektroinstallation", [12], "customer",
            ["für die Erneuerung der Elektroinstallation im Erdgeschoss haben wir einen Kostenvoranschlag erstellt.",
             "Er ist vier Wochen gültig."], ["kostenvoranschlag-elektro.pdf"]),
        new("Protokoll Eigentümerversammlung", [9], "general",
            ["das Protokoll der Eigentümerversammlung vom {d} liegt vor. Beschlossen wurden unter anderem die Dachsanierung und die Rücklagenbildung."],
            ["protokoll-eigentuemerversammlung.pdf"]),
        new("Zahlungserinnerung", [3, 2, 6], "invoice",
            ["unsere Rechnung Nr. {n} ist seit einigen Tagen fällig. Möglicherweise hat sich Ihre Zahlung mit dieser Erinnerung überschnitten.",
             "Falls bereits gezahlt wurde, betrachten Sie dieses Schreiben bitte als gegenstandslos."]),
        new("Fotos vom Wochenende", [5, 0, 10, 14], "family",
            ["hier sind die Fotos vom Wochenende. Die schönsten habe ich in einen Ordner gepackt."], ["fotos-wochenende.zip"],
            ["hier sind die Fotos vom Wochenende. Ich habe die schönsten in einen Ordner gepackt."]),
        new("Kündigungsbestätigung", [6, 3], "general",
            ["wir bestätigen die Kündigung Ihres Vertrags zum Ende der Laufzeit. Die Bestätigung finden Sie als Datei."], ["kuendigungsbestaetigung.pdf"]),
        new("Entwurf Logo", [14], "customer",
            ["hier der erste Entwurf für das Logo in zwei Varianten. Ich freue mich auf Ihr Feedback."], ["logo-entwurf.png"]),
    ];

    private static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };

    private static int FileSize(string fileName, Random rnd) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => rnd.Next(150_000, 2_000_000),
        ".zip" => rnd.Next(2_000_000, 15_000_000),
        ".xlsx" => rnd.Next(25_000, 300_000),
        _ => rnd.Next(40_000, 900_000),
    };

    /// <summary>Which topics belong into which folder (by last path segment).</summary>
    private static IEnumerable<Template> TemplatesFor(string folder)
    {
        var name = folder[(folder.LastIndexOf('/') + 1)..];
        return name switch
        {
            "Gesendet" => Templates.Where(t => t.SentParagraphs is not null),
            "Rechnungen" => Templates.Where(t => t.Topic == "invoice"),
            "Kunden" => Templates.Where(t => t.Topic == "customer"),
            "Dachbau" => Templates.Where(t => t.Topic == "dach"),
            "Gartenhaus" => Templates.Where(t => t.Topic == "garten"),
            "Familie" => Templates.Where(t => t.Topic == "family"),
            "Privat" => Templates.Where(t => t.Topic is "family" or "general"),
            "Projekte" => Templates.Where(t => t.Topic is "dach" or "garten" or "customer"),
            _ => Templates,
        };
    }

    private static readonly Lazy<IReadOnlyList<FakeMail>> _all = new(Generate);
    public static IReadOnlyList<FakeMail> All => _all.Value;

    private static readonly Lazy<Dictionary<string, FakeMail>> _bySha =
        new(() => All.ToDictionary(m => m.Message.Sha256));
    public static FakeMail? Find(string sha) => _bySha.Value.GetValueOrDefault(sha);

    private static IReadOnlyList<FakeMail> Generate()
    {
        var rnd = new Random(20261216);
        var list = new List<FakeMail>(MailCount);
        for (var i = 0; i < MailCount; i++)
        {
            // Weighted account choice: Lima 45 %, Outlook 40 %, PST 15 %. The very recent mails never come from the old PST.
            var r = rnd.Next(100);
            var acc = Accounts[r < 45 ? 0 : r < 85 ? 1 : 2];
            if (i < 25 && acc.Id == Pst2019Id) acc = Accounts[0];
            var folder = acc.Folders[rnd.Next(acc.Folders.Length)];
            var date = acc.Id == Pst2019Id
                ? new DateTimeOffset(2014, 1, 1, 8, 0, 0, TimeSpan.FromHours(1)).AddMinutes(rnd.Next(60 * 24 * 365 * 5))
                : NewestMailDate.AddMinutes(-rnd.Next(1, 60 * 24 * 365 * 6));
            if (i < 25) date = NewestMailDate.AddMinutes(-i * 97); // a few very recent mails ("today" formatting)

            var candidates = TemplatesFor(folder).ToList();
            var t = candidates[i < 25 ? (i * 7 + 3) % candidates.Count : rnd.Next(candidates.Count)]; // recent mails: varied topics
            var sent = folder.EndsWith("Gesendet", StringComparison.Ordinal);
            var cp = Counterparts[t.From[rnd.Next(t.From.Length)]];

            string Fill(string text, int number) => text
                .Replace("{n}", number.ToString())
                .Replace("{m}", date.ToString("MMMM", System.Globalization.CultureInfo.GetCultureInfo("de-DE")))
                .Replace("{y}", date.Year.ToString())
                .Replace("{d}", date.AddDays(7 + rnd.Next(14)).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE")))
                .Replace("{t}", (8 + rnd.Next(9)).ToString("00") + ":" + (rnd.Next(2) == 0 ? "00" : "30"));

            var number = rnd.Next(10000, 99999);
            var subject = Fill(t.Subject, number);
            var attachments = new List<ParsedAttachment>();
            foreach (var an in t.Attach ?? [])
            {
                var fileName = Fill(an, number);
                attachments.Add(new ParsedAttachment(fileName, ContentType(fileName), FileSize(fileName, rnd), null, false));
            }

            var from = sent ? $"Ich <{OwnAddress}>" : cp.Display;
            var to = sent ? new[] { cp.Display } : new[] { OwnAddress };

            var greeting = sent ? (cp.Person ? "Hallo," : "Guten Tag,") : (cp.Person || t.Topic == "family" ? "Hallo," : "Guten Tag,");
            var body = new StringBuilder(greeting).Append("\n\n");
            foreach (var p in sent ? t.SentParagraphs! : t.Paragraphs) body.Append(Fill(p, number)).Append("\n\n");
            if (attachments.Count > 0)
                body.Append("Anhang: ").Append(string.Join(", ", attachments.Select(a => a.FileName))).Append("\n\n");
            body.Append(cp.Person || sent ? "Viele Grüße\n" : "Mit freundlichen Grüßen\n").Append(sent ? "Erika Example" : SenderNameOnly(cp.Display));

            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("fake-mail-" + i))).ToLowerInvariant();
            var size = rnd.Next(4_000, 30_000) + attachments.Sum(a => (int)a.Size) + body.Length;
            var env = new MessageEnvelope
            {
                AccountId = acc.Id,
                FolderPath = folder,
                Source = acc.Kind,
                SourceItemId = $"{i}",
                Format = acc.Kind == SourceKind.Imap ? MessageFormat.Eml : MessageFormat.Msg,
                Date = date,
                Subject = subject,
                From = from,
                To = to,
                HasAttachments = attachments.Count > 0,
                Size = size,
            };
            list.Add(new FakeMail(new ArchivedMessage(sha, env.Size ?? 0, env, $"pack-{date:yyyyMMdd}-{i / 400 + 1:0000}"),
                body.ToString(), attachments, HasRemoteImage: t.Remote));
        }
        list.Sort((a, b) => Nullable.Compare(b.Message.Envelope.Date, a.Message.Envelope.Date));
        return list;
    }

    private static string SenderNameOnly(string s)
    {
        var lt = s.IndexOf('<');
        return lt > 0 ? s[..lt].Trim() : s;
    }

    public static IReadOnlyList<FolderNode> BuildFolderTree()
    {
        var roots = new List<FolderNode>();
        foreach (var acc in Accounts)
        {
            var mails = All.Where(m => m.Message.Envelope.AccountId == acc.Id).ToList();
            FolderNode Build(string path)
            {
                var prefix = path + "/";
                var count = mails.Count(m => m.Message.Envelope.FolderPath == path || m.Message.Envelope.FolderPath.StartsWith(prefix, StringComparison.Ordinal));
                var children = acc.Folders
                    .Where(f => f.StartsWith(prefix, StringComparison.Ordinal) && !f[prefix.Length..].Contains('/'))
                    .Select(Build).ToList();
                return new FolderNode(acc.Id, acc.Name, path, count, children);
            }
            var top = acc.Folders.Where(f => !f.Contains('/')).Select(Build).ToList();
            roots.Add(new FolderNode(acc.Id, acc.Name, "", mails.Count, top));
        }
        return roots;
    }
}
