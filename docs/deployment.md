# Deployment: unattended installation and setup

Mailgrove has **no install-time settings**. The installer only installs. Everything else is done afterwards with the [command line](cli.md): `mailgrove setup ...`, or
`mailgrove config import file.json` plus `mailgrove credential set ...`. This keeps one way to configure Mailgrove, the same on a PC you set up by hand and on one you roll out.

## Install and uninstall silently

| Way | Install | Uninstall |
|---|---|---|
| Setup program | `Mailgrove-win-Setup.exe --silent` (per user, no administrator rights; `--installto <folder>` picks another folder) | `%LOCALAPPDATA%\Mailgrove.App\Update.exe --uninstall --silent` |
| MSI | `msiexec /i Mailgrove-win-Setup.msi /qn` (`VELOPACK_INSTALLDIR="D:\Apps\Mailgrove"` sets the folder) | `msiexec /x Mailgrove-win-Setup.msi /qn` |
| winget (after the package is accepted) | `winget install HugSystems.Mailgrove --silent` | `winget uninstall HugSystems.Mailgrove --silent` |

The install folder is `%LOCALAPPDATA%\Mailgrove.App`. Your settings and the search index stay in `%LOCALAPPDATA%\Mailgrove`, which an uninstall does not touch.

The installer adds the folder of `mailgrove.exe` to the user PATH and the uninstaller removes it again. A new console window is needed before `mailgrove` is found. The installer also registers the `mailgrove://` link type and, when classic Outlook is installed, the Outlook add-in. The uninstaller stops the agent and removes the link type, the add-in, the autostart entry and the scheduled task.

Updates work the same way for all three installers: the app checks GitHub Releases (see [development.md](development.md)). To keep a managed PC on a fixed version, switch *Automatically check for updates* off in Settings › About (it is stored in `updates.json` next to `settings.json`).

What was tried: the Setup program (silent install to a test folder, update from 1.0.0 to 1.0.1, silent uninstall; the registrations went to a test registry key). The MSI is built by the release workflow and was not installed during testing, because a per-machine install changes the whole PC. Try it on a test PC before you roll it out.

## One IMAP account and one network share, without a window

This is the sequence the end-to-end test `CliEndToEndTests` runs (with a local folder instead of the share and a test IMAP server). Run it as the user the archive is for,
because the password goes into that user's Windows Credential Manager and the share is reached with that user's rights.

```powershell
# 1. The password comes from your secret store into an environment variable of this process only. Never on the command line.
$env:MAILGROVE_IMAP_PASSWORD = Get-Secret -Name anna-imap -AsPlainText

# 2. Storage on the share, one IMAP account, daily at 02:00. Stores the password in the Credential Manager.
mailgrove setup --storage \\nas\mail-archive --imap-host imap.example.com --user anna@example.com --email anna@example.com `
                --password-env MAILGROVE_IMAP_PASSWORD --schedule daily --at 02:00 --json
if ($LASTEXITCODE -ne 0) { throw "setup failed ($LASTEXITCODE)" }

# 3. Check the login and the storage location before the first night.
mailgrove account test anna-example-com --json
mailgrove storage test --json            # all storage locations

# 4. First run now (long for a big mailbox), then check the archive.
mailgrove run --json
mailgrove verify --json

Remove-Item Env:MAILGROVE_IMAP_PASSWORD
```

Exit codes to act on: 0 ok, 1 error, 2 usage (including "needs --yes"), 3 partly done or busy, 4 archive not reachable, 130 cancelled. With `--json` every command prints one object, errors as
`{ "error": { "code", "message" } }`.

The account id is made from the email address (`anna@example.com` becomes `anna-example-com`); `mailgrove account list --json` shows it. `setup` on a PC that already has settings refuses with exit code 2 unless you add `--yes`.

### Deleting from the mailbox stays a separate, deliberate step

`setup` never turns deleting on. If you want it, after the first run and a look at `mailgrove status`:

```powershell
mailgrove retention set anna-example-com --delete --delete-older-than 365 --yes
```

`--yes` is required without a terminal. The answer lists the number of required copies and warns when there is only one.

### Roll out the same settings to many PCs

Set up one PC, then:

```powershell
mailgrove config export --out mailgrove-settings.json       # no passwords in it
# on every other PC:
mailgrove config import mailgrove-settings.json --dry-run     # shows what would change
mailgrove config import mailgrove-settings.json --yes
mailgrove credential set anna-example-com --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

`config import` validates the file first, keeps the old file as `settings.json.bak`, and never takes the local data folder from the file.

### After a lost PC

```powershell
mailgrove restore \\nas\mail-archive --dry-run
mailgrove restore \\nas\mail-archive
mailgrove credential set anna-example-com --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

Deleting from mailboxes stays paused after a restore until it is confirmed again (see [development.md](development.md)).

## Tested

- `CliEndToEndTests` (Docker, own GreenMail container `mailgrove-p5-cli-greenmail-*`): setup, account add, credential set from standard input, account test, run, search, retention with `--yes`, run, verify.
- `CliSafetyTests`, `RestoreCliTests`, `JsonSchemaTests`, `ParityTests`, `NoSecretOptionTests`.

Not tested here: a network share (a local folder stands in), the MSI, a real Outlook, the Windows Credential Manager and Task Scheduler (replaced by fakes in the tests).
