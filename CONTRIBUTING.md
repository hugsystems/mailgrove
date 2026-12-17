# Contributing to Mailgrove

Thanks for helping. This page covers building, testing and changing the code. For what Mailgrove does, see the [README](README.md).

## Set up

- Windows 10 22H2 or Windows 11, x64.
- .NET SDK 8.0.420 or a later 8.0.x (`global.json`).
- Visual Studio 2022 with the ".NET desktop development" workload, or the .NET SDK plus the Windows 10 SDK.
- Docker Desktop with Linux containers, only for the GreenMail tests.
- Classic Outlook, only for `Mailgrove.Outlook.LiveTests`. They skip themselves without it.

## Build and test

```
dotnet build src/Mailgrove.Agent
dotnet build Mailgrove.sln -p:Platform=x64
pwsh tools/test-all.ps1                 # everything without Docker and Outlook
pwsh tools/test-all.ps1 -IncludeE2E     # plus the E2E tests (Docker)
```

Always pass `-p:Platform=x64` and build the agent first, because the app copies its output. `tools/test-all.ps1` does both. For parallel builds, give each its own folder with `-ArtifactsPath <folder>`.

CI runs the same script on `windows-latest` with warnings as errors, plus a check for vulnerable packages. A pull request must be green.

The GreenMail tests run locally only. They need a Linux container, which GitHub's Windows runners cannot start. Its Linux runners have no Windows Credential Manager and no Windows agent. In CI they skip themselves. Run them when you touch sources, storage or the agent.

## Test data

Tests and screenshots must never touch your real data. Set `MAILGROVE_DATA_DIR` to a temporary folder for anything that starts the app or the agent. The variables and start options for tests are in [docs/env-hooks.md](docs/env-hooks.md).

## Code style

- `.editorconfig` has the formatting rules. Nullable reference types are on.
- Code, comments, logs and developer docs are in English.
- Text a user can see goes into the resource files, in English and German, never into the code. German uses the du-form and the terms in [docs/glossary.md](docs/glossary.md). Writing rules: [docs/ui-copy-review.md](docs/ui-copy-review.md). The localization tests catch missing keys and hard-coded German.
- Only the agent writes to the archive and the index. The app reads.
- Archive files never change after sealing. Anything that deletes from a source needs a test.

## Dependencies

- Pin exact versions. After a change, `dotnet list package --vulnerable --include-transitive` must be empty.
- A new package needs a license that allows redistribution (no GPL or LGPL). Add it to [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- The Outlook add-in is .NET Framework 4.8 on purpose. Outlook has no `app.config` for binding redirects, so add packages there only when you must.

## Pull requests and releases

Mailgrove uses GitHub Flow. Every merged pull request is a release.

1. Branch from `main`, make the change, open a pull request.
2. Use a [conventional](https://www.conventionalcommits.org) title, such as `fix: keep the add-in registered after an update`. It becomes a line in the release notes that users read in the update dialog.
3. CI must be green. Merges are squash merges, and the branch is deleted afterwards.
4. The `Release` workflow then builds, tests, packages and publishes. Nobody tags by hand.

The version is a patch bump from the latest release. Labels change that:

| Label | Effect |
|---|---|
| `release:minor` | `1.4.2` becomes `1.5.0` |
| `release:major` | `1.4.2` becomes `2.0.0` (wins over `release:minor`) |
| `release:critical` | Same version rule. The update dialog hides *Skip this version*. Use it for security and data-safety fixes. |

*Run workflow* sets an explicit version, which must be higher than the latest release. 1.0.0 was started that way.

Signing needs the secrets `SIGNPATH_API_TOKEN` and `SIGNPATH_ORGANIZATION_ID`. Without them the release is unsigned. `WINGET_PAT` lets the workflow open the pull request to `microsoft/winget-pkgs`. Without it the manifest is attached to the run.

For every PR:

- Keep it focused. Say what changed, why, and how you tested it.
- Add or update tests. A bug fix starts with a failing test.
- Do not commit build output, `settings.json`, credentials or mail.

## License

Your contribution is released under the project license in [LICENSE](LICENSE).
