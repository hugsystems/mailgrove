# Development notes

Reference for the code base: components, start options, settings, storage locations and CI. For building and testing see [CONTRIBUTING.md](../CONTRIBUTING.md); for installing see the [README](../README.md).

Mailgrove is a Windows app (C#/.NET 8, WinUI 3). It saves emails from IMAP accounts, classic Outlook and PST files into a permanent archive (local by default, optionally also on network shares or an IMAP server) and makes them searchable on your PC. It can delete emails from the source, but only when they are verifiably safe in the archive.

The product language is English. German is a full translation. See [Language](#language).

## Components

| Project | Purpose |
|---|---|
| `src/Mailgrove.Contracts` | Interfaces and models |
| `src/Mailgrove.Localization` | Language selection (`UiLanguage`) and texts of the libraries, agent and add-in (`.resx`, English plus `.de`) |
| `src/Mailgrove.Store` | Archive (ZIP archive files, journal), staging, verification, replication to several storage locations |
| `src/Mailgrove.Index` | SQLite FTS5 search index, mail parser, safe HTML |
| `src/Mailgrove.Sources` | IMAP, Outlook COM, PST, Windows credential store, detection of classic Outlook |
| `src/Mailgrove.Engine` | Archive run, deletion pass, status, task scheduling |
| `src/Mailgrove.Composition` | Wiring of the real implementations |
| `src/Mailgrove.Agent` | Command line (`Mailgrove.Agent.exe`), also used for the scheduled run |
| `src/Mailgrove.Links` | Search links (`mailgrove://`), protocol and autostart registration, all name-dependent values (`AppIdentity.cs`) |
| `src/Mailgrove.OutlookAddin` | COM add-in for classic Outlook (net48) and the `Register` exe (`install\|uninstall\|status`), see [docs/outlook-addin.md](outlook-addin.md) |
| `src/Mailgrove.App` | WinUI 3 user interface (`Strings/en-US` and `Strings/de-DE` hold its texts) |

The app starts runs as a separate process (`Mailgrove.Agent.exe`). Only the agent writes to the archive and the index. The app only reads (SQLite WAL).

## Requirements

To run Mailgrove:

- Windows 10 22H2 or Windows 11, x64. (The app targets Windows 10 version 2004, build 19041, as the lowest supported build; 22H2 is the oldest version that is still serviced.)
- Nothing else to install. The app and the agent are self-contained (.NET and the Windows App SDK are included).
- Optional: the Microsoft Edge WebView2 runtime shows emails with full HTML formatting. It is part of Windows 11 and of current Windows 10. Without it (for example Windows Server or LTSC without Edge) the reading pane shows the email as plain text and offers *Open in default app*; nothing else changes.
- Optional: classic Outlook, for the Outlook source and the add-in. See [Without Outlook](#without-outlook).

To build from source: Windows, .NET SDK 8.0.420 (see `global.json`, newer 8.0.x feature bands are accepted) and the Windows 10 SDK that Visual Studio or the .NET workload installs. Docker is only needed for the E2E and IMAP tests.

## Build

```
dotnet build src/Mailgrove.Agent
dotnet build Mailgrove.sln -p:Platform=x64
```

Build the agent on its own first. The app build copies the agent's standalone output next to the app, and a stale agent build there can crash the app at start.

Publish (self-contained, win-x64):

```
dotnet publish src/Mailgrove.App -c Release -p:Platform=x64 -r win-x64 -o publish
```

The `publish` folder holds the app (`Mailgrove.exe`, window and command line), `Mailgrove.com` (the console program a terminal starts for `mailgrove`), the internal agent (`Mailgrove.Agent.exe`), the Outlook add-in in `outlook-addin\`, and `LICENSE.txt` and `THIRD-PARTY-NOTICES.md`. Settings › About links both license files.

**Why there is also `Mailgrove.com`.** `Mailgrove.exe` is a window program, and a terminal does not wait for those, so `mailgrove status` would return the prompt at once and the output would arrive late. `Mailgrove.com` is a small console program with the same name (like Visual Studio's `devenv.com`). A terminal looks for `.com` before `.exe`, so `mailgrove` finds it and waits for it, and `mailgrove status --json > x.json` or `mailgrove status | findstr ok` work like for any console program. If you start `Mailgrove.exe` itself from a terminal, it attaches to that terminal's console and keeps redirected output as it is, but a `cmd` prompt still does not wait for it (use `start /wait Mailgrove.exe status`).

Contributing, code style and the CI checks: [CONTRIBUTING.md](../CONTRIBUTING.md).

## Language

- **Default:** the UI follows the Windows display language. Every `de-*` language shows German, everything else shows English.
- **Setting:** Settings › Language: *System default*, *English* or *Deutsch*. The choice is stored as `ui.language` in `settings.json` (`"system"`, `"en"`, `"de"`). A change applies after a restart; the page offers *Restart now*.
- **Agent:** `--lang <system|en|de>` overrides the setting for one call. Without it the agent uses `ui.language` and then the Windows language. Log files are always English.
- **Outlook add-in:** follows the Office UI language, unless `ui.language` is `en` or `de`. Ribbon labels are provided through `getLabel` callbacks, so they change with the language.
- **Formats:** dates, numbers and sizes follow the language that is in use.
- **Technique:** the app uses MRT Core `.resw` files with `x:Uid` in XAML and the typed `L10n` helper in code. The language is set before the first window through `PrimaryLanguageOverride`, which also works unpackaged. Libraries, agent and add-in use `.resx` files through `Loc`.
- **Terms:** see [docs/glossary.md](glossary.md). The copy review is in [docs/ui-copy-review.md](ui-copy-review.md).

## Run

App: `src\Mailgrove.App\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\Mailgrove.exe`

App options:

| Option | Meaning |
|---|---|
| `--demo` | Sample data instead of the real archive |
| `--lang system\|en\|de` | Language for this start (`en-US`, `de-DE` also work) |
| `--outlook classic\|new\|none` | With `--demo`: pretend which Outlook is installed |
| `--page archive\|runs\|settings` | Open this page |
| `--onboarding` | Show the setup wizard (`--onboarding-step 0..4`, `--onboarding-network`, `--onboarding-manual`, `--onboarding-expand`, `--scroll 0..1` for screenshots) |
| `--demo-fresh`, `--demo-group` | Demo without accounts (first start) or with an account group |
| `--search <text>`, `--select <n>` | Start a search, select a result |
| `--theme dark\|light` | Theme |
| `--storage-test <id>`, `--storage-dialog`, `--analysis new\|space\|existing\|foreign`, `--sync-demo <id>`, `--sync-hold` | Demo views of storage location features (demo only) |
| `--capture <png>` | Render the own window to a PNG and exit (`--capture-scale 1.0\|1.5` renders at 100 % / 150 % pixel density; open dialogs are drawn over the dimmed page) |
| `--tray` | Start in the notification area without a window |
| `--quicksearch <text>` | Open only quick search with this text |
| `--hotkey <keys>` | With `--demo`: shortcut for tests |
| `--wait-for-pid <id>` | Used by *Restart now*: wait until the old process has ended |

A link `mailgrove://search?q=...` also works. With the environment variable `MAILGROVE_DATA_DIR`, settings, index and staging live in another folder (tests, screenshots); no Windows task is created then.

Agent (`Mailgrove.Agent.exe`):

```
run [--account <id>] [--scheduled] [--dry-run-delete]   Archive run (--dry-run-delete only shows what would be deleted)
import-pst <path> [--address <email>]... [--queue] [--from <day>] [--to <day>]
                                                        One-time PST import (--queue: into the import queue, returns at once)
import queue|pause|resume|cancel <id>|set <id>|worker   Import queue (U6), see "Import queue" below
verify [--deep]                                         Check the archive, one line per storage location plus the number of distinct emails
sync [--storage <id>] [--dry-run]                       Refill: copy missing archive files to storage locations (resumable, --dry-run only shows what is missing)
rebuild-index                                           Rebuild the search index from the journal
dedup [--apply] [--source <id>]... [--report <file>]    Find emails that are in the archive more than once (--apply hides them), see cli.md
dedup undo <run-id>                                     Show the emails again that one of these runs hid
dedup runs                                              Runs that still hide emails
search "<query>"                                        Search the index (examples: from:name, has:attachment)
search --json [--limit <n>] [--account <id>] [--folder <path>] [--from <YYYY-MM-DD>] [--to <YYYY-MM-DD>] "<query>"
                                                        Machine readable: one JSON object (schema 1) on stdout, used by the Outlook add-in
accounts --json                                         Accounts of the archive (id, name, count) as JSON
extract <sha256> --out <file>                           Write an archived email unchanged to a file (JSON with path and format)
status                                                  Status, copy state per storage location and last runs
test-storage [--id <id>] [--path <folder>] [--size-mb <n>]
                                                        Test a storage location (default 256 MB), output as a ✓/!/✗ list
```

Global options: `--settings <path>` for another `settings.json`, `--lang <system|en|de>`.

## Without Outlook

Mailgrove does not need Outlook. It checks the registry and file system for classic Outlook (never starts it, never throws, result cached). Without classic Outlook:

- The setup wizard skips account discovery, the Outlook store choice, OST and the empty "nothing found" area. Step 2 offers *Add IMAP account* and *Import PST file…* and one hint line. PST files are always rebuilt by Mailgrove's own reader.
- Settings hide the Outlook store picker and the "PST through Outlook" choice. The add-in switch says *Requires Outlook (classic)*.
- The new Outlook is detected too and is reported as not supported.

## Search links, single instance, quick search

- **Single instance:** only one window runs. A second start (a `mailgrove://search?q=…&from=…&subject=…&account=…&messageId=…` link, `--search "text"`, jump list) passes its arguments to the running app (`AppInstance.RedirectActivationToAsync`) and exits. The running window comes forward, search box and account filter are filled and the search starts. Demo mode and runs with `MAILGROVE_DATA_DIR` use their own instance keys and touch neither a real instance nor the registry.
- **Protocol:** at start, `mailgrove://` is registered for the user or corrected to the current exe (can be turned off in settings; not in demo mode and not with `MAILGROVE_DATA_DIR`).
- **Quick search:** a global shortcut (default `Win+Shift+F`, changeable or switchable off in settings) opens a small search window at the top of the screen with live results (first 8). Enter opens the result in the app, Ctrl+Enter directly in Outlook, Esc closes. If the shortcut is taken, the app says so and suggests a free one. The shortcut works while the app runs, also in the notification area; "Start with Windows (in the notification area)" (default: off) adds `HKCU\…\Run` with `--tray`. The tray menu has an entry *Quick search*.
- **Outlook:** the *Outlook* section in settings shows the add-in status and installs or removes it through `outlook-addin\Mailgrove.OutlookAddin.Register.exe` (next to the app after a build). See [docs/outlook-addin.md](outlook-addin.md).
- **Search in Outlook:** the *Search in archive* button and the entries *In archive: same sender / subject / conversation* open the docked *Mailgrove* pane in Outlook (search box with live search, filters account and period, result list, count and duration). Double-click or Enter opens the archived email as a normal Outlook window. The context menu has *Open*, *Show in Mailgrove* and *Save as file…*. The add-in only needs `Mailgrove.Agent.exe`, not the app window.
- **Jump list:** task *Search in archive* (`ICustomDestinationList`, fixed AppUserModelID `Mailgrove.App`).

## Setup wizard and settings

- **Wizard:** appears at the first start and as long as there is no account (until skipped). It can be started again in settings under *Accounts*. Steps: storage location (local `Documents\Mailgrove` is preselected; network share through the folder dialog, where a drive letter is converted to the UNC path with `WNetGetUniversalName` because the agent runs without drive mappings; an IMAP server as an extra copy) → accounts (found in Outlook: IMAP accounts directly through IMAP with prefilled server data, only the password is missing; *Add IMAP account*, *Archive PST file (ongoing)…*, *Import old PST file once…*; the OST is only a fallback under *More options*) with one common retention for all selected accounts (default off, 365 days, move to *Deleted Items*; *Customize* for exceptions) → schedule → start (autostart in the notification area, default on) → done (*Start the first run*).
- **Auto-save:** all settings pages save by themselves (short delay, validated, atomic); there is no *Save* button. A short *Saved* appears; an error stays next to the field until it is fixed. An account counts as saved only when required fields and password are complete; before that it is listed as *incomplete*. The first save of a file from before B1 keeps a copy as `settings.json.v1.bak`.
- **Defaults (new installation):** hourly schedule that catches up at sign-in (Task Scheduler with an hourly trigger; the run lock prevents overlaps; scheduled runs closer than 30 minutes are skipped); deleting after the retention period at most once a day; archive file check weekly as a sample (last 7 days plus 2 % random) and monthly in full per storage location (*Schedule › Advanced*); autostart in the notification area on; PST read mode automatic (Outlook if installed). The scheduled task is `\Mailgrove\ArchiveRun` (earlier builds used `\Mailgrove\Archivlauf`; the app removes it at the first start and installs the new one).
- **Retention for several accounts:** Settings › Retention: select several accounts, one shared setting, exceptions by selecting a single account. Deleting also applies to PST files that are archived continuously. One-time PST imports and OST/Exchange stores never delete.
- **Account groups:** in the archive tree, right-click an account › *Merge with another account…*, on a group also *Dissolve group*. The group appears as one account, equal folders are merged, search covers all members. No emails are changed or archived again.

## Address view, imports, source types

- **Tree.** A switch above the folder tree: *Sources* (one node per account; each import is its own entry named "PST import <file name>" with its folders, under *Imports*) or *Addresses* (one node per e-mail address, `ui.archiveView` in `settings.json`: `sources` or `addresses`). An address is the *Email address* of a source (IMAP: also the user name if it is an address; Outlook: from discovery; PST: set by the user, otherwise *Other sources*). Manual account groups win. **Below an address node every source of that address is a node of its own** (IMAP account, Outlook store, imports; accounts first), each with its own folder tree. Nothing is merged: the folders of an import stay under the import. The address node searches all its sources (`AccountGroupId`), a source node only that source (`AccountId`). In the address view the same mail from two sources of one address (same Message-ID and date) is listed and counted once, only while looking at that address; the archive is unchanged (`SearchQuery.CollapseDuplicates`).
- **Imports.** A PST imported once is an entry in `imports` (not an account): *Import PST file…* opens a dialog (file, analysis, addresses, optional time range) that puts the import in the queue and closes. `mailgrove import-pst <file> [--address <email>]... [--queue]`, `import list|remove|set`, `import queue|pause|resume|cancel`. The same file again continues where it stopped. Removing an entry keeps the archived mails and never changes the PST. Old accounts with `oneTimeImport` are turned into entries when the settings are loaded (same id, so mails and folders stay).
- **Addresses of an import (U6).** The analysis reads only headers: the sender addresses of the Sent folders (strongest signal) and the To/Cc addresses of up to 500 other mails (`AddressEvidence`). `AddressDetection.Propose` turns that into at most three addresses: senders with at least 10 % of the sent mails (two aliases are both proposed), without Sent mails the recipients that are in at least 30 % of the received mails and at least half as often as the top one; Exchange legacy DNs, no-reply, bounce and list addresses are ignored; an address that an account or import already uses comes first; nothing clear means no proposal (*Other sources*). The dialog preselects them, they can be changed and others added. **One import can have several addresses** (`ImportEntry.EmailAddress` is the main one, `ExtraAddresses` the others): the index maps the import's account to several address groups (`account_groups` has the key `account_id, group_id`; the table is made new at every assignment, which also migrates older indexes), so the import appears under each address, once per address; its emails are not split. The address can be changed afterwards (Settings › Imports, `import set <id> --address …`); the views read the settings, so they follow at the next build of the tree.
- **Source types.** *Mailbox in Outlook* (open in Outlook, PST or OST, read through Outlook), *PST file* (on disk), IMAP (*Take over from Outlook* prefills everything except the password).
- **Dialogs.** One spacing scale (`Views/DialogLayout.cs`): 24 px padding, 12 px between fields, 8 px between label and field, primary button right, equal button widths. Demo screenshots: `--demo --dialog imap|imap-edit|remove-account|remove-import|retention-confirm|choose-store|merge`, `--import-dialog analysis`, `--demo-imports`, `--demo-view addresses`.

## Import queue (U6)

*Import PST file…* only chooses the file, the addresses and an optional time range (collapsed; the default is the whole file), then **Start import / Add to queue** and the dialog closes. The import runs in the background.

- **Queue file.** `import-queue.json` in the local data folder: FIFO order of the entries (running, waiting, paused), progress of the running one, and the number of imports finished since the queue was last empty (for "Import 2 of 3"). App, agent and command line all change it, each change is one read-modify-write under a lock file and the file is replaced atomically (`ImportQueueStore`). A damaged file reads as an empty queue; the PST files are never touched. The queue survives closing the app and a reboot: a run that was interrupted is waiting again when a worker starts, and the same file continues where it stopped (own cursor key per file, plus the range if one was set).
- **Worker.** `Mailgrove.Agent.exe import worker` (hidden; started in the background by the app, at the start of the app when something is waiting, and by `import-pst --queue` / `import resume`). One worker per data folder (`import-worker.lock` is held open), a second one ends at once. It runs one import after the other through `RunCoordinator.RunImportAsync`, so each import writes `status.json` and a run history entry (kind `import-pst`, with the skipped items) like before. Pause, cancel and remove work on the queue file; the worker looks at it twice a second and stops the running import (it keeps its progress). A failed import (storage not reachable, error) is parked as *paused* with the message; a finished one leaves the queue.
- **Archive runs and imports never overlap.** Both take the same run lock (the named mutex), per import and per archive run. Decision: **imports step aside for archive runs** (the simpler of the two options and the one that keeps scheduled archiving on time even during a 10-hour import). An archive run that finds the lock held while an import worker is alive writes `import-yield.request` and waits for the lock (default 2 minutes, `RunCoordinator.DefaultYieldWait`); the worker sees the request, stops the running import like a pause, goes back to waiting at its place, and does not start anything while the request exists. The archive run takes the lock, removes the request and runs; the import continues afterwards where it stopped. Without a worker (or another archive run) the behaviour is as before: *already running*, exit 3. The scheduled task only runs `run --scheduled`; it never starts an import, and a second worker cannot start. A request older than 10 minutes (dead archive run) is ignored.
- **Visible.** Status bar: "Import 1 of 3 · 42 %" (a link; with only paused entries "Imports paused: 2"). The click opens the queue view (`Views/ImportQueueDialog.cs`): running import with done/total, size and time left, the waiting ones in order, each with Pause/Resume and Cancel (running) or Remove from queue.
- **Tests.** `U6ImportQueueTests` (Engine), `U6ImportQueueCliTests` (Cli), `U1ImportViewModelTests` and `U6ImportQueueViewModelTests` (App). Demo views: `--demo-queue`, `--queue-dialog`, `--import-dialog analysis [--import-aliases|--import-noaddress]`, `--demo-alias`.

## Advanced search (U6)

A button *Advanced* next to the search box opens a panel (`Views/AdvancedSearchFlyout.cs`): From, To/Cc, Subject, Words in the email (optionally exactly this phrase), Date from/to, Has an attachment, Attachment name, Account/address and Folder (from the tree), all combined with AND. The panel writes the equivalent query into the search box (so the syntax is learned) and reads the box back into the fields when it opens (`AdvancedSearchFields.ToQueryText/Parse`, operators it has no field for are kept as typed). The operators are defined once in `SearchOperators` (Contracts) and used by the panel, the index parser (`SearchQueryBuilder`), the highlighter and the demo index, so the app, the CLI `search`, the quick search and the Outlook pane (same text through `search --json`) cannot differ. Operators and their meaning: [docs/cli.md](cli.md), "Search syntax". Every term is emitted as a quoted FTS5 string, so input cannot produce an FTS5 syntax error. The old filter row above the hit list is gone: date range, sender and attachment are operators in the search box now. A search without results shows a hint in the list (`ArchiveViewModel.ShowNoResults`); if filters, an account or a folder narrow the search, its button widens it and keeps the words. During the setup the search box, *Advanced* and Ctrl+F are off (`MainViewModel.ShowSearch`).

## Storage locations

Everything is local by default: a fresh system gets a local location `Documents\Mailgrove` (existing installations keep their folder). More can be added in settings under *Storage locations*:

- **Local folder**, **network share (SMB)** with a UNC path (`\\nas\archive\mailgrove`), or an **IMAP server**. Without credentials the Windows sign-in is used. With *Use credentials* Mailgrove connects the share itself, without a drive letter (`WNetAddConnection2`), also in the scheduled run, and disconnects afterwards, but only if it made the connection. The password is stored in the Windows credential store (target `Mailgrove/storage/<id>`), never in `settings.json` or logs. Windows allows only one sign-in per server: if a connection with other credentials exists (error 1219), the message explains how to disconnect it.
- Every active location holds a **complete, independently readable copy** (own `archiveId`, shared `archiveSetId`, see [docs/FORMAT.md](FORMAT.md)). Archive files are sealed once locally, copied to each location and read back.
- **Required** or **Optional:** an email counts as safe for deleting from the source only when it is verified on **all active required locations**. Without a required location deleting is blocked (a hint in settings). If a location is unreachable, the archive file stays in local staging and is copied at the next run; nothing is deleted until then.
- Removing a location ("Remove from Mailgrove, files stay at the location") removes only the setting (and the stored credentials), never data.
- The status bar shows "2/2 storage locations reachable"; disabled locations are not counted and are named.

**Test a storage location** (Settings › Storage locations › *Advanced*, or `Mailgrove.Agent.exe test-storage`): reachable/sign-in, create folder, write, read back with checksum, atomic rename, delete, free space, latency (20 files of 4 KB) and throughput (default 256 MB, with progress and cancel) with an estimate for a 200 GB first import. Everything lives in a subfolder `.mailgrove-storagetest-<random>` that is removed afterwards; foreign files are never touched.

**Add a storage location with analysis:** *Test connection* in the dialog writes a 32 MB test file, reads it back, deletes it, and then analyses without creating anything: archive size, free space at the target (also UNC), estimated duration, and what is already there: empty → new copy; same `archiveId` → "will be completed, X archive files missing"; foreign `archiveId` → stop, nothing is overwritten or mixed; foreign files → warning with a subfolder suggestion. If space is short (archive + 10 % reserve), adding needs an explicit confirmation and copying is not offered.

**Refill (`sync`) and copy state:** `Mailgrove.Agent.exe sync [--storage <id>] [--dry-run]` copies archive files that a location is missing from a location that has them (local first): copy as `.tmp`, read-back check, rename, then a journal entry per archive file. A cancel (`cancel.request`) or an error is resumable at any time: the next start copies only what is missing. Copying is streamed with a 1 MB buffer; on network errors it retries with waits (2, 10, 30 s) and then leaves the file marked as missing (exit 1). The command uses the run lock (exclusive with an archive run and an index rebuild, exit 3), writes `status.json`, `sync-progress.json` and an entry `kind: "sync"` in `runs.jsonl` (page *Runs*). Exit codes: 0 ok, 1 error, 3 another run active, 4 location unreachable, 130 cancelled. In settings each row shows the copy state, a **Refill now** button (active when something is missing) and a progress bar while it runs.

`verify` and `status` print one line per location, for example `local: 1 archive file, 124 emails, ok · nas: 1 archive file, 124 emails, ok · distinct: 124 emails`. The sum over the copies is not shown because it looks like duplicates.

Old settings with only `sharePath` become one location when loaded (UNC = SMB, otherwise local).

## Archive format (short)

Archive files are normal ZIP files with `.eml`/`.msg` files (file name = SHA-256 of the content) and a `manifest.jsonl`. A journal (JSON lines) records what is where. Existing files are never changed. The archive is readable without Mailgrove (for example with `Expand-Archive`). The search index is only a cache and can be rebuilt from the journal at any time. Details: [docs/FORMAT.md](FORMAT.md).

## If your PC is lost

Only the archive on your storage location (for example `\\nas\archive`) has to survive. After every save and every run Mailgrove also keeps a copy of your settings there (`config\settings.json`, no passwords, the last 10 versions; see [docs/FORMAT.md](FORMAT.md), section 10).

1. Install Mailgrove on the new PC.
2. In the setup wizard choose **Restore an existing archive** (also under Settings › Advanced), pick the folder or share. Mailgrove shows what it found: archive ID, number of emails, date range, accounts and the time of the last settings backup. A foreign or damaged folder is refused and nothing is written.
3. Press **Restore**. Mailgrove takes over accounts, schedule, retention, storage locations and account groups from the backup (without a backup it creates the accounts from the archive and you add the server details), rebuilds the search index from the journal with a progress bar and asks for each password again. The archive is searchable right away, also while accounts are still incomplete.
4. **Deleting from your mail accounts stays off** until you have reviewed the retention and one normal run has finished; then you turn it back on (banner *Deleting after the retention period is paused because the archive was restored*).
5. The first run reads every source completely (the cursors are gone). Nothing is stored twice: identical emails are recognised by their checksum, re-exported Outlook emails by their content (see [FORMAT.md](FORMAT.md), section 10.1). An email is never merged on its headers alone: if it looks like an archived one but the content differs or cannot be read completely, Mailgrove keeps both copies. Without a Message-ID it also lists the pair in `dedup-uncertain.jsonl` in your data folder. The status shows *Already in the archive: N*.

Without the app: `mailgrove restore "<folder>" [--dry-run]` does the same on the command line; `--dry-run` only prints what would be restored. The archive stays readable without Mailgrove at any time (see `README.txt` in the archive folder).

If `settings.json` itself gets damaged, Mailgrove keeps the last working copy as `settings.json.bak` and offers **Restore last working settings** in the app; a scheduled run with a damaged file shows *Failed* in the status instead of failing silently.

## Automation

Everything the window does can also be done from the command line, for scripts. There is no network interface: no HTTP listener, no open port.

```
mailgrove setup --storage \\nas\archive --imap-host imap.example.com --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD --schedule daily --at 02:00
mailgrove run --json
mailgrove search "invoice from:anna" --json
mailgrove retention set --archive-older-than 30
mailgrove retention set --delete --yes          # deleting always needs --yes without a terminal
```

- **Grammar:** `mailgrove <noun> <verb> [options]`, `--help` on every level, `--json` on every command (one object, errors as `{ "error": { "code", "message" } }`), exit codes 0 ok, 1 error, 2 usage, 3 partly done or busy, 4 archive not reachable, 130 cancelled.
- **Passwords** never go on the command line: `--password-stdin` or `--password-env NAME`. They are kept in the Windows Credential Manager and never appear in `settings.json`, output or logs.
- **Dangerous actions** (turning on deleting, config import, removing accounts or storage locations, restore over existing settings) need `--yes` without a terminal and refuse with exit code 2 otherwise. The safety rules are those of the window.
- **Reference:** [docs/cli.md](cli.md) (all commands, JSON output, "GUI action → CLI command" table), [docs/deployment.md](deployment.md) (unattended setup and silent install).

## Archive check (hash check)

- **Scheduled:** after a scheduled archive run, in the same process and under the same run lock (never together with an archive run), `VerificationPlanner` decides per pack target: *full* (never checked, every `FullEveryDays`, after a failure, or while a cursor is open), *sample* (every `SampleEveryDays`: all packs of the last `SampleRecentDays` plus `SamplePercent` % random older ones) or nothing. Checks read and hash every entry (`deep`). An unreachable target is postponed; it is not a failed check.
- **State:** `verify-state.json` in the local data folder (per target: last sample, last full, last result, first problem, cursor). It is shown in Settings › Maintenance and in `mailgrove status` (text and `verification` in `--json`): last check, result, next due date.
- **Gentle:** background priority (CPU and disk, `PROCESS_MODE_BACKGROUND_BEGIN`) for the check phase, read throttle `MaxMegabytesPerSecond` (default 40 MB/s, 0 = unlimited), cancellable with the run (Ctrl+C / Cancel). One run checks for at most `MaxMinutesPerRun` (default 20); a full check that is not finished continues after its **cursor** (last pack id) in the next run. The budget is checked between packs, so a started pack is always finished.
- **Failure:** the run ends with an error (`Archive check failed on …`), the status bar and tray text show a warning, and **deleting from the sources is paused** (`allowDelete = false`, with a notice in the run) until a check passes. A failed target is read completely again by the next scheduled run; a manual `verify --deep` / Settings › "Check archive now" with *thorough* that passes also lifts the pause. A target that is no longer configured does not block.
- **Chain check:** every verify also calls the GoBD chain check (`GobdChainCheck`) per reachable pack target; it does nothing where GoBD was never used.
- **Estimate:** `mailgrove verify --full --dry-run --estimate` reads about 1 % of the bytes of each pack target (random packs, at least one), hashes them like a full check and extrapolates. It writes nothing.

### Measurements (W4 P3, scratch data only)

Generated archive: 9 899 mails (7.9 GB raw, 60 % text that compresses, 40 % random bytes), 16 packs, **5 056 MB on disk**, deflate "fastest" as in a real archive. PC: i5-13600K, Samsung 990 PRO NVMe, Windows 11. Speeds are MB per second of pack file read, deep check (read, inflate, SHA-256 of every mail). The check is **CPU bound** (inflate + SHA-256, one thread) on this PC, not disk bound.

| Case | Full check of 5 056 MB | MB/s | 1 % estimate said |
| --- | --- | --- | --- |
| Local NVMe, file cache warm | 26.3 s | 192 | 29 s |
| Local NVMe, cold (cache flushed by writing 50 GB) | 35.7 s | 141 | 36 s |
| SMB loopback `\\localhost\c$\…`, cold | 36.9 s | 137 | 43 s |
| SMB loopback, warm | 34.3 s | 147 | – |
| Demo-sized archive (98 MB, 1 pack) | 0.5 s | 197 | 1 s |

The flat check (ZIP directory and journal only) of the 5 GB archive takes 0.1 s local and 0.3 s over SMB.

**SMB loopback is not a NAS.** It goes through the Windows SMB stack but has no network wire and no NAS disk, so it only shows that the SMB layer costs little. No real network share was measured (no NAS on this PC that may be used; creating a share needs admin). The NAS rows below are **calculated, not measured**, from assumed link speeds.

Time for a full check, `size / speed`:

| Speed | 1 GB | 10 GB | 50 GB | Source of the speed |
| --- | --- | --- | --- | --- |
| 141 MB/s | 7 s | 1 min 13 s | 6 min 3 s | measured, local NVMe cold |
| 40 MB/s | 26 s | 4 min 16 s | 21 min 20 s | the default throttle (what the scheduled check really does) |
| 100 MB/s | 10 s | 1 min 42 s | 8 min 32 s | assumed: NAS on Gigabit Ethernet |
| 50 MB/s | 20 s | 3 min 25 s | 17 min 4 s | assumed: slow NAS or loaded network |
| 20 MB/s | 51 s | 8 min 32 s | 42 min 40 s | assumed: Wi-Fi or VPN |

Even 10 GB on a slow link stays under the 20 minutes of the brief, so a single run would do. The cursor is built in anyway because 50 GB at the default throttle needs 21 minutes: it is then done in two runs. On a spinning-disk PC the local numbers will be lower; run `verify --full --dry-run --estimate` to get the figure for your own storage.

How to repeat: fill a scratch folder with `PackArchiveStore.PutAsync` (generated mail), read it back with `PackArchiveStore.VerifyPacksAsync(new PackVerifyOptions { Deep = true })`. The unit tests cover the throttle, the slice with cursor and the estimate maths (`PackVerifyTests`, `ScheduledVerificationTests`).

## Tests

```
dotnet test tests/Mailgrove.Cli.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Localization.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Store.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Sources.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Engine.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Index.Tests -p:Platform=x64
dotnet test tests/Mailgrove.App.Tests -p:Platform=x64
dotnet test tests/Mailgrove.E2E.Tests -p:Platform=x64
dotnet test tests/Mailgrove.Links.Tests -p:Platform=x64
dotnet test tests/Mailgrove.OutlookAddin.Tests -p:Platform=x64
```

All suites that need neither Docker nor Outlook, in one go (builds the agent and the solution first):

```
pwsh tools/test-all.ps1                 # Debug, without E2E
pwsh tools/test-all.ps1 -IncludeE2E     # plus the E2E suite (needs Docker)
```

Always run without `--no-build` for `-p:Platform=x64`, otherwise an older build output is tested.

Continuous integration (`.github/workflows/ci.yml`) runs on every push to `main` and every pull request on `windows-latest`: a check for packages with known advisories (`dotnet list package --vulnerable --include-transitive` must stay empty), the build with warnings as errors, and all suites from `tools/test-all.ps1`. The GreenMail E2E tests need a Linux container and run on a developer PC only (see [CONTRIBUTING.md](../CONTRIBUTING.md)). `Mailgrove.Outlook.LiveTests` need classic Outlook and also run on a developer PC only.

The localization tests check that every resource key exists in both languages, that every key used in code exists, that placeholders match, and that no German text is hard-coded in `src/` (synthetic German test data carries an `L10N-DATA` comment).

The sources tests and the E2E test need Docker (GreenMail container, loopback only). Without Docker they are skipped or the IMAP tests fail. The E2E test runs without fakes.

## Installer, updates and releases

The installer and the updates are [Velopack](https://velopack.io). `Mailgrove.Updates` holds everything on top of it; the app (dialog, settings, tray) and the command line (`mailgrove update check|apply`) both use it.

- **Install folder:** `%LOCALAPPDATA%\Mailgrove.App` (the pack id). It is not `%LOCALAPPDATA%\Mailgrove`: that folder holds your settings and the search index, and an uninstall removes the whole install folder. Inside: `Update.exe`, the launcher `Mailgrove.exe`, `current\` (the app, replaced by every update), and `addin\<version>\` (see below).
- **Hooks** (`Program.Main` runs `VelopackApp` first): after install and after every update the new version registers the `mailgrove://` link type to the app in `current\`, refreshes the autostart entry when the user has one, registers the Outlook add-in, points the scheduled task to the agent in `current\`, and adds `current\` to the user PATH (so `mailgrove` works in a new terminal). Before the uninstall the agent is stopped and all of this is removed again. A hook that fails is logged and never fails the install or update.
- **Outlook add-in and updates:** Outlook locks the add-in DLL while it runs, and an update replaces `current\`. So the hook copies `outlook-addin\` to `addin\<version>\` and registers the add-in from there. The old copy is deleted when Outlook no longer holds it; otherwise it stays until the next update. A running Outlook keeps using the old copy until it is restarted, then picks up the new one. The agent and the scheduled task live in `current\` and are not locked between runs.
- **Update dialog:** shows the release notes of all versions in between (rendered from the Markdown of the GitHub releases), with *Install update*, *Remind me later* (24 hours) and *Skip this version*. A release whose notes contain the marker `<!-- mailgrove:critical -->` (set by the label `release:critical`) cannot be skipped. *Install and relaunch* waits while an archive run holds the run lock.
- **Settings:** `updates.json` next to `settings.json`: automatic check (default on, at start and every 6 hours), automatic download and install (default off; the update installs at the next start, unless a run is active), the skipped version and the reminder time.
- **Tests:** `Mailgrove.Updates.Tests` runs the hooks against a fake registry root, a fake process runner and a fake process stopper. A process with `MAILGROVE_DATA_DIR` never touches the real registry or Task Scheduler in a hook; with `MAILGROVE_TEST_REGISTRY_ROOT=Software\MailgroveTest_<name>` it writes to that test key instead.

Releases: see "Releases" in [CONTRIBUTING.md](../CONTRIBUTING.md).

## Rename: Mailtresor became Mailgrove

Until December 2026 the product was called "Mailtresor". Names, folders and identifiers now say Mailgrove (`Mailgrove.App.exe`, `Mailgrove.Agent.exe`, `Mailgrove.OutlookAddin.dll`, data folder `%LOCALAPPDATA%\Mailgrove`, environment variables `MAILGROVE_*`, link type `mailgrove://`, new add-in CLSID). Existing installations are taken over at the first start:

- **Data folder:** if `%LOCALAPPDATA%\Mailtresor\settings.json` exists and there is no `%LOCALAPPDATA%\Mailgrove` yet, the old folder is moved at the first start of the app or agent (copied on errors). The old folder then holds `MOVED-TO-MAILGROVE.txt`. Archives at the storage locations are not touched; their paths stay as they are.
- **Registrations:** `Mailgrove.OutlookAddin.Register.exe install` and the app start remove the link type `mailtresor://`, the add-in `Mailtresor.OutlookAddin` with the old CLSID, the run entry and the old scheduled task, but only if the entry points to a Mailtresor file. Autostart and an enabled schedule carry over to Mailgrove.
- **Archive format:** unchanged. `format.json` keeps the identifier `mailtresor` (see [docs/FORMAT.md](FORMAT.md)); `mailgrove` is accepted when reading. The credential entry of an account or location keeps its old name; new entries start with `Mailgrove/`.

## Known limits

- Outlook COM (archive from Outlook, delete in Outlook, open an email in Outlook) needs classic Outlook. The new Outlook is not supported.
- PST import: with classic Outlook it runs through Outlook COM as `.msg` by default (lossless; the choice is under *Advanced*). Without Outlook, Mailgrove rebuilds the emails from the PST as `.eml`, which is lossy (a hint in settings says so).
- The scheduled task is created with `schtasks.exe`. The task XML is checked against the Task Scheduler schema in the tests but not installed.
- The Outlook paths are untested on a PC without classic Outlook beyond the presence logic and the IMAP-only setup test.
- `Win+Shift+F` can already be taken on a PC; the app says so and suggests `Ctrl+Alt+F` or similar.
- The fixed AppUserModelID regroups the window in the taskbar; a pinned shortcut of the exe has to be pinned again once.
