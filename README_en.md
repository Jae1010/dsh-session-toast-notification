# Session event reminders

[简体中文](README.md) · [English](README_en.md)

[![npm version](https://img.shields.io/npm/v/dsh-session-toast-notification)](https://www.npmjs.com/package/dsh-session-toast-notification)
[![GitHub stars](https://img.shields.io/github/stars/Jae1010/dsh-session-toast-notification?style=social)](https://github.com/Jae1010/dsh-session-toast-notification)
[![license](https://img.shields.io/github/license/Jae1010/dsh-session-toast-notification)](LICENSE)

**Session notifications for [DeepSeek Harness](https://www.deepseek.com/harness/): a desktop toast when a turn finishes, when the agent asks you a question mid-turn, or while it waits for approval — and you can answer, approve or jump back to the session right from the notification.**

When a turn finishes, or pauses mid-way to wait for your answer, a notification appears in the system notification center telling you "which session is waiting for you". Windows uses the Windows notification center; macOS uses the system Notification API from inside the page (**macOS is currently beta, and things may not work correctly**).

When several sessions run in parallel (several tasks at once), the notification carries the session title, working directory, elapsed time and a content summary, so you can tell at a glance which one it is. Clicking it jumps straight back to that session; clicking the notification or switching into a session that had been notified also clears that session's entry from the Windows notification center. On Windows, hovering the DSH system-tray icon also shows notifications that are still unhandled (newest at the top) — even after the popup itself has gone away; while unhandled reminders remain, the tray icon itself blinks about once a second (alternating shown and hidden in place), and returns to its steady icon once everything is handled.

## Screenshots

Session finished toast:

![Session finished toast](docs/screenshots/1-session-finished.png)

Question toast: answer directly from the option buttons

![Question toast with option buttons](docs/screenshots/2-question-actions.png)

Approval toast: allow once / deny

![Approval toast with allow once and deny buttons](docs/screenshots/3-approval-actions.png)

Hovering the system-tray icon: unhandled notices, newest first (the card is drawn by the tray helper in the real notification style; sample entries)

![Unhandled notice card shown while hovering the system-tray icon](docs/screenshots/4-tray-hover.png)

Settings page:

![Settings page](docs/screenshots/5-settings.png)

## Install / update

Needs DSH 0.3.0-rc.2 or later (`engines.dsh` in `package.json` is checked at install time); earlier DSH versions are not compatible. Windows 10/11 has the full feature set; macOS is beta (see the "macOS" section below).

### Install inside DSH

**Plugins → Add plugin**, search for `dsh-session-toast-notification`, click install. After installing, reload the page once (`Ctrl+R`) so the switches and sound dropdowns on the plugin page appear.

### Install with the dsh CLI

```sh
dsh plugin --profile web add dsh-session-toast-notification
```

Update:

```sh
dsh plugin --profile web update dsh-session-toast-notification@latest
```

### Link from source (for development)

Link the repository directory into the profile (`plugin_manager`'s `install_bundle`, or `dsh plugin --profile <profile> add <local directory>`). After changing the host half (`index.js`), re-enable the plugin; after changing the page half (`client.js`), just reload the page.

### Install from a plugin-market index source

Plugins → Discover → index sources: add either URL below, then search for `dsh-session-toast-notification` and install:

```
https://cdn.jsdelivr.net/gh/Jae1010/dsh-session-toast-notification@main/market/index-git.json   # straight from GitHub, no npm package needed
https://cdn.jsdelivr.net/gh/Jae1010/dsh-session-toast-notification@main/market/index.json       # from npm
```

(If jsDelivr is unreachable, use `https://raw.githubusercontent.com/Jae1010/dsh-session-toast-notification/main/market/index-git.json` instead.)

## What a notification looks like

A finished turn:

```
✅ Session finished · Popup plugin development
took 4m12s · in dsh\popup
The plugin is installed and verified, and the popup carries the session title, elapsed time and folder…
```

A mid-turn question:

```
❓ Needs your answer · Popup plugin development
in dsh\popup
Detail · Should the popup also show token usage?
```

Waiting for approval:

```
🔐 Waiting for approval · Popup plugin development
in dsh\popup
bash · Delete the build artifacts directory
```

- Line 1: status + session title (falls back to the start of the first prompt when there is no title)
- Line 2: elapsed time for this turn + the last two path segments, to distinguish concurrent sessions with the same name (question-type notifications show only the folder)
- Line 3: content summary — the start of the final reply when finished, the question itself when asking, the operation awaiting approval when asking for approval

| Outcome | Marker |
| --- | --- |
| finished | `✅ Session finished` |
| aborted | `⏹ Session stopped` |
| blocked | `⏸️ Session blocked` |
| error | `❌ Session failed` |
| output limit | `⚠️ Output limit reached` |
| interrupted | `🔌 Session interrupted` |
| goal complete / blocked | `🎯 Goal complete` / `⛔ Goal blocked` |
| question / approval | `❓ Needs your answer` / `🔐 Waiting for approval` |

## Behavior

- Completion notification: when `agent/status` turns `idle` — the moment a turn really ends and waits for your next input.
- Question notification: reads the `ask_user_question` tool call in the session log; approval notification: reads the `approval/asked` audit event. DSH's web relay claims those two waterfalls first (forwards them to the page to wait for an answer), so the plugin does not discover them by intercepting requests; only when those two requests have not been claimed by the page does it hold them and add buttons to the notification.
- The title prefers the session's automatic title; before a title has been generated it falls back to the start of the first prompt.
- Only turns that really ran are counted: a session where "started running" was never observed does not pop a finish notification.
- Subagent sessions are skipped by default, so one multi-agent task does not produce a pile of notifications.
- Clicking the notification (the body, not the small chevron at the side) → brings up the DeepSeek Harness window → the page switches to that session.
- **Hover the tray icon for unhandled notifications (Windows)**: rest the mouse on the DSH icon in the system tray and a card opens listing unhandled notifications in reverse chronological order (newest at the top). Each row is a compact single line that follows the toast headline style directly: on the left the same colored status icon as the toast (for example `✅ Session finished`, `❓ Needs your answer`, `🔐 Waiting for approval`, `⏹ Session stopped`, `⏸️ Session blocked`, `❌ Session failed`), followed immediately by the regular-weight (not bold) dark status word, `·` and the session title, flowing in the same size and color — no separate grey type column, and no summary or elapsed-time details. The card is narrowed to about 260 logical pixels wide. A title that fits stays still; one that overflows its remaining width scrolls back and forth inside the title area only (a short hold at each end, without pushing the icon or status text or widening the whole card), so you can read the start, watch it scroll to the end and come back. The card shows six rows at a time, scrollable with the wheel or the scrollbar on the right, and remembers up to 60 entries. Clicking any row opens that session and restores/brings the DSH window to the foreground (even if it was minimized or buried behind other windows); at the bottom-right is a compact rounded "Dismiss for now" button (its background darkens on hover): clicking it only stops the tray icon blinking — the card stays open and every unhandled entry remains, so you can keep reading. After you open/switch back to a session, click a notification and jump successfully, answer the final question in a batch, or click an approval button, that session's notification is removed from the list. The list is kept in host memory; disabling or restarting the plugin clears it, and nothing is persisted to disk. While there are unhandled notifications in the list and you have not clicked "Dismiss for now", the tray icon itself blinks in place (about a one-second cycle: the original icon for about half a second, then a fully transparent icon for about half a second, so it really appears to flicker; the icon size and position do not change, and no ring or red dot is drawn outside it). When a new unhandled notification arrives, or an existing one changes status/title/content, the blinking resumes by itself. Clearing the list or turning off `trayHover` stops the blinking and restores the steady icon. The hover card is click-through and does not take focus; blinking does not cover the card and does not interfere with clicking the tray icon.
- While you are looking at a session (window in the foreground, that session currently displayed), its finish / question / approval notifications do not pop; other sessions pop as usual. This is based on the page's own report of "current session + whether focused", valid for 120 seconds.
- Question notifications carry option buttons (for a single question: the options of the first question, at most 3). Clicking one is the same as selecting it in the in-app card; the agent gets the answer immediately without going back to DSH. **Batches work too**: when one card holds several questions (1/3, 2/3 …), the notification asks them one by one — after the first click the second pops immediately (its title includes "question 2 of 3"), and only after the last click is the whole set of answers submitted together. If any question needs typing, the notification only reminds you and you answer in the session.
- The approval notification has the same buttons as the card: the card only has "Allow once / Deny", so the notification has only those two too (ordinary tool approvals in DSH have no session-level grant; the notification does not invent one for you). If you do not click within `approvalTimeoutMs` (180 seconds by default), or the request is cancelled, it goes back to DSH's own approval UI and the agent is never stuck. Clicking these buttons does not bring the DSH window to the foreground.
- Goal mode (automatic multi-round continuation) only notifies once on the last round (goal complete / blocked); notifying every intermediate round would spam.
- Volume and quiet hours are set separately for the three kinds (finished / question / approval): when volume is 0 or the time falls inside a quiet window, that notice is shown silently.
- While popping, the taskbar icon flashes too (`flashTaskbar`, on by default): `FlashWindowEx` keeps the taskbar button flashing until you switch to the window; it does not flash if the window is already in the foreground, and a failure to flash does not affect the notification.
- The notification banners belong to DeepSeek Harness: they are subject to system Do Not Disturb (Windows Focus Assist / macOS Focus) and the per-app notification settings; the plugin does not retry when banners are muted by the system. Sounds are played directly from files by the plugin rather than through the system notification audio, so they still play while the system suppresses banners.
- Later notifications for the same session share one Tag (the first 64 characters of the session id), so they do not pile up without bound.
- A session's notification-center entry is cleared when you click its notification or switch into that session; the banner stay time still follows `toastSeconds` on its own.

## Settings on the plugin page

Two entry points; they edit the same settings:

- **Plugin page** (this page): Settings → Plugins → find "Session event reminders". The complete switches and explanations are right below the description.
- **Settings page**: Settings → "Message reminders" (bell icon) in the left navigation — switches and sounds only, handy for day-to-day adjustments; go back to the plugin page for the explanations.

Open Settings → Plugins → find "Session event reminders"; the switches are right there on the page (below the description), no need to edit config files:

| Switch | Effect |
| --- | --- |
| Popup when a turn finishes | When off, a turn ending no longer notifies |
| Popup when the agent asks | Whether to notify when the agent asks you something with `ask_user_question` |
| Popup while approval is pending | Whether to notify when a tool call needs your approval |
| Blink the taskbar icon | **Windows only**: when popping, the DSH taskbar button flashes until the window comes to the foreground; it does not flash if the window is already in front. On macOS this switch is disabled |
| How long a popup stays | A number field, default 5 seconds, accepts any whole number of seconds from 5–25 (want 7 seconds? type 7). This only times the corner popup: when it closes, the notification-center entry stays (Windows manages it itself, up to about 3 days); notifications with buttons stay for 25 seconds so they are not withdrawn before you can click |
| Reply right in the popup | One switch for "can I reply directly from the notification": when on, the question text and its options go into the notification, and approval notifications carry the "Allow once / Deny" buttons (same as the card); when off, notifications only remind you and you reply in the session |
| Click a notification to open that session | When off, the notification is only a reminder; clicking does not jump |
| List unhandled notices on tray hover | **Windows only**: rest the mouse on the DSH system-tray icon to list unhandled notifications in reverse chronological order; click a row to open that session. Disabled on macOS; turning it off clears the list and stops the hover helper |
| Stay quiet for the conversation on screen | Do not notify for the session you are watching; other sessions still notify |
| One reminder per goal, not per round | In automatic multi-round runs, no intermediate notifications; only once when the goal completes / is blocked |
| Turn-finished / question / approval sound | Three separate dropdowns, each with a "Preview" button beside it that plays the sound immediately |
| Volume | Each of the three 0–100%; 0 means silent |
| Quiet hours | One switch for each of the three: turning it on uses the default 22:00 → 08:00; to change it, adjust the two time dropdowns (15-minute steps); turning it off means no quieting. Crossing midnight (start > end) is supported |
| Custom sounds | Pick a `.wav`/`.mp3` and give it a name; it then appears in the three dropdowns above (`Custom: <name>`) |

### The two bells in the composer

At the right end of the composer toolbar (around `+`, permissions, model) there are two small icons; they control **the current session only**:

| Icon | Click | Hover text |
| --- | --- | --- |
| Bell | Mute / restore sound for this session | Sound for this session: on (click to mute) / muted (click to unmute) |
| Rounded square (notification card) | Turn this session's popups off / on | Popup for this session: on (click to turn off) / off (click to turn on) |

Turning them off is **per session**: other sessions keep notifying; when off, the plugin still records that the turn ended, just does not pop. To turn everything off at once, go back to Settings and turn off the master switches. This state is stored in `sessionMutes` in the same `settings.json`; up to 50 sessions are remembered.

The panel is split into three groups: "Notifications" for whether to pop, "Behavior" for how to reply (reply in the popup, click to open, tray hover, stay quiet for the conversation on screen, goal suppression), and "Sounds" for the three sounds, with "Volume" and "Quiet hours" below.

Changes take effect immediately (the next turn or next question uses the new settings) — no restart, no page reload. Choices are saved in `%DSH_HOME%\session-toast\settings.json` (default `D:\dsh\home\session-toast\settings.json`); values here override the same-named entries in `cordis.patch.yml`; delete that file to go completely back to the config defaults.

## Sounds

The order in the dropdown is: 3 system notification sounds → `Silent` → 8 bundled sounds → custom sounds you added.

| Name in dropdown | Value in config | Source |
| --- | --- | --- |
| Default / Reminder / Mail | `default` / `reminder` / `mail` | Windows' own notification tones (the system WAV files, played directly by the plugin) |
| Silent | `silent` | no sound |
| Terminal bell | `terminal-bell` | `sounds/terminal-bell.mp3`, the feel of a Claude Code-style terminal bell |
| Edits undone | `edits-undone` | `sounds/edits-undone.mp3` |
| ZCode pop | `zcode-pop` | `sounds/zcode-pop.mp3` |
| Apple SMS | `apple-sms` | `sounds/apple-sms.mp3` |
| Apple received | `apple-received` | `sounds/apple-received.mp3` |
| Apple sent | `apple-sent` | `sounds/apple-sent.mp3` |
| Success | `success` | `sounds/success.mp3` |
| Task complete | `task-completed` | `sounds/task-completed.mp3` |

The bundled sounds are mp3 files played through Windows MCI (`mciSendString`), cut off after 6 seconds; the three system notification tones also use the matching system WAV files from `%WINDIR%\Media` through the same playback path, so Windows Focus Assist or a full-screen app suppressing system notification audio does not silence them. While they play the notification itself is silent and the sound comes from the file, so with Do Not Disturb on the toast is suppressed but the sound still plays.

## Custom sounds

The system only offers those few notification sounds, and the desktop `Codex` / `OpenCode` / `ZCode` apps themselves ship no audio either (Claude Code only has a terminal bell, Codex's `turn-ended` only emits an event, OpenCode has no sound code), so add your own if you want a signature effect:

1. Have a `.wav` or `.mp3` ready
2. On the plugin page, under "Custom sounds", click "Choose file", pick it, give it a name (for example `Codex`), and click "Add"
3. It then shows up in the three dropdowns above as "Custom: Codex" — pick it to use it; "Preview" next to it lets you listen first

Each custom sound can be previewed and removed individually; up to 12.

## Configuration

The items in the config file (`cordis.patch.yml`) are still honored, especially the few not exposed on the plugin page:

| Option | Default | Description |
| --- | --- | --- |
| `appId` | `com.deepseek.dsh.session-toast` | The AppUserModelID the notification belongs to; the legacy value `com.deepseek.dsh` is mapped to the plugin's own notification identity |
| `language` | `auto` | Language of the notification text: `auto` / `zh` / `en` |
| `includeSubagents` | `false` | Whether subagent sessions also pop |
| `snippet` | `true` | Whether to show the content summary in the notification (about 110 characters) |
| `notifyTurn` | `true` | Whether a turn end pops (also a switch on the plugin page) |
| `soundComplete` | `default` | Sound when a turn ends (also a dropdown on the plugin page) |
| `soundQuestion` | `reminder` | Sound when the agent asks mid-turn (also a dropdown on the plugin page) |
| `soundApproval` | `reminder` | Sound while waiting for approval (also a dropdown on the plugin page) |
| `notifyQuestions` | `true` | Whether a mid-turn question from the agent pops (also a switch on the plugin page) |
| `notifyApprovals` | `true` | Whether a tool call awaiting approval pops (also a switch on the plugin page) |
| `flashTaskbar` | `true` | Whether to also flash the taskbar icon when popping (also a switch on the plugin page; flashing continues until the window is brought to the foreground) |
| `replyInToast` | `true` | Reply in the popup: the question text and options go into the notification, and approval notifications carry the two buttons "Allow once / Deny" (also a switch on the plugin page; off leaves notifications informational only) |
| `customSounds` | `{}` | Custom sound table `{ name: "D:\\sounds\\x.mp3" }` (add/remove on the plugin page) |
| `clickToOpen` | `true` | Whether clicking a notification jumps back to that session (also a switch on the plugin page) |
| `trayHover` | `true` | Windows: hover the DSH tray icon to list unhandled notifications (newest at the top); turning it off clears the list and exits the hover helper (also a switch on the plugin page). This switch only controls the hover card; turning it off does not affect notifications themselves; `clickToOpen` also does not affect opening a session by clicking a row in the hover card |
| `respectFocus` | `true` | Do not pop for the session you are looking at; other sessions still pop (also a switch on the plugin page) |
| `approvalTimeoutMs` | `180000` | How long the notification buttons remain valid; on timeout the request goes back to DSH's own approval UI |
| `suppressWhileGoal` | `true` | In auto-continuing goal mode, only remind on the round where the goal completes / is blocked (also a switch on the plugin page) |
| `volumeComplete` / `volumeQuestion` / `volumeApproval` | `100` | Volume 0–100 for each of the three kinds (also sliders on the plugin page) |
| `quietComplete` / `quietQuestion` / `quietApproval` | `''` | Quiet window for each kind, `"22:00-08:00"`; an empty string means off; turning the switch on in the plugin page writes `"22:00-08:00"` directly (then tune it with the two time dropdowns) |
| `minDurationMs` | `0` | Turns shorter than this do not pop a finish notification — filters out instant small tasks |
| `toastSeconds` | `5` | How many seconds a popup stays, an integer from 5–25 (also editable on the plugin page). When the time is up only the corner banner is dismissed; the notification-center entry stays (Windows keeps it for up to about 3 days); clicking the notification or switching into that session clears its notification-center entry; notifications with buttons always use 25 seconds |
| `sessionMutes` | `{}` | Per-session mute / no-popup state, written by the two composer bells as `{ "<sessionId>": { "sound": false, "toast": false } }`, up to 50 entries |
| `debug` | `false` | When on, writes trigger and click-jump chains to a log |
| `platform` | running platform | Notification backend: `win32` uses Windows notifications, `darwin` the macOS one. Usually no need to change; kept so tests can run the macOS branch on Windows |

Sound values: `default`, `reminder`, `mail` (system notification sounds), `silent`, the 8 bundled sound ids (see the table above), `custom:<name>` pointing to a custom file, or directly `ms-winsoundevent:Notification.Xxx` or an audio file path. Old config values `sms`/`im`/`alarm` still parse (they just are not shown in the dropdowns any more); `sound: false` is equivalent to setting all three sounds to `silent`.

`debug` log location: `%TEMP%\dsh-session-toast.log` (use `debugLog` to point elsewhere).

## macOS (beta, may not work correctly)

> **This section describes a beta capability: the code is written and the logic has run in tests, but it has never been verified on a real Mac.** Whether notifications show, sounds play, or clicking a notification jumps back are all "may work, may not" — do not treat it as an equivalent of the Windows version.

macOS uses a different path, because a normal process cannot directly show a notification "belonging to the DSH app" the way Windows can:

1. The Host half puts notifications into a queue (`GET …/inbox`) and waits 5 seconds
2. The browser half in the page claims every 1.5 seconds (`POST …/inbox/claim`); once claimed it displays via the system `Notification` — **owned by DSH's own app identity**, and clicking the notification switches to the corresponding session
3. If nobody claims within 5 seconds (for example the DSH window is closed), the Host half falls back to `osascript -e 'display notification …'`; these notifications belong to "Script Editor/osascript" and have no click action
4. Sound: the three system sounds map to `/System/Library/Sounds/` (Glass / Ping / Submarine), bundled mp3s and custom files are played with `afplay -v <0-1>`; while the page is running, playback is done by the page at the configured volume (audio bytes are fetched from `GET …/sound?name=`)

**macOS only does simple reminders, not "actions on the notification".** Capability by item:

| Capability | Windows | macOS |
| --- | --- | --- |
| Show notification (title + body + summary) | yes | yes (system notification while the page is running; osascript when the page is closed) |
| Click notification to switch to that session | yes | only while the page is running (the osascript fallback is not clickable) |
| Buttons on the notification (Allow once / Deny, answer options) | yes | **No** — web notifications have no buttons; buttons on macOS need `UNUserNotificationCenter` plus a signed helper app |
| Taskbar / Dock flashing | yes | no (see below) |
| Bundled sounds, custom audio, volume, quiet hours | yes | yes (`afplay -v`) |
| Stay quiet while focused, goal suppression, subagent deduplication | yes | yes |

Differences and limitations:

- **On macOS, approval requests are no longer taken over by the plugin**: there are no buttons to click, so the plugin only reminds you and hands the request back unchanged to the in-app card, without waiting 180 seconds for nothing
- **The "Reply right in the popup" switch is disabled on macOS**, with a note that it is Windows-only
- **No taskbar flashing**: macOS does not allow one process to flash another app's window; `flashTaskbar` has no effect on macOS; the switch shows as disabled in the settings panel with a Windows-only note
- **No tray hover**: the system-tray hover card is a Windows-only WinForms + UI Automation / MSAA helper; on macOS the `trayHover` switch is disabled and hovering the icon does not list unhandled notifications
- **Click-to-jump depends on the page running**: with the window closed you only get the osascript notification, and clicking it does not switch sessions
- **Notification permission**: macOS asks once on first use; if you turn DSH off in System Settings → Notifications, there are no notifications
- **Not verified on a real Mac**: this was written on Windows from the behavior of AppleScript / `afplay` / Web Notifications, and only the queue, claim, sound routing and quiet-hours logic have been exercised with test scripts; if the real Mac differs, send me the log with `debug` turned on

## Implementation notes

- One package, two halves: the Host half (`index.js`) handles events, copy and popups; the browser half (`client.js`) handles "switch the page to that session after a notification click"
- Popups go through Windows PowerShell 5.1 + WinRT (PowerShell 7 cannot load the notification types). The `toast.ps1` script receives a JSON payload via base64 and builds the XML with DOM APIs instead of string concatenation
- The session title comes from `ctx.sessionTitle`, elapsed time from the `running → idle` delta, and the ending status and summary from the cached `turn/end` and `assistant/message` in `session/event`
- The notification click chain: the notification is posted under its own AppUserModelID, `com.deepseek.dsh.session-toast`; the body carries `activationType="background"` + `launch="dsh-session-toast:?session=<id>"`, and buttons carry approval or answer arguments the same way. On activation the plugin registers that notification identity, its icon and a custom COM activator (`toast-activator.ps1`, ASCII-only PowerShell 5.1) under HKCU, then warms one hidden resident activator (with the host-supplied Electron main process id as `-FocusPid`); `toast.ps1` also refreshes the same registration idempotently whenever it posts a notification. Windows sends body or button clicks to the COM activator, which atomically writes the arguments to `%TEMP%\dsh-session-toast-pending.txt`; a body click first finds the DSH main window by `FocusPid` (restoring it if minimized or hidden), brings it to the foreground with `SetForegroundWindow` (on Windows 10 it first dismisses Action Center and retries briefly if that shell surface holds the foreground), and then launches `dsh://open` to wake DSH, while button clicks (carrying `action=`) do not steal focus. The page's `client.js` keeps a long poll `GET /dsh-session-toast-v2/pending?wait=20000` open, and the host watches the file with `fs.watch` and claims the click; the body calls `ctx.uiWorkspace.openSession(id)` while buttons use the existing `/decide` and `/ack` paths (failures are visible only in the debug log). On an unpackaged desktop app, `protocol` toast activation is unreliable on Windows 10 19045 and can be taken by the activator of DSH's own AUMID, so clicks now go through the plugin's COM activator; the `dsh-session-toast:` protocol and `launch.vbs` stay for old notifications and waking DSH.
- Why the chain is fast: the click handler only does two things — write a file + launch `dsh://open` — entirely inside `wscript` (about 60 ms). Up to 1.0.1, `launch.vbs` started a PowerShell to write the file (cold start about 860 ms), and with the page polling every 1.5 seconds, a click took almost 2 seconds to switch sessions. There is no PowerShell now and no waiting for the next poll; measured click-to-page-receives-session-id is about 0.25 seconds. `jump.ps1` is kept for old registry entries (old installations' registry command is unchanged and still points to `launch.vbs`, so upgrading makes it fast without re-registering)
- Route paths are versioned: when upgrading the plugin the old code generation still holds its routes until DSH restarts, so new code uses new paths and the browser half probes the new path first and falls back to the old one
- The plugin page switches use the same route: `GET/POST /dsh-session-toast-v2/settings` read and write settings; "Preview" goes through `POST …/preview`; "Choose file" goes through `POST …/pick` (starts PowerShell's native file dialog in the host process); the panel is registered in the `plugins.bundle.config` slot (key is the package name `dsh-session-toast-notification`) and rendered by hand with the platform-provided `react`, with no other plugin dependencies
- "Which session you are looking at" comes from the browser half: it registers a tiny component that renders `null` into the session-scoped `conversation.session.header.utilities` slot; once it has the current session id, it reports `POST /dsh-session-toast-v2/presence` with `{sessionId, focused, visible}` on window focus / blur / tab visibility changes; the host records the latest report (valid for 120 seconds)
- Buttons on approval notifications: the host first suspends `approval/request` (a waterfall event — returning a result takes over, calling `next()` hands it back to the app); the buttons use `activationType="background"` with `dsh-session-toast:?action=allow|deny&call=<id>`; a click goes through the custom COM activator, which writes the pending file (and does not launch the window when `action` is present), the page picks it up from the long poll and calls `POST /dsh-session-toast-v2/decide`; on timeout or cancellation it automatically calls `next()`, so the buttons never leave the agent stuck
- Volume: Windows system notification sounds cannot carry a volume, and Windows suppresses its own notification audio during Focus Assist or while a full-screen app is active. `toast.ps1` therefore maps the three system sounds to `%WINDIR%\Media\Windows Notify *.wav` and plays them through MCI like bundled mp3s and custom files at every volume, sending `setaudio <alias> volume to <volume*10>` only when `volume < 100`
- Custom sounds: the host resolves `custom:<name>` or a bundled sound id to `file:<path>` and gives it to `toast.ps1`; the script mutes the notification audio and plays it with MCI (`winmm.mciSendString`), exiting only after playback ends, so short cues are not cut off
- Goal mode: follows `goal/change` events in `session/event` to get the session's phase; stays quiet while `active`, and on the `complete` / `blocked` round swaps the title for "🎯 Goal complete" / "⛔ Goal blocked"
- Tray hover card: the Windows 10/11 system tray belongs to Explorer, and an ordinary plugin process cannot attach mouse events to DSH's tray icon directly. So the Host half keeps an in-memory queue of unhandled notifications (up to 60 entries, each with a `seq` as chronological order; when the same question batch moves to the next question the same key is kept and its sequence number is refreshed), and runs a taskbar-less WinForms helper `tray-hover.cs`. The helper is compiled on first use by the system's built-in .NET Framework 4 `csc.exe` to `%DSH_HOME%\session-toast\tray-hover\tray-hover-<source hash>.exe`, starts with the plugin, and exits when the switch is turned off, the plugin is disabled or the host exits. It finds DSH's system-tray button through UI Automation (Windows 11) or MSAA (the classic notification toolbar on Windows 10), uses the cursor position to decide hovering and show the card, and talks to the host via stdin/stdout one JSON object per line (the host pushes the queue; the helper reports back an `open` session id). The host opens the session through the same `launch.vbs` + `dsh://open` chain as toast clicks; because the click lands in the helper process, the helper first finds the DSH main window by the host-provided DSH window process id (`focusPid`, the Electron main process), restores the minimized/hidden window and calls `SetForegroundWindow` to bring DSH to the foreground before reporting `open` (with `dsh://open` alone, Windows often switches the session but leaves the window behind because of the foreground lock). `GET /dsh-session-toast-v2/tray` also reads this queue for tests and troubleshooting. The colored status icons on each row come from a pre-rendered 4×3 sprite sheet (48px transparent PNGs, embedded as Base64 in `tray-hover.cs`), drawn by picking a cell from the `tone` the host computes from the raw status — GDI+ `DrawString` cannot draw color emoji, so the embedded sprite avoids depending on color fonts in the runtime and keeps the glyphs consistent with the toast. The status word after the icon, the `·` and the title flow in the same dark font. While the queue is non-empty the helper sends `Shell_NotifyIconW(NIM_MODIFY)` directly to Electron's tray host window (`Electron_NotifyIconHostWindow`), alternating the original HICON (loaded from DSH's `resources\tray.ico`) and a fully transparent HICON on the original tray item every 600 milliseconds — about a one-second cycle; the icon size, position and tray click behaviour are unchanged, and no extra window or mask is laid over it. The helper locates the real tray item through `focusPid` (the Electron main process id the host provides) and `Shell_NotifyIconGetRect`, and uses UIA to find `SystemTray.NormalButton` (Windows 11) or MSAA to read the classic toolbar icon (Windows 10) for hover decisions. The bottom-right "Dismiss for now" is a compact rounded pill button (its background darkens on hover) that only hits its own rectangle; clicking it only mutes blinking (`blinkMuted`) and restores the original icon, leaving the card and queue untouched until the mouse actually leaves the icon. When an entry's signature changes or a new key appears, the mute is reset and blinking resumes. Clearing the queue, turning off `trayHover`, or disabling the plugin restores the original icon; when stopping the helper the host closes its stdin so it can restore the icon itself, and only force-terminates it if it does not exit within 2 seconds. The card resets its rounded window region to the content size each time, so a grown window is not clipped by the initial `300×300` region
- When entries are removed from the tray queue: clicking a notification and really opening the session (successful `POST …/ack`), answering the final question, or clicking an approval button with a successful acknowledgement removes the corresponding entry; when the browser reports "watching this session with the window focused" all entries for that session are removed; turning off `trayHover` clears everything. Clicking only "Dismiss for now" (which only stops blinking; the card and entries stay) or a failed acknowledgement before a successful open never removes an entry, so nothing disappears from the list before it is handled

## Resource usage

Measured on a Windows 11 machine (32 GB RAM). Bottom line first: **idle it uses essentially nothing; while working, each notification briefly spawns one PowerShell process.**

| Where | What | Measured |
| --- | --- | --- |
| Host half memory | 4 event listeners + a few tables capped at 200 entries | heap delta within measurement noise (< 1 MB), does not grow after 100,000 events |
| Host half CPU | `session/event` dispatch | about 0.3 µs/event; a dense turn of 200 events totals 0.06 ms |
| Client half network | long poll for click callbacks | one request every 20 seconds (about 4,300/day), about 15 ms each, all on `127.0.0.1` |
| Client half CPU | waiting for clicks | 0 (`fs.watch` event-driven, no polling the file) |
| Disk | plugin package (without `.git`) | about 414 KB, of which 8 bundled sounds are 172 KB |
| User data | `%DSH_HOME%\session-toast\settings.json` | about 0.35 KB |
| Internet | — | none. All requests are local loopback |

**Temporary process per toast** (the only part with real weight):

| Scenario | Lifetime | CPU time | Peak memory |
| --- | --- | --- | --- |
| PowerShell idle (baseline) | about 2.5 s | about 0.95 s | about 78 MB |
| Silent notification | 3–3.5 s | 1.4–1.8 s | about 96 MB |
| Short sound (e.g. `zcode-pop`, 296 ms) | 4–5 s | 1.1–1.9 s | about 107 MB |
| Long sound (e.g. `task-completed`, 2.5 s) | 6–15 s | about 1.7 s | about 107 MB |

A few notes:

- The process is not resident; it exits once the notification is gone, so nothing accumulates
- The baseline dominates: an idle Windows PowerShell 5.1 alone needs about 78 MB / 2.5 s; the plugin's own logic adds only 0.5–1 s and about 20 MB
- Sound duration adds directly to process lifetime (it has to finish playing), so choosing long sounds costs a few extra seconds each time
- This is the inherent cost of using native system notifications. Drawing an in-page banner instead (no child process) would save those 100 MB, but the notification would only show inside the DSH window and you would miss it when the window is closed or not in view

## Limitations

- Works only on Windows and macOS: Windows uses WinRT notifications (`toast.ps1`) + `winmm` playback + `FlashWindowEx` taskbar flashing; macOS uses page Web Notifications + `osascript` fallback + `afplay` (see the previous section). Linux has no implementation and does not pop (and does not error either). macOS is beta: it may not work correctly; issues are handled as beta
- Notification content is laid out by Windows, so body length is limited; overly long titles and summaries are truncated by the system
- Not shown when the system Do Not Disturb is on or notifications are turned off for the app; the plugin cannot bypass it
- Sound files support `.wav` and `.mp3`; anything past 6 seconds is cut
- The approval notification's buttons correspond one-to-one with the card (ordinary tool approval has exactly "Allow once / Deny"). Clicking answers the approval card that is waiting on the page on your behalf: when the request is claimed by the page, the page settles it; when no page is connected, the plugin settles it itself — both work. Past `approvalTimeoutMs` (180 s by default), or if the notification is swiped away, go back to the app and click yourself. Clicking a button does not bring the DSH window to the foreground. The "Allow for this session" button left in the notification center by older plugin versions is still clickable (the session grant the plugin recorded itself); new notifications no longer show that button
- Clicking a notification depends on the browser half (`client.js`, the half of the code that runs in the DSH page and polls "which session was just clicked" and switches to it): after installing the plugin you need to **reload the page once or restart DSH** so already-open old pages start polling; until then clicking a notification only brings the window to the front without switching sessions
- The tray hover card is Windows-only, and the list is in-memory (up to 60 entries): cleared when the plugin is disabled, re-enabled, or the host restarts; it does not replace the notification center either, it only lists the still-unhandled reminders again. Blinking is achieved by temporarily changing the DSH tray item's original icon to fully transparent and back to the original (flipping every 600 ms; the tray icon's position, size and click behavior are unchanged, and no extra window is layered on top); clearing the queue, muting, turning the switch off or disabling the plugin restores the steady icon. The tray icon itself is still clickable to open the DSH menu, and the card floats above it when hovered. The hover helper calls the system's built-in .NET Framework 4 `csc.exe` to compile on first start; if it is missing, only a debug log line is written and ordinary notifications are unaffected; the first start also takes a few hundred milliseconds to a few seconds of .NET cold start

## Compatibility

The host interfaces the plugin uses, compatibility status per DSH version, platform capability differences, and "how to verify it yourself after an upgrade" are all in [docs/compatibility.md](docs/compatibility.md). Summary:

- **DSH 0.3.0-rc.2 and later**: supported (current minimum; static checks and five behavior test suites all green)
- **Earlier DSH versions**: not compatible
- **Windows 10/11**: full capability; **macOS 14+**: beta, simple reminders only (no buttons, no taskbar flashing); **Linux**: not implemented

## Like it?

If it saves you from staring at the terminal, a ⭐ on [GitHub](https://github.com/Jae1010/dsh-session-toast-notification) is welcome, and issues / PRs too.

## License

[MIT](LICENSE)
