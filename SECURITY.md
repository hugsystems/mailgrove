# Security

## Reporting a vulnerability

Please report security problems privately, not in a public issue. Use GitHub's
[private vulnerability reporting](https://github.com/hugsystems/mailgrove/security/advisories/new) for this repository.

Include what you found, the version (Settings › About, or `mailgrove version`), and how to reproduce it. Do not attach real mail or passwords; a small synthetic example is enough.

You will get an answer within a few days. Fixes ship as a normal release; one that protects your data is marked critical, so the update dialog does not let you skip it.

## Supported versions

Only the latest release gets fixes. Mailgrove updates itself, so that is the version most people run.

## What Mailgrove does with your data

- Mail and the search index stay on your PC and on the storage locations you choose. Mailgrove has no server of its own and sends no telemetry.
- The only connection it makes on its own is the update check to `github.com/hugsystems/mailgrove`. You can switch it off in Settings › About.
- Passwords are kept in the Windows Credential Manager, never in `settings.json`, and the command line never takes a password as an argument.
- Mailgrove deletes from a mail source only after it has checked the archive copy.
