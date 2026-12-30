# Command line: `mailgrove`

Everything the window does, the command line does too. Scripts can run Mailgrove without the GUI. There is no network interface: no listener, no open port.

You type `mailgrove`. There is one program for the window and the command line, `Mailgrove.exe`: no arguments, a `mailgrove://` link or `--search` open the window; a command word (`status`, `search`, `run`, `help`, ...) runs the command line and never opens a window. The installer puts its folder on your PATH (open a new terminal). A build from source needs the full path.

`mailgrove` in a terminal runs `Mailgrove.com`, a small console program next to `Mailgrove.exe` that waits for the command and keeps redirected output intact (details in `development.md`).

**`Mailgrove.Agent.exe`** is internal. The scheduled task, the app's own runs (archive, sync, import) and the Outlook add-in start it. It runs the same commands. `Mailgrove.exe agent <command>` is the same as `Mailgrove.exe <command>`. You do not need it.

## Grammar

```
mailgrove <noun> <verb> [arguments] [options]
```

Options can stand anywhere after the command. `--name=value` works too. `--` ends the options. `--help` works at every level.

### Options for every command

| Option | Meaning |
|---|---|
| `--json` | One JSON object on stdout instead of text (see "JSON output"). |
| `--yes` | Confirm dangerous actions without asking (see "Dangerous actions"). |
| `--settings <path>` | Use another `settings.json`. |
| `--lang <system\|en\|de>` | Language of the output. Default: the language from the settings. |
| `--help` | Help for this level. |

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Done. |
| 1 | Error (the message says what went wrong). |
| 2 | Usage error: unknown command or option, missing argument, or a dangerous action without `--yes` and without a terminal. |
| 3 | Done in part, or busy: for example another run is already running. |
| 4 | The archive (storage location) is not reachable. |
| 130 | Cancelled (Ctrl+C, `mailgrove cancel`, or "no" at a question). |

## JSON output

`--json` prints one JSON object on stdout. Messages for people go to stderr. Every object has `"version": 1`. Errors look the same on every command:

```json
{ "version": 1, "error": { "code": "not-found", "message": "No account 'x'." } }
```

Codes: `usage`, `not-found`, `exists`, `invalid`, `blocked`, `confirmation-required`, `settings-invalid`, `settings-missing`, `already-running`, `share-unreachable`, `cancelled`, `not-supported`, `failed`. Messages are translated. Scripts should use `code` and the exit code.

Snapshot tests fix the schema (`tests/Mailgrove.Cli.Tests/Snapshots`). Fields are only added, never renamed or removed, unless `version` goes up. What each command prints:

| Command | Top-level fields |
|---|---|
| `version` | `name`, `appVersion`, `os`, `runtime` |
| `about` | `name`, `appVersion`, `publisher` |
| `account list` | `accounts[]`: `id`, `displayName`, `kind`, `enabled`, `oneTimeImport`, `host`, `port`, `ssl`, `emailAddress`, `pstFile`, `group`, `credentialTarget`, `credentialStored`, `retention` |
| `account show <id>` | `account` (as above) |
| `storage list` | `storages[]`: `id`, `displayName`, `kind`, `path`, `required`, `enabled`, `host`, `port`, `ssl`, `user`, `baseFolder`, `credentialTarget`, `credentialStored` |
| `storage status` | `storages[]`: `id`, `name`, `reachable`, `imap`, `packs`, `messages`, `totalPacks`, `totalMessages`, `missingPacks`, `missingBytes`, `complete`, `foreignArchive`, `error` |
| `schedule show` | `schedule`: `mode`, `dailyAt`, `active`, `runAtLogon`, `runOnIdle`, `catchUpMissedRuns`, `nextRunAt` |
| `schedule repair` | `schedule`: `mode`, `active`, `task` (the state before the repair: `ok`, `taskMissing`, `wrongAgentPath`, `notScheduled`, `unknown`), `repaired`. When the task cannot be created: exit 1 and `error` with the code `scheduleRepairFailed`. Without a `settings.json` nothing is created: exit 1, code `settings-missing` |
| `retention show` | `accounts[]`: `id`, `name`, `retention`; `requiredCopies`, `deletePaused`, `deletePausedReason` |
| `retention set` | `accounts[]`: `id`, `retention`; `warnings[]` (only when there are warnings), `dryRun` |
| `gobd on` / `gobd off` | `gobd`: `enabled`, `retentionYears`, `enabledAt`, `disabledAt`, `locksActive`; `on`: `anchored[]`, `notAnchoredYet[]`; `off`: `changed`; `dryRun` |
| `gobd status` | `gobd` (as above), `earliestUnlock`, `locations[]`: `path`, `chainChecked`, `ok`, `journalLines`, `auditEntries`, `problems[]` (`kind`, `file`, `line`, `message`), `notes[]`, `storage` (only with `--probe`) |
| `gobd export` | `ok`, `folder`, `mails`, `chainOk`, `problems[]` |
| `gobd procedure-doc` | `file`, `language`, `placeholders` |
| `config show` | `path`, `settings` (the whole `settings.json`, never a password) |
| `config validate` | `valid`, `problems[]` |
| `status` | `run`, `storages[]`, `lastRuns[]`, `deletePaused`, `archiveChangedAt` (when a run noticed that the archive was replaced or restored from an older state, until the search index is rebuilt; else `null`), `schedule`: `mode`, `active`, `task` (`ok`, `taskMissing`, `wrongAgentPath`, `notScheduled`, `unknown`), `repairCommand` (`mailgrove schedule repair` when the task needs repair, else `null`) |
| `runs list` / `runs show` | `runs[]` / `run`: `kind`, `state`, `startedAt`, `finishedAt`, `added`, `duplicates`, `deleted`, `wouldDelete`, `packs`, `bytes`, `scheduled`, `target`, `errors[]` |
| `run` | `outcome`, `ok`, `added`, `duplicates`, `deleted`, `wouldDelete`, `errors[]`, `message` |
| `import queue` | `workerRunning`, `position`, `batchTotal`, `status`, `entries[]`: `place`, `id`, `name`, `file`, `addresses[]`, `state` (`running`, `waiting`, `paused`), `processed`, `total`, `bytes`, `percent`, `from`, `to`, `message`; `damagedCopy` (the name under which a damaged queue file was put aside, else `null`) |
| `import-pst --queue` | `queued`, `added`, `rangeChanged` (it was in the queue with another time range and has the new one now), `id`, `name`, `place`, `total`, `workerStarted` |
| `import list` | `imports[]`: `id`, `name`, `file`, `address` (the main one), `addresses[]`, `lastImportedAt` |
| `search` | `total`, `shown`, `elapsedMs`, `note` (something to know about the hits, for example that some may only be in a replaced archive, or `null`), `hits[]`: `sha256`, `accountId`, `folder`, `date`, `from`, `subject`, `snippet`, `format`, `hasAttachments`, `messageId` |
| `preview <sha256>` | `sha256`, `format`, `date`, `from`, `to[]`, `cc[]`, `subject`, `text`, `html`, `htmlOmitted`, `textTruncated`, `blockedRemote`, `attachments[]` |
| `extract <sha256>` | `path`, `format`, `size`, `sha256` |
| `verify` | `ok`, `deep`, `uniqueMessages`, `targets[]`: `id`, `name`, `reachable`, `packs`, `messages`, `problems[]` (with `--estimate`: `estimate`, `targets[]`: `packs`, `totalBytes`, `sampledBytes`, `megabytesPerSecond`, `estimatedSeconds`) |
| `index status` | `exists`, `path`, `messages`, `accounts`, `sizeBytes` |
| `log tail` | `file`, `lines[]` |
| `restore` | `outcome`, `ok`, `message`, `deletePaused`, `indexedMessages`, `located`, `tombstoned`, `errors[]`, `plan` |
| `credential test` | `ok`, `target`, `message` |
| `update check` | `supported`, `currentVersion`, `updateAvailable`; with an update also `latestVersion`, `critical`, `notes` (`version`, `text`) |

## Passwords

No option takes a password as its value, so it never shows up in the process list, shell history or logs. Pass it on standard input or through an environment variable:

```
echo %PW% | mailgrove credential set anna --user anna@example.com --password-stdin
mailgrove credential set anna --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

`--password <value>`, `--pass <value>` and `--password=<value>` are refused with exit code 2. Passwords live in the Windows Credential Manager, never in `settings.json`, `config export` or `--json` output. `credential test` and `account test` only say whether the login worked.

## Dangerous actions

These need `--yes` without a terminal. At a terminal the command asks once, and anything but "y" cancels (exit code 130). Without a terminal and without `--yes` they change nothing and exit with code 2 (`confirmation-required`).

| Action | Why |
|---|---|
| `retention set --delete`, `--permanent` (turning it on) | Deleting from the mailbox. The answer shows the number of required copies; with fewer than two it warns. |
| `config import <file>` | Replaces all settings (the old file stays as `settings.json.bak`). |
| `account remove`, `storage remove`, `credential remove` | Removes configuration or a stored password (archive files are never touched). |
| `restore <path>` on a PC that already has accounts | Replaces the settings (the old file stays as `settings.json.bak`). |
| `setup` on a PC that already has a settings file | Replaces storage locations. |

`--dry-run` shows what would happen and changes nothing (`retention set`, `schedule set`, `config import`, `account remove`, `storage remove`, `storage refill`, `restore`, `setup`). The window and the command line share the same safety rules:

- The wait before deleting is at least 1 day. A smaller value is raised, with a warning.
- Deleting needs one required storage location. Deleting for good needs two.
- A location that deleting depends on cannot be removed, switched off or made optional.
- A one-time PST import and an OST store never delete from their source.
- After a restore, deleting stays off until you confirm it.

## Commands

Arguments in `<>` are required, in `[]` optional. `<id>` is the id from `account list` or `storage list`.

| Command | Arguments and options |
|---|---|
| `setup` | `--storage <path>` `--imap-host <name>` `--imap-port <n>` `--no-ssl` `--user <login>` `--email <address>` `--password-stdin` `--password-env <NAME>` `--pst <file>` `--pst-once` `--schedule hourly\|daily\|manual` `--at HH:mm` `--accept-defaults` `--dry-run` |
| `restore <path>` | `--dry-run` |
| `account list` / `account show <id>` | |
| `account add imap` | `--host` `--port` `--no-ssl` `--name` `--id` `--email` `--user` `--password-stdin` `--password-env` |
| `account add pst <file>` | `--once` (adds an import entry, not an account) `--name` `--id` |
| `import-pst <file>` | `--address <email>` (repeatable, or `a@x.com,b@x.com`) `--analyze` `--queue` `--from YYYY-MM-DD` `--to YYYY-MM-DD` (old form: `--account <id>`). A one-time import as an import entry; the same file again continues where it stopped. Without `--queue` the command runs the import and waits for it (as before). With `--queue` it puts the import at the end of the import queue, starts the background worker if none runs, and returns at once. A file that is in the queue already keeps its place and takes over a new time range; while it runs, another time range is refused (exit 3, `already-running`): pause it first. What another time range of the same file has archived is not archived again. |
| `import queue` | Shows the running import with progress and the waiting ones in order. |
| `import cancel <id>` / `import pause <id>` / `import resume <id>` | `cancel` stops the running import or takes a waiting one out of the queue (what was archived stays). `pause` stops a running import where it is or skips a waiting one; `resume` puts it back at its place and starts the worker if needed (`--no-worker`: only change the queue). |
| `import set <id>` | `--address <email>` (repeatable, or `none`) `--dry-run`. Changes the address(es) of an import afterwards; the address view follows. |
| `import list` / `import remove <id>` | `remove`: `--dry-run`. Removes only the entry (and its place in the queue); the archived emails stay and the PST file is not changed. |
| `account add outlook` | `--store-id` `--store-path` `--name` `--id` `--email` |
| `account set <id>` | `--name` `--enable` `--disable` `--host` `--port` `--ssl` `--no-ssl` `--email` `--exclude-folder <path>` (repeatable) `--clear-excluded` `--include-trash` `--no-trash` |
| `account remove <id>` | `--remove-credential` `--dry-run` |
| `account test <id>` / `account discover` | |
| `account group merge <id> <id>...` / `unmerge <id>` / `rename <group-id> <name>` | `merge`: `--name` |
| `storage list` / `storage status` | |
| `storage add [<path>]` | `--kind local\|smb\|imap` `--path` `--name` `--id` `--optional` `--host` `--port` `--no-ssl` `--base-folder` `--user` `--password-stdin` `--password-env` |
| `storage set <id>` | `--name` `--path` `--required` `--optional` `--enable` `--disable` `--host` `--port` `--ssl` `--no-ssl` `--user` `--base-folder` |
| `storage remove <id>` | `--remove-credential` `--dry-run` |
| `storage test [<id>]` | `--path` `--size-mb` |
| `storage analyze [<id>]` | `--path` |
| `storage refill [<id>]` | `--dry-run` |
| `schedule show` / `schedule set <hourly\|daily\|manual>` / `schedule repair` | `set`: `--at HH:mm` `--dry-run`; `repair`: creates the Windows task again if it is missing or starts another program, also from a portable copy (no options) |
| `retention show [<account-id>]` | |
| `retention set [<account-id>...]` | `--archive-older-than <days>` `--delete` `--no-delete` `--delete-older-than <days>` `--permanent` `--no-permanent` `--dry-run` (no account = all accounts) |
| `gobd on` / `gobd off` / `gobd status` | `on`: `--years 6\|8\|10` (default 10; asked at a terminal) `--dry-run`. `off`: `--dry-run`. `status`: `--probe` (also tests what the storage location allows). Details: [gobd.md](gobd.md) |
| `gobd export <folder>` | `--from YYYY-MM-DD` `--to YYYY-MM-DD`; the folder must be new or empty |
| `gobd procedure-doc <file.md>` | Follows `--lang`; an existing file needs `--yes` |
| `config show` / `config get <key>` / `config set <key> <value>` | `set` takes plain values only (`schedule.runAtLogon`, ...); accounts and storage locations have their own commands |
| `config export` | `--out <file>` |
| `config import <file>` | `--dry-run` |
| `config validate [<file>]` | |
| `credential set <account-id\|storage-id\|target>` | `--user` `--password-stdin` `--password-env` |
| `credential remove <...>` / `credential test <...>` | |
| `run` | `--account <id>` `--dry-run-delete` `--scheduled` |
| `cancel` / `status` | `cancel` asks the running command to stop. An import from the queue is paused: `import resume <id>` goes on with it, `import cancel <id>` takes it out. JSON: `requested`, `running`, `import` (the id of that import, or `null`). |
| `runs list` / `runs show [<n>]` | `list`: `--limit <n>` |
| `log tail` | `--lines <n>` |
| `search "<query>"` | `--limit` `--account` `--folder` `--from YYYY-MM-DD` `--to YYYY-MM-DD` |
| `preview <sha256>` | `--text-only` |
| `extract <sha256>` | `--out <file>` |
| `open <sha256>` | `--no-launch` |
| `verify` | `--deep` (`--full`) `--sample`; `--full --dry-run --estimate`: read about 1 % and say how long a full check takes |
| `index rebuild` / `index status` | |
| `addin status\|enable\|disable\|register\|unregister` | |
| `autostart on\|off` | |
| `hotkey set <keys>` | |
| `language set <system\|en\|de>` | |
| `update check` / `update apply` | Only for an installed copy (Setup.exe, MSI). `apply` downloads and installs when the command ends; it refuses while an archive run is active (exit 3). |
| `version` / `about [--licenses]` | |

### Search syntax

`search "<query>"`, the search box of the window, the quick search and the Outlook pane read the same text. All terms must match. Words, `"exact phrases"` and these operators (a value with spaces goes in quotes; the German forms `von:`, `an:`, `betreff:`, `inhalt:`, `anlage:`, `ordner:` and `hat:anhang` work too):

| Operator | Finds |
|---|---|
| `from:anna` | Sender (name or address) |
| `to:info` | Recipients; the index keeps To and Cc together |
| `cc:info` | Same field as `to:` (To and Cc) |
| `subject:invoice` | Subject |
| `body:word` | Text of the email only (not subject, sender or attachments) |
| `attachment:report.pdf` | File names of attachments (and the text found in them) |
| `folder:Inbox` | The folder, its subfolders, and a folder of that name anywhere (`folder:Projects` finds `Inbox/Projects`); not case sensitive |
| `after:2026-01-01` | On or after this day (ISO date, local time). Mails without a date are left out. A month (`after:2026-01`) or a year (`after:2026`) counts from its first day |
| `before:2026-03-31` | On or before this day, up to its last second. A month (`before:2026-03`) or a year (`before:2026`) counts to its last day. A value that is no date is an error (exit 2), not a search without it |
| `has:attachment` | Has an attachment |

Words and values are matched whole (a word at the end of the text also as a prefix while you type), ignore case and diacritics (`schafer` finds `Schäfer`). Everything you type is quoted for the index: operators, `OR`, `NEAR` or quotes in a value cannot break the search. The options `--account`, `--folder`, `--from` and `--to` of the command narrow the search in addition.

The old flat commands (`sync`, `accounts`, `import-pst`, `rebuild-index`, `test-storage`) still work and are not listed in the help. `import-pst` no longer needs `--account`.

## GUI action → CLI command

This table is `ParityMap` in `Mailgrove.Composition`. `ParityTests` fails when a `[RelayCommand]` has no row here or when the table differs from `ParityMap`.

<!-- parity-table:start -->
| GUI action | CLI command | Note |
|---|---|---|
| StartRun | `mailgrove run` |  |
| CancelRun | `mailgrove cancel` |  |
| RebuildIndex | `mailgrove index rebuild` | Writes the whole index; local only. |
| VerifyArchive | `mailgrove verify [--deep\|--sample]` |  |
| RefreshStorageStatus | `mailgrove storage status` |  |
| CancelSync | `mailgrove cancel` |  |
| CancelStorageTest | `Ctrl+C` | A running command is cancelled with Ctrl+C or by 'mailgrove cancel'. |
| UseSuggestedHotkey | `mailgrove hotkey set <keys>` |  |
| ResetHotkey | `mailgrove hotkey set Win+Shift+F` |  |
| FixSchedule | `mailgrove schedule repair` | The [Fix] button of the status bar: creates the Windows task again. |
| TurnOn | `mailgrove gobd on [--years 6\|8\|10]` | GoBD mode (Settings). Asks for the retention period. |
| TurnOff | `mailgrove gobd off` | GoBD mode. Only stops new protection; existing locks stay. |
| Setup assistant | `mailgrove setup` |  |
| Restore after losing the PC | `mailgrove restore <path>` |  |
| Search | `mailgrove search` |  |
| Advanced search | `mailgrove search` | The panel writes operators (from:, to:, cc:, subject:, body:, attachment:, folder:, after:, before:, has:attachment) into the search box; the command takes the same text. |
| Open message preview | `mailgrove preview` |  |
| Save message as file | `mailgrove extract` |  |
| Open message in Outlook | `mailgrove open` |  |
| List accounts | `mailgrove account list` |  |
| Show account details | `mailgrove account show` |  |
| Add account | `mailgrove account add` |  |
| Edit account | `mailgrove account set` |  |
| Remove account | `mailgrove account remove` | Needs --yes. |
| Check account connection | `mailgrove account test` |  |
| Find Outlook accounts | `mailgrove account discover` |  |
| Merge accounts | `mailgrove account group merge` |  |
| Unmerge account | `mailgrove account group unmerge` |  |
| Rename account group | `mailgrove account group rename` |  |
| Import PST once | `mailgrove import-pst` | --analyze shows mails, size, folders and time first; --address (several times for several addresses) sets the address; --from and --to take only a time range. |
| Put an import in the queue | `mailgrove import-pst --queue` | Returns at once. The import runs in the background, one after the other. |
| Show the import queue | `mailgrove import queue` |  |
| Pause or resume import | `mailgrove import pause\|resume` | A paused import continues where it stopped. |
| Cancel import | `mailgrove import cancel` | Also takes a waiting import out of the queue. What was archived stays. |
| List imports | `mailgrove import list` |  |
| Change the address of an import | `mailgrove import set` | --address (several times for several addresses), --address none for no address. The address view follows. |
| Remove import entry | `mailgrove import remove` | Needs --yes. Emails stay, the PST file is not changed. |
| Archive view (sources or addresses) | `mailgrove config set` | Key ui.archiveView: sources or addresses. |
| List storage locations | `mailgrove storage list` |  |
| Add storage location | `mailgrove storage add` |  |
| Edit storage location | `mailgrove storage set` |  |
| Remove storage location | `mailgrove storage remove` | Needs --yes. |
| Test storage location | `mailgrove storage test` |  |
| Analyze new storage location | `mailgrove storage analyze` |  |
| Refill storage location | `mailgrove storage refill` |  |
| Show schedule | `mailgrove schedule show` |  |
| Change schedule | `mailgrove schedule set` |  |
| Show retention | `mailgrove retention show` |  |
| Change retention | `mailgrove retention set` |  |
| Show GoBD status | `mailgrove gobd status` | Mode, earliest unlock day, chain check per storage location. |
| Export for a tax audit (GoBD) | `mailgrove gobd export <folder>` | --from and --to filter by mail date. |
| Procedure documentation template (GoBD) | `mailgrove gobd procedure-doc <file.md>` | Filled with the real settings, English or German (--lang). |
| Audit log (Runs page, filter Audit) | `mailgrove gobd status` | The window shows audit.jsonl; the export holds the file. |
| Show or edit settings | `mailgrove config show\|get\|set` |  |
| Export or import settings | `mailgrove config export\|import\|validate` |  |
| Store or remove a password | `mailgrove credential set\|remove\|test` |  |
| Show runs | `mailgrove runs list\|show` |  |
| Show status | `mailgrove status` |  |
| Show log | `mailgrove log tail` |  |
| Check search index | `mailgrove index status` |  |
| Outlook add-in | `mailgrove addin status\|enable\|disable\|register\|unregister` |  |
| Autostart | `mailgrove autostart on\|off` |  |
| Language | `mailgrove language set` |  |
| Check for updates | `mailgrove update check\|apply` |  |
| About and licenses | `mailgrove about [--licenses]` |  |
<!-- parity-table:end -->

## Known gaps

- **GUI and CLI share the rules by copy.** The CLI rules live in `Mailgrove.Composition` (`ConfigurationRetention`, `ConfigurationEdits`, `ConfigurationValidator`). The window has its own copies (`RetentionEditor`, `AccountItem`, `SettingsPage`, `OnboardingViewModel`). They agree today, but nothing forces it.
- **`update check` and `update apply`** only work for an installed copy. A build from source or the portable zip prints `supported: false`, and `update apply` exits with code 1.
- **`open` and `account discover`** need classic Outlook. Unit tests cover them with a fake session, not with Outlook.
- **`addin`, `autostart` and the scheduled task** change the registry and Task Scheduler. Tests use fakes, so only the arguments and stored settings are checked.
