# Deployment: unattended install and setup

The installer only installs. Everything else is done afterwards with the [command line](cli.md): `mailgrove setup ...`, or `mailgrove config import file.json` plus `mailgrove credential set ...`. There is one way to configure Mailgrove, on a PC you set up by hand and on one you roll out.

## Install and uninstall silently

| Way | Install | Uninstall |
|---|---|---|
| Setup program | `Mailgrove-Setup.exe --silent` (per user, no admin rights; `--installto <folder>` picks another folder) | `%LOCALAPPDATA%\Mailgrove.App\Update.exe --uninstall --silent` |
| MSI | `msiexec /i Mailgrove-Setup.msi /qn` (`VELOPACK_INSTALLDIR="D:\Apps\Mailgrove"` sets the folder) | `msiexec /x Mailgrove-Setup.msi /qn` |
| winget (once accepted) | `winget install HugSystems.Mailgrove --silent` | `winget uninstall HugSystems.Mailgrove --silent` |

The install folder is `%LOCALAPPDATA%\Mailgrove.App`. Settings and the search index stay in `%LOCALAPPDATA%\Mailgrove`. An uninstall leaves them alone.

The installer adds the install folder (`Mailgrove.exe` and `Mailgrove.com`) to the user PATH (open a new terminal), registers the `mailgrove://` link type, and registers the Outlook add-in if classic Outlook is installed. The uninstaller stops the agent (`Mailgrove.Agent.exe`) and removes all of that, plus the autostart entry and the scheduled task.

All three installers update the same way, from GitHub Releases (see [development.md](development.md)). To pin a managed PC to one version, switch *Automatically check for updates* off in Settings › About. It is stored in `updates.json` next to `settings.json`.

Tested: the Setup program (silent install to a test folder, update from 1.0.0 to 1.0.1, silent uninstall, with registrations going to a test registry key). Not tested: the MSI, because a per-machine install changes the whole PC. Try it on a test PC first.

## One IMAP account and one network share, without a window

This is the sequence `CliEndToEndTests` runs, with a local folder instead of the share. Run it as the user the archive is for. The password goes into that user's Credential Manager, and the share is reached with that user's rights.

```powershell
# 1. The password goes into an environment variable of this process only, never onto the command line.
$env:MAILGROVE_IMAP_PASSWORD = Get-Secret -Name anna-imap -AsPlainText

# 2. Storage on the share, one IMAP account, daily at 02:00.
mailgrove setup --storage \\nas\mail-archive --imap-host imap.example.com --user anna@example.com --email anna@example.com `
                --password-env MAILGROVE_IMAP_PASSWORD --schedule daily --at 02:00 --json
if ($LASTEXITCODE -ne 0) { throw "setup failed ($LASTEXITCODE)" }

# 3. Check the login and the storage before the first night.
mailgrove account test anna-example-com --json
mailgrove storage test --json

# 4. First run (long for a big mailbox), then check the archive.
mailgrove run --json
mailgrove verify --json

Remove-Item Env:MAILGROVE_IMAP_PASSWORD
```

Exit codes: 0 ok, 1 error, 2 usage (including "needs --yes"), 3 partly done or busy, 4 archive not reachable, 130 cancelled. With `--json`, errors look like `{ "error": { "code", "message" } }`.

The account id comes from the email address: `anna@example.com` becomes `anna-example-com`. `mailgrove account list --json` shows it. `setup` on a PC that already has settings exits with code 2 unless you add `--yes`.

### Deleting from the mailbox

`setup` never turns deleting on. To enable it after the first run:

```powershell
mailgrove retention set anna-example-com --delete --delete-older-than 365 --yes
```

Without a terminal, `--yes` is required. The answer shows the number of required copies and warns if there is only one.

### Same settings on many PCs

```powershell
mailgrove config export --out mailgrove-settings.json       # no passwords in it
# on every other PC:
mailgrove config import mailgrove-settings.json --dry-run
mailgrove config import mailgrove-settings.json --yes
mailgrove credential set anna-example-com --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

`config import` checks the file first, keeps the old one as `settings.json.bak`, and never takes the local data folder from the file.

### After a lost PC

```powershell
mailgrove restore \\nas\mail-archive --dry-run
mailgrove restore \\nas\mail-archive
mailgrove credential set anna-example-com --user anna@example.com --password-env MAILGROVE_IMAP_PASSWORD
```

Deleting stays paused after a restore until you confirm it.

## Tests

- `CliEndToEndTests` (Docker, own GreenMail container): setup, account add, credential from standard input, account test, run, search, retention with `--yes`, run, verify.
- `CliSafetyTests`, `RestoreCliTests`, `JsonSchemaTests`, `ParityTests`, `NoSecretOptionTests`.

Not covered: a real network share (a local folder stands in), the MSI, real Outlook, and the real Credential Manager and Task Scheduler (fakes in the tests).

## Update from 1.1.0

The program was `Mailgrove.App.exe` plus a copy `mailgrove.exe`; it is now `Mailgrove.exe` plus `Mailgrove.com`. The pack ID and the install folder (`%LOCALAPPDATA%\Mailgrove.App`) do not change. Because `mailgrove.exe` and `Mailgrove.exe` differ only in case, 1.2.0 ships without a delta package (Velopack's delta patch would drop the renamed file): the update downloads the full package once (about 80 MB). The release workflow detects such case-only renames by itself. The update hook (it has 15 seconds on update) runs in the new version and re-registers the `mailgrove://` link, the start-with-Windows entry and the Outlook add-in with `Mailgrove.exe`, writes the scheduled task again (it still starts `Mailgrove.Agent.exe`), keeps the PATH entry (the same folder) and deletes the old `mailgrove.exe` and `Mailgrove.App.exe` if they are still there. The release files are called `Mailgrove-Setup.exe`, `Mailgrove-Setup.msi` and `Mailgrove-Portable.zip` (the update feed files keep their names).
