# Outlook add-in and search links

Search the Mailgrove archive from classic Outlook: a tab *Mailgrove*, a group *Mailgrove* with the large button *Mailgrove search* on the *Home* tab, and the entry *Search Mailgrove* with three choices in the context menu of an email. The button shows and hides the **docked *Mailgrove* pane** on the right of the Explorer (section "The Mailgrove pane" below): type, results appear at once, and below them the reading preview. The app stays closed. The earlier route (a `mailgrove://search?...` link through the Windows shell, the app takes over the search) remains for *Open Mailgrove*, for *Show in Mailgrove* and as a fallback.

The language of the add-in follows the Office UI language (`LanguageSettings.LanguageID(msoLanguageIDUI)`), unless Mailgrove's setting `ui.language` (`en` or `de`) overrides it. Ribbon labels come from `getLabel`, `getScreentip` and `getSupertip` callbacks, so they follow the language too. Texts live in `src/Mailgrove.Localization/Resources/Addin.resx` (English) and `Addin.de.resx` (German). Log files are always English.

## Components

| Project | Target | Purpose |
|---|---|---|
| `src/Mailgrove.Links` | netstandard2.0 (usable from net48 and net8) | `AppIdentity` (all name-dependent values), `SearchLinks` (build/parse links), `ProtocolRegistration` (protocol per user) |
| `src/Mailgrove.OutlookAddin` | net48, AnyCPU | COM add-in (`Connect`), ribbon XML, `AddinRegistration`, `AddinLanguage`; search pane: `Pane\` (model, view, ActiveX host, pane service), `Archive\` (agent client) |
| `src/Mailgrove.OutlookAddin/Register` | net48, exe | `Mailgrove.OutlookAddin.Register.exe install\|uninstall\|status` |
| `tests/Mailgrove.Links.Tests` | net8.0 and net48 | Link tests, registry tests in a test key |
| `tests/Mailgrove.OutlookAddin.Tests` | net48 | Logic, ribbon, registration, language and COM activation tests |

Renaming the product: change `src/Mailgrove.Links/AppIdentity.cs` (scheme, ProgID, display name, description, registry paths) and the texts in `Addin.resx`, and `LegacyIdentity.cs` (the identifiers of the previous name, for cleanup). The CLSID `{E9F6F679-47B0-42F8-AAE3-866D616B1E87}` (`AddinIds.cs`) is the fixed identity of the add-in and does not change any more. It is new since the rename from Mailtresor to Mailgrove (the old add-in had another CLSID and the ProgID `Mailtresor.OutlookAddin`). The ProgID depends on the name. `Register.exe install` (and the start of the app) removes the registrations of the old name, but only if they point to a Mailtresor DLL or exe (`LegacyRegistrationCleanup`); `status` reports an old registration that is still there. If the old entry points to something else, it is left alone.

## Why .NET Framework 4.8 and not .NET 8

Outlook loads COM add-ins into its own process. Microsoft supports only the .NET Framework for this: according to the VSTO documentation, Office add-ins cannot be written with .NET Core and .NET 5+, because these runtimes cannot run together with the .NET Framework in the same process and can cause load errors (COM hosts such as Office tolerate only one .NET runtime per process). Side-by-side execution in a process applies only to .NET Framework 4 next to older Framework versions. Sources: [Microsoft Q&A on Outlook add-ins with .NET 10](https://learn.microsoft.com/en-us/answers/questions/5628592/using-outlook-add-in-with-net-10-(c-project)), [VSTO documentation](https://learn.microsoft.com/en-us/visualstudio/vsto/getting-started-programming-vsto-add-ins?view=visualstudio), [side-by-side execution for COM interop](https://learn.microsoft.com/id-id/previous-versions/dotnet/netframework-4.0/8t8td04t(v=vs.100)). The research confirms the requirement; there is no deviation. `Mailgrove.OutlookAddin.Register.exe` is net48 too, so that it uses the same registry classes and the same runtime and runs on every Windows 10/11 without further installation.

## Architecture

- `Connect` (COM class) implements `IDTExtensibility2`, `IRibbonExtensibility` and `ICustomTaskPaneConsumer` (plus `ICustomQueryInterface` only for the diagnostic log). The interfaces are declared in `Interop/ComInterfaces.cs` itself (no Office PIA, no VSTO runtime). The declarations match the Office type library (`MSO.DLL`), see "Cause: why `CTPFactoryAvailable` never came".
- **No work in `OnConnection`** (and the other lifecycle methods): they only remember the `Application` (and, only with the test hook file, create the automation object); `OnDisconnection`/`OnBeginShutdown` clean up. The language is chosen in `OnConnection` (`AddinLanguage.Apply`, never throws, only reads `settings.json` and one Office property). Outlook disables add-ins that take too long at start. `CTPFactoryAvailable` only remembers the factory (and writes a log line).
- The ribbon XML is an embedded resource (`Ribbon/Ribbon.xml`) with callbacks for all texts (`getLabel`, `getScreentip`, `getSupertip`; `Connect.GetLabel…`, `RibbonXml.LabelFor/ScreentipFor/SupertipFor`). The logo stands only for Mailgrove itself (the two toggles and the context menu entry). It comes from the embedded PNGs (`Assets/mailgrove-16.png`, `-32.png`, copies of the app assets; `loadImage` returns them as `IPictureDisp` through `AxHost.GetIPictureDispFromPicture`). All other commands use a symbol of Office (`imageMso`), a different one each: `WebOpenInNewWindow`, `QuickSearchFrom`, `QuickSearchSubject`, `ArrangeByConversation`. The names are in Microsoft's list for Outlook ([office-fluent-ui-command-identifiers](https://github.com/OfficeDev/office-fluent-ui-command-identifiers), `outlookexplorercontrols.xlsx`). Not every listed control has a picture: `FindRelatedMessages` has none. The ribbon is delivered only for the Explorer (`Microsoft.Outlook.Explorer`).
  - **Own tab *Mailgrove*** (no `insertAfterMso`: Outlook places it after its own tabs): group *Mailgrove* with the large toggle *Mailgrove search* (`toggleButton`, `getPressed`) and *Open Mailgrove*; group *Find related emails* with *Sender*, *Subject*, *Conversation*. Every command has a tool tip with a title and a description.
  - Tab `TabMail` (*Home*), group *Mailgrove*: the same large toggle *Mailgrove search*. No search box in the ribbon any more (the former one did nothing before you pressed the button).
  - Context menu `ContextMenuMailItem`: one line *Search Mailgrove* with a submenu, like Outlook's own *Find Related*: *Emails from this sender*, *Emails with this subject* (without `AW:`, `RE:`, `WG:`, `FW:`, `FWD:`), *Emails in this conversation* (`ConversationTopic`, otherwise subject). They open the pane with the search filled in.
  - The toggle follows the pane: `onAction(control, pressed)` shows (pressed) or hides; the state of the button wins, so a stale button never needs two clicks. `getPressed` never creates the pane service. When the pane changes visibly, the add-in calls `IRibbonUI.Invalidate()`.
- Callbacks (`OnTogglePane`, `GetPanePressed`, `OnLoadImage`, `OnSameSenderClick`, …) are public methods; Outlook finds them through IDispatch (`ClassInterfaceType.AutoDispatch`). With `ClassInterfaceType.None` the class would have no IDispatch interface of its own and Office could not resolve `onAction="OnTogglePane"`; the test `With_AutoDispatch_the_host_resolves_the_ribbon_callbacks_by_name_through_IDispatch` calls `GetIDsOfNames` through the vtable.
- `AddinCommands` builds the link and opens it with `Process.Start` (`UseShellExecute`, does not wait). Before that it checks whether the protocol is registered; otherwise an understandable message appears. Every error is caught and written to the log, never passed on to Outlook.
- Mail access through `IMailItemData` (sender including the Exchange case, subject, ConversationTopic). `ComMailItemData` reads by late binding (`dynamic`) from the selection, inspector or explorer and releases all COM objects with `Marshal.FinalReleaseComObject`. The context object that Outlook passes is not released.
- Sender address: type `SMTP` → `SenderEmailAddress`. Type `EX` (X.500 path) → `AddressEntry.GetExchangeUser().PrimarySmtpAddress`, then MAPI property `PR_SENDER_SMTP_ADDRESS` (0x5D01001F), then `PR_SMTP_ADDRESS` of the sender (0x39FE001F), finally the display name.
- Log: `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log` (rolling, 512 KB, never throws, English).
- Messages to the user are simple message boxes, only after a click and only for problems.

## The Mailgrove pane (briefs O4 and A1)

A custom task pane *Mailgrove*, docked on the right of the Explorer, with WinForms content. Layout from top to bottom (screenshots with invented test data, offscreen with `DrawToBitmap`, produced by `PaneScreenshotTests`; English UI): see `docs/screenshots/l1/addin-*.png`.

The pane looks like a part of Outlook and still says whose it is. Layout, fonts, rows, dates, selection and backgrounds come from Outlook's message list. Two things come from Mailgrove:

- **The logo to the left of the search box**, 24 px, in line with the texts below it, the same place in every state and at every width. It stands beside the box and not in it, so the box keeps the magnifier on the left like every search box. It also tells the box apart from Outlook's own search box. There is no second, larger logo: the empty pane and errors show only their message.
- **The green** as the accent: a filter in use, the link, the line around the focused search box. Never as a fill and never in the list. Each theme has its own step with at least 4.5:1: light `#077A60`, Dark Gray `#A9F5DC`, Black `#37DFAC`.

The name is not repeated: Outlook shows it in the title of the pane. In high contrast the logo is drawn as shapes in the system text colour (`MailgroveMark`).

1. **Search box** with the logo to its left, magnifier at the left end, placeholder *Search Mailgrove* (painted by the pane: the cue banner of Windows needs the version 6 common controls, which a host does not always provide), and a clear symbol at the right end as soon as there is text.
2. **Filters**: account, period, *With attachment* (appends `has:attachment` to the query). Plain text with an arrow like *By Date* above Outlook's list. A filter in use has the accent colour and a line below, the menu marks the choice.
3. **Status line**: count, *Open in Mailgrove* (app with the same search). A problem that leaves the hits on the screen (Outlook could not show or open a mail) gets its own lines below, always with the whole text.
4. **Result list** like Outlook's compact list: sender in a larger size with the paper clip on the right, subject with the date on the right, preview line, folder and account. Rows go from edge to edge with a thin line between them. **Never bold and no coloured bar on the left**: both mean "unread" in Outlook. The selected row is pale blue while the list has the focus and grey otherwise; before a hit is picked, the focused list shows only a frame around its first row. The searched words are yellow, like in Outlook's own search.
5. **Splitter** (height remembered while the pane is open) and below it the **reading preview** of the selected email: header like Outlook's reading pane (subject, sender, To with the full date on the right, Cc, attachments with size) and the text. The preview scrolls on its own; there are no two stacked scroll areas around it. It stays open while the next archived mail is loading.

**Dates** in the list follow Outlook's "best fit" column: today `8:12 AM`, earlier this week `Tue 4:40 PM`, last week `Wed 12/23`, otherwise the short date. The preview shows `Wed 12/30/2026 8:12 AM`. The border between "last week" and "older" is an estimate from a published screenshot.

Empty state: *Type to search your Mailgrove archive*, below it a hint on `from:`, `subject:`, `has:attachment`. Errors are plain text (index missing, archive/location not reachable, timeout, agent missing), separately in the list and in the preview.

### Use

- Open: the toggle *Mailgrove search* (tab *Mailgrove* and tab *Home*) and the context menu entries. Each Explorer window has its own pane (key: IUnknown of the Explorer; the pane of a closed window is recognised at the next call and created again). *Open Mailgrove* starts the app.
- **Width remembered**: if the user changes the width, the service writes it after 600 ms of rest (and when hiding and quitting) to `%LOCALAPPDATA%\Mailgrove\outlook-pane.txt` (`width2=NNN`, 300 to 1000, default 420; the old key `width=` is ignored since W4) and uses it for every new pane. Outlook does not remember the width of an add-in pane itself.
- Search box: live search with **250 ms** debounce, Enter searches at once, Down goes into the list and picks the first hit, Esc clears (also from the list, like in Outlook), the clear icon clears. A new input cancels the running search. At most the 200 newest results are shown.
- **Outlook moves only when the user says so.** Typing, results that arrive, filters and searches from the ribbon select nothing: Outlook keeps its folder and its mail, and no preview is fetched. A click, an arrow key, or Enter in a list without a selection picks a hit; only that shows the mail (in Outlook, or below the list when it is only in the archive). New results drop the selection.
  - Why the first hit is not marked with a preview while typing: a marked row means "this mail is shown", which would not be true for Outlook. It would also start a second agent process and read the archive (often a network share) after every pause in typing, and the preview would take half of the list.
  - Enter in the search box never picks a hit. Otherwise it would depend on the speed of typing whether Enter searches or moves Outlook.
  - When the preview opens, the list scrolls so that the picked hit stays in view.
- Result list: double-click, Enter or Ctrl+O opens the email as an Outlook inspector (reply and forward work). Context menu: *Open*, *Show in Mailgrove* (link with search text and message ID to the app), *Save as file…* (`.msg`/`.eml`, unchanged).
- Keyboard: Tab goes from the search box over the filters and the link to the list and the preview. The context menu key opens the menu at the selected row. Esc in the preview goes back to the list. F6 is left to Outlook, which moves between its panes with it.
- Screen readers: the filters report their value and state, a hit reads as sender, subject, date and attachment, the status line reads its text.
- Look: Segoe UI, 4 pixel grid, custom drawing for list, filters and menus (the standard controls ignore dark colors).
- **Office theme** (`HKCU\Software\Microsoft\Office\16.0\Common\UI Theme`):

  | Value | Theme | Pane |
  |---|---|---|
  | 0, 7 | Colorful (7 in current versions) | light |
  | 5 | White | light |
  | 3 | Dark Gray | dark frame `#666666`, light list `#D4D4D4`, mail text on white |
  | 4 | Black | dark |
  | 6 or no value | Use system setting (the default of new installations) | Windows setting *Apps*: light or dark |

  0, 3, 4 and 5 are the numbers of Microsoft's policy *Default Office theme*. 6 and 7 are not documented by Microsoft; two independent articles name them ([isladogs](https://www.isladogs.co.uk/create-theme-aware-forms/), [excel-bits](https://excel-bits.net/2025/03/23/reading-the-office-ui-theme/)). Office offers COM add-ins no colours, so the values in `PaneTheme` are measured in published screenshots of Outlook. A theme set only by policy (`default ui theme`) is not read.
- **Theme change while the pane is open**: `ThemeWatch` waits for a change of the two registry keys (`RegNotifyChangeKeyValue` on the thread pool, no polling) and for `SystemEvents.UserPreferenceChanged`; the view reads the theme again on the UI thread. The view disposes the watch.
- **High contrast** (`SystemInformation.HighContrast`): system colors only (`PaneTheme.FromSystemColors`), no tints.
- **Scaling**: a task pane runs with the system scaling, and Office passes no change on to it. On a screen with another scaling Windows stretches the pane, which can look blurred ([Microsoft on DPI in Office solutions](https://learn.microsoft.com/en-us/office/client-developer/ddpi/handle-high-dpi-and-dpi-scaling-in-your-office-solution)).

### Reading preview: choice of data source and control

- **Source: new agent command `preview <sha256> --json [--text-only]`** (schema 1). It reads the email like `extract` from the archive, parses it with the app-side MessageParser (MimeKit for `.eml`, MsgReader for `.msg`) and returns header, text, sanitized HTML (no scripts and remote content, cid images embedded) and the attachment list. Nothing is written to disk. The add-in asks with `--text-only` (no HTML, saves the sanitizing); measured about 0.4 s per email including process start.
- Why not `extract` plus MimeKit/MsgReader in the add-in: Outlook has no `app.config`, so there would be no binding redirects for MimeKit and its dependencies (BouncyCastle, System.Memory …) in the Outlook process; a failure there would sit in the user's process instead of a child process. Also, unencrypted emails would additionally lie in the temp folder. The agent is the only program that knows archive and parser anyway, and a broken attachment or a huge email can only hit the child process (timeout 45 s).
- **Control: text in a read-only `RichTextBox`, no WebView2.** WebView2 would pull the native runtime with `WebView2Loader.dll` and two managed assemblies into the Outlook process (again without binding redirects, with a data folder and asynchronous initialization); if that fails, the pane stands there without a preview. The text preview is plain text: no HTML, no scripts, no links that open (`DetectUrls = false`), no remote content, and it follows the dark theme and high contrast without a special case. The price: no formatting and no images; for that there is double-click (inspector) and *Show in Mailgrove* (app with a locked-down WebView2). The agent still returns the sanitized HTML (without `--text-only`), in case a locked-down browser control is added later.
- Display: line breaks normalized, control characters removed, at most one blank line in a row, shortened with a note above 60,000 characters. The searched words are marked yellow in the text.
- The preview loads 150 ms after the selection (arrow keys through the list do not start a process per row), the previous one is cancelled, the last 12 emails are cached.
- **Preview line in the list:** the index returns only the hit snippet (`snippet`, hits with markers), not the start of the text. The line shows this snippet (at most 120 characters, hit highlighted). If the snippet is just the subject (hit in the subject), the line stays empty. The first 120 characters of the text would need a new field in `search --json` from the index (not part of this brief).

### Data access: agent as a child process

The add-in uses **neither the app nor SQLite**. It starts `Mailgrove.Agent.exe` without a window (`CreateNoWindow`, output redirected) and reads one JSON object (schema 1, UTF-8, one line) from stdout:

```
Mailgrove.Agent.exe search --json [--limit N] [--account id] [--folder path] [--from YYYY-MM-DD] [--to YYYY-MM-DD] "<query>"
  -> {"version":1,"total":14,"shown":14,"elapsedMs":12,"hits":[{"sha256","date","accountId","folder","from","subject","hasAttachments","format":"msg|eml","messageId","snippet"}]}
Mailgrove.Agent.exe accounts --json
  -> {"version":1,"accounts":[{"id","name","count"}]}
Mailgrove.Agent.exe extract <sha256> --out <file>
  -> {"version":1,"path","format":"msg|eml","size","sha256"}
Mailgrove.Agent.exe preview <sha256> --json [--text-only]
  -> {"version":1,"sha256","format","date","from","to":[],"cc":[],"subject","text","textTruncated","html","htmlOmitted","blockedRemote","attachments":[{"name","contentType","size","inline"}]}
Errors (all four): {"version":1,"error":{"code","message"}}, exit 1; share-unreachable: exit 4; usage: exit 2; cancelled: exit 130
```

The JSON is machine readable and not localized. Codes: `index-missing` (index not created yet; the agent then does not open the database at all, so that it does not create an empty one), `search-failed`, `share-unreachable` (error while reading **and** no storage location reachable), `not-found`, `failed`, `usage`, `cancelled`. `--limit` 1 to 1000 (default 50, the add-in asks 200); the end date `--to` is inclusive. `extract` writes through `<file>.<guid>.part` and renames; if the target is currently open in Outlook and already holds exactly this email (same SHA-256), that counts as success. The fields of the schema are only added to, never changed.

Why a child process and not a named pipe service: no permanently running process, no extra trouble with permissions and lifecycle (who starts/stops the service, pipe ACLs), and the agent is the only program that knows index and archive anyway. Cost: one process start per search (.NET 8, measured about 0.2 to 0.4 s including the search); for live search with debounce that is enough. Direct SQLite from net48 is out: it would have to rebuild the index schema (row ID with date, FTS query translation) in the add-in and load a native SQLite library into the Outlook process.

The add-in finds the agent in `<add-in folder>`, then in the folder above (default: `<app>\outlook-addin\..`), finally next to the app registered for `mailgrove://`. Work never runs on the UI thread: the process runs on a pool thread (timeout 20 s for search, 90 s for extract), a new input cancels the running search (the process is ended, an old result that arrives late is discarded), the result goes to the UI thread through `Control.BeginInvoke`. Outlook COM is touched only on the UI thread. Errors appear as readable text in the pane (index missing, archive/location not reachable, timeout, agent missing); searching needs only the local index, opening needs the archive.

### Opening an email

Double-click/Enter: agent `extract` to `%TEMP%\Mailgrove\open\<sha>.msg|.eml` (same folder and names as the launcher of the app), then on the UI thread `Session.OpenSharedItem(file).Display()`: a normal Outlook window in which reply and forward work. For `.eml`, `OpenSharedItem` is tried first as well, and on an error `outlook.exe /eml "<file>"` (like the launcher; not checked live, the test archive contains only `.msg`). Cleanup: files of this session when the add-in closes, files and `.part` leftovers older than a day when the pane is opened for the first time; a file that Outlook still holds stays until next time. The hash goes into a file name only as exactly 64 hex digits.

### Foreground problem (app does not come to the front)

Windows lets only the process with the last input bring a window to the front. Outlook had the click, the app started through the shell (or the already running instance that takes over the link) did not. Now `ShellLauncher` calls `AllowSetForegroundWindow(ASFW_ANY)` before `Process.Start` (valid until the next input); the app also passes the right on to the running instance when it redirects (`Program.RedirectToRunningInstance`, already there before) and has the fallback `ForegroundWindow.BringToFront`. The order is tested (right before start, an error does not block the link); the effect on screen could not be measured in the test session (no foreground window, session locked), the user has to check that.

### Checking without a mouse click (test hook)

`COMAddIn.Object` returns an automation object (`AddinAutomation`) only if the file `%LOCALAPPDATA%\Mailgrove\addin-testhook.enabled` exists at load time (and at every call again): `Version()` (always), `OpenPane(text)`, `PaneStatus()`, `HitSubject(i)`, `OpenHit(i)`, `ShowInApp(i)`, `CloseWindow()`. The calls are redirected to Outlook's UI thread (the object is freely threaded; a call from outside would otherwise arrive on an RPC worker thread, and windows created there would never get a message loop). PowerShell: `InvokeMember` through `[System.__ComObject]`, because `$addin.Object` directly fails at the COM adapter. Nothing is created or changed, only the pane and archived emails are opened; close windows afterwards with `Inspector.Close(olDiscard)`.

### Cause: why `CTPFactoryAvailable` never came (brief A1)

**Finding** (`%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log`): even after an Outlook restart (start 16 Dec 23:49), the add-in reported "Task pane factory not delivered by Outlook" on 17 Dec at 09:20, so Office never called `CTPFactoryAvailable`. The add-in itself was loaded (ribbon, `OnConnection`); only this one interface was missing.

**Cause: wrong IID and wrong vtable in the own interop declaration.** The Office type library (`MSO.DLL`, `{2DF8D04C-5BFA-101B-BDE5-00AA0044DE52}` v2.8, read with `ITypeLib`, test `The_declared_interface_is_the_one_in_the_office_type_library_dual_dispid_1_vtable_slot_7`) says:

| | Type library (MSO.DLL) | Declaration until A1 | now |
|---|---|---|---|
| `ICustomTaskPaneConsumer` | **`000C033E`-0000-0000-C000-000000000046** | `000C033A` (another Office interface) | `000C033E` |
| Kind | dual (`TYPEFLAG_FDUAL`, IDispatch based) | `InterfaceIsIUnknown` | `InterfaceIsDual` |
| `CTPFactoryAvailable` | memid 1, vtable slot 7, one pointer parameter | slot 3 (IUnknown vtable) | `[DispId(1)]`, slot 7 |
| `ICTPFactory` (the argument) | `000C033D` | used through IDispatch (`CreateCTP`) | unchanged |

Office asks the add-in with `QueryInterface` for `000C033E`. The old class implemented only `000C033A` and answered `E_NOINTERFACE`; Office concludes "no consumer" and never delivers. This was not a problem of `ClassInterfaceType`, of the registration or of the order of calls: the registration is that of the loaded add-in (CLSID, `InprocServer32`, `Assembly`, `Class`, `RuntimeVersion`, `CodeBase`, `ThreadingModel=Both` are right, otherwise not even `OnConnection` would run), and `AutoDispatch` is needed for the ribbon callbacks (see above).

**Proof before/after** (`QueryInterface` on the COM-callable wrapper of `Connect`; before = copy of the DLL from `MailgrovePreview\app2\outlook-addin`, after = this state):

```
                                    old (app2)                new (a1)
ICustomTaskPaneConsumer 000C033E    0x80004002 E_NOINTERFACE  0x00000000 OK
old declaration         000C033A    0x00000000 OK             0x80004002 E_NOINTERFACE
IRibbonExtensibility    000C0396    OK                        OK
IDTExtensibility2       B65AD801    OK                        OK
```

In the new state the test `Host_can_query_the_add_in_for_000C033E_and_deliver_the_factory_through_vtable_slot_7` does exactly what Office does: `QueryInterface(000C033E)`, then slot 7 of the vtable with an IDispatch pointer. `Connect` stores the factory and writes "Task pane factory received from Outlook (CTPFactoryAvailable)." to the log. **That Office itself now calls the method can be shown only after an Outlook restart** (a loaded DLL stays locked and is not replaced).

**Diagnostic log.** `Connect` also implements `ICustomQueryInterface` and writes one line per requested IID (at most 64): `Host asks for interface {000C033E-…} ICustomTaskPaneConsumer - offered` or `… - not offered`. It answers nothing itself (`NotHandled`). Known IIDs carry their name.

**Check after the restart** (start Outlook with the add-in from the new folder, then read the log). Expected, in this order or similar (Office decides):

```
… INFO  Host asks for interface {B65AD801-ABAF-11D0-BB8B-00A0C90F2744} IDTExtensibility2 - offered
… INFO  Host asks for interface {000C033E-0000-0000-C000-000000000046} ICustomTaskPaneConsumer - offered
… INFO  Task pane factory received from Outlook (CTPFactoryAvailable).
… INFO  OnConnection (mode ext_cm_Startup)
```

Then press *Mailgrove search*: `Task pane opened (width 420).` (and no `Task pane factory not delivered`). If `CTPFactoryAvailable` stays away, the requested IIDs are in the log (line with `not offered`). With the test hook: `OpenPane("x")` returns `ok`, in the fallback `ok (search window: Outlook did not deliver the pane factory)`.

### Click on a hit: Outlook's reading pane shows the mail (brief U1)

Outlook does not let an add-in replace the central reading pane. The pane therefore **selects the mail in Outlook** (`Explorer.CurrentFolder`, `ClearSelection`, `AddToSelection`), and Outlook's normal preview shows it in the middle. A click, and arrow keys through the list (after a 150 ms pause, like the archive preview), do this when the mail still exists in Outlook (typing and filters never do):

| Hit comes from | Lookup | Otherwise |
|---|---|---|
| Outlook source | `GetItemFromID(EntryID, StoreID)`. The EntryID is `hit.itemId`, the store id comes from `accounts --json` (`storeId`) | archive preview |
| IMAP source | `Message-ID` (DASL `PR_INTERNET_MESSAGE_ID`) in the **same folder** of an Outlook store with the **same address** (`accounts --json`: `address`, `kind`, `storeId`). `INBOX` is the default Inbox of that store | archive preview |
| PST file source (read directly) | none: not in Outlook | archive preview |

- **Read-only.** The code only looks mails up and changes folder and selection of the active window. It moves, flags and edits nothing. Whether Outlook marks the mail as read after the selection depends on the user's Outlook setting *Reading pane › Mark items as read when selection changes*; the add-in cannot prevent that. The same applies to the own window (`Display`): Outlook marks the mail as read, and for IMAP accounts that flag is synced to the server.
- **Archive-only mails** (gone from Outlook, other address, PST) show the preview in the pane, as before.
- **Back to where I was.** The first jump remembers the folder and selected mail of the active window; the button *Back to where I was* goes back (and forgets the place). Further jumps keep the first place.
- **Sequence (W4 P1).** (1) Switch the folder: set `CurrentFolder` and wait, without blocking, until the explorer really shows the mail's folder (a UI-thread timer polls every 100 ms, at most 15 times = 1.5 s). (2) Only then `IsItemSelectableInView`, `ClearSelection`, `AddToSelection`; if the view is not ready or does not contain the mail, retry on the next poll. (3) Read `Explorer.Selection[1].EntryID`; only when it equals the mail's EntryID the pane says *Selected in Outlook …*. (4) After 1.5 s without success (list filter, grouped view, Outlook refuses) the mail is opened in **its own inspector window** (`MailItem.Display(false)`, read-only) and the pane says so (*Opened in its own Outlook window …*). If even that fails: *Could not show this email in Outlook.* The add-in never clears or changes a view filter.
- **Layout (W4 P1).** Mails that are in Outlook have **no preview area** in the pane: the hit list gets the whole width and one line under the buttons says what happened. Only mails that exist in the archive alone show the preview, always **below** the list (never beside it), with a *Hide preview / Show preview* bar. *Open in Mailgrove* and *Back to where I was* are real buttons (at least 32 px high) on their own row under the status line. The search box is 32+ px high. The filters wrap onto a second row when the pane is narrow. A hit shows its account only when the results span more than one account. The stored pane width is `width2=` (default 420 px); an old `width=` value (for example 864 from the side-by-side layout) is ignored.
- **Limits.** The lookup by Message-ID looks only in the folder with the archived path (no search through a whole store; IMAP folders that Outlook names differently, such as a localized Inbox, are handled only for `INBOX`). An Outlook account configured by file path only (no store id) cannot be found. The active Explorer is used, which is not always the window of the pane.
- **Manual acceptance test (W4 P1, classic Outlook, add-in rebuilt, Outlook restarted by the user).**
  1. In Outlook open a folder with an active list filter (status bar *Filter applied*), for example Archive. Open the Mailgrove pane (width should be 420 px).
  2. Search a word that has hits in other folders. Click a hit. Expected: Outlook's middle switches to that mail's folder and the mail is selected and shown in Outlook's reading pane; the pane list is full width, no preview area, the line under the buttons says *Selected in Outlook …*; *Back to where I was* is a button.
  3. If the folder's own filter hides the mail: Outlook opens the mail in its own window, the pane says *Opened in its own Outlook window …* (never *Selected in Outlook*). Close that window.
  4. Click *Back to where I was*: Outlook returns to the first folder and mail.
  5. Click a hit that exists only in the archive (a deleted mail or a PST source): the preview is shown below the list; *Hide preview* collapses it.
  6. Narrow the pane to 320 px: the three filters wrap onto a second row, nothing is cut off. With hits from one account only, no account name is shown in the hits.
  7. Check `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log` (for the preview build: the `MailgrovePreview` data folder instead): `Jump: mail selected in Outlook and verified.` or `... opened the mail in its own window.`
- **Tested** with a fake Outlook (decision, polling, verification, window fallback, return, layout). The COM side (`ComOutlookExplorer`) has **not** been run against a real Outlook in this brief: the live test needs the add-in registered in the user's Outlook and moves the window of their running session.

### Limits and good to know

- **Pane factory only at start.** Office hands over the factory (`ICustomTaskPaneConsumer.CTPFactoryAvailable`) only when Outlook starts the add-in; if it is switched on later (`COMAddIn.Connect = true` in a running session), it does not come (measured, Office 16.0.20625). Then, and on every error while creating the pane, the same pane opens as a **window attached to Outlook** (not modal, owned by the Outlook main window, to the right of the Explorer, no taskbar entry, no search button of its own) instead of docked. After an Outlook restart it is docked. Proven are the interface (see above), the ActiveX control (can be activated through its ProgID by an OLE container `AxHost`, registration and class are right) and `CreateCTP` with a fake factory; creating a real pane by Office can be checked only after the restart.
- **Replacing the add-in in a running session is not possible.** A loaded DLL stays locked, and the .NET Framework binds **unsigned** assemblies only by their simple name: a new version of the same name is not loaded (measured, not even with a changed `AssemblyVersion`, new `CodeBase` and `Connect = false/true`). To test new code in a running Outlook, the same source was loaded under another assembly name and a second CLSID/ProgID created only for that (removed afterwards). For the user: restart Outlook once after an update.
- `AddinStatus.PaneRegistered`/`status`: an installation from before O4 lacks the pane class; `status` reports "incomplete", `install` fixes that. `install` writes the control entries like `regasm` (`Control`, `Programmable`, `MiscStatus` 131473, categories), per user and without admin.
- No packages: JSON through `System.Web.Extensions` (part of the .NET Framework), because Outlook has no `app.config` for binding redirects.
- **Result count app vs. agent.** The same search returns the same number only if the scope is the same. Measured: `from:"Anna Berger"` = 18 results in the index; the 7 of the app are exactly the results in the folder *Inbox* (7 of the 18 are there), so the app had the folder *Inbox* as scope. The route through an Outlook link resets the folder in the view model (reproduced with the real index: 18); how the app got into the observed state could not be reproduced without the user interface. The agent and the Outlook pane always search the whole archive (without account/period filter unless chosen). The app now names what restricts in the result line ("only in folder "Inbox"", "period filtered", "only with attachment"); a link from Outlook still resets the folder to *All accounts* (test `HitCountParityTests` against the real SQLite index).
- The list loads at most 200 results, no loading more. There are no events when an Explorer closes (panes are cleaned up only at the next call).

## Search links

Format: `mailgrove://search?q=...&from=...&subject=...&account=...&messageId=...` and `mailgrove://open` (only open the window).

- Encoding: UTF-8, percent encoding (`Uri.EscapeDataString`). Umlauts, quotation marks, `&`, `%` and emojis survive the round trip.
- Length at most 2,000 characters. When building, it is shortened (first `q`, then subject, sender, account, the message ID last; never in the middle of a surrogate pair). A message ID that does not fit on its own is dropped.
- Field limits when building and parsing: `q` 500, `from` 320, `subject` 300, `account` 128, `messageId` 998 characters.
- When parsing, anything invalid is rejected (`TryParse` returns `false`): wrong scheme or host, too long, broken percent encoding, invalid UTF-8, control characters, raw spaces/quotation marks. Unknown parameters are ignored; for duplicate parameters the first wins.
- Robust against injection: there are only the five known parameters, and everything is a value. `SearchLinks.ToSearchText` turns them into the search text of the app: `from:"…"` and `subject:"…"` as quoted terms, with quotation marks removed from the values, so that a value cannot end its term and smuggle in operators. The search text then goes through the index's `SearchQueryBuilder` like any user input. The free text `q` is deliberately taken over unchanged (users may type `from:` etc. there).
- Windows passes the link as `"%1"`. Because `"` is always encoded as `%22`, a link cannot break the command line.

## Registration

Everything per user, without admin and without `regasm`.

```
Mailgrove.OutlookAddin.Register.exe install [--dll <path>] [--app <App.exe>] [--no-outlook-key]
Mailgrove.OutlookAddin.Register.exe uninstall [--with-protocol]
Mailgrove.OutlookAddin.Register.exe status
```

The output of `Register.exe` is English and machine readable (for example `Outlook add-in: not registered.`). The app maps it to localized text.

`install` writes (default DLL: `Mailgrove.OutlookAddin.dll` next to the exe):

- `HKCU\Software\Classes\CLSID\{guid}`: `InprocServer32` with `(Default) = mscoree.dll`, `ThreadingModel = Both`, `Class`, `Assembly`, `RuntimeVersion = v4.0.30319`, `CodeBase = file:///…`; plus `ProgId` and the category ".NET".
- The same under `HKCU\Software\Classes\WOW6432Node\CLSID\{guid}` (see bitness).
- `HKCU\Software\Classes\Mailgrove.OutlookAddin` (ProgID) with `CLSID`.
- `HKCU\Software\Microsoft\Office\Outlook\Addins\Mailgrove.OutlookAddin`: `LoadBehavior = 3` (DWORD), `FriendlyName`, `Description`. With `--no-outlook-key` this part is left out.
- With `--app <App.exe>` also the protocol `HKCU\Software\Classes\mailgrove` with `shell\open\command = "<App.exe>" "%1"`.

`uninstall` deletes exactly these keys (never parent keys, never foreign add-ins), the protocol only with `--with-protocol`. `status` shows what is there. Exit codes: 0 ok, 1 error, 2 wrong call. After `install`, Outlook has to be restarted.

### Bitness (checked on Windows 11)

- The assembly is AnyCPU. `mscoree.dll` loads it in 32-bit and 64-bit Outlook; with registration through `CodeBase` one file is enough.
- **Deviation from the assumption in the brief:** under `HKCU\Software\Classes` only the ProgID part (and the protocol) is shared between the 32-bit and 64-bit view. The `CLSID` branch is **not** shared: 32-bit Office reads `Classes\WOW6432Node\CLSID`. Measured: a key created through the 32-bit view under `Classes\CLSID` is not visible in the 64-bit view under `Classes\CLSID`; a key under `Classes\WOW6432Node\CLSID` (64-bit view) appears in the 32-bit view as `Classes\CLSID`. `AddinRegistration` therefore writes both places on 64-bit Windows and always opens the root key in the 64-bit view (`RegistryView.Registry64`), regardless of the bitness of the exe.
- Proof: with both branches, `New-Object -ComObject Mailgrove.OutlookAddin` starts in 64-bit and in 32-bit PowerShell. Without the WOW branch, 32-bit activation fails with `0x80040154` (class not registered).
- `HKCU\Software\Microsoft\Office\Outlook\Addins` is not redirected and applies to both bitnesses.

## Uninstall

1. `Mailgrove.OutlookAddin.Register.exe uninstall --with-protocol` (the later installer calls this).
2. Restart Outlook.
3. Optionally delete the log `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log`.

If Outlook disabled the add-in, it is listed under *File → Options → Add-ins → Manage: Disabled Items*. Enable it again there.

## Known limits

- **No new Outlook.** The new Outlook for Windows (`olk.exe`) has no COM add-ins; the add-in is not loaded there. It works only in classic Outlook (`OUTLOOK.EXE`). For the new Outlook a web add-in would be needed (not part of this package). The Mailgrove app detects which Outlook is installed and shows *Requires Outlook (classic)* at the add-in switch when there is none.
- **Security policies.** Administrators can block COM add-ins through group policy or allow only approved ones (*Manage add-ins in Outlook*, `HKCU\Software\Policies\Microsoft\Office\16.0\Outlook\Resiliency\AddinList`). Then the per-user registration does not apply and the add-in has to be approved. The add-in uses the Outlook object model read-only (sender, subject); because of the programmatic access check, Outlook can show security prompts for address fields when antivirus is missing or outdated. The sender then stays the display name.
- **"Add-in disabled" on slow start.** Outlook measures the load time and disables add-ins that noticeably slow down the start (threshold 1000 ms on average over several starts; entry under `Resiliency\DisabledItems`, `LoadBehavior` is set to 2). Countermeasures: `OnConnection` stays nearly empty, no registry/file/network access while loading beyond reading the language setting, the log is written only at the first action, the ribbon XML is small. If the add-in crashes, it is disabled too; that is why every callback catches all exceptions.
- The add-in is not signed. Strong name or Authenticode are not needed (registration through `CodeBase` works, checked on this machine), but policies like "only signed add-ins" would reject it. Signing is an installer topic.
- Messages appear as message boxes (modal, short) and only after a click.
- `messageId` is foreseen in the link, the add-in does not set it yet (that would need `PR_INTERNET_MESSAGE_ID`). The app can evaluate it.
- The look of the `imageMso` symbols and the position of the group (at the end of the tab) are not checked in Outlook.
- The ribbon XML is tested for well-formedness, namespace, unique IDs, known `idMso` values and existing callbacks, **not** against the Office customUI schema (no local XSD).

## Integration in the app

**State (brief O2): built in.** The rest of this section describes the design; what is actually implemented:

- Solution: `Links`, `OutlookAddin`, `Register` and both test projects are in `Mailgrove.sln` (net48 projects: `Any CPU`, also with `-p:Platform=x64`).
- Build: `Mailgrove.OutlookAddin.Register.exe`, `Mailgrove.OutlookAddin.dll` and dependencies are in `outlook-addin\` next to `Mailgrove.exe` after the app build.
- Protocol: `ProtocolRegistration.EnsureCurrent` at app start (setting `integration.registerProtocolOnStart`, default on; not in demo mode and not with `MAILGROVE_DATA_DIR`).
- Single instance: own `Program.Main` (`DISABLE_XAML_GENERATED_MAIN`), `AppInstance.FindOrRegisterForKey`, redirect from a background thread. Key `mailgrove-main`, demo `mailgrove-demo`, with data folder `mailgrove-data-<hash>`. For redirected starts, `ILaunchActivatedEventArgs.Arguments` returns the **whole command line including the exe path** (measured); `ActivationRequest.ParseCommandLine` copes with that. With `MAILGROVE_LOG_ACTIVATION=<file>` the app writes the arriving arguments to a file (diagnostics, only on request). After a language switch the app restarts with `--wait-for-pid <id>` so that the old instance releases the key first.
- Account filter: `ArchiveViewModel.ApplyLinkAsync`. `account` is found as account ID or display name; an unknown account gives 0 results and is named in the result line. `messageId` selects, among the loaded results, the one with this message ID (the index has no message ID field, so no search of its own for it).
- Settings *Outlook*: status (installed / not installed / classic Outlook not found / incomplete), the switch calls `install --app <App.exe>` or `uninstall`, evaluates the exit code (0 ok, 1 error, 2 call) and reads `status` afterwards as a check. Without classic Outlook the switch is disabled and says *Requires Outlook (classic)*. Tests run against `FakeAddinRunner`.
- Quick search, shortcut, autostart and jump list: see the README.

The following design stays as background.

### 1. Include the projects

- `src/Mailgrove.Links` (netstandard2.0) by `ProjectReference` in `Mailgrove.App` (and add it to the solution).
- The add-in project and the Register exe are **not** referenced by the app. They are built with `dotnet build -c Release` and copied by the installer to a folder next to the app, for example `<App>\OutlookAddin\` with `Mailgrove.OutlookAddin.dll`, `Mailgrove.Links.dll`, `Microsoft.Win32.Registry.dll` (a type-forwarding facade to mscorlib on net48; its two dependencies `System.Security.AccessControl` and `System.Security.Principal.Windows` are deliberately not copied, see C-05) and `Mailgrove.OutlookAddin.Register.exe` (all from `src\Mailgrove.OutlookAddin\Register\bin\Release\net48\`). The DLL must not be moved after registration (CodeBase).

### 2. Register the protocol (app start or installer)

At app start, when the path has changed (idempotent, without admin):

```csharp
var reg = ProtocolRegistration.ForCurrentUser();
var status = reg.GetStatus();
var exe = Environment.ProcessPath!;               // Mailgrove.exe
if (!status.IsRegistered || !string.Equals(status.ExecutablePath, exe, StringComparison.OrdinalIgnoreCase))
    reg.Register(exe);
```

Not in `--demo` mode and not when `MAILGROVE_DATA_DIR` is set (tests/screenshots must not change the user's registration; same rule as for the Windows task). The installer calls `Mailgrove.OutlookAddin.Register.exe install --app "<App.exe>"` instead; at uninstall `uninstall --with-protocol`.

### 3. Single instance and redirecting the activation (Windows App SDK)

A link starts `Mailgrove.exe "mailgrove://search?q=..."`. If the app is already running, the link should go into the running window. In an own `Program.Main` (set `DISABLE_XAML_GENERATED_MAIN` in the project):

```csharp
[STAThread]
static int Main(string[] args)
{
    WinRT.ComWrappersSupport.InitializeComWrappers();
    var main = AppInstance.FindOrRegisterForKey("mailgrove-main");
    if (!main.IsCurrent)
    {
        // Another instance owns the key: hand over the activation arguments and exit.
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        main.RedirectActivationToAsync(activation).AsTask().GetAwaiter().GetResult();   // call from a non-UI context if it blocks
        return 0;
    }
    main.Activated += (_, e) => App.OnRedirectedActivation(e);   // later instances arrive here (any thread)
    Application.Start(p =>
    {
        var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
        SynchronizationContext.SetSynchronizationContext(context);
        _ = new App();
    });
    return 0;
}
```

With a normal activation the command line argument is in `Environment.GetCommandLineArgs()` (as `ParseArgs` did before); with a redirected activation it is in `AppActivationArguments` (`Kind == ExtendedActivationKind.Launch`, `((ILaunchActivatedEventArgs)Data).Arguments`). Both go through the same method:

```csharp
static void HandleLink(string? raw)
{
    // raw may be the whole command line; take the first token that looks like our link
    var url = raw?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.Trim('"').StartsWith("mailgrove://", StringComparison.OrdinalIgnoreCase))?.Trim('"');
    if (url == null || !SearchLinks.TryParse(url, out var link)) return;   // invalid links are ignored
    MainWindow?.DispatcherQueue.TryEnqueue(() => MainWindow.ApplyLink(link!));
}
```

The window is brought to the front (`MainWindow.Activate()`; if minimized, restored first through `AppWindow`/`ShowWindow(SW_RESTORE)`). Without a link (`mailgrove://open`) only that happens.

### 4. Fill the search box and filters from the link

`MainWindow.ApplyLink(SearchLink link)` on the UI thread:

```csharp
var text = SearchLinks.ToSearchText(link);        // from:"…" subject:"…" free text
ViewModel.Archive.AccountId = link.Account;       // if the view model knows the account filter, otherwise add the field
SearchBox.Text = text;
ViewModel.Archive.SearchText = text;              // triggers the debounced search (like --search)
Navigate("archive");                              // switch to the archive page
```

- `AccountId` belongs in `SearchQuery.AccountId` (not in the text); `ArchiveViewModel.BuildQuery` has to take the filter over for that. An unknown account ID leads to 0 results and is shown in the status line; it is not silently ignored.
- `messageId`: if set, search for `Message-ID` first and select the result (needs a search field `messageid:` in the index; ignore it until then).
- Never build the values into code, SQL or FTS expressions; they go only through `SearchQuery.Text`/`AccountId` to the existing `SearchQueryBuilder`.
- The start parameter `--search <text>` stays usable unchanged.

### 5. Settings switch "Install/remove Outlook add-in"

In settings (section *Outlook*), visible only if `OutlookAddin\Mailgrove.OutlookAddin.Register.exe` is next to the app:

1. Status: referencing `AddinRegistration.ForCurrentUser().GetStatus()` from the add-in DLL is not needed. Simpler and without a net48 dependency in the app: start the Register exe with `status` and evaluate the line `Outlook add-in: registered`, or read the registry directly (`HKCU\Software\Classes\CLSID\{FBED0A58-A9A3-4C0B-ADCB-116FB7C75CC9}\InprocServer32`, `Software\Microsoft\Office\Outlook\Addins\Mailgrove.OutlookAddin\LoadBehavior`).
2. Display: *Installed* / *Not installed* / *Incomplete* (file missing) and *Classic Outlook found: yes/no* (key `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE`; in the new Outlook case a hint *The add-in works only in classic Outlook*).
3. Button *Install*: `Register.exe install --app "<App.exe>"`, then read the status again. Button *Remove*: `Register.exe uninstall`. Start the process without a window (`CreateNoWindow`), evaluate output and exit code, show errors as text. Afterwards the hint *Restart Outlook*.
4. Texts from the resources, names from `AppIdentity`.

## Test plan for a PC with classic Outlook

Prerequisites: Windows 10/11, classic Outlook (Microsoft 365 Apps or Office 2016/2019/2021, with a profile and at least one email), Mailgrove app built. Note: Outlook 32 or 64 bit (*File → Office Account → About Outlook*).

1. [ ] Build: `dotnet build src\Mailgrove.OutlookAddin\Register\Mailgrove.OutlookAddin.Register.csproj -c Release`. The folder `src\Mailgrove.OutlookAddin\Register\bin\Release\net48\` contains the exe, `Mailgrove.OutlookAddin.dll`, `Mailgrove.Links.dll`.
2. [ ] `Mailgrove.OutlookAddin.Register.exe status`: "not registered".
3. [ ] Check the protocol: Outlook closed. `install --app "<path>\Mailgrove.exe"`. Then enter `mailgrove://open` in the Run dialog (Win+R): the app opens.
4. [ ] `mailgrove://search?q=test` in the Run dialog: the app opens (with a running app: no second window) and shows `test` in the search box.
5. [ ] Start Outlook. The start does not take noticeably longer than before.
6. [ ] *File → Options → Add-ins*: "Mailgrove" is listed under "Active Application Add-ins" (not under "Disabled").
7. [ ] Tab *Home*: group *Mailgrove* with the large button *Mailgrove search* (Mailgrove logo) is visible, no search box next to it. The tab *Mailgrove* is there (group *Mailgrove* with *Mailgrove search* and *Open Mailgrove*, group *Find related emails*). Each command has its own symbol, only the toggle has the logo.
8. [ ] Press *Mailgrove search*: the pane *Mailgrove* appears on the right, the cursor is in the search box, the button looks pressed. Type `invoice`: results appear after a short pause without Enter, none is selected and Outlook keeps its folder and email. Change a filter: the same. Click a result: Outlook shows that email, or the preview opens below the list if it is only in the archive. Down in the search box picks the first result.
9. [ ] Press the button again (or close the pane with its close icon): the pane disappears, the button jumps back. Change the width, hide and show the pane and restart Outlook: the width stays.
10. [ ] *Open Mailgrove* (tab *Mailgrove*): the app appears.
11. [ ] Right-click an email from an SMTP sender (POP3/IMAP account): the entry *Search Mailgrove* with its three choices is in the context menu.
12. [ ] *Search Mailgrove* > *Emails from this sender*: the pane opens with `from:"…"` in the search box and shows results at once.
13. [ ] The same with an email from an Exchange sender (if available): the SMTP address is used, not `/O=…`.
14. [ ] *Search Mailgrove* > *Emails with this subject* on an email `RE: FW: Test`: search for `Test`.
15. [ ] *Search Mailgrove* > *Emails in this conversation*: search for the conversation topic.
16. [ ] Email with umlauts, `&` and quotation marks in the subject: the search shows the subject unchanged.
17. [ ] Email opened in its own window (double-click): the *Message* tab has no archive group (not foreseen); the context menu entry appears only in the main list.
18. [ ] Select several emails, context menu: the first selected email is used, no error.
19. [ ] Remove the protocol (`uninstall --with-protocol` only for this test, then `install` again): a click on *Open Mailgrove* shows the message "… not set up …", Outlook stays usable (the pane keeps working, it needs only the agent).
20. [ ] Check the log: `%LOCALAPPDATA%\Mailgrove\logs\outlook-addin.log` contains "Task pane factory received from Outlook (CTPFactoryAvailable).", "Task pane opened", "Opened link" lines and a WARN line for test 19, no ERROR lines.
21. [ ] Load time: *File → Options → Add-ins → Manage: COM Add-ins → Go* shows the "Load time" under "Mailgrove" (Outlook shows it when you select the entry). It should be well under 1 s (with activation through `CodeBase`, 50–300 ms for the first load of the runtime assemblies, depending on the PC).
22. [ ] Restart Outlook several times (5×): the add-in stays active, not in "Disabled Items".
23. [ ] Bitness check: if Outlook runs as 32 bit, the add-in is loaded only if `status` shows that both CLSID branches exist (`reg query "HKCU\Software\Classes\WOW6432Node\CLSID\{FBED0A58-A9A3-4C0B-ADCB-116FB7C75CC9}"`).
24. [ ] New Outlook: the add-in does not appear there and causes no errors (expected).
25. [ ] Language: with Office in German (or `ui.language` = `de` in `settings.json`), ribbon labels, context menu and pane texts are German; with Office in English they are English. Restart Outlook after changing the setting.
26. [ ] Office theme: with the pane open, switch *File → Office Account → Office Theme* through all five choices. The pane follows at once and matches the message list next to it; logo and green text stay readable.
27. [ ] Uninstall: close Outlook, `uninstall --with-protocol`, start Outlook: group and context menu entries are gone. `status`: "not registered". `reg query` on `HKCU\Software\Classes\CLSID\{FBED0A58-A9A3-4C0B-ADCB-116FB7C75CC9}`, `HKCU\Software\Classes\WOW6432Node\CLSID\{…}`, `HKCU\Software\Classes\Mailgrove.OutlookAddin`, `HKCU\Software\Microsoft\Office\Outlook\Addins\Mailgrove.OutlookAddin` and `HKCU\Software\Classes\mailgrove` return "not found".

If there are problems: read the log, run `status`, check whether `File: … (MISSING)` appears, and whether an entry under `HKCU\Software\Microsoft\Office\16.0\Outlook\Resiliency\DisabledItems` has disabled the add-in (delete the entry and set `LoadBehavior` to 3).

## Tests and acceptance

```
dotnet build src\Mailgrove.OutlookAddin\Register\Mailgrove.OutlookAddin.Register.csproj
dotnet test tests\Mailgrove.Links.Tests
dotnet test tests\Mailgrove.OutlookAddin.Tests
```

- Registry tests run only in `HKCU\Software\MailgroveTest_<guid>` and clean up after themselves (and check that).
- `RealComActivationTests` registers the add-in once for real (only CLSID/ProgID, never the key `Office\Outlook\Addins`), activates it with `Type.GetTypeFromProgID` + `Activator.CreateInstance`, calls `OnConnection` with a fake application and `GetCustomUI`, deregisters in `finally` and checks that nothing is left. If the add-in is already registered (a real installation), the test stops instead of overwriting something.
- `TaskPaneConsumerComTests` (brief A1): the Office type library, `QueryInterface`/vtable call on the COM wrapper, IDispatch name resolution of the ribbon callbacks.
- `AddinLanguageTests`: reading `ui.language`, the setting wins over Office, "system" follows the Office UI language, an application that does not answer never throws.
- `PaneScreenshotTests` writes the offscreen images to `%TEMP%\mailgrove-pane-shots` (or `MAILGROVE_PANE_SHOTS`); the images in `tests\Mailgrove.OutlookAddin.Tests\screenshots\` are a state of that (invented test data).
- `PaneGalleryTests` renders every state (four themes, both languages, three widths, 100 to 200 %) when `MAILGROVE_PANE_GALLERY` names a folder; otherwise it does nothing.
- `PaneThemeTests` checks the contrast of every text (at least 4.5:1), the theme change of an open pane, and that opening, closing and theme changes lose no GDI, USER or kernel handles.
- `PaneJumpOnDemandTests`: typing, results and filters never move Outlook; click, arrow keys and Enter do (real window messages). `PaneBrandTests`: the logo beside the search box in every state and theme, no second logo, no overlap at 300 px and at 200 %, and high contrast.
- `ProcessWideCollection` holds the test classes that show windows, change the language of the process or count its handles. They run one after another, after the parallel tests. A new test class of that kind belongs there too: a window activated by another test takes the keyboard focus away. A window of another program that comes to the front during the run can still do that.
- `SampleMailbox` holds the invented mails of the gallery and writes the Outlook side of them as `postfach.tsv` for montages, so that both sides show the same mails.
- Agent command `preview`: `tests\Mailgrove.Engine.Tests\PreviewCommandTests.cs`.
- Untested without an Outlook restart: that Office itself calls `CTPFactoryAvailable` and `CreateCTP` returns a real pane, visibility and icons of the new ribbon (tab, toggle, logo), width in a real pane. Untested without classic Outlook at all: loading by Outlook, real Outlook COM objects (`ComMailItemData` is checked only against fakes with the same object shape), Exchange resolution against a real server, load time, Outlook security prompts.

## Installer and updates

With the installer (Setup.exe, MSI) the app registers the add-in itself. Outlook locks the add-in DLL while it runs, and an update replaces the app folder `current\`, so the add-in is not registered from there. After install and after every update, the hook copies `current\outlook-addin\` to `addin\<version>\` (next to `current\`, in `%LOCALAPPDATA%\Mailgrove.App`) and registers the add-in from that copy, through `Register.exe install --dll … --app …`. The copy of the previous version is deleted when Outlook no longer holds it, and otherwise kept until the next update.

What you see: an update never fails because Outlook is open. A running Outlook keeps the old add-in until you restart it, then loads the new one. The hook registers the add-in only on a PC with classic Outlook, or where it was registered before. The uninstaller removes the registration. See "Installer, updates and releases" in [development.md](development.md).
