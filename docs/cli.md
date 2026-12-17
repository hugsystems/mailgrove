# Command line: `mailgrove`

Everything you can do in the Mailgrove window you can do from the command line, so that scripts and AI agents can run Mailgrove without the GUI.
There is no network interface: no HTTP listener, no open port. The command line runs locally only.

`mailgrove.exe` is the same program as `Mailgrove.Agent.exe` (a copy of the apphost next to it). `Mailgrove.Agent.exe` stays for the scheduled task, the
app and the Outlook add-in. The installer puts the folder of `mailgrove.exe` on the user PATH (a new terminal is needed). A copy built from source is called by its full path.

## Grammar

```
mailgrove <noun> <verb> [arguments] [options]
```

Options may stand anywhere after the command; `--name=value` works too; `--` ends the options (an argument that starts with a dash goes behind it).
`mailgrove --help`, `mailgrove <noun> --help` and `mailgrove <noun> <verb> --help` explain every level.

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

Code 4 is an addition to the list of the first draft (0, 1, 2, 3, 130); the app and the Outlook add-in already relied on it.

## JSON output

`--json` prints exactly one JSON object on stdout; messages for people go to stderr. Every object has `"version": 1`.
Errors have the same shape on every command (exit code 1, 2, 3, 4 or 130 with it):

```json
{ "version": 1, "error": { "code": "not-found", "message": "No account 'x'." } }
```

Codes seen so far: `usage`, `not-found`, `exists`, `invalid`, `blocked`, `confirmation-required`, `settings-invalid`, `already-running`, `share-unreachable`, `cancelled`,
`not-supported`, `failed`. Messages are written for people and are translated; scripts should use `code` and the exit code.

The schema is fixed by snapshot tests (`tests/Mailgrove.Cli.Tests/Snapshots/*.txt`: one line per property path and type). A field is only added, never renamed or removed,
without raising `version`. What each command prints:

| Command | Top-level fields |
|---|---|
| `version` | `name`, `appVersion`, `os`, `runtime` |
| `about` | `name`, `appVersion`, `publisher` |
| `account list` | `accounts[]`: `id`, `displayName`, `kind`, `enabled`, `oneTimeImport`, `host`, `port`, `ssl`, `emailAddress`, `pstFile`, `group`, `credentialTarget`, `credentialStored`, `retention` |
| `account show <id>` | `account` (as above) |
| `storage list` | `storages[]`: `id`, `displayName`, `kind`, `path`, `required`, `enabled`, `host`, `port`, `ssl`, `user`, `baseFolder`, `credentialTarget`, `credentialStored` |
| `storage status` | `storages[]`: `id`, `name`, `reachable`, `imap`, `packs`, `messages`, `totalPacks`, `totalMessages`, `missingPacks`, `missingBytes`, `complete`, `foreignArchive`, `error` |
| `schedule show` | `schedule`: `mode`, `dailyAt`, `active`, `runAtLogon`, `runOnIdle`, `catchUpMissedRuns`, `nextRunAt` |
| `retention show` | `accounts[]`: `id`, `name`, `retention`; `requiredCopies`, `deletePaused`, `deletePausedReason` |
| `retention set` | `accounts[]`: `id`, `retention`; `warnings[]` (only when there are warnings), `dryRun` |
| `config show` | `path`, `settings` (the whole `settings.json`, never a password) |
| `config validate` | `valid`, `problems[]` |
| `status` | `run`, `storages[]`, `lastRuns[]`, `deletePaused` |
| `runs list` / `runs show` | `runs[]` / `run`: `kind`, `state`, `startedAt`, `finishedAt`, `added`, `duplicates`, `deleted`, `wouldDelete`, `packs`, `bytes`, `scheduled`, `target`, `errors[]` |
| `run` | `outcome`, `ok`, `added`, `duplicates`, `deleted`, `wouldDelete`, `errors[]`, `message` |
| `search` | `total`, `shown`, `elapsedMs`, `hits[]`: `sha256`, `accountId`, `folder`, `date`, `from`, `subject`, `snippet`, `format`, `hasAttachments`, `messageId` |
| `preview <sha256>` | `sha256`, `format`, `date`, `from`, `to[]`, `cc[]`, `subject`, `text`, `html`, `htmlOmitted`, `textTruncated`, `blockedRemote`, `attachments[]` |
| `extract <sha256>` | `path`, `format`, `size`, `sha256` |
| `verify` | `ok`, `deep`, `uniqueMessages`, `targets[]`: `id`, `name`, `reachable`, `packs`, `messages`, `problems[]` |
| `index status` | `exists`, `path`, `messages`, `accounts`, `sizeBytes` |
| `log tail` | `file`, `lines[]` |
| `restore` | `outcome`, `ok`, `message`, `deletePaused`, `indexedMessages`, `located`, `tombstoned`, `errors[]`, `plan` |
| `credential test` | `ok`, `target`, `message` |
| `update check` | `supported`, `currentVersion`, `updateAvailable`; with an update also `latestVersion`, `critical`, `notes` (`version`, `text`) |

Arrays that were empty when the snapshot was taken (`attachments[]`, `cc[]`, `problems[]`) are fixed as arrays, but not by the shape of their elements.

## Passwords

No option takes a password as its value, so a password never shows up in the process list, in shell history or in a log. Give it on standard input or by the name of an
environment variable:

```
echo %PW% | mailgrove credential set anna --user anna@example.com --password-stdin
mailgrove credential set anna --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

`--password <value>`, `--pass <value>` and `--password=<value>` are refused with exit code 2, and the message does not repeat the value. Passwords are kept in the Windows
Credential Manager, never in `settings.json`, never in `config export` and never in `--json` output. `credential test` and `account test` log in with the stored password and
print only whether it worked.

## Dangerous actions

These need `--yes` when there is no terminal (a script, an agent). At a terminal the command asks once; anything but "y" cancels with exit code 130.
Without a terminal and without `--yes` they refuse with exit code 2 and the code `confirmation-required`, and change nothing.

| Action | Why |
|---|---|
| `retention set --delete`, `--permanent` (turning it on) | Deleting from the mailbox. The answer shows the number of required copies; with fewer than two it warns. |
| `config import <file>` | Replaces all settings (the old file stays as `settings.json.bak`). |
| `account remove`, `storage remove`, `credential remove` | Removes configuration or a stored password (archive files are never touched). |
| `restore <path>` on a PC that already has accounts | Replaces the settings (the old file stays as `settings.json.bak`). |
| `setup` on a PC that already has a settings file | Replaces storage locations. |

`--dry-run` shows what would happen and changes nothing (`retention set`, `schedule set`, `config import`, `account remove`, `storage remove`, `storage refill`, `restore`, `setup`).
The safety rules of the window apply unchanged, because the command line uses the same rules (`Mailgrove.Composition`, `ConfigurationRetention` and `ConfigurationEdits`):

- the wait before deleting is at least 1 day (a smaller value is raised to 1, with a warning);
- deleting needs at least one required storage location; deleting for good needs at least two;
- a storage location that deleting depends on cannot be removed, switched off or made optional;
- a one-time PST import and an OST store never delete from their source;
- deleting stays off for the pause after a restore, until it is confirmed.

## Commands

Arguments in `<>` are required, in `[]` optional. `<id>` is the id from `account list` or `storage list`.

| Command | Arguments and options |
|---|---|
| `setup` | `--storage <path>` `--imap-host <name>` `--imap-port <n>` `--no-ssl` `--user <login>` `--email <address>` `--password-stdin` `--password-env <NAME>` `--pst <file>` `--pst-once` `--schedule hourly\|daily\|manual` `--at HH:mm` `--accept-defaults` `--dry-run` |
| `restore <path>` | `--dry-run` |
| `account list` / `account show <id>` | |
| `account add imap` | `--host` `--port` `--no-ssl` `--name` `--id` `--email` `--user` `--password-stdin` `--password-env` |
| `account add pst <file>` | `--once` `--name` `--id` |
| `account add outlook` | `--store-id` `--store-path` `--name` `--id` `--email` |
| `account set <id>` | `--name` `--enable` `--disable` `--host` `--port` `--ssl` `--no-ssl` `--email` `--exclude-folder <path>` (repeatable) `--clear-excluded` |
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
| `schedule show` / `schedule set <hourly\|daily\|manual>` | `set`: `--at HH:mm` `--dry-run` |
| `retention show [<account-id>]` | |
| `retention set [<account-id>...]` | `--archive-older-than <days>` `--delete` `--no-delete` `--delete-older-than <days>` `--permanent` `--no-permanent` `--dry-run` (no account = all accounts) |
| `config show` / `config get <key>` / `config set <key> <value>` | `set` takes plain values only (`schedule.runAtLogon`, ...); accounts and storage locations have their own commands |
| `config export` | `--out <file>` |
| `config import <file>` | `--dry-run` |
| `config validate [<file>]` | |
| `credential set <account-id\|storage-id\|target>` | `--user` `--password-stdin` `--password-env` |
| `credential remove <...>` / `credential test <...>` | |
| `run` | `--account <id>` `--dry-run-delete` `--scheduled` |
| `cancel` / `status` | |
| `runs list` / `runs show [<n>]` | `list`: `--limit <n>` |
| `log tail` | `--lines <n>` |
| `search "<query>"` | `--limit` `--account` `--folder` `--from YYYY-MM-DD` `--to YYYY-MM-DD` |
| `preview <sha256>` | `--text-only` |
| `extract <sha256>` | `--out <file>` |
| `open <sha256>` | `--no-launch` |
| `verify` | `--deep` `--sample` |
| `index rebuild` / `index status` | |
| `addin status\|enable\|disable\|register\|unregister` | |
| `autostart on\|off` | |
| `hotkey set <keys>` | |
| `language set <system\|en\|de>` | |
| `update check` / `update apply` | Only for an installed copy (Setup.exe, MSI). `apply` downloads and installs when the command ends; it refuses while an archive run is active (exit 3). |
| `version` / `about [--licenses]` | |

The first flat commands of the agent (`sync`, `accounts`, `import-pst`, `rebuild-index`, `test-storage`) still work for old scripts and are not listed in the help.

## GUI action → CLI command

The same table is `ParityMap` in `Mailgrove.Composition`. A test (`ParityTests`) reads every `[RelayCommand]` in the ViewModels and fails when one has no row here,
and when this table differs from `ParityMap`.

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
| Setup assistant | `mailgrove setup` |  |
| Restore after losing the PC | `mailgrove restore <path>` |  |
| Search | `mailgrove search` |  |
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
| Import PST once | `mailgrove account add pst --once / mailgrove import-pst` |  |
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

- **GUI and CLI share the rules by copy, not by one code path.** The safety rules of the CLI are in `Mailgrove.Composition` (`ConfigurationRetention`, `ConfigurationEdits`,
  `ConfigurationValidator`) and are tested there. The window still has its own copies (`RetentionEditor`, `AccountItem`, `SettingsPage`, `OnboardingViewModel`). They agree today, but nothing
  forces them to. The next step is to call the shared services from those ViewModels.
- **`update check` and `update apply`** work for an installed copy only. A build from source or the portable zip has no installer to update it: `update check` prints `supported: false` and `update apply` exits with code 1.
- **`open` and `account discover` need classic Outlook.** They are covered by the shared code and by unit tests with a fake session, but were not run against Outlook here.
- **`addin`, `autostart` and the scheduled task** change the registry and the Task Scheduler. The tests replace both with a fake, so only the arguments and the stored settings are tested.
