<p align="center">
  <img src="src/Mailgrove.App/Assets/mailgrove-256.png" width="128" alt="">
</p>

<h3 align="center">Mailgrove</h3>

<p align="center">
  Open-source email archive for Windows and Outlook.
</p>

<p align="center">
  <img src="docs/screenshots/public/archive-light.png" width="720" alt="Mailgrove showing an archive with a folder tree, a result list and a message">
</p>

## Install

Download `Mailgrove-win-Setup.exe` from [Releases](https://github.com/hugsystems/mailgrove/releases/latest) and run it. It installs for your user, needs no administrator rights and starts Mailgrove when it is done.

For managed PCs there is an MSI, `Mailgrove-win-Setup.msi`, which can also install per machine. Silent options are in [docs/deployment.md](docs/deployment.md). winget will follow once the package is accepted: `winget install HugSystems.Mailgrove`.

Mailgrove updates itself. When a new version is out, it shows what changed and asks. *Skip this version* and *Remind me later* are there too. To look right now, use *Check for updates* in Settings › About or in the tray menu, or run `mailgrove update check`. You can switch the checks off, or let it install updates by itself, in Settings › About.

The builds are not code-signed yet. Windows SmartScreen may say "Windows protected your PC": choose *More info*, then *Run anyway*.

Requires Windows 10 22H2 or Windows 11 (x64). Nothing else to install.

## How it works

1. Add your accounts: IMAP, classic Outlook, or PST files. The setup assistant finds your Outlook accounts.
2. Choose where the archive lives: a local folder, a network share, or an extra copy on an IMAP server.
3. Mailgrove saves new mail on a schedule. Every archive file is checked after it is written.
4. Search all of it in the window, with a hotkey (`Win+Shift+F`), or from a pane inside Outlook.

Mailgrove can delete mail from the source, but only when it has checked that the archive holds a complete copy. This is off until you turn it on.

The archive is made of ordinary ZIP files with the original `.eml` and `.msg` messages. You can read it without Mailgrove ([format](docs/FORMAT.md)). Passwords stay in the Windows Credential Manager.

<p align="center">
  <img src="docs/screenshots/public/quick-search.png" width="560" alt="The quick search window">
</p>

## Command line

The installer adds `mailgrove` to your PATH. Open a new terminal afterwards.

```sh
mailgrove status             # archive, storage locations, last runs
mailgrove search "invoice"   # search the archive
mailgrove run                # archive now
mailgrove update check       # is there a newer version?
mailgrove help               # all commands
```

Everything the window does is also a command, with `--json` output for scripts. See [docs/cli.md](docs/cli.md).

## Build

Needs Windows, the .NET SDK from `global.json` and the Windows 10 SDK.

```sh
dotnet build src/Mailgrove.Agent
dotnet build Mailgrove.sln -p:Platform=x64
pwsh tools/test-all.ps1
```

More in [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/development.md](docs/development.md).

## License

MIT, see [LICENSE](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
