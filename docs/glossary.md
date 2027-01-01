# Glossary

One word per thing, in the UI, the CLI, the logs and the docs. The English column is the source; the German column is what the German UI says.

**Address form (German):** *du*, as in the existing product and in the review RV2-A. Instructions use the imperative ("Prüfe den Servernamen", "Füge dein Konto hinzu"), states have no address ("Das Passwort fehlt"). *Sie* is never used. English addresses the user as "you" only where it cannot be avoided.

| English | Deutsch | Meaning and use |
|---|---|---|
| Mailgrove | Mailgrove | The product. Not translated. |
| email, emails | Mail, Mails | A message in the archive. Never "message" in the UI. *E-Mail* is used only in running text where the full word reads better (for example "deine E-Mails"). |
| archive | Archiv | All emails Mailgrove has saved, in one or more storage locations. |
| archive file | Archivdatei | One file of the archive (a ZIP with emails, on disk called a *pack*). The UI says *archive file*, never *pack*. FORMAT.md keeps `pack` for the on-disk names. |
| storage location | Speicherort | A place where a copy of the archive lies: local folder, network share or IMAP server. Not "target", "share" or "destination" in the UI. |
| local folder | Lokaler Ordner | Kind of storage location. |
| network share | Netzwerkfreigabe | Kind of storage location (SMB). A network folder in the wizard is called *Netzwerkordner*. |
| IMAP server | IMAP-Server | Kind of storage location, and the kind of an account. |
| required / optional | Pflicht / Optional | Setting of a storage location. An email counts as safely archived only when it is on all required locations. Deleting from the source needs at least one required location. |
| refill | Nachfüllen | Copy the archive files that a storage location is missing. Button *Refill now* / *Jetzt nachfüllen*. The UI never says "sync". The CLI command is still `sync`. |
| run | Lauf | One pass that archives new emails. *Archive run* / *Archivlauf* when the context needs it. Page *Runs* / *Läufe*. |
| duplicate, hide duplicates | Duplikat, Duplikate ausblenden | The same email stored more than once. *Hidden* / *ausgeblendet*: the copy no longer shows, but its archive file stays and `dedup undo` shows it again. Never "deleted" or "removed". |
| flag, categories | Kennzeichnung, Kategorien | What the user has marked an email with in Outlook, in the words of Outlook. *Follow up* / *Zur Nachverfolgung*, *due* / *fällig*, *completed* / *erledigt*. Together: *marks* in FORMAT.md and the code, never in the UI. |
| scheduled run | Geplanter Lauf | A run started by the Windows task. |
| source | Quelle | Where emails come from (IMAP account, Outlook, PST file). |
| account | Konto | A mailbox that Mailgrove archives. |
| address view / sources view | Adressansicht / Quellenansicht | The two views of the folder tree: one node per e-mail address, or one node per source. Buttons *Addresses* / *Adressen* and *Sources* / *Quellen*. |
| no address | Ohne Adresse | The node of the address view for sources without an address. |
| import | Import | A PST file imported once. It is no account: an entry in the settings (list *Imports*) and a node in the tree; it never runs again by itself. The dialog is *Import PST file* / *PST-Datei importieren*. |
| mailbox in Outlook | Postfach in Outlook | Source type: a mailbox or data file (PST or OST) that is open in Outlook, read through Outlook, ongoing. |
| PST file (source) | PST-Datei | Source type: a PST on disk that does not need to be open in Outlook, ongoing. |
| account group | Kontogruppe | Several accounts with the same address shown as one account in the tree. Nothing is changed in the archive. |
| retention | Aufbewahrung | The rule that deletes archived emails from the source after N days. Off by default. Deleting only happens when the email is confirmed on all required storage locations. |
| delete from source | Aus der Quelle löschen | What retention does. Not "purge". |
| quick search | Schnellsuche | The small global search window (shortcut). |
| search | Suche | The search in the app and the pane in Outlook. |
| checksum check | Prüfsummenprüfung | Checking archive files against their checksum. Button *Check archive now* / *Archiv jetzt prüfen*. The UI says *checksum*, the logs may say *hash*. |
| GoBD log | GoBD-Protokoll | The tamper-evident log of GoBD mode (`audit.jsonl` on disk). Filter *GoBD log* / *GoBD-Protokoll* on the Runs page. Not "audit log" or *Prüfprotokoll* in the UI. |
| email date / mail date | Mail-Datum | The date of the email itself (its date header), from which the retention period is counted. English running text says *email date*, never "received date". |
| password | Passwort | Never *Kennwort*. |
| setup / setup wizard | Einrichtung / Einrichtungsassistent | The first-start wizard. |
| settings | Einstellungen | |
| PST file | PST-Datei | Outlook data file used as a source. |
| classic Outlook | Klassisches Outlook | The desktop Outlook with COM and add-ins. The new Outlook is not supported. |
| add-in | Add-in | The Outlook add-in. |
| pane | Bereich | The Mailgrove pane inside Outlook. |
| incomplete | Unvollständig | An account that is missing required fields or the password. |
| not reachable | Nicht erreichbar | A storage location or server that does not answer. |

## Words the UI does not use

| Avoid | Use |
|---|---|
| pack, shard, replica | archive file, storage location |
| sync, synchronize | refill |
| share (for any location) | storage location (network share only for SMB) |
| message | email |
| audit log, Prüfprotokoll | GoBD log, GoBD-Protokoll |
| Kennwort, Kennungen | Passwort, Anmeldedaten (sign-in details) |
| hash, UIDVALIDITY, journal, cursor, flush, archiveId, store ID | nothing: these belong to the logs and to FORMAT.md |
| "(s)", "(e)" for plural | plural keys with `.One` and `.Other` |
