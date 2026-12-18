// L10N-DATA-FILE: demo data (see the comment below): the German sample set is deliberately German.
// L10N-DATA: this file is demo data. The German set is deliberately German (umlauts, German month names, "Anhang") because it is mail content
// that the search and the highlighting are tested with; it is not UI text. The English set is what the UI shows when it is not German.
using System.Globalization;

namespace Mailgrove.App.Services.Fakes;

/// <summary>
/// One mail topic. Subject, sender, text and attachments belong together: the text mentions an attachment only if the
/// mail has one (and names it), newsletters come from the newsletter sender only, invoices carry an invoice file, etc.
/// Placeholders: {n} number, {m} month name, {y} year, {d} date, {t} time.
/// </summary>
internal sealed record FakeTemplate(string Subject, int[] From, string Topic, string[] Paragraphs, string[]? Attach = null,
    string[]? SentParagraphs = null, bool Remote = false);

/// <summary>Everything language dependent in the demo data. Both sets have the same structure: same templates (by index), counterparts and folders.</summary>
internal sealed class FakeDataTexts
{
    public required bool IsGerman { get; init; }
    public required CultureInfo Culture { get; init; }
    public required string DateFormat { get; init; }
    public required string TimeFormat { get; init; }
    public required string[] LimaFolders { get; init; }
    public required string[] OutlookFolders { get; init; }
    public required string[] PstFolders { get; init; }
    /// <summary>Folder name (last path segment) to role: sent, invoices, customers, roof, shed, family, private, projects.</summary>
    public required Dictionary<string, string> FolderRoles { get; init; }
    public required string SentFolder { get; init; }
    public required (string Display, bool Person)[] Counterparts { get; init; }
    public required FakeTemplate[] Templates { get; init; }
    public required string Me { get; init; }
    public required string OwnName { get; init; }
    public required string AttachmentLabel { get; init; }
    public required string GreetingPerson { get; init; }
    public required string GreetingFormal { get; init; }
    public required string ClosingPerson { get; init; }
    public required string ClosingFormal { get; init; }
    public required string SkippedMailSubject { get; init; }
    public required string SkippedCalendarItem { get; init; }
    public required string SkippedInboxMail { get; init; }

    public string FormatTime(int hour, int minute) => new DateTime(2000, 1, 1, hour, minute, 0).ToString(TimeFormat, Culture);

    public static readonly FakeDataTexts German = new()
    {
        IsGerman = true,
        Culture = CultureInfo.GetCultureInfo("de-DE"),
        DateFormat = "dd.MM.yyyy",
        TimeFormat = "HH:mm",
        LimaFolders = ["Posteingang", "Posteingang/Rechnungen", "Posteingang/Kunden", "Gesendet", "Archiv"],
        OutlookFolders = ["Posteingang", "Gesendet", "Projekte", "Projekte/Dachbau", "Projekte/Gartenhaus"],
        PstFolders = ["Posteingang", "Gesendet", "Privat", "Privat/Familie"],
        FolderRoles = new()
        {
            ["Gesendet"] = "sent", ["Rechnungen"] = "invoices", ["Kunden"] = "customers", ["Dachbau"] = "roof", ["Gartenhaus"] = "shed",
            ["Familie"] = "family", ["Privat"] = "private", ["Projekte"] = "projects",
        },
        SentFolder = "Gesendet",
        Me = "Ich",
        OwnName = "Erika Example",
        AttachmentLabel = "Anhang",
        GreetingPerson = "Hallo,",
        GreetingFormal = "Guten Tag,",
        ClosingPerson = "Viele Grüße",
        ClosingFormal = "Mit freundlichen Grüßen",
        SkippedMailSubject = "Re: Rückfrage zum Angebot",
        SkippedCalendarItem = "Kalender/Termin 2016",
        SkippedInboxMail = "Posteingang/Re: Rückfrage",
        Counterparts =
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
        ],
        Templates =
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
        ],
    };

    public static readonly FakeDataTexts English = new()
    {
        IsGerman = false,
        Culture = CultureInfo.GetCultureInfo("en-US"),
        DateFormat = "MM/dd/yyyy",
        TimeFormat = "h:mm tt",
        LimaFolders = ["Inbox", "Inbox/Invoices", "Inbox/Customers", "Sent", "Archive"],
        OutlookFolders = ["Inbox", "Sent", "Projects", "Projects/Roof", "Projects/Garden shed"],
        PstFolders = ["Inbox", "Sent", "Private", "Private/Family"],
        FolderRoles = new()
        {
            ["Sent"] = "sent", ["Invoices"] = "invoices", ["Customers"] = "customers", ["Roof"] = "roof", ["Garden shed"] = "shed",
            ["Family"] = "family", ["Private"] = "private", ["Projects"] = "projects",
        },
        SentFolder = "Sent",
        Me = "Me",
        OwnName = "Erika Example",
        AttachmentLabel = "Attachment",
        GreetingPerson = "Hi,",
        GreetingFormal = "Hello,",
        ClosingPerson = "Best regards",
        ClosingFormal = "Kind regards",
        SkippedMailSubject = "Re: Question about the quote",
        SkippedCalendarItem = "Calendar/Appointment 2016",
        SkippedInboxMail = "Inbox/Re: Question",
        Counterparts =
        [
            ("Max Miller <max.miller@sample.example>", true),                    // 0
            ("Anna Baker <anna.baker@baker-construction.example>", true),        // 1
            ("Springfield Utilities <service@springfield-utilities.example>", false),   // 2
            ("Mobile Network Example <billing@mobile-network-example.example>", false), // 3
            ("Schulz Roofing <info@schulz-roofing.example>", false),             // 4
            ("Lisa Walker <lisa.walker@mail.example>", true),                    // 5
            ("Northern Insurance <post@northern-insurance.example>", false),     // 6
            ("Thomas Keller <t.keller@keller-trading.example>", true),           // 7
            ("Example Mail Order <orders@example-mailorder.example>", false),    // 8
            ("Roth Property Management <office@roth-property.example>", false),  // 9
            ("Sarah Hoffman <sarah.hoffman@post.example>", true),                // 10
            ("Springfield Tax Office <office@tax-springfield.example>", false),  // 11
            ("Kevin Newman <kevin.newman@newman-electric.example>", true),       // 12
            ("Newsletter Example Hardware <news@example-hardware.example>", false),     // 13
            ("Julia Smith <julia.smith@smith-design.example>", true),            // 14
            ("Example Rail Travel <booking@example-rail.example>", false),       // 15
        ],
        Templates =
        [
            new("Invoice {m}", [2, 3], "invoice",
                ["your invoice for {m} {y} (invoice number {n}) is ready. The amount will be collected by direct debit on the due date.",
                 "If you have questions about your bill, you can reach us by phone from Monday to Friday."], ["invoice-{n}.pdf"]),
            new("Roof construction quote", [4, 1], "dach",
                ["thank you for your inquiry about the roof renovation. The quote covers scaffolding, insulation and new roofing.",
                 "The work is scheduled for next week. Please let us know soon whether the proposal suits you."],
                ["quote-roof-construction.pdf"]),
            new("Appointment confirmation", [4, 12, 9], "general",
                ["we hereby confirm the appointment on {d} at {t}.", "If the date does not suit you, please let us know two days in advance."]),
            new("Your order is on its way", [8], "general",
                ["Your order {n} has been shipped. Delivery is expected within three to five business days.",
                 "You can track the status in your customer account at any time."], Remote: true),
            new("Reminder No. {n}", [6, 2, 3], "invoice",
                ["we have not yet received a payment for our claim no. {n}.",
                 "Please transfer the outstanding amount to the usual account by the end of the month."], ["reminder-{n}.pdf"]),
            new("Annual electricity statement {y}", [2], "invoice",
                ["the statement contains all consumption values of the past year as well as the advance payments.",
                 "A credit will be transferred to your account in the next few days."], ["statement-electricity-{y}.pdf"]),
            new("Re: Question about the quote", [4, 7, 12], "customer",
                ["thank you for your question. The insulation item is included in the quote, the disposal of the old material is charged separately.",
                 "If you agree, we will set the date."],
                null,
                ["thank you for the quote. We still have a question about the insulation item: is the disposal of the old material included?",
                 "Please let us know shortly, then we will decide by the end of the week."]),
            new("Fwd: Garden shed documents", [1, 5, 0], "garten",
                ["I am forwarding you the documents for the garden shed. The dimensions are in the sketch, the details in the survey."],
                ["sketch-garden-shed.png", "survey-garden-shed.pdf"],
                ["we are forwarding you the documents for the garden shed. The dimensions are in the sketch, the details in the survey."]),
            new("Family party invitation", [5, 0, 10], "family",
                ["we are celebrating on {d} at {t} and would love for you to join us.", "Please let us know how many people are coming."], null,
                ["thank you for the invitation, we would love to come. There will be three of us and we will bring a cake."]),
            new("Contract change effective {m}", [6], "general",
                ["we have adjusted your contract at the earliest possible date. The new terms apply from {m}.",
                 "Please review the amendment and send us a short confirmation."], ["contract-amendment-{n}.pdf"]),
            new("Tax assessment {y}", [11], "general",
                ["the assessment for the tax year {y} has been issued. An objection is possible within one month of notification."], ["tax-assessment-{y}.pdf"]),
            new("Roof area survey", [4, 1], "dach",
                ["we have measured the roof area. You will find the results for each side of the roof in the table.",
                 "On this basis we will prepare the materials list."], ["survey-roof-area.xlsx"]),
            new("Delivery note {n}", [8, 7], "invoice",
                ["the goods were delivered today. Please check the delivery for completeness and transport damage."], ["delivery-note-{n}.pdf"]),
            new("Newsletter {m}", [13], "newsletter",
                ["{m} brings special offers for house and garden: garden sheds, tools and paint at special prices.",
                 "The offers are valid while supplies last. Enjoy browsing!"], Remote: true),
            new("Train ticket Hamburg – Munich", [15], "general",
                ["Your booking is confirmed. Outbound journey on {d}, departure {t}. You will receive the ticket as a PDF."], ["train-ticket-{n}.pdf"]),
            new("Heating maintenance appointment", [12, 9], "general",
                ["the annual maintenance of your heating system is scheduled for {d} from {t}. Please make sure the boiler room is accessible."]),
            new("Cost estimate electrical installation", [12], "customer",
                ["we have prepared a cost estimate for the renewal of the electrical installation on the ground floor.",
                 "It is valid for four weeks."], ["cost-estimate-electrical.pdf"]),
            new("Minutes of the owners' meeting", [9], "general",
                ["the minutes of the owners' meeting of {d} are available. Among other things, the roof renovation and the reserve fund were approved."],
                ["minutes-owners-meeting.pdf"]),
            new("Payment reminder", [3, 2, 6], "invoice",
                ["our invoice no. {n} has been due for a few days. Your payment may have crossed with this reminder.",
                 "If you have already paid, please consider this letter void."]),
            new("Photos from the weekend", [5, 0, 10, 14], "family",
                ["here are the photos from the weekend. I put the best ones in a folder."], ["photos-weekend.zip"],
                ["here are the photos from the weekend. I put the best ones in a folder."]),
            new("Cancellation confirmation", [6, 3], "general",
                ["we confirm the cancellation of your contract at the end of the term. You will find the confirmation as a file."], ["cancellation-confirmation.pdf"]),
            new("Logo draft", [14], "customer",
                ["here is the first draft of the logo in two variants. I look forward to your feedback."], ["logo-draft.png"]),
        ],
    };
}
