# Contributing to Mailgrove

Thanks for helping. This page covers what you need to build, test and change the code. For what the product does, see the [README](README.md).

## Set up

- Windows 10 22H2 or Windows 11, x64.
- .NET SDK 8.0.420 or a later 8.0.x feature band (`global.json`).
- Visual Studio 2022 with the ".NET desktop development" workload, or the .NET SDK and the Windows 10 SDK on their own.
- Docker Desktop with Linux containers, only for the GreenMail E2E and IMAP tests.
- Classic Outlook, only for `Mailgrove.Outlook.LiveTests`. Those tests skip themselves when Outlook is missing.

## Build and test

```
dotnet build src/Mailgrove.Agent
dotnet build Mailgrove.sln -p:Platform=x64
pwsh tools/test-all.ps1                 # all suites without Docker and Outlook
pwsh tools/test-all.ps1 -IncludeE2E     # plus E2E (Docker)
```

Always pass `-p:Platform=x64`, and build the agent first (the app copies its output). `tools/test-all.ps1` does both. If several builds run at once on one PC, give each its own output folder: `-ArtifactsPath <folder>` (the script) or `-p:UseArtifactsOutput=true -p:ArtifactsPath=<folder>` (dotnet).

CI runs the same script on `windows-latest` (warnings are errors) plus a check for vulnerable packages. A pull request must be green there.

The GreenMail E2E tests (`-IncludeE2E`) are **local only**. They need a Linux container, which GitHub's Windows runners cannot start, and the Windows Credential Manager and the Windows agent, which its Linux runners do not have. In CI they skip themselves; the E2E tests that need no Docker do run. Run the full set yourself when you touch sources, storage or the agent.

## Test data and your own mailbox

Tests and screenshots must never touch your real data. Set `MAILGROVE_DATA_DIR` to a temporary folder for everything that starts the app or the agent. Do not point tests at your real mailbox, PST files or `%LOCALAPPDATA%\Mailgrove`. The environment variables and start options for tests are listed in [docs/env-hooks.md](docs/env-hooks.md).

## Code style

- `.editorconfig` holds the formatting rules; your editor picks it up. Nullable reference types are on.
- Code, comments, log lines and developer docs are in English.
- Every text a user can see goes into the resource files, English and German, never into the code. Use the du-form in German and the terms in [docs/glossary.md](docs/glossary.md). The writing rules are in [docs/ui-copy-review.md](docs/ui-copy-review.md). The localization tests fail when a key is missing in one language or German text is hard-coded.
- The agent is the only writer to the archive and the index. The app reads.
- Archive files are never changed after sealing. Anything that deletes from a source needs a test.

## Dependencies and licenses

- Pin exact package versions. Run `dotnet list package --vulnerable --include-transitive` after every change; the result must be empty.
- A new package needs a license that allows redistribution. Add it to [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) with version and license. No GPL or LGPL.
- The Outlook add-in is .NET Framework 4.8 on purpose. Do not add packages to it unless it cannot work without them; Outlook has no `app.config` for binding redirects.

## Pull requests and releases

Mailgrove uses GitHub Flow, and every merged pull request is a release.

1. Branch from `main`, change, open a pull request.
2. Give the PR a [conventional](https://www.conventionalcommits.org) title, for example `fix: keep the add-in registered after an update` or `feat: remove duplicates by header`. The title becomes the line in the release notes that users read in the update dialog, so write it for them.
3. CI must be green. Merges are squash merges only; the branch is deleted afterwards.
4. After the merge, the `Release` workflow builds, tests, packages and publishes the new version. No one tags by hand.

The version comes from the latest release: a patch bump by default. Labels on the PR change that:

| Label | Effect |
|---|---|
| `release:minor` | `1.4.2` becomes `1.5.0` |
| `release:major` | `1.4.2` becomes `2.0.0` (wins over `release:minor`) |
| `release:critical` | Same version rule as without a label. The update dialog hides *Skip this version* for this release. Use it for security fixes and data-safety fixes. |

An explicit version can be set with *Run workflow* (`workflow_dispatch`); it must be higher than the latest release. The first release, 1.0.0, was started that way.

Signing: when the repository secrets `SIGNPATH_API_TOKEN` and `SIGNPATH_ORGANIZATION_ID` exist, the release is signed with SignPath. Without them the workflow says so and publishes unsigned. For winget, `WINGET_PAT` lets the workflow open the pull request to `microsoft/winget-pkgs`; without it the manifest is attached to the workflow run.

Rules for any PR:

- Keep a change focused. Say what changed and why, and how you tested it.
- Add or update tests with the change. A bug fix starts with a test that fails.
- Do not commit build output, `settings.json`, credentials or mail content.

## License

By contributing you agree that your contribution is released under the project license in [LICENSE](LICENSE).
