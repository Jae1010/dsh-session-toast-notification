# Session event popup

[简体中文](README.md) · [English](README_en.md)

[![npm version](https://img.shields.io/npm/v/dsh-session-toast-notification)](https://www.npmjs.com/package/dsh-session-toast-notification)
[![GitHub stars](https://img.shields.io/github/stars/Jae1010/dsh-session-toast-notification?style=social)](https://github.com/Jae1010/dsh-session-toast-notification)
[![license](https://img.shields.io/github/license/Jae1010/dsh-session-toast-notification)](LICENSE)

**Session notifications for [DeepSeek Harness](https://www.deepseek.com/harness/): a desktop toast when a turn ends, when the agent asks you something, or when a tool needs approval — and you can answer, approve or jump back from the notification itself.**

With several sessions running in parallel, the notification carries the session title, working directory, elapsed time and a short summary, so you can tell which task is waiting for you. Clicking it opens that session.

On Windows, hovering the DSH system-tray icon also opens a card of unhandled notifications, newest first, even after the toast itself has gone; while any remain (unless muted with the footer's Dismiss for now button), the tray icon itself blinks in place (about once a second).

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

Needs DSH 0.3.0-rc.2 or later (`engines.dsh` is checked at install time); earlier DSH versions are not compatible. Windows 10/11 is fully supported; macOS is beta (see below).

```sh
dsh plugin --profile web add dsh-session-toast-notification
dsh plugin --profile web update dsh-session-toast-notification@latest
```

Or use **Plugins → Add plugin** in DSH, search `dsh-session-toast-notification`, install, then reload the page once (`Ctrl+R`) so the plugin page and Settings → Popups show up.

From a market index source (Plugins → Discover → index sources), add either URL and search the package name:

```
https://cdn.jsdelivr.net/gh/Jae1010/dsh-session-toast-notification@main/market/index-git.json   # straight from GitHub, no npm package needed
https://cdn.jsdelivr.net/gh/Jae1010/dsh-session-toast-notification@main/market/index.json       # from npm
```

## What a notification looks like

```
✅ Session finished · Popup plugin development
Took 4m12s · Folder dsh\popup
The plugin is installed and verified end to end…
```

```
❓ Answer needed · Popup plugin development
Folder dsh\popup
Detail · Should the toast also show token usage?
```

- Line 1: outcome + session title (falls back to the start of the first prompt)
- Line 2: elapsed time + last two path segments, so parallel sessions are distinguishable
- Line 3: the ending summary, the question itself, or the operation awaiting approval

| Outcome | Marker |
| --- | --- |
| finished | `✅ Session finished` |
| aborted | `⏹ Session aborted` |
| blocked | `⏸️ Session blocked` |
| error | `❌ Session errored` |
| output limit | `⚠️ Output limit` |
| interrupted | `🔌 Session interrupted` |
| goal complete / blocked | `🎯 Goal complete` / `⛔ Goal blocked` |
| question / approval | `❓ Answer needed` / `🔐 Waiting for approval` |

## Behaviour

- Fires when `agent/status` turns `idle` — the moment a turn actually ends. Sessions that never started running do not notify.
- Question and approval notices are driven by the session log (`tool/call` for `ask_user_question`, the `approval/asked` audit event), because the web relay claims those waterfalls first and never calls `next()`.
- Clicking the body of a question toast answers it: one button per option, up to three, for a single question. A batch (1/3, 2/3 …) is walked one question at a time — each click posts the next question as a new toast, and only the last click submits the whole answer set. If any question needs free typing, the toast only reminds you.
- **Tray hover card (Windows)**: hovering the DSH notification-area icon lists unhandled notifications newest first. Each row is one compact line in the same style as the toast headline: a colored status icon matching the toast (for example `✅ Finished`, `❓ Needs an answer`, `🔐 Waiting for approval`, `⏹ Session stopped`, `⏸ Session blocked`, `❌ Error`), followed directly by the regular-weight (not bold) dark status word, `·` and the session title in one continuous type style — no separate gray type column, and answer snippets, elapsed time and other detail are still omitted. The card is narrow, about 260 logical pixels wide. A title that fits stays still; a longer title scrolls back and forth within its remaining title area only (a short hold at each end, without moving the icon or status word or resizing the card), so the start and end are both readable. Up to six rows are visible at once with scroll wheel / scrollbar, and up to 60 entries are kept in host memory. Clicking a row opens that session. The footer contains a compact rounded "Dismiss for now" pill at the bottom-right (not a full-width strip). Clicking that pill only stops the tray icon blinking; the card stays open and every entry is kept. A new entry arriving or an existing entry changing (status, title or detail) resumes the blinking, and clearing the list resets it. Opening or returning to a session, a successful notification jump, the final answer in a batch or a successful approval click removes the corresponding entry. The queue is RAM-only and clears when the plugin is disabled or restarted. While any unhandled entry remains and blinking has not been muted with the footer pill, the tray icon itself blinks in place: a roughly one-second cycle with the icon visible for about half a second, then covered for about half a second by a same-size mask filled from the surrounding taskbar pixels, so it appears to vanish and reappear. The system icon is not modified or replaced, and there is no outer ring or dot. Clearing the queue, switching off the hover setting, or clicking the footer pill stops the blinking (the latter keeps every entry). The mask is click-through and never takes focus; the hover card still opens above it. It can be switched off with **Hover the tray icon to list unhandled notices** (Windows only; disabled on macOS).
- Approval toasts carry exactly the two buttons the in-app card has (allow once / deny). The request is held for `approvalTimeoutMs` (180s by default) and handed back to the app if you do not answer, so the agent never gets stuck. Clicking those buttons does not steal focus.
- While you are looking at a session (window focused, that session on screen), its own notices stay quiet; other sessions still notify.
- Goal mode (auto-continuing rounds) only notifies on the last round — complete or blocked.
- Volume and quiet hours are set per kind (finished / question / approval); volume 0 or a quiet window keeps the toast silent but still visible.
- Optionally blinks the taskbar button (`FlashWindowEx`, Windows only) until the window comes forward.

## Settings

Two entries, same switches: the plugin page (full write-up) and **Settings → Popups** (configuration only). Everything takes effect immediately and is stored in `%DSH_HOME%\session-toast\settings.json`, which overrides `cordis.patch.yml`.

- **Notifications**: finished / question / approval, taskbar blink
- **Behaviour**: reply inside the toast, click to open the session, tray hover card (Windows), respect focus, hold back during goal rounds
- **Sounds**: three sound pickers (3 system sounds, 8 bundled effects, silent), custom `.wav`/`.mp3` files by name, volume sliders, quiet windows with 15-minute pickers

## Platforms and compatibility

- **DSH 0.3.0-rc.2 and later**: supported; earlier DSH versions are not compatible.
- **Windows 10/11**: full capability — WinRT toast with buttons, MCI playback with volume, `FlashWindowEx`, `dsh-session-toast:` protocol callbacks, and a WinForms + UI Automation tray hover card (compiled on first use with the built-in .NET Framework 4 `csc.exe`; toasts still work without it).
- **macOS 14+ (beta)**: reminders only — notifications come from the page via the Web Notifications API (falling back to `osascript`), sounds via `afplay`. No buttons, no taskbar blink. Written but never verified on a real Mac; expect rough edges.
- **Linux**: not implemented.

Interface-by-interface compatibility, the supported DSH releases, and a five-step self-check are in [docs/compatibility.md](docs/compatibility.md).

## License

[MIT](LICENSE)
