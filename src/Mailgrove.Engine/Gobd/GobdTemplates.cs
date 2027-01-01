namespace Mailgrove.Engine.Gobd;

/// <summary>The texts of the procedure documentation template and of the export README (English and German), compiled in.</summary>
internal static class GobdTemplates
{
    public const string ProcedureEn = """
    # Procedure documentation: email archiving with Mailgrove

    Created by `mailgrove gobd procedure-doc` on {{date}}. Mailgrove version {{version}}.

    > Mailgrove supports GoBD-compliant archiving. The operator is responsible for compliance and for the procedure documentation. Mailgrove is not certified. This template is a help, not legal or tax advice. Everything marked `[TODO: ...]` can only be filled in by the operator. Have the finished document checked by your tax advisor.

    ## 1. General description

    **Company / operator:** [TODO: name, address]
    **Responsible person for the archive:** [TODO: name, role, deputy]
    **Purpose:** [TODO: which business emails are archived and why, for example commercial letters and booking documents under § 147 AO]
    **Types of documents:** emails with attachments, received and sent. [TODO: other types]
    **Legal basis and retention periods:** [TODO: which periods apply to which mails; Mailgrove locks the archive for {{retentionYears}} years, counted from the end of the calendar year of the mail date (see 2.4)]
    **Date of this version:** {{date}}. [TODO: version history of this document]

    ## 2. User documentation

    ### 2.1 Sources (mailboxes that are archived)

    {{sources}}

    [TODO: who owns each mailbox; how new mailboxes are added and who approves it]

    ### 2.2 Capture and archiving

    - **IMAP:** Mailgrove copies every mail as the server delivers it, byte for byte, into the archive. The identity of a mail is the SHA-256 hash of these bytes.
    - **Outlook and PST:** Outlook and PST files do not hold the original mail as delivered. Mailgrove creates an `.msg` or `.eml` file from the item when it archives it; from then on that file is stored byte for byte. This creation is a conversion of the format.
    - [TODO: conversion (GoBD Rz. 135): if the original is kept elsewhere, say where; if only the converted file is kept, document the conversion, check the result and decide whether the original must stay]
    - Schedule: {{schedule}}
    - Every run is recorded in the run history and, in GoBD mode, in the audit log (`audit.jsonl`).
    - [TODO: how mails that are not in a mailbox (paper, other channels) are handled, if relevant]

    ### 2.3 Search and display

    - Full-text search in the Mailgrove app and with `mailgrove search`. Every hit shows the original mail.
    - Export for a tax audit: `mailgrove gobd export <folder> [--from --to]` writes the original mails, an index as CSV, the audit log, the journal and a verification report as plain files (data access "Z3").
    - [TODO: who may search and export, and how that is recorded]

    ### 2.4 Deleting

    - Deleting from the **source** follows the retention rules per mailbox (see 2.1). Mailgrove deletes from a source only after the mail is confirmed on every required storage location.
    - Mailgrove has **no function to remove mails from the archive**. In GoBD mode the store also refuses internal "forget" entries before the retention period ends: {{retentionYears}} years (GoBD mode: {{gobdState}}). Turning GoBD mode off does not lift this, and the lock also covers mails that are archived after turning it off. Whoever has write access to the storage can still delete files; the checks then report it (see 3.2).
    - **How the period is counted:** from the end of the calendar year of the mail date (if the date in the mail lies after the time of archiving, the time of archiving counts). A mail is kept until 1 January of the year *mail year + period + 1*.
    - [TODO: who decides on deletion after the period, and how it is documented]

    #### Retention periods (§ 147 AO)

    | Kind of document | Period | Examples |
    |---|---|---|
    | Commercial and business letters (received and sent) | 6 years | emails that are letters about a business transaction |
    | Accounting vouchers (Buchungsbelege) | 8 years | invoices, receipts |
    | Books, records, annual accounts | 10 years | ledgers, balance sheets |

    The period starts at the end of the calendar year in which the document was received or sent (§ 147 Abs. 4 AO). **The period does not end** as long as the tax authority has not finished the audit of a tax year the documents belong to (§ 147 Abs. 3 Satz 5 AO, suspension of expiry). Mailgrove does not know about audits: [TODO: who checks that nothing is removed during an audit]. Mailgrove has one period per archive (6, 8 or 10 years): choose the longest that applies to what you archive. Have the periods checked by your tax advisor.

    ## 3. Technical system documentation

    ### 3.1 Storage locations

    {{storages}}

    - Every storage location is a complete, independent copy in a documented format (`docs/FORMAT.md`): ZIP packs, JSON journal, readable without Mailgrove.
    - In GoBD mode every journal line carries the hash of the previous line (hash chain), finished archive files get the read-only attribute, and each location has an append-only, chained audit log.
    - **Immutability of the storage itself** is not enforced by Mailgrove. [TODO: what the storage offers and how it is set up: for example Synology WriteOnce, immutable snapshots, access rights, offline copy]

    ### 3.2 Integrity checks

    {{checks}}

    `mailgrove verify` also checks the hash chains of the journal and the audit log and reports every break, gap or edit with its position. A broken chain is reported but does not stop deleting from the source (a chain can break without tampering, for example after a power cut); a failed archive file check or a missing archive file does.
    The check is **tamper-evident, not tamper-proof**: someone who rewrites the journal, the anchors and the audit log together and consistently on one location cannot be found by hashes alone. Use a second location on another device and storage-side protection (see 3.1). The check cannot show mails that were never archived.
    [TODO: who reads the results and what happens after an error]

    ### 3.3 Data protection and access

    [TODO: who has access to the archive and to the storage locations; encryption; backup of the settings; passwords are kept in the Windows Credential Manager]

    ### 3.4 Software

    [TODO: operating system, Mailgrove version and update policy, Outlook version if used] Mailgrove is open source; the archive format is documented.

    ## 4. Operation documentation

    - **Start of GoBD mode:** {{enabledAt}} (retention period {{retentionYears}} years). **Last turned off:** {{disabledAt}}.
    - **Daily operation:** the scheduled task archives automatically. [TODO: who checks that runs succeed, how often]
    - **Errors:** [TODO: procedure for failed runs, unreachable storage, failed checks]
    - **Restore:** `mailgrove restore <path>` rebuilds the setup and index from an archive. [TODO: test restore: when and who]
    - **Change of storage or PC:** [TODO]
    - **Internal control system (IKS):** [TODO: periodic checks, four-eyes principle, review of the audit log]

    ## 5. Annexes

    - [TODO: organisation chart, roles and permissions]
    - [TODO: contracts with service providers, if the storage is hosted]
    - The audit log and an export with a verification report can be produced at any time with `mailgrove gobd export`.
    """;

    public const string ProcedureDe = """
    # Verfahrensdokumentation: E-Mail-Archivierung mit Mailgrove

    Erstellt mit `mailgrove gobd procedure-doc` am {{date}}. Mailgrove-Version {{version}}.

    > Mailgrove unterstützt GoBD-konforme Archivierung. Die Verantwortung für die Einhaltung und die Verfahrensdokumentation liegt beim Betreiber. Mailgrove ist nicht zertifiziert. Diese Vorlage ist eine Hilfe, keine Rechts- oder Steuerberatung. Alles mit `[TODO: ...]` kann nur der Betreiber ausfüllen. Lassen Sie das fertige Dokument von Ihrer Steuerberatung prüfen.

    ## 1. Allgemeine Beschreibung

    **Unternehmen / Betreiber:** [TODO: Name, Anschrift]
    **Verantwortliche Person für das Archiv:** [TODO: Name, Funktion, Vertretung]
    **Zweck:** [TODO: welche geschäftlichen E-Mails archiviert werden und warum, zum Beispiel Handelsbriefe und Buchungsbelege nach § 147 AO]
    **Belegarten:** E-Mails mit Anhängen, empfangen und gesendet. [TODO: weitere Arten]
    **Rechtsgrundlage und Aufbewahrungsfristen:** [TODO: welche Fristen für welche Mails gelten; Mailgrove sperrt das Archiv {{retentionYears}} Jahre, gerechnet ab Ende des Kalenderjahres des Mail-Datums (siehe 2.4)]
    **Stand dieser Fassung:** {{date}}. [TODO: Änderungshistorie dieses Dokuments]

    ## 2. Anwenderdokumentation

    ### 2.1 Quellen (archivierte Postfächer)

    {{sources}}

    [TODO: wem jedes Postfach gehört; wie neue Postfächer aufgenommen werden und wer das freigibt]

    ### 2.2 Erfassung und Archivierung

    - **IMAP:** Mailgrove kopiert jede Mail so, wie der Server sie liefert, Byte für Byte, ins Archiv. Die Identität einer Mail ist der SHA-256-Hash dieser Bytes.
    - **Outlook und PST:** Outlook und PST-Dateien enthalten die Mail nicht im gelieferten Original. Mailgrove erzeugt beim Archivieren aus dem Element eine `.msg`- oder `.eml`-Datei; ab da wird diese Datei Byte für Byte gespeichert. Diese Erzeugung ist eine Umwandlung des Formats.
    - [TODO: Umwandlung (GoBD Rz. 135): Wenn das Original anderswo bleibt, sagen Sie wo; wenn nur die umgewandelte Datei bleibt, dokumentieren Sie die Umwandlung, prüfen Sie das Ergebnis und entscheiden Sie, ob das Original aufbewahrt werden muss]
    - Zeitplan: {{schedule}}
    - Jeder Lauf steht im Laufprotokoll und, im GoBD-Modus, im Prüfprotokoll (`audit.jsonl`).
    - [TODO: Umgang mit Mails, die in keinem Postfach liegen (Papier, andere Kanäle), falls relevant]

    ### 2.3 Suche und Anzeige

    - Volltextsuche in der Mailgrove-App und mit `mailgrove search`. Jeder Treffer zeigt die Original-Mail.
    - Export für die Betriebsprüfung: `mailgrove gobd export <Ordner> [--from --to]` schreibt die Original-Mails, einen Index als CSV, das Prüfprotokoll, das Journal und einen Prüfbericht als einfache Dateien (Datenzugriff „Z3“).
    - [TODO: wer suchen und exportieren darf und wie das festgehalten wird]

    ### 2.4 Löschen

    - Das Löschen in der **Quelle** folgt den Aufbewahrungsregeln je Postfach (siehe 2.1). Mailgrove löscht in einer Quelle erst, wenn die Mail auf jedem erforderlichen Speicherort bestätigt ist.
    - Mailgrove hat **keine Funktion, um Mails aus dem Archiv zu entfernen**. Im GoBD-Modus lehnt der Speicher außerdem interne „Vergessen“-Einträge vor Ablauf der Aufbewahrungsfrist ab: {{retentionYears}} Jahre (GoBD-Modus: {{gobdState}}). Wer den GoBD-Modus ausschaltet, hebt das nicht auf, und die Sperre gilt auch für Mails, die nach dem Ausschalten archiviert werden. Wer Schreibrechte auf dem Speicher hat, kann Dateien trotzdem löschen; die Prüfungen melden das dann (siehe 3.2).
    - **So wird die Frist gerechnet:** ab Ende des Kalenderjahres des Mail-Datums (liegt das Datum in der Mail nach dem Zeitpunkt der Archivierung, zählt der Zeitpunkt der Archivierung). Eine Mail bleibt bis zum 1. Januar des Jahres *Mail-Jahr + Frist + 1* erhalten.
    - [TODO: wer nach Ablauf der Frist über das Löschen entscheidet und wie es dokumentiert wird]

    #### Aufbewahrungsfristen (§ 147 AO)

    | Art des Dokuments | Frist | Beispiele |
    |---|---|---|
    | Handels- und Geschäftsbriefe (empfangen und gesendet) | 6 Jahre | E-Mails, die Briefe zu einem Geschäftsvorfall sind |
    | Buchungsbelege | 8 Jahre | Rechnungen, Quittungen |
    | Bücher, Aufzeichnungen, Jahresabschlüsse | 10 Jahre | Kontenblätter, Bilanzen |

    Die Frist beginnt mit dem Ende des Kalenderjahres, in dem das Dokument empfangen oder abgesendet wurde (§ 147 Abs. 4 AO). **Die Frist läuft nicht ab**, solange die Finanzbehörde die Prüfung eines Steuerjahres, zu dem die Unterlagen gehören, nicht abgeschlossen hat (§ 147 Abs. 3 Satz 5 AO, Ablaufhemmung). Mailgrove kennt keine Prüfungen: [TODO: wer sicherstellt, dass während einer Prüfung nichts entfernt wird]. Mailgrove hat eine Frist je Archiv (6, 8 oder 10 Jahre): Wählen Sie die längste, die für das gilt, was Sie archivieren. Lassen Sie die Fristen von Ihrer Steuerberatung prüfen.

    ## 3. Technische Systemdokumentation

    ### 3.1 Speicherorte

    {{storages}}

    - Jeder Speicherort ist eine vollständige, eigenständige Kopie in einem dokumentierten Format (`docs/FORMAT.md`): ZIP-Archivdateien, JSON-Journal, ohne Mailgrove lesbar.
    - Im GoBD-Modus trägt jede Journalzeile den Hash der vorigen Zeile (Hash-Kette), fertige Archivdateien bekommen das Schreibschutz-Attribut, und jeder Speicherort hat ein angehängtes, verkettetes Prüfprotokoll.
    - **Unveränderbarkeit des Speichers selbst** erzwingt Mailgrove nicht. [TODO: was der Speicher bietet und wie er eingerichtet ist: zum Beispiel Synology WriteOnce, unveränderliche Snapshots, Zugriffsrechte, Offline-Kopie]

    ### 3.2 Integritätsprüfungen

    {{checks}}

    `mailgrove verify` prüft auch die Hash-Ketten von Journal und Prüfprotokoll und meldet jeden Bruch, jede Lücke und jede Änderung mit der Stelle. Eine gebrochene Kette wird gemeldet, hält das Löschen aus der Quelle aber nicht an (eine Kette kann ohne Manipulation brechen, zum Beispiel nach einem Stromausfall); eine fehlgeschlagene Prüfung der Archivdateien oder eine fehlende Archivdatei tut das.
    Die Prüfung macht Veränderungen **sichtbar, verhindert sie aber nicht**: Wer Journal, Anker und Prüfprotokoll auf einem Speicherort gemeinsam und stimmig umschreibt, wird durch Hashes allein nicht gefunden. Nutzen Sie einen zweiten Speicherort auf einem anderen Gerät und den Schutz auf der Speicherseite (siehe 3.1). Mails, die nie archiviert wurden, zeigt die Prüfung nicht.
    [TODO: wer die Ergebnisse liest und was nach einem Fehler geschieht]

    ### 3.3 Datenschutz und Zugriff

    [TODO: wer auf das Archiv und die Speicherorte zugreifen darf; Verschlüsselung; Sicherung der Einstellungen; Passwörter liegen in der Windows-Anmeldeinformationsverwaltung]

    ### 3.4 Software

    [TODO: Betriebssystem, Mailgrove-Version und Update-Regel, Outlook-Version, falls verwendet] Mailgrove ist Open Source; das Archivformat ist dokumentiert.

    ## 4. Betriebsdokumentation

    - **Beginn des GoBD-Modus:** {{enabledAt}} (Aufbewahrungsfrist {{retentionYears}} Jahre). **Zuletzt ausgeschaltet:** {{disabledAt}}.
    - **Laufender Betrieb:** Die geplante Aufgabe archiviert automatisch. [TODO: wer prüft, dass die Läufe gelingen, wie oft]
    - **Fehler:** [TODO: Vorgehen bei fehlgeschlagenen Läufen, nicht erreichbarem Speicher, fehlgeschlagenen Prüfungen]
    - **Wiederherstellung:** `mailgrove restore <Pfad>` baut Einstellungen und Index aus einem Archiv neu auf. [TODO: Test der Wiederherstellung: wann und durch wen]
    - **Wechsel von Speicher oder PC:** [TODO]
    - **Internes Kontrollsystem (IKS):** [TODO: regelmäßige Prüfungen, Vier-Augen-Prinzip, Durchsicht des Prüfprotokolls]

    ## 5. Anlagen

    - [TODO: Organigramm, Rollen und Berechtigungen]
    - [TODO: Verträge mit Dienstleistern, falls der Speicher gehostet wird]
    - Das Prüfprotokoll und ein Export mit Prüfbericht lassen sich jederzeit mit `mailgrove gobd export` erzeugen.
    """;

    public const string ExportReadmeEn = """
    Mailgrove: data export (GoBD "Z3" data handover)

    This folder holds plain files. No program is needed to read them.

      mails\<year>\<sha256>.eml|.msg   The archived mails as stored (IMAP: byte for byte as delivered; Outlook and PST: the .msg or .eml
                                       file Mailgrove created when it archived the mail). The file name is the SHA-256 hash of the file.
      index.csv                        One line per mail: date (UTC), from, to, subject, message-id, sha256, pack, account, file.
                                       UTF-8 with BOM, separator ";", every field in double quotes (a quote inside is doubled), line end CRLF.
      tombstones.csv                   One line per removal from the archive that the journal records: time (UTC), sha256, reason, still-removed, date, from, subject. Same format as index.csv.
      index.xml                        Description of both CSV files (columns, separator, encoding) in the structure of the "Beschreibungsstandard".
                                       The DTD file it names (gdpdu-01-09-2004.dtd) is not part of this export.
      FIELDS.txt                       The fields of audit\audit.jsonl, audit\anchors.jsonl and the journal files.
      SHA256SUMS.txt                   SHA-256 of every other file in this folder ("hash *path"). Check with: sha256sum -c SHA256SUMS.txt
      audit\audit.jsonl                The audit log, one JSON object per line, each with the hash of the previous line.
      audit\anchors.jsonl              The chain anchors (hash of the journal when GoBD mode started).
      journal\                         The journal files of the archive, unchanged copies.
      verification-report.txt          Result of the chain check and of the export.

    To check a mail: the SHA-256 of the file (PowerShell: Get-FileHash -Algorithm SHA256 <file>) must equal the file name.
    To check the whole export: compare every line of SHA256SUMS.txt the same way.
    Mailgrove supports GoBD-compliant archiving. The operator is responsible for compliance and for the procedure documentation. Mailgrove is not certified.
    """;

    public const string ExportReadmeDe = """
    Mailgrove: Datenexport (GoBD „Z3“-Datenüberlassung)

    Dieser Ordner enthält einfache Dateien. Zum Lesen braucht es kein Programm.

      mails\<Jahr>\<sha256>.eml|.msg   Die archivierten Mails, wie gespeichert (IMAP: Byte für Byte wie geliefert; Outlook und PST: die .msg- oder
                                       .eml-Datei, die Mailgrove beim Archivieren erzeugt hat). Der Dateiname ist der SHA-256-Hash der Datei.
      index.csv                        Eine Zeile je Mail: date (UTC), from, to, subject, message-id, sha256, pack, account, file.
                                       UTF-8 mit BOM, Trennzeichen ";", jedes Feld in Anführungszeichen (ein Anführungszeichen darin ist verdoppelt), Zeilenende CRLF.
      tombstones.csv                   Eine Zeile je Entfernung aus dem Archiv, die das Journal festhält: time (UTC), sha256, reason, still-removed, date, from, subject. Gleiches Format wie index.csv.
      index.xml                        Beschreibung beider CSV-Dateien (Spalten, Trennzeichen, Kodierung) in der Struktur des „Beschreibungsstandards“.
                                       Die darin genannte DTD-Datei (gdpdu-01-09-2004.dtd) gehört nicht zu diesem Export.
      FIELDS.txt                       Die Felder von audit\audit.jsonl, audit\anchors.jsonl und der Journaldateien.
      SHA256SUMS.txt                   SHA-256 jeder anderen Datei in diesem Ordner („Hash *Pfad“). Prüfen mit: sha256sum -c SHA256SUMS.txt
      audit\audit.jsonl                Das Prüfprotokoll, ein JSON-Objekt je Zeile, jede mit dem Hash der vorigen Zeile.
      audit\anchors.jsonl              Die Ketten-Anker (Hash des Journals zu Beginn des GoBD-Modus).
      journal\                         Die Journaldateien des Archivs, unveränderte Kopien.
      verification-report.txt          Ergebnis der Kettenprüfung und des Exports.

    Eine Mail prüfen: Der SHA-256 der Datei (PowerShell: Get-FileHash -Algorithm SHA256 <Datei>) muss dem Dateinamen entsprechen.
    Den ganzen Export prüfen: Vergleichen Sie jede Zeile von SHA256SUMS.txt auf dieselbe Weise.
    Mailgrove unterstützt GoBD-konforme Archivierung. Die Verantwortung für die Einhaltung und die Verfahrensdokumentation liegt beim Betreiber. Mailgrove ist nicht zertifiziert.
    """;

    public const string ExportFieldsEn = """
    Mailgrove: fields of the log files in this export

    journal\<yyyy-MM>\<pc>-<yyyyMMddTHHmmssZ>-<nnnn>.jsonl   one JSON object per line, in the order of the UTC stamp in the file name, then the name
      type        "added" (a mail was archived), "located" (the same mail was seen in another folder or account), "tombstoned" (removed from the archive)
      timestamp   time of the entry (UTC, ISO 8601)
      sha256      SHA-256 of the mail file (lower case hex); the mail is mails\<year>\<sha256>.eml|.msg
      envelope    for added and located: accountId, folderPath, source, sourceItemId, format (eml or msg), date (mail date), subject, from, to, cc,
                  messageIdHeader, hasAttachments, size
      packId      the archive file (ZIP) that holds the mail
      reason      for tombstoned: why
      marks       for located, only when the flag or the categories of the mail in Outlook differ from the mail file: flag (none, flagged or complete), text, start, due,
                  completedAt, replyRequested, categories, otherFlags (flags of further copies), seenAt (when they were read). The mail file itself never changes; the last line of
                  an account counts.
      prev        GoBD mode: SHA-256 of the previous journal line (the line as written, UTF-8, without the line end). The first line after the start of
                  GoBD mode carries the hash of the anchor.

    audit\audit.jsonl   one JSON object per line, append only
      seq         running number, starting with 1
      time        UTC, ISO 8601 with milliseconds
      machine     PC name
      user        Windows user
      event       archiveRun, deleteFromSource, export, verification, settingsChange, gobdOn, gobdOff, restore, chainAnchor, tornTail
      details     event specific. settingsChange: changes = list of path, old, new (secrets are never written). gobdOff: reason (optional).
                  tornTail: remnantSha256 and remnantBytes of a cut-off line that was found.
      prev        SHA-256 of the previous line; 64 zeros for the first entry

    audit\anchors.jsonl   one JSON object per line: the chain anchors
      createdAt, machine, user   when and by whom
      upToFile, lines, sha256    the journal up to this file: number of lines and SHA-256 over all lines (each with line end LF)
      files                      per journal file: file, lines, sha256
      chainOk, chainProblems     result of the chain check made just before the anchor
      auditLength, auditLastSha256   number of the last audit entry at that time and the hash of its line
    """;

    public const string ExportFieldsDe = """
    Mailgrove: Felder der Protokolldateien in diesem Export

    journal\<jjjj-MM>\<PC>-<jjjjMMddTHHmmssZ>-<nnnn>.jsonl   ein JSON-Objekt je Zeile, in der Reihenfolge des UTC-Stempels im Dateinamen, dann des Namens
      type        "added" (eine Mail wurde archiviert), "located" (dieselbe Mail wurde in einem anderen Ordner oder Konto gesehen), "tombstoned" (aus dem Archiv entfernt)
      timestamp   Zeit des Eintrags (UTC, ISO 8601)
      sha256      SHA-256 der Mail-Datei (Kleinbuchstaben, hex); die Mail ist mails\<Jahr>\<sha256>.eml|.msg
      envelope    bei added und located: accountId, folderPath, source, sourceItemId, format (eml oder msg), date (Mail-Datum), subject, from, to, cc,
                  messageIdHeader, hasAttachments, size
      packId      die Archivdatei (ZIP), in der die Mail liegt
      reason      bei tombstoned: warum
      marks       bei located, nur wenn Kennzeichnung oder Kategorien der Mail in Outlook von der Mail-Datei abweichen: flag (none, flagged oder complete), text, start, due,
                  completedAt, replyRequested, categories, otherFlags (Kennzeichnungen weiterer Kopien), seenAt (wann sie gelesen wurden). Die Mail-Datei selbst ändert sich nie; die
                  letzte Zeile eines Kontos gilt.
      prev        GoBD-Modus: SHA-256 der vorigen Journalzeile (die Zeile wie geschrieben, UTF-8, ohne Zeilenende). Die erste Zeile nach dem Start des
                  GoBD-Modus trägt den Hash des Ankers.

    audit\audit.jsonl   ein JSON-Objekt je Zeile, nur anhängend
      seq         laufende Nummer, beginnt mit 1
      time        UTC, ISO 8601 mit Millisekunden
      machine     PC-Name
      user        Windows-Benutzer
      event       archiveRun, deleteFromSource, export, verification, settingsChange, gobdOn, gobdOff, restore, chainAnchor, tornTail
      details     je nach Ereignis. settingsChange: changes = Liste aus path, old, new (Geheimnisse werden nie geschrieben). gobdOff: reason (optional).
                  tornTail: remnantSha256 und remnantBytes einer abgebrochenen Zeile, die gefunden wurde.
      prev        SHA-256 der vorigen Zeile; 64 Nullen beim ersten Eintrag

    audit\anchors.jsonl   ein JSON-Objekt je Zeile: die Ketten-Anker
      createdAt, machine, user   wann und von wem
      upToFile, lines, sha256    das Journal bis zu dieser Datei: Zeilenzahl und SHA-256 über alle Zeilen (jede mit Zeilenende LF)
      files                      je Journaldatei: file, lines, sha256
      chainOk, chainProblems     Ergebnis der Kettenprüfung unmittelbar vor dem Anker
      auditLength, auditLastSha256   Nummer des letzten Prüfprotokoll-Eintrags zu dieser Zeit und der Hash seiner Zeile
    """;

    public static string Get(string name, bool german) => (name, german) switch
    {
        ("procedure", false) => ProcedureEn, ("procedure", true) => ProcedureDe,
        ("export-readme", false) => ExportReadmeEn, ("export-readme", true) => ExportReadmeDe,
        ("export-fields", false) => ExportFieldsEn, ("export-fields", true) => ExportFieldsDe,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };
}
