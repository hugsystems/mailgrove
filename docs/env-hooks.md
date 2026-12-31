# Environment variables and start options (test and diagnosis hooks)

These switches exist for tests, screenshots and diagnosis. A normal installation sets none of them. They are not a public interface and may change between versions.

## Environment variables

| Variable | Read by | Effect |
|---|---|---|
| `MAILGROVE_DATA_DIR` | app, agent, add-in | Moves all local data (settings, index, staging, status, logs) to this folder instead of `%LOCALAPPDATA%\Mailgrove`. With it set, the app writes nothing to the user's registry, does not take over old Mailtresor data and does not create scheduled tasks. **Every test that starts the app or the agent sets it.** |
| `MAILGROVE_AGENT` | app (`AgentProcess`) | Full path of the agent exe to start, instead of `Mailgrove.Agent.exe` next to the app. Used by the E2E tests. |
| `MAILGROVE_NO_SCHEDULER` | app | `1` = never create or change the Windows scheduled task. |
| `MAILGROVE_LOG_ACTIVATION` | app | Path of a text file. When set, the app writes how a link or search was handed to a running instance (no mail content). |
| `MAILGROVE_ADDIN_LOG` | Outlook add-in | Path of the add-in log. Without it the add-in writes `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log`. The add-in tests set it so they never write to the real log. |
| `MAILGROVE_SYNC_PACK_DELAY_MS` | agent (`sync`) | Pause in milliseconds after each copied archive file, so a cancel in the middle of a refill can be reproduced. |
| `MAILGROVE_E2E_REPORT` | E2E tests | Path of the file the E2E report is written to. |
| `MAILGROVE_E2E_KEEP` | E2E tests | `1` keeps the data folder and the share after the run (for screenshots). The container and the credentials are always removed. |
| `MAILGROVE_PANE_SHOTS` | add-in tests | Folder for screenshots of the Outlook pane. |
| `WEBVIEW2_USER_DATA_FOLDER` | app (set by the app itself) | The WebView2 profile lives in `<data folder>\WebView2`. |

## App start options

`Mailgrove.exe --option [value]`

| Option | Effect |
|---|---|
| `--demo` | Fake data instead of the real archive; nothing is written to the registry. |
| `--lang system\|en\|de` | Forces the UI language. |
| `--theme dark\|light` | Forces the theme. |
| `--page archive\|runs\|settings` | Opens this page first. |
| `--search <text>`, `--select <n>`, `--scroll <0..1>` | Search, selection and scroll position for screenshots. |
| `--capture <png>`, `--capture-delay <s>`, `--capture-size <w>x<h>` | Renders the window content to a picture and exits; also works in a disconnected session. |
| `--demo-schedule off\|failed`, `--demo-run [dedup\|notices]`, `--demo-queue [damaged\|locked]`, `--demo-audit`, `--demo-restore`, `--demo-no-tray [n]`, `--dialog <name>` | Only with `--demo`: states and dialogs for screenshots (missing Windows task, running archive run or deduplication, finished run with notices, import queue, GoBD log, found archive, tray icon refused by Windows). |
| `--tray` | Starts in the tray without a window (autostart). |
| `--quicksearch` | Shows only the quick search window. |
| `--wait-for-pid <pid>` | Waits for that process to end before it starts (restart from the settings). |

## Logs

| File | Written by |
|---|---|
| `%LOCALAPPDATA%\Mailgrove\logs\app-crash.log` | The app: unhandled exceptions, failed start steps, errors from event handlers. One older generation is kept as `app-crash.log.1`. |
| `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log` | The Outlook add-in. |
| `%LOCALAPPDATA%\Mailgrove\logs\agent-yyyyMMdd.log` | The agent, one file per day, files older than 14 days are deleted at start. |

With `MAILGROVE_DATA_DIR` the logs go to `<that folder>\logs`. Logs never contain mail content.
