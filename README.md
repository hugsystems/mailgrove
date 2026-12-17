<p align="center">
  <img src="src/Mailgrove.App/Assets/mailgrove-256.png" width="128" alt="">
</p>

<h3 align="center">Mailgrove</h3>

<p align="center">
  Archives your email on Windows and keeps it searchable.
</p>

<p align="center">
  <img src="docs/screenshots/public/archive-light.png" width="720" alt="">
</p>

## Install

Download the latest version from [Releases](https://github.com/hugsystems/mailgrove/releases/latest) and run it. Mailgrove updates itself.

Requires Windows 10 22H2 or Windows 11. The app is not code-signed yet, so Windows may show a SmartScreen warning.

## How It Works

1. Add your mail accounts: IMAP, Outlook or PST files.
2. Choose where the archive goes: a local folder or a network share.
3. Mailgrove saves new mail every hour. Search it in the app or right in Outlook.

The archive is plain ZIP files with the original messages, so you can open it without Mailgrove. Passwords stay in the Windows Credential Manager.

Mailgrove supports GoBD-compliant archiving ([GoBD mode](docs/gobd.md)). The operator is responsible for compliance and the procedure documentation. Mailgrove is not certified.

## Command Line

```sh
mailgrove status           # Show accounts and the last run
mailgrove search invoice   # Search the archive
mailgrove run              # Archive now
mailgrove help             # List all commands
```

## Build

```sh
dotnet build Mailgrove.sln -p:Platform=x64
pwsh tools/test-all.ps1
```

## License

MIT, see [LICENSE](LICENSE).
