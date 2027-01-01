# Mailgrove: archive format (version 1)

This document describes exactly what `Mailgrove.Store` writes to a storage location. The archive is readable without the program: archive files (called *packs* on disk) are normal ZIP files, and the journal and manifest are UTF-8 text files with one JSON line per entry.

## 1. Directory layout

```
<location>\
  README.txt                                   Short instructions in the language of the app, written at the first flush
  format.json                                  Format identifier, version, archive ID
  packs\<yyyy>\pack-<yyyyMMdd>-<machine>-<nnnn>.zip
  packs\<yyyy>\pack-....zip.tmp                Unfinished copy (may be deleted)
  journal\<yyyy-MM>\<machine>-<yyyyMMdd'T'HHmmss'Z'>-<nnnn>.jsonl
  journal\<yyyy-MM>\....jsonl.tmp              Unfinished journal file (may be deleted)
  verify\last-verify.json                      Result of the last check
```

- `<machine>`: computer name, reduced to `A-Z a-z 0-9 _ . -` (other characters become `_`).
- `<yyyy>` and `<yyyyMMdd>` in the pack name are the UTC date of the upload. `<nnnn>` counts per machine and day from `0001`.
- Journal name: UTC time of the flush; `<nnnn>` counts up within the same second. The month folder is the UTC month.
- **Pack ID** = file name without `.zip`, for example `pack-20261216-HOSTA-0001`. The path follows from it: `packs\<year from characters 6-9>\<pack ID>.zip`.
- Existing packs and journal files are **never overwritten or changed**. The only exception: `verify\last-verify.json` is replaced at every check.

## 2. format.json

```json
{
  "format": "mailtresor",
  "version": 1,
  "archiveId": "0f6c0a52-0d2b-4a77-9d3c-2f6f5a8a1b11",
  "archiveSetId": "7d1e43c0-5b0f-4c0e-8f55-1c4d2a9b6e20",
  "created": "2026-12-16T10:00:00+00:00"
}
```

| Field | Meaning |
|---|---|
| `format` | Always `mailtresor`. This is the unchanged format identifier of version 1 from before the product was renamed to Mailgrove; it stays so that the format does not change. When reading, `mailgrove` is accepted too; it is never written. |
| `version` | Integer. Version 1 = this document. Software that finds a higher version writes nothing and reports an error. |
| `archiveId` | GUID. Local caches belong to exactly one archive ID. If it differs (the location was replaced), the cache is discarded. |
| `archiveSetId` | GUID, optional (since S1). All copies (storage locations) of the **same** archive carry the same `archiveSetId`, but each copy has its **own** `archiveId`. If the field is missing (older archives), `archiveSetId` = `archiveId`. A single storage location writes `archiveSetId` = `archiveId`. |
| `created` | Time of creation (UTC). |

### 2.1 Several storage locations (since S1)

Every active storage location is a complete, independently readable copy in this format (own packs, own journal, own `format.json`). Decision: **own `archiveId` per copy, shared `archiveSetId`.**

- The `archiveId` ties the local caches (lookup, pack lengths, journal state) to exactly one copy, as before. If it were shared, a replaced or rolled-back location could no longer be told apart from its copy (hardening H1 from FX1).
- The `archiveSetId` says "belongs to the same archive". The software uses it to recognise that a location belongs to the archive. The source mapping (source map, cursor) is bound to the `archiveSetId`, so that switching the preferred reading location resets nothing.
- A new, empty location takes over the `archiveSetId` of the existing archive. If a location already holds an archive with a **different** `archiveSetId`, it is not written to and not mixed with the others (message "contains a different archive").
- The pack files of one copy are byte-identical with those of the others (sealed once locally, then copied to each target). Pack names (`pack-<day>-<machine>-<nnnn>`) are assigned per target and can differ. The journals are independent per copy (same events; `packId` refers to the own copy).

Versioning: extensions that do not disturb older readers (new optional fields) keep `version` 1. Incompatible changes raise `version`; then a new document applies.

## 3. Pack (ZIP)

Standard ZIP (Deflate, ZIP64 where needed), target size 512 MB (sum of the raw emails). Content:

| Entry | Content |
|---|---|
| `<sha256>.eml` or `<sha256>.msg` | The raw email, byte for byte unchanged. `<sha256>` = SHA-256 of the raw bytes, 64 characters, lower-case hex. |
| `manifest.jsonl` | One JSON line per email in the pack (see 3.1). |

An email appears at most once in a pack across the whole archive (dedup by hash). The timestamp of an entry is the email date (fallback: time of archiving).

### 3.1 manifest.jsonl

One JSON object per line, UTF-8, line end `\n`, field names in camelCase. Fields without a value are left out.

| Field | Type | Meaning |
|---|---|---|
| `sha256` | string | Hash of the raw email. |
| `file` | string | File name in the pack (`<sha256>.eml` / `.msg`). |
| `size` | number | Size of the raw email in bytes. |
| `format` | string | `eml` or `msg`. |
| `accountId` | string | Account identifier from the program configuration. |
| `folderPath` | string | Folder, separated by `/` (location at the first archiving). |
| `source` | string | `imap`, `outlookStore` or `pstFile`. |
| `sourceItemId` | string | ID in the source (IMAP `uidvalidity:uid`, Outlook EntryID, PST node). |
| `date` | string | Email date, ISO 8601. |
| `subject` | string | Subject. |
| `from` | string | Sender. |
| `to` | string[] | Recipients. |
| `cc` | string[] | Cc recipients. |
| `messageId` | string | `Message-ID` header, if known. |
| `hasAttachments` | bool | Has attachments. |
| `archivedAt` | string | Time of archiving (UTC, ISO 8601). |

Example (one line, wrapped here):

```json
{"sha256":"9b2f…","file":"9b2f….eml","size":20480,"format":"eml","accountId":"lima-info",
 "folderPath":"Inbox/Invoices","source":"imap","sourceItemId":"1:4711",
 "date":"2026-03-12T10:00:00+00:00","subject":"Invoice March","from":"max@example.org",
 "to":["info@example.org"],"cc":[],"hasAttachments":true,"archivedAt":"2026-12-16T02:00:11+00:00"}
```

## 4. Journal

At most one new file is created per flush. It is written as `*.jsonl.tmp`, flushed to disk and then renamed. Only after that does an email count as permanently archived. One line per event, UTF-8, `\n`.

| Field | Type | Meaning |
|---|---|---|
| `type` | string | `added`: email is new in the archive. `located`: the same email was seen in another folder or account. `tombstoned`: deletion mark. |
| `timestamp` | string | Time of the event (UTC, ISO 8601). For `added`, the time of archiving. |
| `sha256` | string | Hash of the email. |
| `packId` | string | For `added`, the pack ID. For `located`, the pack ID if the email was already in the archive at that time. |
| `envelope` | object | For `added`/`located`: location and header data (see below). |
| `reason` | string | For `tombstoned`: the reason (for example retention, user, or a deduplication, see 4.1). For `located`: only when a deduplication wrote the line (4.1). |
| `marks` | object | Only for `located`, since 1.3.2: flag and categories of the email in this place, see 4.2. Readers that do not know the field ignore it. |
| `prev` | string | Only in GoBD mode (section 11): SHA-256 of the previous journal line. Absent otherwise. Readers that do not know the field ignore it. |

`envelope`: `accountId`, `folderPath`, `source`, `sourceItemId`, `format`, `date`, `subject`, `from`, `to`, `cc`, `messageIdHeader`, `hasAttachments`, `size` (meaning as in 3.1), and since 1.3.2 only in `located` lines `deliveredTo` (4.3).

Rules:

- Order: files by the UTC timestamp in the file name (then by name), lines in file order. Within a file, `added` comes before `located` and `tombstoned`.
- A tombstone changes **no** pack. The email stays in the pack. Whoever wants to show a "tidied" archive hides tombstoned hashes.
- **Reappearing (rule since FX1):** an `added` or `located` for the same hash that comes **after** a `tombstoned` in the order cancels the deletion mark. The email counts as present again, with only the location of that later event (locations from before the tombstone are not restored). A tombstone without a later event stays valid. The running archive run (index) and the rebuild from the journal apply exactly this rule and produce the same index (test `M5_TombstoneThenSeenAgain_LiveIndexAndRebuiltIndexAreIdentical`).
- The mapping hash → pack comes only from the `added` events. It can therefore be rebuilt from the journal at any time. Locally it is cached in `<LocalDataDir>\state\<hash of the location path>\` (`lookup.txt`; plus `packs.txt` with pack length and journal file per pack, and `invalid-packs.txt` with packs that were missing on the reachable location). Deleting this folder does no harm.
- Journal files with unreadable lines are an error (no silent skipping).
- A `located` for a hash that has no `added` before it in the same journal does not count (that location got the place before the pack; see 5.1).

### 4.1 Duplicates (since 1.3.1)

**One email from several sources.** An email whose content is already in the archive under other bytes (Outlook writes other bytes at every export) is not stored again. The journal gets a `located` for the hash that is in the archive, with the account, folder and item id of the new place and without `size`. What counts as the same content is written in section 10.1, *Secondary dedup*.

**Hiding duplicates that are already stored** (`mailgrove dedup --apply`). The format does not change: no pack is touched, only `located` and `tombstoned` lines are added. For a pair of copies the one that was archived first stays (the earliest `timestamp` of its `added` lines, then the smaller hash: the same choice on every PC and in every location), the other one is hidden:

1. `located` lines for the copy that stays, one per place of the duplicate it does not have yet, with `reason` = `dedup:<run>:<hash of the duplicate>`.
2. After these lines are on every required location: a `tombstoned` line for the duplicate, with `reason` = `dedup:<run>:<hash of the copy that stays>`.

`<run>` is `<yyyyMMdd'T'HHmmss'Z'>-<6 hex characters>`. Older software shows the same result, because it applies the rules above and does not look at `reason`. The duplicate stays in its pack, so **no space is freed** and the run can be undone.

**Several PCs.** Each PC has its own lock, so two of them can hide duplicates at the same time, also copies under each other. After its last step a deduplication reads the journal of every location once more, and so does the start of the next one. An email that no visible copy stands for gets `located` lines for its places again (`reason` = `dedup-undo:<run>:<its hash>`); in a circle of copies that is the one that was archived first. A place that got stuck at a hidden copy is added to the visible one. A process that is ended before that leaves the local file `dedup-unsettled`, and the next archive run does it. A tombstone with another `reason` was set on purpose and stays.

**A damaged copy.** When the copy that stays is damaged, the hidden one usually is not. `verify` names it and the run to undo; `index rebuild` shows it in place of the damaged one.

**Undo** (`mailgrove dedup undo <run>`). First a `located` line for every place the hidden copy had, which cancels its tombstone (`reason` = `dedup-undo:<run>:<its hash>`). Then, in one journal file, a `tombstoned` and right after it `located` lines for the other copy, without the places it got from that run. Between the two steps an email is shown twice, never not at all. While the retention of GoBD mode forbids the second step, that copy stays in both places.

### 4.2 Flags and categories (since 1.3.2)

The file of an email is stored once and never changes. When the user flags the email in Outlook, completes it or gives it categories afterwards, that is a **note in the journal**: a `located` line with the field `marks`. The line is written only when these marks are known neither from the file nor from the last note.

```json
{"type":"located","timestamp":"2027-01-10T18:00:03+00:00","sha256":"9b2f…","packId":"pack-20261216-HOSTA-0001",
 "envelope":{"accountId":"office","folderPath":"Inbox/Invoices","source":"outlookStore","sourceItemId":"0000…21","format":"msg","date":"2026-12-12T10:00:00+00:00","subject":"Invoice December","from":"max@example.org","to":["info@example.org"],"cc":[],"hasAttachments":true},
 "marks":{"categories":["Customer","To pay"],"flag":"flagged","text":"Follow up","start":"2027-01-14","due":"2027-01-15","replyRequested":true,"seenAt":"2027-01-10T18:00:02+00:00"}}
```

| Field of `marks` | Meaning |
|---|---|
| `categories` | The categories as they are written in Outlook. Empty: none. |
| `flag` | `none`, `flagged` or `complete`. Readers must accept other words (as *not known*). |
| `text` | Text of the flag. |
| `start`, `due` | Day `yyyy-MM-dd` in the calendar of the user. With a time when Outlook holds one; then with `Z` when it is UTC. |
| `completedAt` | When it was completed (UTC, ISO 8601). |
| `replyRequested` | `true`: Outlook has set *reply requested* together with the flag, or the sender had asked for it. Nobody can tell, so it is kept. |
| `otherFlags` | Only when copies of the email in one account have different flags: the further ones, each with `flag`, `text`, `start`, `due`, `completedAt` and `replyRequested` (and an empty `categories`). |
| `seenAt` | When the marks were read in Outlook (UTC). Where they were read stands in the `envelope` of the line: account, folder, item. |

Rules:

- **The last note of an account counts** (by `seenAt`, for all its folders). An account without a note has the marks that are in the file. A note without any marks says that they were taken away. Earlier notes stay in the journal as the history. A new note always has a later `seenAt` than the ones before.
- **Several copies in one account:** when the same email is there more than once, in one folder or in several, a note holds the marks of all copies together: all categories, and every flag (`otherFlags`). Marks are only added then, because nobody can tell one that was taken away from one that only the other copy has. So a mark that is taken away from one of several copies is still shown: one too many rather than one too few. An email that was only moved is no second copy, also when it got a new id: Outlook no longer knows the old one. What Mailgrove has deleted itself counts as a copy. When Outlook cannot say, there is another copy.
- A `tombstoned` line ends the notes of the email like its places; notes after it count again.
- **What is shown:** the marks of all accounts together, in the same way. An unmarked copy takes nothing away.
- **Deduplication** (4.1): the places move to the copy that stays, and in every account it gets the marks of both copies together. These lines have the `reason` `dedup:<run>:<hash of the duplicate>`, and an undo takes them back. A note that was written for such a place afterwards goes back with the place.
- **Several locations** (5.1): notes are events without a pack. A location that was away, is new or was replaced gets the last note of every place, with the time it was written.
- **Before an email is deleted in the source**, the journals of all required locations are read. If one of them lacks the marks the email has now, they are noted first, and nothing is deleted until every required location has taken the line. An IMAP server as a location holds emails and no journal, so it has no notes.
- **Older versions** read the line as a further place of the email, which it is. The archive stays readable for them, `version` stays 1. Checked with 1.3.0 and 1.3.1: rebuilding the index, searching and checking the archive give the same emails and places. They do not show the notes. A `dedup` or `dedup undo` with 1.3.1 on such an archive moves the places without their notes: these stay in the journal, but they no longer count for the copy that is shown.

### 4.3 Where a copy was delivered to (since 1.3.2)

The same email can reach a mailbox twice, or two mailboxes, at two addresses. Its content is the same, so only the first file is stored (4.1, 10.1). The servers write the address into the headers `X-Original-To`, `Delivered-To` and `X-Envelope-To`, and for the copy that is not stored these headers would be lost. So its `located` line names them: the field `deliveredTo` in the `envelope`, a list of texts.

```json
{"type":"located","timestamp":"2027-01-10T18:00:03+00:00","sha256":"9b2f…","packId":"pack-20261216-HOSTA-0001",
 "envelope":{"accountId":"office","folderPath":"Inbox/Orders","source":"imap","sourceItemId":"7:21","format":"eml","date":"2026-12-12T10:00:00+00:00","subject":"Order 4711","from":"max@example.org","to":["orders@example.org"],"cc":[],"hasAttachments":false,"deliveredTo":["sales@example.org"]}}
```

- **Only what the stored file does not say.** An address that stands in one of the three headers of the stored file is left out (the case of the letters does not matter). Without such an address the field is not there.
- **Values:** every header and every address in it counts by itself, each address once. A value that is not a clean list of addresses is kept as it is written, without control characters. At most 100 addresses per email and 500 characters each. In a `.msg` the headers are read from `0x007D`; those of an attached email do not count.
- **They add up.** Further lines about the same place add addresses and take none away. A `tombstoned` line ends them like the places.
- **When a line is written:** always with the line of a new place. For a place that is known, and for a copy in the trash of an account that has the email already (for which there is no line otherwise), only when no line of this account names the address yet. So a run that meets the same copies again writes nothing.
- **Before a copy is deleted in the source**, every required location must have taken the line. In Outlook the emails are read again right before, and then the journals of all required locations are asked, as for the notes in 4.2. An IMAP server as a location holds emails and no journal, so it has no such lines.
- **Deduplication** (4.1): with a place the addresses noted for it move to the copy that stays, and those in the file of the hidden copy. These lines have the `reason` `dedup:<run>:<hash of the duplicate>`, and an undo takes them back. What was noted for such a place afterwards goes back with the place.
- **Several locations** (5.1): a location that was away, is new or was replaced gets every address of every place, and for one that a deduplication has moved a line for every hidden copy it came from.
- **Search:** the local index finds an email by these addresses and by those in the headers of its file, like a recipient (see [cli.md](cli.md), *Search syntax*).
- **Copies that an earlier version has met** have a line without the address. In Outlook it is added when the copy is read again before it is deleted. In an IMAP mailbox a copy that is known is not read again, so its address is not noted later.
- **Older versions** ignore the field. Checked with 1.3.0 and 1.3.1: rebuilding the index, searching and checking the archive work as before. A `dedup` or `dedup undo` with 1.3.1 on such an archive moves the places without it: the lines stay in the journal, but they no longer count for the copy that is shown.

## 5. Writing and durability

1. `PutAsync`: the raw bytes are hashed while streaming and stored locally under `<LocalDataDir>\staging\open\` (large emails through a temporary `.part` file). If the hash is already known (locally, in the cache or from the journal of the location), only a `located` event is queued.
2. Sealing (when the target size is reached or at `FlushAsync`): `staging\sealed\<id>.zip` with the emails plus `manifest.jsonl`.
3. `FlushAsync`: copy to `packs\<year>\<pack ID>.zip.tmp`, read-back check (every entry is hashed again, manifest and entries must match), atomic rename (never overwrites). Then the journal (`tmp` + rename). Only then is `IsDurableAsync` = `true` and the local staging deleted.
4. Location unreachable or error while copying: staging stays, `LastFlushError` holds the reason, the next flush tries again. Leftovers are at most `*.tmp` files. If the run stops between the pack rename and the journal, the next flush does not upload the existing pack again and only writes the journal.
5. Packs that are on the location but in no journal (stop before step 3, journal) are reported by `VerifyAsync` as a hint.
6. **Outlook: every email is read before it is deleted (since 1.3.2).** It can have been changed since it was archived, also in the same folder and under the same id, and it can have come back to a folder in which an older content was archived. So it is exported once more and compared with the archived copy (10.1). With other content it is stored as a further email first; other marks and another address it was delivered to are noted (4.2, 4.3). It stays in the mailbox when it cannot be read, when it or the archived copy cannot be compared, and when Outlook has saved or moved it since it was read (time of the last change, size, subject, flag, categories and folder, looked at once more right before each deletion). An email that was saved less than two seconds before it was read stays too: the next change could have the same time.

   The mailbox is listed to its end first, and nothing is deleted while it is listed. Then 25 emails at a time are read, stored or noted, confirmed and deleted, so a run that is stopped keeps what it has done. An email that a required location does not confirm stays, and the pass goes on with the others. A batch of which nothing is confirmed is not read, and when nothing at all is confirmed for two minutes, the pass stops. When deleting fails or is stopped, Outlook is asked which emails of the batch are still in their folder; only the others count as deleted.

   Before every deletion batch in the source mailbox (since FX1): `VerifyDurableOnShareAsync` checks against the location itself, not against the local cache: location reachable, `format.json` carries the same `archiveId` as the cache, the pack file exists with the length recorded at upload, the journal file that announced the pack exists. Only confirmed hashes are deleted. If a pack or journal is missing or damaged on a reachable location (rollback, restore), Mailgrove looks again after a short pause. Only if the second look and the folder listing say the same, the pack is discarded locally (`invalid-packs.txt`, the name is never assigned again) and the email is stored again at the next put. The flush always checks reachability of the location, even when it uploads nothing.
   - **A location that disappears is an outage, never a new archive.** Once a run has seen or created an archive at a location, it checks before every pack and every journal file that `format.json` is still there with the same `archiveId`. If not (folder renamed, share gone, another or an empty folder in its place), nothing is written, nothing is confirmed and nothing is deleted; the staging keeps the data. Folders are created one level at a time below the location, so the location itself is never created again. The next run does not create the missing folder of a known archive either. An existing empty folder at the start of a run is a deliberate new start: it gets a new archive. A folder with packs or journal files but without `format.json` is not empty: that is an error, nothing is written and the local cache stays.
   - **Replaced or restored archive.** Journal files are never deleted. If one that was read before is gone (the location was restored from an older state), the packs it announced no longer count. At the start of each run the source map is compared with what the store knows from the journals (no access to the location per email). An email counts as missing only if every journal file that is there was read to its end in this run. If a file is locked, cut off or damaged, or a location is offline, the state is unknown: nothing is forgotten and nothing is read again, and the next run compares again. Emails that no location holds any more are forgotten and the source is read again from the start; what the archive still holds is not read again. That run deletes nothing in the source and reports the number. The search index is not emptied, because the old archive may come back; `archive-changed.json` in the local data folder keeps the notice until the index is rebuilt.
7. Several storage locations (since S1): sealing happens once locally; the pack is copied to every active location and read back there (step 3 per target). The local staging (`sealed\<id>.zip` and the event batches in `pending-batches\`) stays until **all required targets** have confirmed (marker per target `<id>.done.<target>`); then it is cleaned up. An unreachable target gets the pack at the next run. Targets that are added after the cleanup or were missing for a while (optional targets) are refilled from a target that has the packs (copy pack, read back, write journal events from the `manifest.jsonl`).
8. Durable for deleting in the source: an email counts as durable only if `VerifyDurableOnShareAsync` confirms it on **all required targets**. Optional targets do not count. With no active required target nothing is durable and deleting is blocked. Reading (opening, index rebuild) uses the first reachable target; local folders come before network targets.

### 5.1 Journal events without a pack on several locations (since 1.3.1)

`located` and `tombstoned` events wait in `staging\pending-batches\` (one file per flush or per step of a deduplication; a deduplication writes its file completely or not at all). The files are written in the order of their names; a new name is always later than the last one, also when the clock was set back. A batch is deleted when all required locations have it.

A location that was away at that time (optional, or switched off), and one that got packs from another location (new, replaced, refilled: a pack brings only its `added` events), lacks events. It then shows a hidden duplicate again, or lacks a place. Nothing is lost by that, but the locations differ. So:

- Local marks say which location is behind: `staging\released-batch.txt` (the newest batch that was deleted), `state\<location>\delivered-batch.txt` (the newest one this location took), `state\<location>\events-missing.txt` (it got packs, or journal files disappeared from it). Deleting them does no harm.
- After the packs, a flush brings a location that is behind to the state of one that has everything, by appending the lines it lacks: first places and emails that are shown again, then tombstones. `storage refill` does it always. Per email it compares what each journal says in the end, not the lines one by one.
- A duplicate is hidden on a location only when the copy that stays is there. Until then the location stays behind.
- An email with a newer event on the location that is behind stays visible.
- Reading (index rebuild, search) prefers a location that is not behind.

## 6. verify\last-verify.json

```json
{ "timestamp": "…", "machine": "HOSTA", "deep": true, "packsChecked": 5, "messagesChecked": 10000, "ok": true, "problems": [] }
```

Shallow check: packs from the journal exist, the ZIP directory is readable, `manifest.jsonl` exists, all emails expected by the journal are there as entries. Deep check in addition: every entry is hashed and compared with its file name, `manifest.jsonl` is reconciled with the entries.

## 7. Recovery without the program

**A single email in Explorer:** double-click the pack ZIP, open `manifest.jsonl` in an editor, search for subject or sender; the line contains `file`. Copy this file out of the ZIP and open it in Outlook/Thunderbird (`.eml`) or in Outlook (`.msg`).

**Extract all emails of a pack (PowerShell):**

```powershell
Expand-Archive -Path '\\nas\archive\mailgrove\packs\2026\pack-20261216-HOSTA-0001.zip' -DestinationPath 'C:\Temp\mails'
```

**Search the whole archive for a subject (reads only the manifests, extracts nothing):**

```powershell
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = '\\nas\archive\mailgrove\packs'
$term = 'Invoice March'
Get-ChildItem $root -Recurse -Filter *.zip | ForEach-Object {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($_.FullName)
    try {
        $e = $zip.GetEntry('manifest.jsonl')
        $r = New-Object System.IO.StreamReader($e.Open(), [Text.Encoding]::UTF8)
        while (($line = $r.ReadLine()) -ne $null) {
            if ($line -like "*$term*") {
                $m = $line | ConvertFrom-Json
                [pscustomobject]@{ Pack = $_.Name; File = $m.file; Date = $m.date; Subject = $m.subject; From = $m.from; Folder = $m.folderPath }
            }
        }
        $r.Dispose()
    } finally { $zip.Dispose() }
}
```

**Get a found email out of a pack:**

```powershell
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead('\\nas\archive\mailgrove\packs\2026\pack-20261216-HOSTA-0001.zip')
$e = $zip.GetEntry('<sha256>.eml')
[System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, 'C:\Temp\mail.eml', $true)
$zip.Dispose()
```

**Check integrity:** `(Get-FileHash -Algorithm SHA256 C:\Temp\mail.eml).Hash` must equal (in lower case) the file name before `.eml`.

**Restore the folder structure of the source:** every line in `manifest.jsonl` (first location) and every `located` event in the journal (further locations) holds `accountId` and `folderPath`.

## 8. Refilling a storage location (since S2)

`Mailgrove.Agent.exe sync` does not change the format. For every pack that a target is missing (at least one email of the source pack is not in the target's journal), the procedure from section 5 applies: copy the pack as `.zip.tmp`, read it back completely (all hashes), rename atomically with `File.Move`, then write **immediately** a journal file of its own with the `Added` events of exactly this pack. Pack IDs are per target. A pack is copied as a whole, so it may contain emails that the target already has from another pack (a duplicate at pack level, not in the email count). A target whose `archiveSetId` differs from that of the archive is never written to. On cancel at most one `.tmp` file stays behind, which the command removes itself. No pack is created without a journal entry, except when the process is killed between the rename and the journal file (then `verify` reports the pack as "not listed in the journal").

## 9. IMAP server as a storage location (since A3)

An IMAP server (for example the mail server of a Synology) can serve as an **additional** storage location. It is not a pack target but a **mirror**: the emails lie there as they came from the IMAP account, readable in any mail program, without Mailgrove and without SMB. The archive format from sections 1 to 8 does not change.

**Rules**

- There is **no IMAP-only archive.** At least one local folder or network share stays necessary as a required target. Reason: the format, the index rebuild and recovery without the program need the packs and the journal. `StorageValidation.ValidateSet` checks this when saving; `RealBackend.CreateStore` and `ReplicatedArchiveStore` refuse an archive without a pack target.
- An IMAP target is **never read from**: not for opening, not for the index, not as a source for `sync`. Reading uses the first reachable pack target.
- Like the other targets, an IMAP target is **required** or **optional**. A required IMAP target must have confirmed an email before it may be deleted in the source (section 5, point 8); an optional one blocks nothing. Deleting in the source stays blocked if no pack target is required, even if an IMAP target is required.
- Mailgrove deletes nothing on the server except a copy of its own that it has just written and that did not match when read back.

### 9.1 Settings (`settings.json`, `storages[]`)

`kind` = `imap`. In addition to `id`, `displayName`, `required`, `enabled`:

| Field | Meaning |
|---|---|
| `imapHost` | Server name or address, without `imap://`, port and path. |
| `imapPort` | Default 993. With `imapSsl`, 993 means TLS from the start (implicit), any other port STARTTLS. |
| `imapSsl` | Default `true`. `false` = unencrypted, only for a trusted test server. |
| `imapUser` | Sign-in name; empty = the user stored with the credential entry. |
| `credentialTarget` | **Required.** Entry in the Windows credential store (user and password). The password is never in `settings.json`. |
| `imapBaseFolder` | Top folder on the server, default `Mailgrove`; can be nested with `/` (`Archive/Mailgrove`). |
| `path` | Display text only, `imap://user@host:993/Mailgrove` (built from the fields, `StorageTarget.CreateImap`). |

Older settings files without these fields stay readable unchanged.

### 9.2 Folder scheme

```
<base folder>/<account name>/<original folder>
```

- `<account name>` is the display name of the account from the settings (`accounts[].displayName`); without an entry, the account ID.
- `<original folder>` is the `folderPath` from manifest and journal (location, separated by `/`). Every location of an email (`added` and `located`) results in a copy in the matching folder: an email in two folders lies twice on the server.
- Missing folders are created (and subscribed). MailKit handles separators and modified UTF-7 names. For the names themselves: `/`, `\`, `*`, `%` and control characters in a name become `_`, and so does the server's separator (on servers with `.` as separator, `a.b` becomes the folder `a_b`); an empty name becomes `_`.
- Example: `Mailgrove/Office Mueller/Projects/Roof`.

### 9.3 The copy on the server

For every email the following is sent with `APPEND`:

1. the **raw bytes of the original, unchanged**, preceded by exactly **one** additional header line `X-Mailgrove-Sha256: <hash>\r\n`;
2. `INTERNALDATE` = email date (fallback: none), flag `\Seen`.

**The hash stays that of the original.** The header line is added only to the copy on the server. Pack, manifest, journal, index and all file names still use the SHA-256 of the raw bytes without this line. To check the copy, cut off the first line and hash the rest. The line is always first; if the original already has a header of the same name, it stays in the copy as part of the original. The line makes matching and dedup possible without local state (search for the header).

The raw bytes go out over a narrow IMAP connection of their own (`APPEND` with a literal), because MailKit would serialize an email again when writing. Everything else (folders, reading back, checking) goes through MailKit.

**.msg emails (Outlook)** are not stored as .msg on the server, because an IMAP server stores RFC 5322. For the IMAP copy they are converted to MIME:

1. **Conversion** (normal case, header `X-Mailgrove-Conversion: msgreader`): MsgReader reads sender, recipients (To, Cc), subject, date, message ID, text, HTML and attachments; MimeKit writes a normal email from them. Inline images keep their Content-ID, attached emails become `message/rfc822`. The .msg itself is not attached: the IMAP copy is a readable view, the lossless original is in the pack.
2. **Fallback** (when MsgReader cannot read the file or finds nothing in it, `X-Mailgrove-Conversion: wrapper`): an email with a short note and the **original .msg as an attachment** (`<hash>.msg`, `application/vnd.ms-outlook`). The note names the hash and says that the original is in the pack archive.

Both carry `X-Mailgrove-Original-Format: msg`. For the same input and the same library version the conversion is **byte-identical** (fixed MIME boundaries, fixed substitute date 1970-01-01 if the .msg has no date), so that a copy that was already written is recognised after the local state is lost. The `X-Mailgrove-Sha256` header also names the hash of the **.msg** here; the read-back check compares the hash of the converted bytes that were sent.

### 9.4 Procedure, read-back check, local state

After every `FlushAsync` of the pack targets and at `sync`: the journal of the first readable pack target names, with `added` and `located`, which (hash, account, folder) must be on the IMAP target (`tombstoned` changes nothing; nothing is ever deleted on the server). The `located` lines of a deduplication ask for nothing new where the server already is to hold the hidden copy: the same email is there. So after a deduplication the server keeps both copies, each in its own folder, and nothing is uploaded again; the server does not get smaller. A place that a later run finds is delivered like any other. What is missing is sent in order by folder and, within a folder, by date.

An email counts as durable for this target only when:

1. `APPEND` succeeded and the UID is known (`APPENDUID` through UIDPLUS, otherwise a search for `X-Mailgrove-Sha256`);
2. the email was **read back**: first line = `X-Mailgrove-Sha256` with the expected hash, and the hash of the bytes after it matches what was sent. If a server stores line ends only as CRLF, the content counts as equal with the same hash after normalizing line ends (recorded as `norm`);
3. only then is the entry in the local state written. If the copy does not match, it is removed again (only this one, by `UID EXPUNGE`), the email counts as not transferred, `sync` reports the error and tries again at the next run.

**Local state** per IMAP target: `<LocalDataDir>\imap\<id>-<key>\map.jsonl`, one JSON line per confirmed copy (append only, never rewritten; deletions as a line of their own with `gone`):

| Field | Meaning |
|---|---|
| `sha` | Hash of the original. |
| `folder` | Logical folder (`base/account/folder`, separated by `/`). |
| `validity`, `uid` | `UIDVALIDITY` and UID on the server. |
| `sent` | Only if the bytes after the header are not the original (.msg): hash of the bytes sent. |
| `conv` | `msgreader` or `wrapper` for .msg. |
| `norm` | `true` if the server stores only CRLF (then comparison is done that way). |
| `at` | Time of the confirmed read-back check (UTC). |

The folder is a cache. If it is lost, Mailgrove writes nothing twice: if a target folder holds more emails than the state knows, or after a connection drop, it first searches for `X-Mailgrove-Sha256`, checks the find as above and adopts it. A cancel or crash loses at most the email that is being transferred.

### 9.5 `sync`, `verify`, copy state

- **`sync`** refills the IMAP target like a pack target: resumable (every email is confirmed on its own), cancellable (output "copied", exit 130), `--dry-run` shows the number per folder. After connection errors it retries with a new connection; sign-in, certificate and settings errors end the run for this target at once with a plain message. After 10 errors in a row it stops. An unreachable target lets the flush succeed (the pack targets have the data), is reported as a warning and skipped for 5 minutes at the flush; `sync` always tries.
- **`verify`** checks every stored mapping on the server: folder there, same `UIDVALIDITY`, UID there, header with the hash. The content is hashed **for all emails with `--deep`**, otherwise for the emails of the last 7 days plus a random sample of 2 %. If an email is missing or does not match, that is a problem; the mapping is discarded and the next `sync` writes it again. Emails that the journal names and that the target is missing are reported too.
- **Copy state / display:** for IMAP targets, "archive files" counts **email copies** (an email in two folders is two), "emails" counts the distinct emails. `verify` shows "folders, emails" per IMAP target instead of "archive files, emails". Free space is not shown for IMAP (the server reports no folder).
- **Durable for deleting in the source:** in addition to section 5, point 8, every required IMAP target must confirm the email **now** on the server (folder, `UIDVALIDITY`, UID and header, without a download); an unreachable server confirms nothing.

## 10. Configuration backup (since RC1)

The archive alone brings back every email, but not the setup: accounts, schedule, retention and storage locations live in `settings.json` on the PC. So that a lost PC can be restored from the archive, Mailgrove keeps a copy of the settings **on every pack target** (local folder and network share, never on an IMAP mirror). The archive format from sections 1 to 8 does not change (`version` stays 1); older software ignores the `config\` folder.

```
<location>\
  config\
    settings.json                              Current settings
    settings-<yyyyMMdd'T'HHmmssfff'Z'>.json    The last 10 versions (UTC time of the write)
    state\<sourceId>.json                      Cursor hint per source
```

- **`settings.json`** is the same JSON as the local `settings.json` (camelCase, version 2, migrated on reading like the local file). It holds **no secrets**: passwords live only in the Windows Credential Manager, the file names the credential targets (`credentialTarget`, for example `Mailgrove/a1`). Nothing in `config\` is ever needed to read the archive.
- **When it is written:** after every successful save of the settings (app, agent, wizard) and at the end of every archive run (the first run creates the archive, so the first backup can only happen then). The file is written atomically (temp file, then replace). A save that changes nothing writes nothing and creates no new version. Only locations that already hold an archive (`format.json` exists) are written; an empty folder is never turned into "foreign files". A location that is unreachable is skipped; the next save or run tries again.
- **Versions:** each change creates `settings-<time>.json`; older ones beyond the 10 newest are deleted. If `settings.json` cannot be read, the restore tries the versions from new to old.
- **`state\<sourceId>.json`** (written after every run): `{ "sourceId", "savedAt", "archiveId", "cursor": { "accountId", "state" } }`. `cursor.state` is the opaque cursor of the source; for IMAP it holds the UIDVALIDITY and the last UID per folder. It is a hint for a faster continuation and **never required**: without it the first run after a restore reads the source completely, and the content hash plus the secondary dedup (see below) make sure nothing is stored twice. A restore does not adopt the hints.
- **Reading:** `restore <path>` and the wizard step *Restore an existing archive* read `format.json`, the journal (account, folder and source kind of every email, the same events as the index rebuild) and `config\settings.json`. Without `config\` (an archive from before this section) the accounts are created from the journal: id, name (= id), source kind. Server details and passwords are then added by the user; such accounts start switched off.

- **Trash (since 1.2.1):** the account setting `includeTrash` in `settings.json` (default `true`; a file without the field, e.g. from 1.2.0, counts as `true`) makes the run also read the IMAP trash folder (SPECIAL-USE `\Trash` or a well-known name) or the Outlook "Deleted Items" folder, with the folders below. The archive format and the cursor format do not change: the IMAP cursor simply gets an entry for the trash folder (UIDVALIDITY and last UID, like any folder) the first time it is read. A mail from the trash is stored only if neither its hash nor its Message-ID fingerprint (secondary dedup) is known; otherwise it is skipped completely (no extra location, no duplicate count). The delete pass never reads the trash, so nothing in the trash is ever deleted or moved. Spam / Junk is not special: it is a normal folder.
- **Outlook cursor (since 1.2.3):** the cursor `state` of an Outlook account is a flat JSON map `{ key: UTC ticks }`. `"<folder>"` is the high-water mark of the folder (the last received date). `"<folder>\u0001<EntryID>"` is a mail handled exactly at that mark. New in 1.2.3: `"<folder>\u0002undated\u0002<EntryID>"` (value = the date the mail was archived with) marks an item that has **no receive date** (typical for old PST imports of sent mail). Such items are archived once, with their sent date (`SentOn`, else `CreationTime`) as the email date, and are not exported again because of this key. These keys never move the folder mark and are kept until the folder is read again from scratch. Drafts (a mail with `Sent = false` and no date) are not archived and get no key. A cursor from 1.2.2 has no such keys and stays valid: the first run with 1.2.3 archives the undated items once. Software before 1.2.3 ignores the new keys. The archive format itself does not change.
- **Outlook cursor, retry of skipped items (since 1.2.6):** the high-water mark moves past an item the cursor could not read (counted as "could not be read"), so it would never be read again. The cursor therefore remembers it by EntryID in the same flat map: `"<folder>\u0002retry\u0002<EntryID>"` = order × 1,000,000 + reason number × 10 + failed retries so far. The order rises with every new entry; at most 5,000 entries per folder are kept, the oldest is dropped first and named in the run notice. `"\u0002reason\u0002<text>"` = reason number stores each reason once (`ExceptionType: message`, no mail content; number 0 = no reason). A date that could not be read is such an error too; only a property that does not exist, or the year 4501, means "no receive date".
  - **When:** the remembered items are read again by EntryID after the new mail of all folders, once per run, starting with the run after the skip. The normal pass over a folder can read one earlier. When Outlook does not answer for an item or goes away while the item is read or exported, the run ends at that point (or goes on in a new session if Outlook is running again), and this counts as a failed retry, at most once per item and run. After 5 failed retries an item is not read again but stays in the list and in the notice with its reason.
  - **Unusable receive date:** an item whose receive date is there but cannot be used (for example the year 1601) is found neither by the mark nor by the search for items without a date. It gets a retry key with the reason `The receive date is not usable` and is archived in the same run with the date of an undated item (`SentOn`, else `CreationTime`) and an `undated` key.
  - **The mark does not move:** the retry never raises the mark of a folder, because mail with an older date may have arrived since the pass over it. An item it archives whose date is after the mark is noted as `"<folder>\u0002done\u0002<EntryID>"` = receive date (UTC ticks) and skipped by the pass over the folder. The key is dropped when the mark is past that date (not yet when it is equal). An item exactly at the mark gets the normal `\u0001` key.
  - **Already archived:** an item in the minute of the mark is read again in every run, so an item that was archived long ago can get on the list. The engine looks up every item of the list in the source map by its EntryID (in any folder) and asks the archive whether it really holds that hash. If so, the item leaves the list without being exported again and is not counted as a duplicate.
  - **When an entry goes:** the item was archived (by the retry or by a normal pass), it no longer exists under its EntryID, it is a draft or of a class that is not archived, or the limit per folder drops it. "No longer exists" needs an unambiguous error (`0x8004010F`, `0x8004010A`) from a store that still answers; it is reported once. An item moved to another folder with the same EntryID is archived under the folder it is in now; in an excluded folder or the trash it stays in the list. A move that gives the item a new EntryID cannot be told from a deletion, and the notice says so.
  - **Not part of this:** an item whose EntryID cannot be read is only counted. An item that is not on the list and whose `.msg` export fails is retried by the engine's quarantine (the cursor does not move past it, `quarantine.jsonl` after 3 failed runs). For an item on the list a failed export is a failed retry: it does not hold the cursor back and does not go into the quarantine. An error after the export (for example a full disk) does hold the cursor back.
  - **Other versions:** cursors of 1.2.5 and older have none of these keys and load as before; older versions ignore the keys (1.2.5 archives an item with a `done` key once more). The cursor is also saved when a run ends early and only the cursor changed.
- **Counts (local only):** `sourcemap\<accountId>.db` gets a table `gone` (items Mailgrove deleted or moved itself). The settings, the status bar and `mailgrove status` read it read-only to show "emails in the archive / in the mailbox / duplicates". Not part of the archive.

### 10.1 After a restore

- The index is rebuilt from the journal; the archive is searchable while the accounts are still incomplete.
- **Deleting from the sources is paused:** the local file `delete-paused.json` blocks all deleting from the sources until the user turns it back on (after reviewing the retention and one normal run). A restored PC has no cursors and no source map and must never delete because of that.
- **Secondary dedup:** an item whose hash is unknown may still be an email the archive holds, because its bytes differ from export to export. Mailgrove looks for candidates (the same Message-ID in the search index, from any account; without a Message-ID the same second and subject; and the keys in `dedup.db`) and compares the **content** of each one. If it is the same, the run records another location for the stored email instead of a second copy. If anything differs, or one of the two cannot be read completely, both are stored.
  - **What must be the same.** `.eml`: Message-ID, date, sender (From, Sender, Reply-To), all recipients (To, Cc, Bcc, Resent-To), subject, every text part (without blanks at line ends and empty lines at the end), the text in front of and behind the parts of a multipart, the kind of multipart, every attachment by name, type with its parameters, Content-ID and hash, the names of inline parts, In-Reply-To, References, List-Id, whether it was delivered (has a `Received` line) or is the copy of the sender, and **what the sender or the user has set**: Resent-From, -Sender, -Reply-To, -Cc, -Bcc, -Date and -Message-ID, Importance, X-Priority, Priority, X-MSMail-Priority, Sensitivity (the value *normal* is like no header), Keywords, X-Keywords, X-Label, Comments, Organization, and the wish for a receipt (Disposition-Notification-To, Return-Receipt-To, X-Confirm-Reading-To). `.msg`: the same in MAPI values (text, HTML and compressed RTF as stored; recipients with kind, name and address; attached messages by the same rule), and **every other property as well**, also a stream that no property names. The raw container is never compared.
  - **Nothing is guessed.** Text, subject and names are decoded strictly. If a byte does not fit the charset, the charset is unknown or the text does not lead back to the same bytes, the bytes are compared. So are encoded parts with characters that do not belong there. A `Content-` header or a parameter that is there twice counts as it is written. A multipart without a single part, and a `.msg` that has one property twice, cannot be compared: both copies stay. A `.msg` with an attachment that is only a link is never taken for another email either, but the same Outlook item can be recognised when it is read again before deleting.
  - **What does not count.** The route (Received, spam headers, time of receipt, who received it), MIME boundaries and encodings. In `.eml` **every header that is not named above is ignored**: Return-Path, Delivered-To, Authentication-Results, DKIM-Signature, X-Mailer, User-Agent, Thread-Topic and Thread-Index, Precedence, Auto-Submitted, other `List-` headers and other `X-` headers. In `.msg`: creation and change time (`0x3007`, `0x3008`, also in attachments and attached messages), reserved bytes, ids of the copy, its store and folder, computed sizes and access rights, address book ids of people whose name and address are compared, the read mark, **flag and categories, which are noted in the journal instead (since 1.3.2, see below and 4.2)**, what the user did with the email (`0x1080` icon, `0x1081` last action, `0x1082` its time: read, answered, forwarded; `0x1096` whether blocked pictures are shown; also in attached messages), the Outlook version that saved the copy last and the account that fetched it (named properties `0x8552`, `0x8554`, `0x8580`, `0x8581` of PSETID_Common), and since 1.3.2, also in attached messages: a random id that is another one in every file (`InTransitMessageCorrelator` of PSETID_Common), `0x8F01` of `{00062014-0000-0000-c000-000000000046}` (not documented; it looks like the account or the server that the copy came from), the account that an answer is sent with (`0x0E28`, `0x0E29`), and how the windows of Outlook behave (`0x8510` of PSETID_Common). The list is in `MsgPrinter.cs`, with the reasons. A property that is not on it keeps two copies apart; `mailgrove dedup` names it and counts it.
  - **Two values of a `.msg` are taken apart before they are compared** (since 1.3.2, also in attached messages). If one is not built exactly like this, it counts byte by byte.
    - The header `content-type` (`{00020386-0000-0000-c000-000000000046}`): the type, the names of the parameters and the charset without regard to case, blanks between the parts and quotation marks around the charset do not count, and the boundary is left out. Every other parameter counts as it is written, and so does the order. A parameter that is there twice, a comment or a character that is not plain ASCII makes it count as a whole.
    - The addresses for replies (`0x004F`): number and entries, in their order, without the bytes that only fill up an entry to a multiple of four. If number and lengths do not fit, or there is more behind the last entry, it counts as a whole.
  - **The headers of the delivery** (`0x007D` in a `.msg`) do not count, except List-Id, Resent-*, X-Message-Flag and Reply-By. So the same email that came by two ways, or to two addresses, is one email, and the archive holds the file that was archived first, with its headers. A copy that `dedup` hides keeps its file. A second copy that a run meets is not stored: its account and folder are noted, and the address it was delivered to when it is another one (4.3).
  - **Flag and categories in a `.msg`** (measured in classic Outlook: set, saved, exported). A sender can flag an email for its recipients, and Outlook then uses some of the same properties. So each one is decided by itself, and only a value that a note can hold completely is left out of the comparison. Everything else keeps two copies apart, as before.

    | Property | Decision |
    |---|---|
    | `Keywords` (PS_PUBLIC_STRINGS), type `101F` | Noted, in every kind of item. A sender can have set categories too: the note holds every one as it is written. |
    | `0x1090` status, `0x0E2B` to-do flags | Noted when they are a flag of the user. `0x0E2B` with bit 8, or no to-do property at all: a flag of the sender. Then none of the properties below is left out, except the order in the to-do list. |
    | `0x8530` text | Noted with a flag of the user. Without one it is content. |
    | `0x0063`, `0x0C17` reply requested | Noted (`replyRequested`) with a flag of the user, because Outlook sets them with it. Without one, *true* is a wish of the sender and content. |
    | `0x1091`, `0x810F` completed | Noted (`completedAt`) when the status is *complete*. |
    | `0x8104`, `0x8105` start and due day; `0x8516`, `0x8517` the same as an instant | Noted. The second pair only when it fits the first one. |
    | `0x8101`, `0x8102`, `0x811C` state of the task | Left out when they say the same as the flag. *In progress* or 50 % is content. |
    | `0x1095` colour | Left out when it is red (6), the only one since Outlook 2007. Another one is content. |
    | `0x85A0`, `0x85A1` order in the to-do list | Left out, also without a flag: when a flag is taken away, Outlook leaves `0x85A0` behind with the date that stands for "none" (1 January 4501). They still count as to-do properties for the question whose flag it is. |
    | `0x85A4` title in the to-do list | Left out when it is the subject. Another title was written by the user and is content. |
    | `0x8503` reminder | *false* is like not there. *true* is content. |

    Only in emails (`IPM.Note`): in meetings and tasks these properties are the thing itself. In an attached email they are content of the email it is attached to. *False*, 0 and an empty text are like a property that is not there. The headers `X-Message-Flag` and `Reply-By` always count: they prove a flag of the sender. So an email that the sender had flagged and the user flags as well is stored a second time; nothing is merged there.
  - `.eml` and `.msg` are never taken for the same email: the `.eml` holds the original bytes with signatures, the `.msg` holds Outlook's properties.
  - Without a Message-ID, two items with the same content in one folder of one account stay two emails (a notice sent twice in one second). For IMAP such items are merged only by their bytes, because the server is asked for the size before one is deleted there.
  - **Local files:** `fingerprints.db` holds a hash of the content of each compared email, so that it is not read from the archive twice (`PRAGMA user_version` is the version of the rule; another one empties the file). `dedup.db` maps account + Message-ID + date + size class, and a normalized header hash, to the hash in the archive (keys of older versions stay valid; they lead to a candidate, which is compared), and names for each hidden duplicate the copy that stays. A header match without a Message-ID and with other content appends the pair to `dedup-uncertain.jsonl`. The restore fills `dedup.db` from the journal; every run adds to it. Both are caches and can be deleted at any time. A damaged one is kept as `<name>.damaged-<time>.db`, the run goes on with a new one and says so. The hidden duplicates come back into `dedup.db` from the journal at the start of the next run; `mailgrove dedup --apply` also corrects the index and the source maps.
  - **Up to 1.3.0** the Message-ID, date and size class of the same account were enough without a comparison. Such an email was **not stored**, the source map named the other one, and the place went only into the search index, not into the journal. The first run of 1.3.1 finds these entries and reads the emails again, see 10.2.

### 10.2 Entries of 1.3.0 and older in the source map (since 1.3.1)

`sourcemap\<key>.db` holds for every item of a source the hash it is archived under. The column `proof` (first 16 characters of the hash) says that the content of this very item was compared with the archive. Older versions do not know the column and leave it as it is, so an entry they change later is not proven either.

- **Finding them.** An entry without proof is proven when the journal has an `added` or `located` line with the same account, folder, item id and hash. Every other one goes into the table `recheck`. The journal is read once for that. If it cannot be read completely, that run deletes nothing in the source.
- **Before deleting.** An item without proof is read again first. With the same content it gets a `located` line; otherwise, or when anything is unclear, it is stored by itself. Only then it can be deleted, after the usual check of the storage locations.
- **Once for all.** After the archive pass and the delete pass, the source is listed once more from the start with a cursor of its own (`cursors\<key>.recheck.json`), and only the items in `recheck` are opened, plus once every email in the trash without an entry (what looked known there left no trace) and, in Outlook, every email without an entry while something is still to be checked (see "Moved Outlook items"). An email that is known by then gets the state `known` in `recheck`, so that it is read once only. A run reads at most 2,000 emails, 512 MB or 10 minutes of this per account; the next run goes on. The cursor of the account does not change.
- **Emails that were skipped without a trace.** Up to 1.3.0 the date filter for Outlook was written in the language of Mailgrove, but Outlook reads it by the region of Windows. When they differ, a filter could skip new emails, and the cursor went past them. (Now the format of the region is used, and only when Windows reads the written date back as the same date. Otherwise the bound is left out and applied by Mailgrove itself, which lists the whole folder.) No entry and no journal line names them. So every Outlook account that is there at the update is looked through once like this, also when nothing is in `recheck`: every email without an entry is read, compared and stored when the archive does not hold it. Until this is over, `meta.recheckCatchUp` holds the number of points it has used up (or is missing), and then `done`. It is over when one pass was complete and took a single run. An incomplete pass costs 4 points, a run in which the mailbox broke off 1, a complete pass that took several runs 16; after 12 points it waits a week when a pass was not complete, and at 32 points it is given up. A new account has nothing to catch up (no source map and no cursor at its first run). When an older version has run in between, it starts again: entries without `proof` that nobody has tested show that. IMAP accounts and imports of PST files are not affected.
- **One pass** over the mailbox can take several runs. `recheck.seen` says for every open entry whether the pass has met the item; it is written before the item is opened and before the cursor of the pass is saved, and the cursor carries the number of the pass (`processed`). An item counts as gone only when a pass came to the end of the mailbox, left nothing out (a folder or an item that Outlook cannot open counts as left out) and did not meet it. Every pass uses up one attempt of what stays open, so the reading always comes to an end.
- **Moved Outlook items** get a new id in a PST file (measured with classic Outlook; not measured for Exchange and OST). No entry leads to such an item, and the cursor of the account is past its date. So as long as there is something in `recheck`, a pass also reads what has no entry at all, within the age limit and the excluded folders of the account, and the trash only when it is included. It is compared like any other email and not stored twice. The old entry is counted as not found in its old place. Where the id stays, a pass does not meet an item that was moved to a folder it has read already. So in Outlook two passes in a row must have missed an item, both from the start to the end in one run (the second one follows at once). A pass that went on in a later run does not count. When the content of an item was read and stored in the folder it is in now, its entries in `recheck` under other folders are removed together with those in `map`, also when the old folder is excluded now. Nothing is marked as proven without reading it: while such an entry is open, the item is read before it is deleted, also when the entry of its present folder is proven (that can be about an older content).
- **What cannot be read** is tried in three passes and then once a week (since 1.3.2 the date for that is always written in the moment an email is given up); a mailbox that fails at the same place in five runs is asked once a day. The same goes for what was not found while no pass was complete. When the user leaves the trash out and the server cannot open it, the pass goes on without it and counts as not complete. When Outlook left something out in the first pass, which reads the trash, the trash is looked at again in the next two passes and then once a week, eight times at most. None of it is ever deleted in the mailbox. What is no longer in the mailbox is counted. Both numbers are in the notices of the run that finishes this.
- **Imports** of PST files do not run by themselves. The next archive run reports the number of emails that may be missing, and `mailgrove import list` shows it. Importing the same file again reads only these.
- **Not to be found:** emails in the trash that an older version skipped and that are gone since; emails whose source map was deleted; accounts that are switched off (they are checked when they run again); emails that the date filter had skipped and that were deleted since, that are in a folder that is excluded now or in the trash while it is left out, or in a folder that could not be opened until the look for them was given up; items that were archived in a folder and changed there later (the entry and the journal line are the same as before the change; since 1.3.2 this is found before such an item is deleted, not without deleting); Outlook items that are moved out of an excluded folder after the passes are done, or that were moved into one (they are counted as not found); emails that an older version or the user moved to the trash while the trash is left out, in IMAP and in PST files: the move gives them a new id, so they are counted as not found (including the trash archives them while something is still to be checked; taking them out of it later does not); items that are moved while an import of a PST file is not finished.

## 11. GoBD mode: hash chain, audit log, read-only files (since W4)

An opt-in mode (`mailgrove gobd on`, see [gobd.md](gobd.md)). **The format version stays 1.** Everything below is additive: new optional fields and new files that older readers do not look at. An archive written with GoBD mode on is read by older software exactly like any other; the journal lines carry one more field, `prev`, which unknown-field-tolerant readers ignore. With GoBD mode off (or never used) nothing in sections 1 to 10 changes and none of the files below exist.

```
<location>\
  audit.jsonl                  Audit log of this location (append only, chained)
  gobd\anchors.jsonl           Chain anchors (append only)
  journal\...                  Journal lines carry "prev" while GoBD mode is on
```

### 11.1 Hash rule

The hash of a line is **SHA-256 over the line as written, as UTF-8 bytes, without the line end** (`\n`), as lower-case hex (64 characters). Check one line in PowerShell: `[BitConverter]::ToString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($line))).Replace('-','').ToLower()`.

### 11.2 Journal chain

- Every journal line written while GoBD mode is on has the field `prev` = hash of the line before it. The first new line after an anchor has the anchor's `sha256` as `prev`.
- "Before" means the order of section 4: files by the UTC stamp in the file name, lines in file order. All journal files of a location form one chain.
- Lines written while GoBD mode was off have no `prev`. They are not protected; `verify` reports their number as a note, not as an error. If GoBD mode is turned on again, a new anchor covers them.

### 11.3 Chain anchor (`gobd\anchors.jsonl`)

A new line type in the journal would break older readers, so the one-time "chain anchor" is not a journal line. It is one JSON line in `gobd\anchors.jsonl`, written when GoBD mode starts on a location that already has a journal (and again after a pause without chaining):

| Field | Meaning |
|---|---|
| `createdAt`, `machine`, `user` | When and where it was made. |
| `upToFile` | Key (`yyyy-MM/name.jsonl`) of the last journal file it covers; absent for an empty journal. |
| `lines` | Number of journal lines it covers. |
| `sha256` | SHA-256 over all covered lines, each as written plus `\n`, in journal order. This is the `prev` of the first chained line. |
| `files[]` | Per file: `file`, `lines`, `sha256` (same rule for the single file), so that a change is located to a file. |

The anchor also writes an audit entry `chainAnchor`.

### 11.4 Audit log (`audit.jsonl`)

One JSON object per line, UTF-8, `\n`, append only, one file per storage location:

| Field | Meaning |
|---|---|
| `seq` | 1, 2, 3, ... without gaps. |
| `time` | UTC, `yyyy-MM-ddTHH:mm:ss.fffZ`. |
| `machine`, `user` | PC name and Windows user of the process that wrote it. |
| `event` | `archiveRun`, `deleteFromSource`, `export`, `verification`, `settingsChange`, `gobdOn`, `gobdOff`, `restore`, `chainAnchor`, `dedupStart` (run, `dedup` or `undo`, number of emails planned; written before the first change, so that a run that was ended in between is not missing), `dedup`, `dedupUndo` (run, number of emails). The three are also written when GoBD mode is off but the log exists. |
| `details` | Object, depends on the event (counts, ranges, changed settings areas; never passwords or paths of secrets). `archiveRun` holds `journalHead`: the hash of the last journal line at that time. |
| `prev` | Hash of the previous audit line; the first line has 64 zeros. |

An entry waits up to 30 seconds for a file that another program holds. If it still cannot be written, the recorded action goes on, and the missing entry is reported in the log and in the notices of the run.

### 11.5 What `verify` reports

Every break is reported with file and line: a journal line whose `prev` does not match (changed, removed or inserted line before it), a missing or changed file inside an anchored range, an anchor that no longer matches, a journal end that the audit log recorded but that is gone (removed tail), a gap or a changed line in the audit log. This is **tamper evidence**: someone who rewrites journal, anchors and audit log together, consistently, cannot be found by hashes alone. That is why the files are copied to several locations and why storage-side protection (WORM, snapshots) matters; see [gobd.md](gobd.md).

### 11.6 Read-only attribute

While GoBD mode is on, every finished pack and every finished journal file gets the Windows read-only attribute right after the atomic rename. This is a hint for people and programs, not a protection: whoever has write access can remove the attribute. `audit.jsonl` and `anchors.jsonl` cannot have it, because they are appended to.

### 11.7 Settings

`settings.json` key `gobd`: `enabled`, `retentionYears` (6, 8 or 10), `enabledAt`, `disabledAt`. The key is not written until GoBD mode was used once. Older files stay readable.
