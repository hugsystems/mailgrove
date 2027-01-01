# GoBD mode

> Mailgrove supports GoBD-compliant archiving. The operator is responsible for compliance and for the procedure documentation. **Mailgrove is not certified.** This page describes what the program does and what it does not. It is not legal or tax advice.

GoBD mode is an opt-in switch (Settings › GoBD mode, or `mailgrove gobd on`). It makes changes and removals in the archive **detectable** and **logged**, keeps the store from forgetting a mail before its retention period ends, and prepares the data handover for a tax audit. It does not make the storage physically unchangeable. Whoever has write access to the storage can still change or delete files; Mailgrove then finds out, it does not prevent it.

Old archives stay readable. GoBD mode changes nothing in the archive format that an older version cannot read (see [FORMAT.md](FORMAT.md), section 11).

## What it does

| Measure | What happens |
|---|---|
| **Hash chain in the journal** | Every new journal line carries `prev`, the SHA-256 of the previous line. When GoBD mode starts, a one-time *chain anchor* hashes the whole existing journal. `verify` reports every edited, removed, inserted or reordered line with file and line. |
| **Flags and categories as notes** | The file of an archived mail never changes. When a mail is flagged, completed or gets a category in Outlook afterwards, that is a further journal line (`marks`, [FORMAT.md](FORMAT.md), section 4.2) with the values, the place and the time. It is part of the hash chain like every other line, earlier notes stay, and `gobd export` hands them out with the journal files. They are not in `index.csv`. |
| **Audit log** | `audit.jsonl` on every storage location, append only and chained the same way. It records archive runs, deleting from the source, exports, verifications, settings changes, GoBD on/off, restores, and hiding duplicates or showing them again, each with time, PC name and Windows user. Hiding duplicates or showing them again writes two entries: `dedupStart` stands before the first change, so that a run that was ended in between is not missing, and `dedup` or `dedupUndo` follows at the end. The Runs page shows it under the filter **GoBD log**. Settings changes are logged with the old and new value of everything that changed (rules and excluded folders of accounts, storage locations, checks, GoBD); passwords and credential names are never written. |
| **No internal removal before the period ends** | Mailgrove has **no function to remove mails from the archive**. The store also refuses its own internal "forget" entries (tombstones) before the retention period ends, and says from which day it is possible. This guards against mistakes and bugs. It does not stop someone who deletes files on the storage; the checks then report it. |
| **Read-only attribute** | Finished archive files and journal files get the Windows read-only attribute. A hint, not a protection. |
| **Audit export** | `mailgrove gobd export <folder>` writes the data handover (plain files and CSV). |
| **Procedure documentation** | `mailgrove gobd procedure-doc <file.md>` writes a template filled with your real settings. |

Retention period: 6, 8 or 10 years (default 10), set when you turn the mode on. **How it is counted** (§ 147 Abs. 3 and 4 AO): the period starts at the end of the calendar year of the **mail date**, and a mail is kept until **1 January of (year of the mail date + period + 1)**. A mail from 12 March 2020 with 10 years is kept until 1 January 2031. The mail date is the date in the mail, unless that date lies later than the time of archiving (plus one day of tolerance) or the mail has none; then the time of archiving counts. The lock also covers mails that are archived after GoBD mode was turned off.

| Kind of document (§ 147 AO) | Period | Examples |
|---|---|---|
| Commercial and business letters, received and sent | 6 years | emails that are letters about a business transaction |
| Accounting vouchers (Buchungsbelege) | 8 years | invoices, receipts |
| Books, records, annual accounts | 10 years | ledgers, balance sheets |

**Suspension of expiry** (§ 147 Abs. 3 Satz 5 AO): the period does not end while the tax authority has not finished the audit of a tax year the documents belong to. Mailgrove knows nothing about audits; the operator makes sure that nothing is removed in that case. Mailgrove has one period per archive: choose the longest one that applies to what you archive. The same table is in the procedure documentation template.

The period is not only in `settings.json`: every `gobdOn` entry of a location's audit log records it, and the store uses the **highest** period of the settings and of the log. `config set gobd...` is refused, and a settings save can never shorten the period or clear the start.

### What it does not change

- **Which version of a mail is archived.** Mailgrove archives a mail when it reads it. If the text of an Outlook mail is changed later, the new version is stored as a further mail before Mailgrove deletes it in the mailbox, and both stay in the archive. As long as nothing is deleted in the source, such a change is not noticed.

- **The same mail from two deliveries is stored once.** When a mail reaches a mailbox twice, or two mailboxes, and both copies have the same content, a run stores only the first file. For the second one the journal gets a line with its account, folder and time (none for a copy in the trash of an account that has the mail already). If the second copy was delivered to another address (`X-Original-To`, `Delivered-To`, `X-Envelope-To`), the line names it, also for a copy in the trash, and the copy is deleted in the mailbox only after every required location has the line ([FORMAT.md](FORMAT.md), section 4.3). The line is part of the hash chain. The other delivery headers of the second copy (the route) are not in the archive, and if deleting from the source is on, they are gone with the mail there. This is the same with GoBD mode on and off. What counts as the same content is in [FORMAT.md](FORMAT.md), section 10.1. Without a Message-ID, two mails with the same content in the same folder stay two mails, and from an IMAP server a mail without a Message-ID counts as the same only when it is byte for byte the same. `mailgrove dedup` does not work like that: it only hides a copy that is stored already, its file stays in the archive, and in GoBD mode it refuses to hide a mail before its retention period ends. `gobd export` hands out the mails that are shown; a hidden copy is only a line in `tombstones.csv`.

- **Deleting from the source mailbox.** That stays governed by the retention rules of each account (Settings › Retention) and by the existing safety checks (a mail is deleted in the source only after it is confirmed on every required storage location). GoBD mode adds an audit entry when a run deleted mails from a source. It does not change when mails are deleted there.
- **What you archive.** Mailgrove archives the mailboxes you connect. Which mails are *business records* under the GoBD, and how mail that is not in a mailbox is handled, is for the operator to decide and document.

## Turning it on and off

```
mailgrove gobd on [--years 6|8|10]     asks for the period at a terminal; default 10
mailgrove gobd off [--reason "text"]    the reason is stored in the audit log
mailgrove gobd status [--probe]
```

- **On:** saves the period, writes the chain anchor and a `gobdOn` audit entry on every storage location that already holds an archive. A location without an archive yet is anchored by its first archive run. Turning on cannot be undone for the mails already in the archive: from then on their deletion lock applies.
- **Off:** Turning off only stops the chain and the read-only marking; the lock stays. After `gobd off`, new mails are no longer chained or logged and files are no longer marked read-only. But the lock on every mail that is already in the archive stays until its own period ends, and the retention period can no longer be shortened (it can be extended by turning on again with a longer period). There is no way to unlock earlier: a switch that could do that would make the lock worthless. The `gobdOff` entry (with the reason, if given) stays in the audit log. While the lock is active, the audit log keeps being written (archive runs, checks, settings changes); "off" stops only the chain and the read-only marking. Journal lines written while the mode was off have no `prev`; `verify` notes how many, and a new anchor covers them when you turn it on again.
- The state is in `settings.json` (`gobd`), the key is not written until the mode was used once.

## `verify` and the chain check

`mailgrove verify` (also the check in Settings › Maintenance and the scheduled check) and `gobd status` run the chain check on every reachable storage location through one interface (`IIntegrityCheck`, see `docs/briefs/W4-interfaces.md`). Every finding is a problem and `verify` exits with 1. What it does to deleting from the source depends on the kind:

- **Archive file problems** (a hash that does not match, a missing archive file) pause deleting from the source until a check passes.
- **Chain and audit findings** are reported, but do **not** pause deleting. Why: a chain can break without anyone tampering (a clock that was set back, a power cut in the middle of a write, two PCs writing at once), and a break cannot be repaired afterwards. If it paused deleting, one broken line would lock deleting from the source for good. Deleting from the source depends on the archive files, and those are checked by hash.
- A damaged or unreadable `verify-state.json` pauses deleting too (fail closed), with a line in the log. A missing file does not: nothing has been checked yet, nothing failed.

What it finds, with the position:

- a journal line whose `prev` does not match: a line before it was changed, removed or inserted;
- a journal file inside the anchored range that is missing, changed or added;
- the journal end that the last archive run recorded in the audit log is gone: files were removed from the end;
- a gap, a changed line or a wrong sequence number in `audit.jsonl`;
- a journal line without `prev` after the chain started, while GoBD mode is on;
- the audit log is missing although anchors exist; it holds fewer `chainAnchor` entries than there are anchors; it is shorter than when an anchor was made, or the entry an anchor saw at its end was changed. Each anchor stores the length of the audit log and the hash of its last line, and `verify` compares them.

Notes (no error): journal lines written while GoBD mode was off; a cut-off last line in the audit log (below); an anchor that was made over a chain that already had problems (the anchor stores the result of the chain check that ran first: it seals a break in, it does not repair it).

**Cut-off audit line.** If the last line of `audit.jsonl` has no line end, a write was cut off (crash, power loss). The next write ends that line, chains to the last complete entry and adds a `tornTail` entry with the SHA-256 of the leftover bytes. `verify` reports it as a note. A new journal file gets the time stamp `max(now, newest stamp + 1 s)`, so a clock that was set back never sorts a new file before the one it chains to.

**What it cannot find (limits of the chain check):** someone who rewrites the journal, the anchors and the audit log together, consistently, on a location. Hashes alone cannot show that. That is what storage-side protection and a copy on a second device are for. It cannot show mails that were never archived or what happened before the first anchor. It makes changes visible; it does not prevent them.

## Storage immutability: what the storage can add

Mailgrove writes only normal files and sets the read-only attribute on finished ones. **It cannot enforce immutability, and it does not claim to.** `gobd status --probe` tells you what it can see (local, network or removable; whether the read-only attribute holds on that location). It does **not** see WORM or snapshot settings on a NAS. To get real protection, set it up on the storage and write it into your procedure documentation:

- **Synology (DSM) WriteOnce / immutable shared folder or immutable snapshots.** On a Synology NAS you can protect a shared folder with WriteOnce (on supported volumes and models) or take immutable snapshots with Snapshot Replication, so that files cannot be changed or deleted before a set date. Check the exact feature names and limits for your model and DSM version in the Synology documentation.
- **Snapshots and backups elsewhere** (other NAS, Windows Server Volume Shadow Copy, backup with retention lock): keep at least one copy that the PC and its user cannot write to.
- **Access rights:** the Windows user that runs Mailgrove should have *add* rights on the location, not *modify* or *delete* where the storage allows that split.
- **Several locations:** use at least two, on different devices. Mailgrove keeps each as a complete copy with its own chain.

One writer at a time: the chain assumes that one PC writes to a location at a time. Two PCs archiving into the same location at the same moment can interleave journal files and make the chain check report a break that is not tampering. Give each PC its own location, or archive in turns.

## Audit export (data handover, "Z3")

"Z3" is the name of the data access type in a tax audit where the auditor receives the data on a storage medium for their own analysis (Datenträgerüberlassung, § 147 Abs. 6 AO). The export below is made for that.

```
mailgrove gobd export <folder> [--from YYYY-MM-DD] [--to YYYY-MM-DD]
```

The folder must be new or empty; nothing is ever overwritten. `--from` and `--to` filter by mail date. `index.xml` describes `index.csv` and `tombstones.csv` in the structure of the "Beschreibungsstandard" of the data access, so audit software can read them; the DTD file it names is not part of the export. It writes:

| Path | Content |
|---|---|
| `mails\<year>\<sha256>.eml` or `.msg` | The archived mails as stored. IMAP: byte for byte as the server delivered them. Outlook and PST: the `.msg` or `.eml` file that Mailgrove created when it archived the mail (see "Known limits"). The file name is the SHA-256 of the file. Every mail is hashed again while writing; a mismatch is reported. |
| `index.csv` | One line per mail: `date` (UTC), `from`, `to`, `subject`, `message-id`, `sha256`, `pack`, `account`, `file`. UTF-8 with BOM, separator `;`, every field in double quotes, line end CRLF, so Excel opens it. |
| `tombstones.csv` | One line per removal from the archive that the journal records (time, `sha256`, reason, whether it is still removed, date, sender and subject). Same format as `index.csv`. |
| `index.xml` | Description of the two CSV files: columns, separator, encoding. |
| `FIELDS.txt` | The fields of `audit.jsonl`, `anchors.jsonl` and the journal files. |
| `SHA256SUMS.txt` | SHA-256 of every other file in the folder (`hash *path`); check with `sha256sum -c`. |
| `audit\audit.jsonl`, `audit\anchors.jsonl` | The audit log and the chain anchors, as they are. |
| `journal\` | The journal files, unchanged copies. |
| `verification-report.txt` | The chain check of the location and the result of the export, with problems and the "not certified" notice. |
| `README.txt` | What each part is and how to check a mail by hand. |

Everything is plain files and CSV; no program is needed to read it. The export itself is an audit entry (`export`).

`verification-report.txt` and `auditudit.jsonl` contain the PC name and the Windows user of each recorded action. Keep that in mind before you hand the export on.

## Procedure documentation

```
mailgrove gobd procedure-doc <file.md> [--lang en|de]
```

Writes a Markdown template (English or German, by `--lang` or the program language) with sections for the general description, user documentation, technical system documentation and operation. It is filled in with what Mailgrove knows: sources and their retention rules, storage locations, schedule, retention period, GoBD state, check settings. Everything only the operator can say (company, roles, purpose, legal basis, access rights, storage protection, internal controls) is a `[TODO: ...]` placeholder, and the command tells you how many there are. The template is a starting point. Have the finished document checked by your tax advisor.

## Known limits

Known gaps, not hidden ones. One line each for the later work (B1–B10 of the GoBD review):

- **Original format (Rz. 135):** mails from Outlook and PST are not the original as delivered; `.msg`/`.eml` is created at archiving. The procedure template has a `[TODO]` section on conversion and on keeping the original.
- B1: an audit entry for a location that is offline is skipped, so locations can hold different logs (a queue with a `delayed` mark is planned).
- B2: lock and time stamps rely on the Windows clock; `verify` does not yet report time jumps; the template has no time-sync section yet.
- B3: audit entries and anchors do not carry the Mailgrove version yet.
- B4: `archiveOlderThanDays` and excluded folders are not warned about in `gobd status` or listed in the template.
- B5: the export filters by date only; no `--account`, no note on private or secret content.
- B6: no guide yet for read-only access for the auditor (Z1/Z2).
- B7: `index.csv` lacks cc, direction, folder, archive time, original `Date` header, size and attachment names.
- B8: the export, journal and check use the first storage location only; no `--location` yet.
- B9: there is no `tombstone` audit event yet (no function removes mails).
- B10: template gaps: keeping the procedure documentation itself, change history as table, e-invoices (version 2025).

## Checklist for the operator

1. Turn on GoBD mode **before** you start archiving, if you can; otherwise the anchor protects what is there from then on.
2. Use two or more storage locations, at least one with storage-side protection (WORM or immutable snapshots).
3. Keep `verify` scheduled (Settings › Maintenance) and look at failed checks.
4. Write the procedure documentation (`gobd procedure-doc`) and keep it up to date.
5. Try `gobd export` once into an empty folder and open the result, so that you know it before an audit.
6. Decide and document how business mail outside the mailboxes you connect is archived.

## For developers

- Code: `src/Mailgrove.Engine/Gobd/` (chain, anchors, audit log, check, export, procedure template). Hooks in the store: `IJournalChain` in `Mailgrove.Store` (`PackArchiveStore.WriteJournal`, `TombstoneAsync`, pack and journal rename).
- Tests: `tests/Mailgrove.Engine.Tests/GobdTests.cs`, `tests/Mailgrove.Cli.Tests/GobdCliTests.cs`, `tests/Mailgrove.App.Tests/GobdAppTests.cs`.
- Format: [FORMAT.md](FORMAT.md), section 11.
