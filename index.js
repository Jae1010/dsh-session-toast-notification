// Windows toast notifications for DSH sessions.
//
// Host plugin. It watches the durable `agent/status` transition
// (running -> idle) and the interactive seams (`user-questions/request`,
// `approval/request`), then pops a native Windows notification through Windows
// PowerShell 5.1 + WinRT. Every notification carries the session title,
// working directory and turn outcome so parallel sessions stay
// distinguishable, and clicking one jumps straight back to that session.

import { execFile, spawn, spawnSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, watch } from 'node:fs'
import { appendFile, mkdir, readFile, rename, rm, writeFile } from 'node:fs/promises'
import { homedir, tmpdir } from 'node:os'
import { basename, dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const POWERSHELL = 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe'
const REG = 'C:\\Windows\\System32\\reg.exe'
const WSCRIPT = 'C:\\Windows\\System32\\wscript.exe'
const CONHOST = 'C:\\Windows\\System32\\conhost.exe'
const TASKKILL = 'C:\\Windows\\System32\\taskkill.exe'
const HERE = dirname(fileURLToPath(import.meta.url))
const TOAST_SCRIPT = join(HERE, 'toast.ps1')
const JUMP_SCRIPT = join(HERE, 'jump.ps1')
const TRAY_HELPER_SOURCE = join(HERE, 'tray-hover.cs')
const TOAST_ACTIVATOR_SCRIPT = join(HERE, 'toast-activator.ps1')
const TOAST_ICON = join(HERE, 'toast-icon.png')
// A URL handler starts from Explorer, where a console program flashes a black
// window before it manages to hide itself. wscript is a GUI process, so it can
// start PowerShell hidden and the click stays silent.
const LAUNCH_SCRIPT = join(HERE, 'launch.vbs')
/**
 * A toast posted under its own AUMID can name a COM activator that receives
 * every click on both Windows 10 and 11. The DSH shell's com.deepseek.dsh
 * would route activation to DSH's own activator instead, so use a dedicated
 * identity and register it under HKCU when the plugin activates.
 */
const LEGACY_TOAST_APP_ID = 'com.deepseek.dsh'
const OWN_TOAST_APP_ID = 'com.deepseek.dsh.session-toast'
const TOAST_ACTIVATOR_CLSID = '{88A7E2D8-54F6-4BF5-89A0-B19CD6D51157}'
const TOAST_DISPLAY_NAME = 'DeepSeek Harness'
/**
 * The version this process actually loaded. It is echoed by the settings route
 * so a running install can be told apart from the checkout on disk.
 */
const PACKAGE_VERSION = (() => {
  try {
    const manifest = JSON.parse(readFileSync(join(HERE, 'package.json'), 'utf8'))
    return typeof manifest.version === 'string' ? manifest.version : '0.0.0'
  } catch {
    return '0.0.0'
  }
})()

/** Custom protocol the toast activates; its handler records the target session. */
const PROTOCOL = 'dsh-session-toast'
/**
 * Where the browser half asks "which session was clicked?". Versioned because a
 * plugin upgrade leaves the previous module generation registered on the old
 * path until DSH restarts, and two generations cannot own the same prefix.
 */
const ROUTE = '/dsh-session-toast-v2'
/** Path used before 1.1.0; the client still falls back to it. */
const LEGACY_ROUTE = '/dsh-session-toast'
/**
 * Where the click handler leaves "which session/button was clicked". It has to
 * sit in a directory both the protocol handler (`launch.vbs`, in `%TEMP%`) and
 * this process agree on; the override exists so tests do not fight a live page
 * over the same file.
 */
const PENDING_FILE = join(process.env.DSH_SESSION_TOAST_TMP || tmpdir(), 'dsh-session-toast-pending.txt')
/**
 * A click used to wait for the page's next poll (up to 1.5 s on top of the
 * handler's own start-up). `GET …/pending?wait=<ms>` holds the request open
 * instead and answers the moment the file shows up, so the page switches
 * conversation within about one poll interval of the click landing.
 */
const PENDING_WAIT_MAX_MS = 25_000
/** Only used when the directory watcher cannot be armed on this machine. */
const PENDING_WAIT_POLL_MS = 120
/** How long a click may take to appear after the watcher fires (antivirus, slow disk). */
const PENDING_WATCH_GRACE_MS = 1_000
/**
 * Process-wide slot holding the newest click handler. The web server refuses a
 * second handler on the same path, so every generation after the first one
 * would otherwise keep answering with its own (older) code.
 */
const ROUTE_SLOT = Symbol.for('dsh-session-toast.handler')
/**
 * Process-wide slot holding the click that has landed but is not settled yet.
 *
 * The hand-off file has a single consumer, so two open pages (the desktop
 * window plus a browser tab, or a stale page left over from an earlier
 * reload) used to race for it: whichever polled first ate the click, and when
 * that one happened to be a window the user was not looking at, the visible
 * window never moved and the click was gone. Keeping the click here instead
 * lets every page see it until one of them reports it actually opened the
 * session.
 */
const CLICK_SLOT = Symbol.for('dsh-session-toast.click')
/** Pages currently holding a `GET …/pending` long poll, keyed by per-page id. */
const WAITER_SLOT = Symbol.for('dsh-session-toast.waiters')
/** A click nobody settles is dropped after this long, so stale ones cannot fire later. */
const CLICK_TTL_MS = 90_000
/** Buttons a toast can carry; anything else in the pending file is ignored. */
const PENDING_ACTIONS = new Set(['allow', 'allow-session', 'deny', 'answer'])

/**
 * Switches the plugin page writes. They live beside the profile's other plugin
 * state instead of inside the package, so re-checking out the plugin checkout
 * does not reset what the user picked.
 */
const STORE_FILE = join(process.env.DSH_HOME || join(homedir(), '.dsh'), 'session-toast', 'settings.json')

/** Maximum characters of the final answer shown in the notification body. */
const SNIPPET_LIMIT = 110
/**
 * A Windows toast renders at most three text elements and each one is one row,
 * so a line that overflows is dropped entirely instead of wrapping.
 */
const NOTIFY_LINES = 3
/** Toast buttons clip their label, so option labels are kept short. */
const QUESTION_LABEL_LIMIT = 12
/** Upper bound on remembered per-session state before the oldest entries go. */
const STATE_LIMIT = 200
/** Most unhandled entries kept for the tray hover card. */
const TRAY_LIMIT = 60

const DEFAULTS = {
  appId: OWN_TOAST_APP_ID,
  /**
   * Which notification backend to use. Defaults to the running platform; the
   * config key exists so the test harness can exercise the macOS path on
   * Windows.
   */
  platform: process.platform,
  language: 'auto',
  includeSubagents: false,
  snippet: true,
  notifyTurn: true,
  soundComplete: 'default',
  soundQuestion: 'reminder',
  soundApproval: 'reminder',
  notifyQuestions: true,
  notifyApprovals: true,
  /** Blink the taskbar button of this window while a notification is shown. */
  flashTaskbar: true,
  /**
   * Let the user answer from the notification itself: the question text and its
   * options go into the notice, and approvals get allow once / allow for this
   * session / deny buttons.
   */
  replyInToast: true,
  /** Stay quiet for the conversation the user is looking at right now. */
  respectFocus: true,
  /** How long the approval toast may hold a request before the app takes it. */
  approvalTimeoutMs: 180000,
  /** A running goal continues by itself, so only its final round is announced. */
  suppressWhileGoal: true,
  /** Playback level per notification kind, 0 mutes that kind. */
  volumeComplete: 100,
  volumeQuestion: 100,
  volumeApproval: 100,
  /** Per-kind mute window as `HH:MM-HH:MM`, empty means no window. */
  quietComplete: '',
  quietQuestion: '',
  quietApproval: '',
  /**
   * How long a popup stays on screen, in seconds. Windows itself only knows
   * "short" (about 5 s) and "long" (about 25 s), so anything else is done by
   * asking for the long span and withdrawing the notice at the chosen moment.
   */
  toastSeconds: 5,
  /** Per-session bells: `{ [sessionId]: { sound: boolean, toast: boolean } }`. */
  sessionMutes: {},
  /** Extra sounds named by the user, `{ name: 'C:\\path\\sound.wav' }`. */
  customSounds: {},
  clickToOpen: true,
  /** Hovering the DSH tray icon lists unhandled notifications. */
  trayHover: true,
  minDurationMs: 0,
  debug: false,
  debugLog: join(tmpdir(), 'dsh-session-toast.log'),
}

/** Windows notification sounds; the panel only offers the first three. */
const SOUNDS = {
  default: 'ms-winsoundevent:Notification.Default',
  reminder: 'ms-winsoundevent:Notification.Reminder',
  mail: 'ms-winsoundevent:Notification.Mail',
}

/** Retired ids stay resolvable so saved settings keep working. */
const LEGACY_SOUNDS = {
  sms: 'ms-winsoundevent:Notification.SMS',
  im: 'ms-winsoundevent:Notification.IM',
  alarm: 'ms-winsoundevent:Notification.Looping.Alarm',
}

/**
 * Sounds shipped with the package, played back as files because Windows only
 * offers its own chimes through the notification API.
 */
const PACK_SOUNDS = {
  'terminal-bell': 'terminal-bell.mp3',
  'edits-undone': 'edits-undone.mp3',
  'zcode-pop': 'zcode-pop.mp3',
  'apple-sms': 'apple-sms.mp3',
  'apple-received': 'apple-received.mp3',
  'apple-sent': 'apple-sent.mp3',
  success: 'success.mp3',
  'task-completed': 'task-completed.mp3',
}

const SOUND_DIR = join(HERE, 'sounds')

/**
 * macOS has no WinRT toast, so the three system sounds map onto files the
 * system already ships; everything else is played from the package.
 */
const MAC_SOUNDS = {
  default: '/System/Library/Sounds/Glass.aiff',
  reminder: '/System/Library/Sounds/Ping.aiff',
  mail: '/System/Library/Sounds/Submarine.aiff',
}

/** How long a notification waits for a live page before osascript takes over. */
const MAC_FALLBACK_MS = 5_000

/** Where macOS keeps the shell tools this half relies on. */
const OSASCRIPT = '/usr/bin/osascript'
const AFPLAY = '/usr/bin/afplay'

const STRINGS = {
  zh: {
    completed: '✅ 会话完成',
    aborted: '⏹ 会话已中止',
    blocked: '⏸️ 会话已阻塞',
    error: '❌ 会话出错',
    'max-tokens': '⚠️ 已到输出上限',
    interrupted: '🔌 会话被中断',
    finished: '🔔 会话已结束',
    question: '❓ 需要回答',
    approval: '🔐 等待授权',
    goalDone: '🎯 目标完成',
    goalBlocked: '⛔ 目标受阻',
    allowOnce: '允许一次',
    allowSession: '本次会话允许',
    deny: '拒绝',
    options: '选项',
    answerNeeded: '等你回答',
    questionCount: (count) => `共 ${count} 个问题`,
    questionStep: (step, total) => `第 ${step}/${total} 题`,
    answerInApp: '这组问题要逐个填，回到会话里回答',
    untitled: '未命名会话',
    preview: '🔔 提示音试听',
    previewDetail: '会话事件消息提醒 · 设置',
    duration: (text) => `耗时 ${text}`,
    folder: (text) => `目录 ${text}`,
    dismiss: '暂不处理',
  },
  en: {
    completed: '✅ Session finished',
    aborted: '⏹ Session stopped',
    blocked: '⏸️ Session blocked',
    error: '❌ Session failed',
    'max-tokens': '⚠️ Output limit reached',
    interrupted: '🔌 Session interrupted',
    finished: '🔔 Session ended',
    question: '❓ Needs your answer',
    approval: '🔐 Waiting for approval',
    goalDone: '🎯 Goal complete',
    goalBlocked: '⛔ Goal blocked',
    allowOnce: 'Allow once',
    allowSession: 'Allow for this session',
    deny: 'Deny',
    options: 'Options',
    answerNeeded: 'Waiting for your answer',
    questionCount: (count) => `${count} questions`,
    questionStep: (step, total) => `question ${step} of ${total}`,
    answerInApp: 'This batch is filled in one by one; answer it in the app',
    untitled: 'Untitled session',
    preview: '🔔 Sound preview',
    previewDetail: 'Session event reminders · settings',
    duration: (text) => `took ${text}`,
    folder: (text) => `in ${text}`,
    dismiss: 'Dismiss for now',
  },
}

const TRAY_STATUS_LABEL_KEYS = [
  'completed', 'aborted', 'blocked', 'error', 'max-tokens', 'interrupted',
  'finished', 'question', 'approval', 'goalDone', 'goalBlocked',
]

const TRAY_TONES = [
  ['\u2705', 'done'],
  ['\u{1F3AF}', 'goal'],
  ['\u23F9', 'stopped'],
  ['\u23F8', 'paused'],
  ['\u274C', 'error'],
  ['\u26D4', 'blocked'],
  ['\u26A0', 'warning'],
  ['\u{1F50C}', 'interrupted'],
  ['\u{1F514}', 'finished'],
  ['\u2753', 'question'],
  ['\u{1F510}', 'approval'],
]

/** Plain one-line text for the WinForms card, which cannot draw colour emoji. */
function tidyTrayText(value) {
  return String(value || '')
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    // The tray card draws its own colored status sprite; strip pictographs
    // from the status text so the glyph is not doubled or left as a tofu box.
    .replace(/[\p{Extended_Pictographic}\uFE0F\u200D]+/gu, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

/** A colour/glyph family for the status column, independent of the label wording. */
function trayTone(rawStatus, kind) {
  const raw = String(rawStatus || '')
  for (const [icon, tone] of TRAY_TONES) {
    if (raw.includes(icon)) return tone
  }
  if (kind === 'question') return 'question'
  if (kind === 'approval') return 'approval'
  if (kind === 'turn') return 'done'
  return 'info'
}

export function apply(ctx, config) {
  const settings = { ...DEFAULTS }
  if (config && typeof config === 'object') {
    for (const [key, value] of Object.entries(config)) {
      if (value === undefined || value === null) continue
      if (key === 'sound') {
        // Legacy `sound: false` still means "no sound anywhere".
        if (value === false) {
          settings.soundComplete = 'silent'
          settings.soundQuestion = 'silent'
          settings.soundApproval = 'silent'
        }
        continue
      }
      settings[key] = value
    }
  }
  const language = resolveLanguage(settings.language)
  const strings = STRINGS[language]

  // Switches written by the plugin page win over the patch: the page is the
  // place a user is expected to change them, and it must take effect at once.
  /** Keys the settings panel owns and may persist. */
  const PANEL_KEYS = [
    'notifyTurn', 'notifyQuestions', 'notifyApprovals', 'flashTaskbar', 'clickToOpen', 'trayHover',
    'respectFocus', 'replyInToast', 'suppressWhileGoal',
    'soundComplete', 'soundQuestion', 'soundApproval', 'customSounds',
    'volumeComplete', 'volumeQuestion', 'volumeApproval',
    'quietComplete', 'quietQuestion', 'quietApproval',
    'toastSeconds',
  ]
  /** Panel keys that hold a sound name rather than a switch. */
  const SOUND_KEYS = new Set(['soundComplete', 'soundQuestion', 'soundApproval'])
  /** Panel keys that hold a switch. */
  const BOOL_KEYS = new Set([
    'notifyTurn', 'notifyQuestions', 'notifyApprovals', 'flashTaskbar', 'clickToOpen', 'trayHover',
    'respectFocus', 'replyInToast', 'suppressWhileGoal',
  ])
  /** Panel keys that hold a playback level from 0 to 100. */
  const VOLUME_KEYS = new Set(['volumeComplete', 'volumeQuestion', 'volumeApproval'])
  /** Panel keys that hold a mute window, empty when the window is off. */
  const QUIET_KEYS = new Set(['quietComplete', 'quietQuestion', 'quietApproval'])
  const QUIET_PATTERN = /^([01]?\d|2[0-3]):[0-5]\d-([01]?\d|2[0-3]):[0-5]\d$/
  /** Windows banners run from the session message duration (at least 5 s) for
   * plain notices; buttons keep a fixed long span so they can be clicked. */
  const TOAST_SHORT_SECONDS = 5
  const TOAST_LONG_SECONDS = 25
  const TOAST_SECONDS_MIN = TOAST_SHORT_SECONDS
  const TOAST_SECONDS_MAX = TOAST_LONG_SECONDS
  const store = pickStore(readStore())
  mergeStore(store)

  // Where the user is looking, as reported by the client half. It exists only
  // to keep the conversation already on screen from chiming at itself; every
  // other session still gets its toast.
  const presence = { sessionId: '', focused: false, at: 0 }
  /** Unhandled notifications shown by the Windows tray hover card. */
  const trayPending = []
  let traySeq = 0
  let trayHelper = null
  let trayHelperBrokenAt = 0
  // Sessions whose Windows notification was shown by this host and may still
  // have an entry in Action Center. The banner closes after `toastSeconds`,
  // but Windows keeps the center entry for days; entering the conversation
  // removes that entry. `toastCenterRemovedAt` debounces the two paths that
  // notice the same visit (presence and the jump ack).
  const toastCenterSessions = new Map()
  const toastCenterRemovedAt = new Map()
  const TOAST_CENTER_REMOVE_DEDUPE_MS = 1500

  // macOS has no equivalent of a WinRT toast a plain process may post, so the
  // notification travels to the page first: there it is a real notification
  // owned by the app, and a click can open the conversation. When no page picks
  // it up in time, this half falls back to osascript.
  const isMac = String(settings.platform || process.platform) === 'darwin'
  const inbox = { nextId: 1, items: [] }

  function updatePresence(body) {
    const id = String(body?.sessionId || '')
    presence.sessionId = id
    presence.focused = body?.focused === true
    presence.at = Date.now()
    if (presence.focused && id) {
      clearTraySession(id)
      clearToastCenter(id, 'focused', true)
    }
    report(`presence session=${id || 'none'} focused=${presence.focused}`)
  }

  /** True when this exact conversation is on screen and focused right now. */
  function watching(sessionId) {
    if (settings.respectFocus === false || !sessionId) return false
    if (presence.sessionId !== sessionId || !presence.focused) return false
    return Date.now() - presence.at < 120_000
  }

  /**
   * The per-session bells the composer's bell button flips: `sound: false` keeps
   * the notice but drops its chime, `toast: false` drops the notice entirely.
   * They live next to the global switches because the same session may deserve
   * a different answer in the middle of a long task.
   */
  function sessionMuteOf(sessionId) {
    const all = settings.sessionMutes
    if (!sessionId || !all || typeof all !== 'object') return undefined
    const entry = all[sessionId]
    return entry && typeof entry === 'object' ? entry : undefined
  }

  function setSessionMute(sessionId, patch) {
    const id = String(sessionId || '')
    if (!id) return undefined
    const all = { ...(settings.sessionMutes && typeof settings.sessionMutes === 'object' ? settings.sessionMutes : {}) }
    const entry = { ...(all[id] && typeof all[id] === 'object' ? all[id] : {}) }
    if (typeof patch?.sound === 'boolean') entry.sound = patch.sound
    if (typeof patch?.toast === 'boolean') entry.toast = patch.toast
    if (entry.sound === true && entry.toast === true) delete all[id]
    else all[id] = entry
    // A forgotten entry must not grow the settings file without bound.
    const ids = Object.keys(all)
    if (ids.length > 50) delete all[ids[0]]
    settings.sessionMutes = all
    store.sessionMutes = all
    void writeStore(store)
    report(`session mute session=${id} sound=${entry.sound === false ? 'off' : 'on'} toast=${entry.toast === false ? 'off' : 'on'}`)
    return { sessionId: id, sound: entry.sound !== false, toast: entry.toast !== false }
  }

  /** Playback level for one kind of notification. */
  function volumeFor(kind) {
    const key = kind === 'question' ? 'volumeQuestion' : kind === 'approval' ? 'volumeApproval' : 'volumeComplete'
    const level = Number(settings[key])
    return Number.isFinite(level) ? Math.max(0, Math.min(100, Math.round(level))) : 100
  }

  /** How long the popup should stay, in whole seconds. */
  function toastSeconds() {
    const value = Number(settings.toastSeconds)
    if (!Number.isFinite(value)) return TOAST_SHORT_SECONDS
    return Math.max(TOAST_SECONDS_MIN, Math.min(TOAST_SECONDS_MAX, Math.round(value)))
  }

  /** True when the clock is inside this kind's mute window. */
  function inQuietWindow(kind) {
    const key = kind === 'question' ? 'quietQuestion' : kind === 'approval' ? 'quietApproval' : 'quietComplete'
    const window = String(settings[key] || '').trim()
    const match = /^(\d{1,2}):(\d{2})-(\d{1,2}):(\d{2})$/.exec(window)
    if (!match) return false
    const now = new Date()
    const minutes = now.getHours() * 60 + now.getMinutes()
    const from = Number(match[1]) * 60 + Number(match[2])
    const to = Number(match[3]) * 60 + Number(match[4])
    if (from === to) return false
    // A window that ends before it starts wraps over midnight.
    return from < to ? minutes >= from && minutes < to : minutes >= from || minutes < to
  }

  function pickStore(value) {
    const picked = {}
    if (!value || typeof value !== 'object') return picked
    for (const key of PANEL_KEYS) {
      const entry = value[key]
      // A key the file does not mention keeps whatever the patch config set.
      if (entry === undefined) continue
      if (key === 'customSounds') {
        const sounds = pickCustomSounds(entry)
        if (sounds) picked.customSounds = sounds
        continue
      }
      if (SOUND_KEYS.has(key)) {
        if (typeof entry === 'string' && entry.length > 0 && entry.length <= 60) picked[key] = entry
        continue
      }
      if (BOOL_KEYS.has(key)) {
        if (typeof entry === 'boolean') picked[key] = entry
        continue
      }
      if (VOLUME_KEYS.has(key)) {
        const level = Number(entry)
        if (Number.isFinite(level)) picked[key] = Math.max(0, Math.min(100, Math.round(level)))
        continue
      }
      if (QUIET_KEYS.has(key)) {
        const window = String(entry ?? '').trim()
        if (window === '') picked[key] = ''
        else if (QUIET_PATTERN.test(window)) picked[key] = window
        continue
      }
      if (key === 'toastSeconds') {
        const seconds = Number(entry)
        if (Number.isFinite(seconds)) picked.toastSeconds = Math.max(TOAST_SECONDS_MIN, Math.min(TOAST_SECONDS_MAX, Math.round(seconds)))
        continue
      }
      if (typeof entry === 'boolean') picked[key] = entry
    }
    return picked
  }

  function mergeStore(value) {
    for (const [key, entry] of Object.entries(value)) settings[key] = entry
  }

  function panelSnapshot() {
    const snapshot = {}
    for (const key of PANEL_KEYS) {
      snapshot[key] = key === 'customSounds'
        ? { ...(settings.customSounds || {}) }
        : settings[key]
    }
    return snapshot
  }

  /** Every sound the panel may offer: shipped files first, then the user's own. */
  function soundChoices() {
    const custom = settings.customSounds && typeof settings.customSounds === 'object' ? settings.customSounds : {}
    return [
      ...Object.keys(SOUNDS),
      'silent',
      ...Object.keys(PACK_SOUNDS).filter((id) => existsSync(join(SOUND_DIR, PACK_SOUNDS[id]))),
      ...Object.keys(custom).map((name) => `custom:${name}`),
    ]
  }

  async function updatePanel(patch) {
    const picked = pickStore(patch)
    if (Object.keys(picked).length === 0) return false
    Object.assign(store, picked)
    mergeStore(picked)
    if (picked.trayHover === false) trayPending.length = 0
    await writeStore(store)
    report(`settings ${JSON.stringify(picked)}`)
    syncTrayHelper()
    return true
  }

  /** Turn start time per agent id, so a finished turn has a measurable span. */
  const started = new Map()
  /** Latest turn outcome per session id, filled by `session/event`. */
  const turns = new Map()
  /** First user prompt per session id, used when no title was generated yet. */
  const prompts = new Map()
  /** Latest `session/title` text per session id, straight off the live log. */
  const titles = new Map()
  /** Latest goal phase per session id, filled by `session/event`. */
  const goals = new Map()
  /** Approvals this plugin holds while the toast waits for a button press. */
  const claims = new Map()
  /**
   * Grants made from a toast button: session id -> Set of `<tool>|<reason>`
   * signatures. DSH only has one approval policy per agent and its outcomes are
   * allow-once or reject, so "allow for this session" is remembered here and
   * answered by this plugin instead of asking again.
   */
  const sessionAllows = new Map()
  /** callId -> the question card a click may walk through, question by question. */
  const questionCards = new Map()

  const allowSignature = (toolName, reason) => `${String(toolName || '')}|${String(reason || '')}`

  function sessionAllowsRequest(sessionId, toolName, reason) {
    const granted = sessionAllows.get(sessionId)
    return Boolean(granted && granted.has(allowSignature(toolName, reason)))
  }

  function rememberSessionAllow(sessionId, toolName, reason) {
    if (!sessionId) return
    const granted = sessionAllows.get(sessionId) || new Set()
    granted.add(allowSignature(toolName, reason))
    sessionAllows.set(sessionId, granted)
    if (sessionAllows.size > STATE_LIMIT) {
      const oldest = sessionAllows.keys().next()
      if (!oldest.done) sessionAllows.delete(oldest.value)
    }
  }

  function rememberTitle(sessionId, title) {
    if (!sessionId) return
    titles.set(sessionId, title)
    if (titles.size > STATE_LIMIT) {
      const oldest = titles.keys().next()
      if (!oldest.done) titles.delete(oldest.value)
    }
  }

  const log = (message) => {
    if (!settings.debug) return
    appendLine(settings.debugLog, message)
  }
  const report = (note) => log(`${new Date().toISOString()} ${note}`)

  const remember = (id, patch) => {
    const entry = turns.get(id) || {}
    turns.set(id, { ...entry, ...patch })
    if (turns.size > STATE_LIMIT) {
      const oldest = turns.keys().next()
      if (!oldest.done) turns.delete(oldest.value)
    }
  }

  /**
   * Requests already announced, so one request that reaches us through both the
   * session log and the waterfall seam still rings once. Keyed by session plus
   * request id; a minute of memory is enough for both seams to agree.
   */
  const announced = new Map()
  const ANNOUNCE_WINDOW_MS = 60_000

  function announce(key) {
    const now = Date.now()
    const seen = announced.get(key)
    if (seen !== undefined && now - seen < ANNOUNCE_WINDOW_MS) return false
    announced.set(key, now)
    if (announced.size > STATE_LIMIT) {
      const oldest = announced.keys().next()
      if (!oldest.done) announced.delete(oldest.value)
    }
    return true
  }

  /** The question batch out of a logged `ask_user_question` argument value. */
  function questionsOf(raw) {
    let value = raw
    if (typeof value === 'string') {
      try {
        value = JSON.parse(value)
      } catch {
        return []
      }
    }
    const items = Array.isArray(value?.questions) ? value.questions : []
    return items.filter((item) => item && typeof item === 'object')
  }

  // Once the web bridge has claimed `user-questions/request`, the logged
  // `tool/call` payload is the only place the batch is still readable, so the
  // arguments are looked for under every field name the log has used.
  function questionsFromCall(data) {
    if (!data || typeof data !== 'object') return []
    const candidates = [data.arguments, data.input, data.args, data.params, data.toolArguments]
    for (const candidate of candidates) {
      const items = questionsOf(candidate)
      if (items.length > 0) return items
    }
    if (Array.isArray(data.questions)) return data.questions.filter((item) => item && typeof item === 'object')
    if (settings.debug) {
      const shape = Object.keys(data).map((key) => {
        const value = data[key]
        if (typeof value === 'string') return `${key}=string:${value.length}`
        if (Array.isArray(value)) return `${key}=array:${value.length}`
        if (value && typeof value === 'object') return `${key}=object:{${Object.keys(value).join('|')}}`
        return `${key}=${typeof value}`
      })
      report(`tool/call shape ${shape.join(' ')}`)
    }
    return []
  }

  function questionLines(session, agent, items, step) {
    const list = Array.isArray(items) ? items : []
    const total = list.length
    const at = Math.min(Math.max(Number(step) || 0, 0), Math.max(total - 1, 0))
    const current = list[at] || list[0]
    const title = session ? titleOf(session, agent) : strings.untitled
    const folder = shortenDirectory(session?.header?.cwd)
    const header = String(current?.header || '').trim()
    const ask = String(current?.question || '').trim()
    const options = optionLabels(current)
    const head = total > 1
      ? `${strings.question} · ${title} (${strings.questionStep(at + 1, total)})`
      : `${strings.question} · ${title}`
    // A Windows toast renders at most three text elements (each one wraps
    // instead of being cut), so the folder only shows up when the body does not.
    const lines = [head]
    if (settings.replyInToast === false) {
      if (folder) lines.push(strings.folder(folder))
      if (header) lines.push(truncate(clean(header), SNIPPET_LIMIT))
      return lines.slice(0, NOTIFY_LINES)
    }
    const body = [header ? clean(header) : '', ask ? clean(ask) : ''].filter(Boolean).join(' · ')
    if (body) lines.push(truncate(body, SNIPPET_LIMIT))
    else if (folder) lines.push(strings.folder(folder))
    if (options.length > 0) lines.push(`${strings.options}：${truncate(clean(options.join(' / ')), SNIPPET_LIMIT)}`)
    else lines.push(total > 1 ? strings.answerInApp : strings.answerNeeded)
    return lines.slice(0, NOTIFY_LINES)
  }

  function optionLabels(item) {
    const options = Array.isArray(item?.options) ? item.options : []
    return options.map((option) => String(option?.label || '').trim()).filter(Boolean)
  }

  /**
   * A batch is answered one question at a time: every question has to be
   * pickable from a button, because the toast walks through them in order and
   * only submits once the last one is picked.
   */
  function clicksAnswerable(items) {
    const list = Array.isArray(items) ? items : []
    if (list.length === 0) return false
    return list.every((item) => optionLabels(item).length > 0)
  }

  function announceQuestion(session, agent, items, sessionId, callId) {
    if (settings.notifyQuestions === false) return
    if (watching(sessionId)) {
      report(`skip focused question session=${sessionId || '-'}`)
      return
    }
    const list = Array.isArray(items) ? items.slice(0, 12) : []
    // Keep the card around so a click can move the toast on to the next
    // question of a batch without asking the page again.
    if (callId && list.length > 0) {
      questionCards.set(callId, {
        sessionId,
        items: list,
        total: list.length,
        linesFor: (step) => questionLines(session, agent, list, step),
        at: Date.now(),
      })
      if (questionCards.size > STATE_LIMIT) questionCards.delete(questionCards.keys().next().value)
    }
    const actions = settings.replyInToast !== false && settings.clickToOpen !== false && callId
      && clicksAnswerable(list)
      ? questionActions(callId, list, 0)
      : []
    const extra = callId ? { trayKey: `question:${callId}` } : undefined
    if (extra && actions.length > 0) extra.actions = actions
    notify('question', sessionId, questionLines(session, agent, list, 0), settings.soundQuestion, extra)
  }

  /**
   * One button per option of the question currently being asked. Windows shows
   * at most a handful, so three are offered. The step in the arguments tells the
   * page which question of a batch the click belongs to.
   */
  function questionActions(callId, items, step) {
    const list = Array.isArray(items) ? items : []
    const at = Math.min(Math.max(Number(step) || 0, 0), Math.max(list.length - 1, 0))
    const current = list[at]
    const options = optionLabels(current)
    if (options.length === 0) return []
    const id = encodeURIComponent(callId)
    return options.slice(0, 3).map((label, index) => ({
      label: truncate(clean(label), QUESTION_LABEL_LIMIT),
      activationType: 'background',
      arguments: `${PROTOCOL}:?action=answer&call=${id}&index=${index}&step=${at}`,
    })).filter((action) => action.label !== '')
  }

  function approvalLines(session, agent, toolName, reason) {
    const title = titleOf(session, agent)
    const folder = shortenDirectory(session?.header?.cwd)
    const lines = [`${strings.approval} · ${title}`]
    if (folder) lines.push(strings.folder(folder))
    const detail = [String(toolName || ''), String(reason || '')].filter(Boolean).join(' · ')
    if (detail) lines.push(truncate(clean(detail), SNIPPET_LIMIT))
    return lines
  }

  // ---- tray hover card ---------------------------------------------------

  /** Title / status / optional detail / visual tone for one row of the hover card. */
  function trayDisplay(kind, lines) {
    const rawLines = (Array.isArray(lines) ? lines : []).map((value) => String(value || ''))
    const rawHead = rawLines[0] || ''
    const rawSep = rawHead.indexOf(' · ')
    const rawStatus = rawSep > 0 ? rawHead.slice(0, rawSep) : ''
    const list = rawLines.map(tidyTrayText).filter(Boolean)
    const head = list[0] || ''
    const sep = head.indexOf(' · ')
    const fallback = kind === 'question'
      ? strings.question
      : kind === 'approval' ? strings.approval : strings.finished
    const status = (tidyTrayText(sep > 0 ? head.slice(0, sep) : fallback) || strings.finished).slice(0, 40)
    const title = ((sep > 0 ? head.slice(sep + 3) : strings.untitled).trim() || strings.untitled).slice(0, 80)
    const detail = list.slice(1).join(' · ').slice(0, 240)
    return { title, status, detail, tone: trayTone(rawStatus, kind) }
  }

  function trayRows() {
    return trayPending.slice()
      .sort((a, b) => b.seq - a.seq)
      .map((entry) => ({
        id: String(entry.id),
        sessionId: entry.sessionId,
        kind: entry.kind,
        title: entry.title,
        status: entry.status,
        detail: entry.detail,
        tone: entry.tone,
        at: new Date(entry.at).toISOString(),
      }))
  }

  function removeTrayWhere(predicate) {
    let removed = false
    for (let index = trayPending.length - 1; index >= 0; index -= 1) {
      if (predicate(trayPending[index])) {
        trayPending.splice(index, 1)
        removed = true
      }
    }
    return removed
  }

  function removeTrayKey(key) {
    if (!key) return
    if (removeTrayWhere((entry) => entry.key === key)) syncTrayHelper()
  }

  function clearTraySession(sessionId) {
    const id = String(sessionId || '')
    if (!id) return
    if (removeTrayWhere((entry) => entry.sessionId === id)) {
      report(`tray cleared session=${id}`)
      syncTrayHelper()
    }
  }

  function rememberToastCenter(sessionId) {
    const id = String(sessionId || '')
    if (!id) return
    toastCenterSessions.delete(id)
    toastCenterSessions.set(id, Date.now())
    if (toastCenterSessions.size > STATE_LIMIT) {
      const oldest = toastCenterSessions.keys().next()
      if (!oldest.done) toastCenterSessions.delete(oldest.value)
    }
    // A fresh notification for the same session must be removable right away,
    // even if the previous one was cleared moments ago.
    toastCenterRemovedAt.delete(id)
  }

  function clearToastCenter(sessionId, source, onlyIfShown = false) {
    if (isMac) return false
    const id = String(sessionId || '')
    if (!id) return false
    if (onlyIfShown && !toastCenterSessions.has(id)) return false
    toastCenterSessions.delete(id)
    const now = Date.now()
    if (now - (toastCenterRemovedAt.get(id) || 0) < TOAST_CENTER_REMOVE_DEDUPE_MS) return false
    toastCenterRemovedAt.delete(id)
    toastCenterRemovedAt.set(id, now)
    if (toastCenterRemovedAt.size > STATE_LIMIT) {
      const oldest = toastCenterRemovedAt.keys().next()
      if (!oldest.done) toastCenterRemovedAt.delete(oldest.value)
    }
    const label = `toast history remove session=${id} source=${source}`
    report(`request ${label}`)
    showToast({
      appId: toastAppId(settings.appId),
      tag: sessionTag(id),
      group: 'dsh-session-toast',
      remove: true,
    }, report, { ok: `${label}: removed`, failed: `${label}: failed` })
    return true
  }

  /** A click that really landed consumes its notification (jump, answer, approval). */
  function resolveTrayFromAck(acked) {
    if (!acked || acked.ok !== true) return
    const action = String(acked.action || '')
    const call = String(acked.call || '')
    if (action === 'answer' && call) {
      // A batch is answered one question at a time: its page reports the
      // in-between clicks with an error ("next question") and the toast step
      // is now showing the next question under the same key. Only the final,
      // error-free answer consumes the row.
      if (!acked.error) removeTrayKey(`question:${call}`)
      return
    }
    if ((action === 'allow' || action === 'allow-session' || action === 'deny') && call) {
      removeTrayKey(`approval:${call}`)
      return
    }
    const sessionId = String(acked.sessionId || '')
    if (sessionId) {
      clearTraySession(sessionId)
      clearToastCenter(sessionId, 'ack')
    }
  }

  /** Remember a notification for the tray hover card until it is handled or viewed. */
  function recordTray(kind, sessionId, lines, extra) {
    if (settings.trayHover === false) return
    const id = String(sessionId || '')
    const key = typeof extra?.trayKey === 'string' ? extra.trayKey : ''
    const display = trayDisplay(kind, lines)
    const at = Date.now()
    if (key) {
      const old = trayPending.find((entry) => entry.key === key)
      if (old) {
        // The same request moved to a new question step (or was asked again):
        // its content is fresh, so it counts as the newest row again.
        Object.assign(old, display, { kind, sessionId: id, at, seq: ++traySeq })
        syncTrayHelper()
        return
      }
    }
    const seq = ++traySeq
    trayPending.push({
      key: key || `seq:${seq}`,
      id: seq,
      seq,
      at,
      kind,
      sessionId: id,
      ...display,
    })
    while (trayPending.length > TRAY_LIMIT) trayPending.shift()
    syncTrayHelper()
  }

  function stopTrayHelper() {
    const child = trayHelper
    trayHelper = null
    if (!child) return
    try { child.stdin?.end() } catch { /* already gone */ }
    // Closing stdin lets the helper restore the real tray icon before it exits.
    // Only force it down if that graceful shutdown hangs.
    const timer = setTimeout(() => {
      try { if (child.exitCode === null) child.kill() } catch { /* already gone */ }
    }, 2000)
    timer.unref?.()
    child.once('exit', () => clearTimeout(timer))
  }

  function ensureTrayHelper() {
    if (isMac || settings.trayHover === false || process.env.DSH_SESSION_TOAST_NO_TRAY_HELPER === '1') return null
    if (trayHelper && trayHelper.exitCode === null) return trayHelper
    if (Date.now() - trayHelperBrokenAt < 5_000) return null
    if (!existsSync(TRAY_HELPER_SOURCE)) {
      trayHelperBrokenAt = Date.now()
      report(`tray helper source missing at ${TRAY_HELPER_SOURCE}`)
      return null
    }
    const dir = join(dirname(STORE_FILE), 'tray-hover')
    const framework = 'C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319'
    try {
      mkdirSync(dir, { recursive: true })
      const hash = createHash('sha1').update(readFileSync(TRAY_HELPER_SOURCE)).digest('hex').slice(0, 12)
      const exe = join(dir, `tray-hover-${hash}.exe`)
      if (!existsSync(exe)) {
        const csc = join(framework, 'csc.exe')
        if (!existsSync(csc)) {
          trayHelperBrokenAt = Date.now()
          report(`tray helper compile skipped: csc.exe missing at ${csc}`)
          return null
        }
        const libs = [
          'mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Drawing.dll',
          'System.Windows.Forms.dll', 'System.Web.Extensions.dll', 'Accessibility.dll',
          'WPF\\UIAutomationClient.dll', 'WPF\\UIAutomationTypes.dll', 'WPF\\WindowsBase.dll',
        ]
        const built = spawnSync(csc, [
          '/nologo', '/nostdlib+', '/noconfig', '/target:winexe', '/optimize+',
          `/out:${exe}`,
          ...libs.map((name) => `/reference:${join(framework, name)}`),
          TRAY_HELPER_SOURCE,
        ], { encoding: 'utf8', windowsHide: true })
        if (built.error || built.status !== 0 || !existsSync(exe)) {
          trayHelperBrokenAt = Date.now()
          report(`tray helper compile failed status=${built.status ?? '-'} ${String(built.error ? describeError(built.error) : built.stderr || built.stdout || '').trim().slice(0, 400)}`)
          return null
        }
      }
      const child = spawn(exe, [], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] })
      trayHelper = child
      let buffered = ''
      child.stdout?.setEncoding('utf8')
      child.stdout?.on('data', (chunk) => {
        buffered += chunk
        let cut = buffered.indexOf('\n')
        while (cut >= 0) {
          const line = buffered.slice(0, cut).trim()
          buffered = buffered.slice(cut + 1)
          const message = parseJson(line)
          if (message?.type === 'open' && typeof message.sessionId === 'string') {
            openTraySession(message.sessionId)
          } else if (message?.type === 'diag' && typeof message.text === 'string') {
            report(`tray helper ${message.text.slice(0, 200)}`)
          }
          cut = buffered.indexOf('\n')
        }
        if (buffered.length > 16_384) buffered = ''
      })
      let lastStderrAt = 0
      child.stderr?.setEncoding('utf8')
      child.stderr?.on('data', (chunk) => {
        const now = Date.now()
        if (now - lastStderrAt < 5_000) return
        lastStderrAt = now
        report(`tray helper stderr ${String(chunk).trim().slice(0, 300)}`)
      })
      child.stdin?.on('error', (error) => {
        report(`tray helper stdin ${describeError(error)}`)
      })
      child.on('error', (error) => {
        if (trayHelper === child) trayHelper = null
        report(`tray helper failed ${describeError(error)}`)
      })
      child.on('exit', (code, signal) => {
        if (trayHelper === child) trayHelper = null
        if (settings.trayHover !== false) {
          report(`tray helper exited code=${code ?? '-'} signal=${signal || '-'}`)
        }
      })
      return child
    } catch (error) {
      trayHelperBrokenAt = Date.now()
      report(`tray helper start failed ${describeError(error)}`)
      return null
    }
  }

  function syncTrayHelper() {
    if (isMac || settings.trayHover === false || process.env.DSH_SESSION_TOAST_NO_TRAY_HELPER === '1') {
      stopTrayHelper()
      return
    }
    if (trayPending.length === 0 && !trayHelper) return
    const child = ensureTrayHelper()
    if (!child || !child.stdin || child.stdin.destroyed || !child.stdin.writable) return
    const state = {
      type: 'state',
      items: trayRows(),
      labels: {
        dismiss: strings.dismiss,
        untitled: strings.untitled,
        statusSamples: TRAY_STATUS_LABEL_KEYS.map((key) => tidyTrayText(strings[key])).join('\u001f'),
        trayName: process.env.DSH_SESSION_TOAST_TRAY_NAME || 'DeepSeek Harness',
        focusPid: String(process.ppid || 0),
      },
    }
    try {
      child.stdin.write(`${JSON.stringify(state)}\n`)
    } catch (error) {
      report(`tray helper write failed ${describeError(error)}`)
    }
  }

  /** The card only names a session; the launcher exercises the same jump path as a toast click. */
  function openTraySession(sessionId) {
    const id = String(sessionId || '')
    if (!id) return
    report(`tray open session=${id}`)
    if (!existsSync(LAUNCH_SCRIPT) || !existsSync(WSCRIPT)) {
      report('tray open skipped: launcher missing')
      return
    }
    try {
      const child = spawn(WSCRIPT, ['//B', '//Nologo', LAUNCH_SCRIPT, `${PROTOCOL}:?session=${encodeURIComponent(id)}`], {
        windowsHide: true,
        stdio: 'ignore',
      })
      child.on('error', (error) => report(`tray open failed ${describeError(error)}`))
      child.unref?.()
    } catch (error) {
      report(`tray open failed ${describeError(error)}`)
    }
  }

  function notifyApproval(session, agent, toolName, reason, extra) {
    const sessionId = String(session?.id || '')
    if (settings.notifyApprovals === false) return
    if (watching(sessionId)) {
      report(`skip focused approval session=${sessionId || '-'}`)
      return
    }
    notify('approval', sessionId, approvalLines(session, agent, toolName, reason), settings.soundApproval, extra)
  }

  ctx.on('session/event', (session, event) => {
    try {
      if (!session || !event) return
      const id = String(session.id)
      if (event.type === 'turn/start') {
        turns.set(id, { turn: Number(event.data?.turn), snippet: '', reason: undefined })
        return
      }
      if (event.type === 'turn/end') {
        remember(id, { reason: String(event.data?.reason?.kind || '') })
        return
      }
      if (event.type === 'assistant/message') {
        const text = messageText(event.data?.message)
        if (text) remember(id, { snippet: text })
        return
      }
      if (event.type === 'tool/call') {
        // The web bridge claims `user-questions/request` before any other
        // listener sees it, so the question itself is read off the log.
        if (String(event.data?.name || '') === 'ask_user_question') {
          const callId = String(event.data?.callId || event.data?.id || '')
          if (announce(`${id}|question|${callId}`)) {
            announceQuestion(session, agentOf(id), questionsFromCall(event.data), id, callId)
          }
        }
        return
      }
      if (event.type === 'approval/asked') {
        const data = event.data || {}
        // Both seams carry the tool call id, so that is what keeps one request
        // from ringing twice; the audit id is only a fallback.
        const key = `${id}|approval|${String(data.callId || data.id || '')}`
        if (announce(key)) {
          // The page usually owns the request itself, so the buttons also work
          // for a notice the plugin only observed: the page answers its own
          // pending request when the button comes back through jump.ps1.
          const callId = String(data.callId || '')
          const extra = settings.replyInToast !== false && settings.clickToOpen !== false && callId
            ? { actions: approvalActions(callId) }
            : undefined
          notifyApproval(session, agentOf(id), data.toolName, data.reason, extra)
        }
        return
      }
      if (event.type === 'session/title') {
        // `sessionTitle.get()` folds the in-memory snapshot only, and a long
        // session keeps its title event far outside that window, so the title
        // is remembered straight off the live log instead.
        const title = clean(String(event.data?.title || ''))
        if (title) rememberTitle(id, title)
        else titles.delete(id)
        return
      }
      if (event.type === 'goal/change') {
        const change = event.data || {}
        const goal = change.goal
        if (goal && goal.phase) goals.set(id, { phase: String(goal.phase), rounds: Number(change.roundsStarted || 0) })
        else goals.delete(id)
        return
      }
      if (event.type === 'user/message' && !prompts.has(id)) {
        const text = messageText(event.data?.message)
        if (text) {
          prompts.set(id, text)
          if (prompts.size > STATE_LIMIT) {
            const oldest = prompts.keys().next()
            if (!oldest.done) prompts.delete(oldest.value)
          }
        }
      }
    } catch (error) {
      report(`session/event error ${describeError(error)}`)
    }
  })

  ctx.on('agent/status', (payload) => {
    try {
      const agent = payload?.agent
      const status = payload?.status
      const session = agent?.session
      if (!session) return
      const id = String(agent.id ?? session.id ?? '')

      if (status === 'running') {
        started.set(id, Date.now())
        return
      }
      if (status !== 'idle') return

      const startedAt = started.get(id)
      started.delete(id)
      // A session that was never observed running (an idle re-emit, or a
      // session created before this plugin loaded) has no measurable turn.
      if (startedAt === undefined) return

      const header = session.header
      if (!settings.includeSubagents && isSubagent(header)) {
        report(`skip subagent session=${id}`)
        return
      }

      const elapsed = Math.max(0, Date.now() - startedAt)
      if (elapsed < Number(settings.minDurationMs || 0)) {
        report(`skip short session=${id} elapsed=${elapsed}ms`)
        return
      }

      const sessionId = String(session.id)
      if (settings.notifyTurn === false) {
        report(`turn notification off session=${sessionId}`)
        return
      }
      if (watching(sessionId)) {
        report(`skip focused session=${sessionId}`)
        return
      }
      const goal = goals.get(sessionId)
      // A goal keeps starting rounds on its own: announcing every round would
      // turn one objective into a stream of identical popups. The last round,
      // where the goal completes or blocks, is still announced below.
      if (goal && goal.phase === 'active' && settings.suppressWhileGoal !== false) {
        report(`goal round session=${sessionId} rounds=${goal.rounds} — quiet until it ends`)
        return
      }

      const outcome = turns.get(sessionId) || {}
      turns.delete(sessionId)

      const title = titleOf(session, agent)
      const folder = shortenDirectory(header?.cwd)
      const meta = [strings.duration(formatDuration(elapsed, language))]
      if (folder) meta.push(strings.folder(folder))

      let headline = strings[outcome.reason] || strings.finished
      if (goal && goal.phase === 'complete') headline = strings.goalDone
      else if (goal && goal.phase === 'blocked') headline = strings.goalBlocked
      const lines = [`${headline} · ${title}`, meta.join(' · ')]
      if (settings.snippet && outcome.snippet) lines.push(truncate(outcome.snippet, SNIPPET_LIMIT))

      notify('turn', sessionId, lines, settings.soundComplete)
    } catch (error) {
      report(`agent/status error ${describeError(error)}`)
    }
  })

  // The agent stopped to ask something: the user has to come back to the app.
  // The web bridge usually claims this waterfall first, so the log seam above is
  // what rings in a normal session; this one still fires when nothing else takes
  // the request.
  ctx.on('user-questions/request', (request, next) => {
    try {
      const agent = request?.agent
      const session = agent?.session
      const sessionId = String(session?.id || '')
      const callId = String(request?.wait?.callId || '')
      if (announce(`${sessionId}|question|${callId}`)) {
        const items = Array.isArray(request?.questions) ? request.questions : []
        announceQuestion(session, agent, items, sessionId, String(request?.wait?.callId || ''))
      }
    } catch (error) {
      report(`user-questions error ${describeError(error)}`)
    }
    // A waterfall listener that swallows the request would stall the agent.
    return next()
  })

  ctx.on('approval/request', (request, next) => {
    const callId = String(request?.callId || '')
    const agent = request?.agent
    const session = agent?.session
    const sessionId = String(session?.id || '')
    const reason = pickText(request?.displayReason, language) || String(request?.reason || '')
    const toolName = String(request?.toolName || '')

    // A grant the user already gave from a toast button: answer it here so the
    // same request stops interrupting them.
    if (settings.replyInToast !== false && sessionAllowsRequest(sessionId, toolName, reason)) {
      report(`approval allowed by earlier session grant session=${sessionId || '-'} tool=${toolName || '-'}`)
      return 'allowed-once'
    }

    // The session log announces the request too, and it does so first in a normal
    // session. When it already rang, this listener only defers: holding the
    // request here would wait for a toast button nobody was shown.
    if (!announce(`${sessionId}|approval|${callId}`)) return next()

    if (settings.notifyApprovals === false) return next()
    if (watching(sessionId)) {
      report(`skip focused approval session=${sessionId || '-'}`)
      return next()
    }

    // Without a call id, or with the buttons switched off, the toast is only a
    // notification and the app keeps the request. macOS never has buttons, so
    // there is nothing to wait for there either.
    if (isMac || settings.replyInToast === false || !callId) {
      const extra = callId ? { trayKey: `approval:${callId}` } : undefined
      notifyApproval(session, agent, toolName, reason, extra)
      return next()
    }

    const timeoutMs = Math.max(5_000, Number(settings.approvalTimeoutMs) || 180_000)
    return new Promise((resolve) => {
      let settled = false
      let timer
      const finish = (outcome) => {
        if (settled) return
        settled = true
        claims.delete(callId)
        clearTimeout(timer)
        try {
          request?.signal?.removeEventListener?.('abort', onAbort)
        } catch {
          // An unusual signal object must not trap the request.
        }
        resolve(outcome)
      }
      const onAbort = () => finish('cancelled')
      if (request?.signal?.aborted) return finish('cancelled')

      timer = setTimeout(() => {
        report(`approval toast timed out call=${callId}; handing it back to the app`)
        finish('delegate')
      }, timeoutMs)
      timer.unref?.()
      try {
        request?.signal?.addEventListener?.('abort', onAbort, { once: true })
      } catch {
        // Same as above: keep going without the abort hook.
      }

      claims.set(callId, {
        decide(action) {
          report(`approval decided from toast call=${callId} action=${action}`)
          if (action === 'allow-session') {
            rememberSessionAllow(sessionId, request?.toolName, reason)
            report(`session grant stored session=${sessionId || '-'} tool=${request?.toolName || '-'} reason=${JSON.stringify(reason)}`)
            return finish('allowed-once')
          }
          finish(action === 'allow' ? 'allowed-once' : 'rejected')
        },
      })

      notifyApproval(session, agent, toolName, reason, {
        actions: approvalActions(callId),
        trayKey: `approval:${callId}`,
      })
    }).then((outcome) => (outcome === 'delegate' ? next() : outcome))
  })

  /**
   * The decision buttons, mirroring the card the page is showing: an ordinary
   * tool approval offers "allow once" and "deny" only. DSH has no session-scoped
   * approval of its own, so inventing a third button here would promise
   * something the in-app card cannot do.
   */
  function approvalActions(callId) {
    const id = encodeURIComponent(callId)
    return [
      { label: strings.allowOnce, activationType: 'background', arguments: `${PROTOCOL}:?action=allow&call=${id}` },
      { label: strings.deny, activationType: 'background', arguments: `${PROTOCOL}:?action=deny&call=${id}` },
    ]
  }

  if (settings.clickToOpen !== false && !isMac) {
    installJumpTarget(log)
    installToastActivator(log, toastAppId(settings.appId))
  }

  // The plugin page reads and writes its switches here, so the route stays
  // registered even when click-to-open is off; only the jump wiring is
  // optional. The path is versioned so an older module generation, which still
  // owns the legacy prefix until DSH restarts, cannot shadow the current one.
  const bridge = {
    report,
    panel: { snapshot: panelSnapshot, update: updatePanel, sounds: soundChoices },
    preview,
    pick: pickSoundFile,
    presence: updatePresence,
    tray: () => trayRows(),
    resolveAck: resolveTrayFromAck,
    /** The composer bell: read or flip the per-session sound/toast switches. */
    sessionMute: (body) => {
      const id = String(body?.sessionId || '')
      if (!id) return undefined
      if (typeof body?.sound === 'boolean' || typeof body?.toast === 'boolean') return setSessionMute(id, body)
      const entry = sessionMuteOf(id)
      return { sessionId: id, sound: entry?.sound !== false, toast: entry?.toast !== false }
    },
    /** Notifications waiting for a live page to show them (macOS only). */
    inbox: listInbox,
    claim: claimMac,
    /** Stream one sound file so the page can play it with the right volume. */
    sound: serveSound,
    /**
     * A batch is answered one question at a time: after a click the page asks
     * for the next question, and this puts that question on screen with its own
     * buttons. False means the card is gone (the page already settled it).
     */
    step(body) {
      const callId = String(body?.call || '')
      const card = callId ? questionCards.get(callId) : undefined
      if (!card) return false
      const step = Math.min(Math.max(Number(body?.step) || 0, 0), Math.max(card.total - 1, 0))
      const actions = settings.replyInToast !== false && settings.clickToOpen !== false
        ? questionActions(callId, card.items, step)
        : []
      const extra = { trayKey: `question:${callId}` }
      if (actions.length > 0) extra.actions = actions
      notify('question', card.sessionId, card.linesFor(step), settings.soundQuestion, extra)
      return true
    },
    /** Resolve one claimed approval; false means it already expired. */
    decide(body) {
      const callId = String(body?.call || '')
      const action = String(body?.action || '')
      if (action !== 'allow' && action !== 'allow-session' && action !== 'deny') return false
      const claim = claims.get(callId)
      if (claim) {
        claim.decide(action)
        return true
      }
      // When the page owns the request, the answer is taken there; only the
      // session-wide grant has to be remembered here so later requests of the
      // same shape are allowed without a second notification.
      if (action !== 'allow-session') return false
      const sessionId = String(body?.sessionId || '')
      const toolName = String(body?.toolName || '')
      if (!sessionId || !toolName) return false
      rememberSessionAllow(sessionId, toolName, String(body?.reason || ''))
      report(`session grant from page session=${sessionId} tool=${toolName}`)
      return true
    },
  }
  const handler = createClickHandler(bridge)
  // Keep the newest handler reachable from whichever module generation owns the
  // route: a reload of the plugin tears down its own registration only when the
  // fiber is disposed, and a stale generation would otherwise keep serving old
  // logic for the rest of the process lifetime.
  globalThis[ROUTE_SLOT] = handler
  const routeEntry = (req, res) => {
    const current = globalThis[ROUTE_SLOT] || handler
    return current(req, res)
  }
  try {
    ctx.inject(['webServer'], (scoped) => {
      scoped.effect(() => {
        try {
          const dispose = scoped.webServer.register({ kind: 'prefix', path: ROUTE, handler: routeEntry })
          return () => dispose()
        } catch (error) {
          // A previous module generation already owns this path and keeps
          // serving it with the same behaviour, so the feature still works.
          report(`route already owned, reusing it: ${describeError(error)}`)
          return () => {}
        }
      })
    })
  } catch (error) {
    report(`webServer unavailable ${describeError(error)}`)
  }
  try {
    ctx.effect?.(() => () => {
      stopTrayHelper()
      stopToastActivator()
    })
  } catch (error) {
    report(`tray effect unavailable ${describeError(error)}`)
  }

  /**
   * Notifications a live page has not shown yet. The page asks with the last id
   * it saw, so a reload never repeats a notice and a missed one is delivered.
   */
  function listInbox(since) {
    const after = Number(since) || 0
    return {
      cursor: inbox.nextId - 1,
      items: inbox.items.filter((entry) => entry.id > after).map((entry) => ({ id: entry.id, ...entry.item })),
    }
  }

  /** Hand one queued notification to the page; null means it is already gone. */
  function claimMac(id) {
    const index = inbox.items.findIndex((entry) => entry.id === Number(id))
    if (index < 0) return null
    const [entry] = inbox.items.splice(index, 1)
    report(`mac claimed id=${entry.id} session=${entry.item.sessionId || '-'}`)
    return { id: entry.id, ...entry.item }
  }

  function deliverMac(item) {
    const entry = { id: inbox.nextId++, item }
    inbox.items.push(entry)
    if (inbox.items.length > 20) inbox.items.shift()
    const timer = setTimeout(() => {
      // Nothing claimed it: this process posts the notification itself. The
      // trade-off is that an osascript notification has no click handler.
      const index = inbox.items.findIndex((candidate) => candidate.id === entry.id)
      if (index < 0) return
      inbox.items.splice(index, 1)
      report(`mac fallback id=${entry.id} session=${item.sessionId || '-'}`)
      showMacToast(item)
    }, MAC_FALLBACK_MS)
    timer.unref?.()
  }

  function showMacToast(item) {
    const [title, subtitle, body] = item.lines
    const script = [
      'on run argv',
      'set theTitle to item 1 of argv',
      'set theSubtitle to item 2 of argv',
      'set theBody to item 3 of argv',
      'if theBody is "" then',
      'display notification theSubtitle with title theTitle',
      'else',
      'display notification theBody with title theTitle subtitle theSubtitle',
      'end if',
      'end run',
    ].join('\n')
    runMac(OSASCRIPT, ['-e', script, String(title || ''), String(subtitle || ''), String(body || '')], 'notification')
    playMacSound(item.sound, item.volume)
  }

  function playMacSound(sound, volume) {
    const file = macSoundPath(sound, settings.customSounds)
    if (!file || !existsSync(file)) return
    const level = Math.max(0, Math.min(100, Math.round(Number(volume) || 0))) / 100
    runMac(AFPLAY, ['-v', level.toFixed(2), file], 'sound')
  }

  function runMac(command, args, label) {
    if (!existsSync(command)) {
      report(`mac ${label}: ${command} missing`)
      return
    }
    try {
      const child = spawn(command, args, { stdio: ['ignore', 'pipe', 'pipe'] })
      let stderr = ''
      child.stderr?.on('data', (chunk) => {
        stderr += chunk.toString('utf8')
      })
      child.stdout?.on('data', () => {})
      child.on('error', (error) => report(`mac ${label} error ${describeError(error)}`))
      child.on('close', (code) => {
        report(code === 0 ? `mac ${label} ok` : `mac ${label} failed exit=${code} ${stderr.trim().slice(0, 200)}`)
      })
    } catch (error) {
      report(`mac ${label} spawn failed ${describeError(error)}`)
    }
  }

  /** Serve a sound file to the page so it can play it at the right volume. */
  function serveSound(res, name) {
    const file = macSoundPath(name, settings.customSounds)
    if (!file || !existsSync(file)) {
      res.statusCode = 404
      res.end()
      return Promise.resolve()
    }
    return readFile(file)
      .then((data) => {
        const extension = /\.([a-z0-9]+)$/i.exec(file)?.[1]?.toLowerCase() || ''
        res.statusCode = 200
        res.setHeader('content-type', MAC_MIME_TYPES[extension] || 'application/octet-stream')
        res.setHeader('cache-control', 'no-store')
        res.end(data)
      })
      .catch(() => {
        res.statusCode = 500
        res.end()
      })
  }

  /** Play one notification sound without leaving the settings panel. */
  function preview(sound) {
    const choice = typeof sound === 'string' && sound ? sound : settings.soundComplete
    if (isMac) {
      report(`preview sound=${macSoundPath(choice, settings.customSounds) || 'silent'}`)
      playMacSound(choice, 100)
      return
    }
    const value = resolveSound(choice, settings.customSounds)
    report(`preview sound=${value}`)
    showToast({
      appId: toastAppId(settings.appId),
      tag: 'dsh-session-toast-preview',
      group: 'dsh-session-toast',
      sound: value,
      lines: [strings.preview, strings.previewDetail],
    }, report)
  }

  report(`activated includeSubagents=${settings.includeSubagents} sounds=${settings.soundComplete}/${settings.soundQuestion}`)

  function titleOf(session, agent) {
    const sessionId = String(session?.id || '')
    const title = readTitle(ctx, session, agent, titles.get(sessionId))
    if (title) rememberTitle(sessionId, title)
    return title
      || truncate(prompts.get(sessionId) || '', 40)
      || strings.untitled
  }

  /**
   * The live Agent for a session id. Log-driven notification paths only carry a
   * `Session`, but the agent name is the last-resort title, so it is worth
   * asking the agent registry for it before giving up.
   */
  function agentOf(sessionId) {
    if (!sessionId) return undefined
    try {
      const registry = lookupService(ctx, 'agents')
      return registry?.get?.(sessionId)
    } catch {
      return undefined
    }
  }

  function notify(kind, sessionId, lines, sound, extra) {
    const id = String(sessionId || '')
    // Bells flipped from the composer are per conversation: the bell button is
    // right there while the task runs, so it answers "this one, not the rest".
    const sessionMute = sessionMuteOf(id)
    if (sessionMute?.toast === false) {
      report(`notify skipped: session toast off kind=${kind} session=${id}`)
      return
    }
    const quiet = inQuietWindow(kind)
    const volume = volumeFor(kind)
    const muted = quiet || volume <= 0 || sessionMute?.sound === false
    // Only the first three text elements reach the screen.
    const texts = (Array.isArray(lines) ? lines : [])
      .filter((line) => typeof line === 'string' && line.trim() !== '')
      .slice(0, NOTIFY_LINES)
    if (isMac) {
      const item = {
        kind,
        sessionId: id,
        lines: texts,
        // Keep the friendly name: the page streams the file through our route
        // so it can play it at the requested volume.
        sound: muted ? 'silent' : String(sound || settings.soundComplete),
        volume: muted ? 0 : volume,
        clickToOpen: settings.clickToOpen !== false && Boolean(sessionId),
        // A macOS notice shown by the page has no buttons: the browser
        // Notification API does not offer any, and the osascript fallback cannot
        // carry them either. macOS is a reminder-only platform.
        actions: [],
      }
      report(`mac notify kind=${kind} session=${item.sessionId || '-'} sound=${item.sound} volume=${item.volume} quiet=${quiet} click=${item.clickToOpen ? 'yes' : 'no'} actions=${item.actions.length} lines=${JSON.stringify(texts)}`)
      deliverMac(item)
      return
    }
    recordTray(kind, id, texts, extra)
    const staySeconds = toastSeconds()
    const hasActions = Array.isArray(extra?.actions) && extra.actions.length > 0
    const payload = {
      appId: toastAppId(settings.appId),
      tag: sessionTag(sessionId),
      group: 'dsh-session-toast',
      sound: muted ? 'silent' : resolveSound(sound, settings.customSounds),
      volume,
      lines: texts,
      // A plain notice lets toast.ps1 lend Windows' session banner duration
      // (5-25 s) so the banner closes on time while the notification-center
      // entry stays; buttons keep the fixed long span so they can be clicked.
      duration: hasActions ? 'long' : 'system',
      showSeconds: staySeconds,
    }
    if (extra && Array.isArray(extra.actions) && extra.actions.length > 0) payload.actions = extra.actions
    // Blink the taskbar button of this process next to the notification; the
    // helper refuses when the window is already in front.
    if (settings.flashTaskbar !== false) {
      payload.flash = true
      payload.windowPid = process.pid
    }
    if (settings.clickToOpen !== false && sessionId) {
      payload.activationType = 'background'
      payload.launch = `${PROTOCOL}:?session=${encodeURIComponent(sessionId)}`
    }
    report(`notify kind=${kind} session=${sessionId || '-'} sound=${payload.sound} volume=${volume} quiet=${quiet} duration=${payload.duration} seconds=${payload.showSeconds} flash=${payload.flash ? 'yes' : 'no'} click=${payload.launch ? 'yes' : 'no'} actions=${payload.actions ? payload.actions.length : 0} lines=${JSON.stringify(texts)}`)
    rememberToastCenter(id)
    showToast(payload, report)
  }
}

function sessionTag(sessionId) {
  const value = String(sessionId || '')
  return (value || 'dsh-session').slice(0, 64)
}

/**
 * Map a friendly sound name to what the PowerShell side understands:
 * `ms-winsoundevent:…` for a system sound, `file:<path>` for a user file, or
 * `silent`.
 */
function resolveSound(sound, custom) {
  if (sound === false || sound === null || sound === undefined) return 'silent'
  const value = String(sound).trim()
  if (value === '' || value === 'silent' || value === 'none' || value === 'off') return 'silent'
  if (value === true || value === 'on' || value === 'default') return SOUNDS.default
  if (value.startsWith('custom:')) {
    const name = value.slice('custom:'.length)
    const file = custom && typeof custom === 'object' ? custom[name] : undefined
    return typeof file === 'string' && file ? `file:${file}` : 'silent'
  }
  const packed = PACK_SOUNDS[value]
  if (packed) {
    const file = join(SOUND_DIR, packed)
    return existsSync(file) ? `file:${file}` : 'silent'
  }
  return SOUNDS[value] || LEGACY_SOUNDS[value] || value
}

/** System chimes expressed as the files macOS ships in /System/Library/Sounds. */
const WINSOUND_TO_MAC = {
  'ms-winsoundevent:Notification.Default': MAC_SOUNDS.default,
  'ms-winsoundevent:Notification.Reminder': MAC_SOUNDS.reminder,
  'ms-winsoundevent:Notification.Mail': MAC_SOUNDS.mail,
  'ms-winsoundevent:Notification.SMS': MAC_SOUNDS.reminder,
  'ms-winsoundevent:Notification.IM': MAC_SOUNDS.reminder,
  'ms-winsoundevent:Notification.Looping.Alarm': MAC_SOUNDS.default,
}

/** Content types for the sounds the page may stream. */
const MAC_MIME_TYPES = {
  mp3: 'audio/mpeg',
  wav: 'audio/wav',
  aiff: 'audio/aiff',
  aif: 'audio/aiff',
}

/**
 * A concrete audio file for a friendly sound name, or `''` for silence. Used by
 * `afplay` in this process and by the sound route the page streams.
 */
function macSoundPath(sound, custom) {
  const resolved = resolveSound(sound, custom)
  if (resolved === 'silent') return ''
  if (resolved.startsWith('file:')) {
    const file = resolved.slice('file:'.length)
    return existsSync(file) ? file : ''
  }
  const mapped = WINSOUND_TO_MAC[resolved]
  if (mapped) return existsSync(mapped) ? mapped : ''
  return existsSync(resolved) ? resolved : ''
}

/** Keep only well-formed `{ name: path }` pairs coming from the panel. */
function pickCustomSounds(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return undefined
  const picked = {}
  for (const [rawName, rawPath] of Object.entries(value)) {
    if (Object.keys(picked).length >= 12) break
    if (typeof rawName !== 'string' || typeof rawPath !== 'string') continue
    const name = rawName.trim()
    const path = rawPath.trim()
    if (!name || name.length > 24) continue
    if (!path || path.length > 260 || !/\.(wav|mp3)$/i.test(path)) continue
    picked[name] = path
  }
  return picked
}

/**
 * Ask the user for an audio file with the native picker. Runs in its own
 * PowerShell process so a cancelled or slow dialog cannot block the host.
 */
function pickSoundFile(report) {
  return new Promise((resolve) => {
    const script = [
      'Add-Type -AssemblyName System.Windows.Forms | Out-Null',
      "$dialog = New-Object System.Windows.Forms.OpenFileDialog",
      "$dialog.Title = 'Notification sound'",
      "$dialog.Filter = 'Audio (*.wav;*.mp3)|*.wav;*.mp3|WAV audio (*.wav)|*.wav|MP3 audio (*.mp3)|*.mp3'",
      '$dialog.Multiselect = $false',
      'if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { Write-Output $dialog.FileName }',
    ].join('; ')
    let out = ''
    const timer = setTimeout(() => {
      report('pick timed out')
      resolve('')
    }, 60_000)
    timer.unref?.()
    try {
      const child = spawn(POWERSHELL, ['-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-Command', script], {
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'pipe'],
      })
      child.stdout?.on('data', (chunk) => {
        out += chunk.toString('utf8')
      })
      child.on('close', (code) => {
        clearTimeout(timer)
        const file = out.trim().split(/\r?\n/).pop() || ''
        report(`pick exit=${code} file=${file || 'none'}`)
        resolve(/\.(wav|mp3)$/i.test(file) ? file : '')
      })
    } catch (error) {
      clearTimeout(timer)
      report(`pick failed ${describeError(error)}`)
      resolve('')
    }
  })
}

function pickText(display, language) {
  if (!display) return ''
  if (typeof display === 'string') return display
  if (typeof display === 'object') {
    const value = display[language] || display.zh || display.en
    if (typeof value === 'string') return value
  }
  return ''
}

/** Register the toast protocol so a click can name the session to jump to. */
function installJumpTarget(log) {
  if (!existsSync(JUMP_SCRIPT)) {
    log(`${new Date().toISOString()} jump script missing at ${JUMP_SCRIPT}`)
    return
  }
  const quietLaunch = existsSync(WSCRIPT) && existsSync(LAUNCH_SCRIPT)
  const command = quietLaunch
    ? `"${WSCRIPT}" //B //Nologo "${LAUNCH_SCRIPT}" "%1"`
    : `"${POWERSHELL}" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "${JUMP_SCRIPT}" "%1"`
  const key = `HKCU\\Software\\Classes\\${PROTOCOL}`
  const steps = [
    [key, '/ve', '/d', 'URL:dsh-session-toast', '/f'],
    [key, '/v', 'URL Protocol', '/d', '', '/f'],
    [`${key}\\shell\\open\\command`, '/ve', '/d', command, '/f'],
  ]
  for (const args of steps) {
    try {
      const child = spawn(REG, ['add', ...args], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] })
      let stderr = ''
      child.stderr?.on('data', (chunk) => {
        stderr += chunk.toString('utf8')
      })
      child.on('close', (code) => {
        if (code !== 0) log(`${new Date().toISOString()} reg add failed ${args[0]} exit=${code} ${stderr.trim().slice(0, 200)}`)
      })
    } catch (error) {
      log(`${new Date().toISOString()} reg add error ${describeError(error)}`)
    }
  }
}

/**
 * Toast AppUserModelID: keep the dedicated identity unless the user configured
 * another well-formed one. The shell's own com.deepseek.dsh is deliberately
 * remapped because its CustomActivator swallows our toast clicks on Windows 10.
 */
function toastAppId(configured) {
  const value = String(configured || '').trim()
  if (!value || value === LEGACY_TOAST_APP_ID) return OWN_TOAST_APP_ID
  return /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(value) ? value : OWN_TOAST_APP_ID
}

/** Process-local handle of the warmed COM server, owned by this plugin host. */
let toastActivatorChild = null
let toastActivatorEnabled = false

function runRegAdd(args) {
  return new Promise((resolve) => {
    try {
      execFile(REG, ['add', ...args], { windowsHide: true }, (error) => {
        resolve(error ? describeError(error) : '')
      })
    } catch (error) {
      resolve(describeError(error))
    }
  })
}

/** Start one hidden COM local server so the first click has no cold start. */
function startToastActivator(log) {
  if (!toastActivatorEnabled || (toastActivatorChild && toastActivatorChild.exitCode === null)) return
  if (!existsSync(POWERSHELL) || !existsSync(TOAST_ACTIVATOR_SCRIPT)) {
    log(`${new Date().toISOString()} toast activator helper missing`)
    return
  }
  const headless = existsSync(CONHOST)
  const args = [
    '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
    '-File', TOAST_ACTIVATOR_SCRIPT,
    '-PendingFile', PENDING_FILE,
    '-WatchPid', String(process.pid),
    '-FocusPid', String(process.ppid),
  ]
  try {
    const child = spawn(headless ? CONHOST : POWERSHELL, headless ? ['--headless', POWERSHELL, ...args] : args, {
      windowsHide: true,
      stdio: 'ignore',
    })
    toastActivatorChild = child
    child.on('error', (error) => {
      if (toastActivatorChild === child) toastActivatorChild = null
      log(`${new Date().toISOString()} toast activator spawn error ${describeError(error)}`)
    })
    child.on('exit', (code) => {
      if (toastActivatorChild === child) toastActivatorChild = null
      if (code && code !== 0) log(`${new Date().toISOString()} toast activator exited code=${code}`)
    })
    child.unref?.()
  } catch (error) {
    log(`${new Date().toISOString()} toast activator spawn failed ${describeError(error)}`)
  }
}

function stopToastActivator() {
  toastActivatorEnabled = false
  const child = toastActivatorChild
  toastActivatorChild = null
  if (!child || typeof child.pid !== 'number') return
  try {
    spawnSync(TASKKILL, ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' })
  } catch {
    // Already gone.
  }
}

/**
 * Register the AUMID identity, its icon and the COM local server under HKCU,
 * then warm the server. Windows 10 19045 does not dispatch an unpackaged
 * toast's protocol activation; the CustomActivator callback is what carries
 * every body/button click back to us. Registration is refreshed in toast.ps1
 * too, so old hosts and updated helper files stay compatible.
 */
async function installToastActivator(log, appId) {
  toastActivatorEnabled = true
  if (!existsSync(TOAST_ACTIVATOR_SCRIPT) || !existsSync(POWERSHELL)) {
    log(`${new Date().toISOString()} toast activator unavailable script=${existsSync(TOAST_ACTIVATOR_SCRIPT)} powershell=${existsSync(POWERSHELL)}`)
    return
  }
  // The harness points the hand-off file at its scratch directory; never let
  // that test-only path replace the user's real click registration.
  if (process.env.DSH_SESSION_TOAST_TMP) {
    toastActivatorEnabled = false
    log(`${new Date().toISOString()} toast activation registration skipped under DSH_SESSION_TOAST_TMP`)
    return
  }
  const headless = existsSync(CONHOST)
  const server = headless
    ? `"${CONHOST}" --headless "${POWERSHELL}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "${TOAST_ACTIVATOR_SCRIPT}" -PendingFile "${PENDING_FILE}"`
    : `"${POWERSHELL}" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "${TOAST_ACTIVATOR_SCRIPT}" -PendingFile "${PENDING_FILE}"`
  const appKey = `HKCU\\Software\\Classes\\AppUserModelId\\${appId}`
  const clsidKey = `HKCU\\Software\\Classes\\CLSID\\${TOAST_ACTIVATOR_CLSID}`
  const steps = [
    [appKey, '/v', 'DisplayName', '/d', TOAST_DISPLAY_NAME, '/f'],
    [appKey, '/v', 'CustomActivator', '/d', TOAST_ACTIVATOR_CLSID, '/f'],
    [clsidKey + '\\LocalServer32', '/ve', '/d', server, '/f'],
  ]
  if (existsSync(TOAST_ICON)) steps.splice(2, 0, [appKey, '/v', 'IconUri', '/d', TOAST_ICON, '/f'])
  let failed = ''
  for (const args of steps) {
    const failure = await runRegAdd(args)
    if (failure) {
      failed = `${args[0]} ${failure}`
      log(`${new Date().toISOString()} toast activator registration failed ${failed.slice(0, 240)}`)
      break
    }
  }
  if (!failed) log(`${new Date().toISOString()} toast activation registered appId=${appId}`)
  if (toastActivatorEnabled) startToastActivator(log)
}

/** Read the persisted panel switches; a missing or broken file is simply empty. */
function readStore() {
  try {
    const parsed = JSON.parse(readFileSync(STORE_FILE, 'utf8'))
    return parsed && typeof parsed === 'object' ? parsed : {}
  } catch {
    return {}
  }
}

async function writeStore(values) {
  try {
    await mkdir(dirname(STORE_FILE), { recursive: true })
    await writeFile(STORE_FILE, `${JSON.stringify(values, null, 2)}\n`, 'utf8')
  } catch (error) {
    // A read-only home must not break notifications; the value still applies
    // for this process, it just will not survive a restart.
    void error
  }
}

/**
 * Serve the plugin page and the toast click:
 * `GET …/settings` and `POST …/settings` for the switches, `POST …/preview` for
 * the sound test, `GET …/pending` + `POST …/ack` for the click-to-open handoff.
 * Loopback callers only.
 */
function createClickHandler(bridge) {
  const { report, panel, preview, pick, presence, tray, resolveAck, decide, inbox, claim, sound, step, sessionMute } = bridge

  return async function handler(req, res) {
    try {
      const remote = String(req.socket?.remoteAddress || '')
      const local = remote === '' || remote === '127.0.0.1' || remote === '::1' || remote === '::ffff:127.0.0.1'
      if (!local) {
        res.statusCode = 404
        res.end()
        return
      }
      const url = String(req.url || '')

      if (url.startsWith(`${ROUTE}/settings`)) {
        if (req.method === 'POST') {
          const body = parseJson(await readBody(req, 4_000))
          const changed = await panel.update(body)
          sendJson(res, 200, { ok: changed, version: PACKAGE_VERSION, values: panel.snapshot(), sounds: panel.sounds() })
          return
        }
        sendJson(res, 200, { ok: true, version: PACKAGE_VERSION, values: panel.snapshot(), sounds: panel.sounds() })
        return
      }

      if (url.startsWith(`${ROUTE}/pick`) && req.method === 'POST') {
        const file = await pick(report)
        sendJson(res, 200, { path: file || null })
        return
      }

      if (url.startsWith(`${ROUTE}/presence`) && req.method === 'POST') {
        presence(parseJson(await readBody(req, 800)))
        res.statusCode = 204
        res.end()
        return
      }

      // The bell in the composer tool row: GET reads the switches for the
      // conversation on screen, POST flips one of them.
      if (url.startsWith(`${ROUTE}/session-mute`)) {
        if (req.method === 'POST') {
          const body = parseJson(await readBody(req, 800))
          sendJson(res, 200, sessionMute(body) || null)
          return
        }
        const query = new URL(url, 'http://127.0.0.1').searchParams
        sendJson(res, 200, sessionMute({ sessionId: query.get('session') || '' }) || null)
        return
      }

      if (url.startsWith(`${ROUTE}/decide`) && req.method === 'POST') {
        const body = parseJson(await readBody(req, 800))
        const applied = decide(body)
        report(`decide call=${body?.call || '-'} action=${body?.action || '-'} applied=${applied}`)
        sendJson(res, 200, { ok: applied })
        return
      }

      if (url.startsWith(`${ROUTE}/preview`) && req.method === 'POST') {
        const body = parseJson(await readBody(req, 1_000))
        preview(body?.sound)
        res.statusCode = 204
        res.end()
        return
      }

      // macOS: the page shows the notification and plays the sound itself, so
      // it needs the queue and the audio bytes.
      if (url.startsWith(`${ROUTE}/inbox`)) {
        const query = new URL(url, 'http://127.0.0.1').searchParams
        if (url.startsWith(`${ROUTE}/inbox/claim`) && req.method === 'POST') {
          const body = parseJson(await readBody(req, 400))
          const item = claim(body?.id)
          sendJson(res, 200, { item: item || null })
          return
        }
        const listing = inbox(query.get('since'))
        sendJson(res, 200, listing)
        return
      }

      if (url.startsWith(`${ROUTE}/sound`)) {
        const name = new URL(url, 'http://127.0.0.1').searchParams.get('name') || ''
        await sound(res, name)
        return
      }

      if (url.startsWith(`${ROUTE}/ack`)) {
        const text = await readBody(req, 400)
        const acked = parseJson(text)
        // Only a page that really opened the session takes the click out of
        // circulation; a failed attempt leaves it for another window.
        if (acked && acked.ok === true) {
          settleClick()
          resolveAck?.(acked)
        }
        report(`ack ${text || '(empty)'}`)
        res.statusCode = 204
        res.end()
        return
      }

      // The Windows tray hover card asks for the unhandled notifications.
      if (url.startsWith(`${ROUTE}/tray`) && req.method === 'GET') {
        sendJson(res, 200, { ok: true, version: PACKAGE_VERSION, items: tray?.() || [] })
        return
      }

      if (url.startsWith(`${ROUTE}/step`) && req.method === 'POST') {
        const body = parseJson(await readBody(req, 1_000))
        const applied = step(body)
        report(`step requested call=${body?.call || '-'} step=${body?.step ?? '-'} applied=${applied}`)
        sendJson(res, 200, { ok: applied })
        return
      }

      if (!url.startsWith(`${ROUTE}/pending`)) {
        res.statusCode = 404
        res.end()
        return
      }

      const query = new URL(url, 'http://127.0.0.1').searchParams
      const wait = Math.min(PENDING_WAIT_MAX_MS, Math.max(0, Number(query.get('wait')) || 0))
      const pageId = String(query.get('id') || '').slice(0, 80)
      const focused = query.get('focused') === '1'
      const settle = query.get('settle') === '1'
      const waiters = pageWaiters()
      const startedAt = Date.now()
      for (const [id, waiter] of waiters) {
        if (startedAt - waiter.at > 60_000) waiters.delete(id)
      }
      if (pageId) waiters.set(pageId, { focused, at: startedAt })
      let pending
      try {
        pending = await waitForPending(wait, res, Number(query.get('since')) || 0, {
          settle,
          focusedOthers: () => {
            let count = 0
            const now = Date.now()
            for (const [id, waiter] of waiters) {
              if (now - waiter.at > 60_000) waiters.delete(id)
              else if (id !== pageId && waiter.focused) count += 1
            }
            return count
          },
        })
      } finally {
        if (pageId && waiters.get(pageId)?.at === startedAt) waiters.delete(pageId)
      }
      const empty = !pending.sessionId && !pending.action && !pending.call
      // A held request that found nothing is the normal case; logging it every
      // few seconds would bury the clicks that did land.
      if (!empty || !wait) {
        report(`pending read session=${pending.sessionId || 'none'} action=${pending.action || '-'} click=${pending.click || '-'} site=${req.headers?.['sec-fetch-site'] || '-'} origin=${req.headers?.origin || '-'}`)
      }
      sendJson(res, 200, {
        sessionId: pending.sessionId || null,
        action: pending.action || null,
        call: pending.call || null,
        index: Number(pending.index || 0),
        step: Number(pending.step || 0),
        click: Number(pending.click || 0),
        settled: pending.settled === true,
        focusedOthers: Number(pending.focusedOthers || 0),
      })
    } catch (error) {
      report(`route error ${describeError(error)}`)
      res.statusCode = 500
      res.end()
    }
  }
}

function sendJson(res, status, body) {
  res.statusCode = status
  res.setHeader('content-type', 'application/json')
  res.setHeader('cache-control', 'no-store')
  res.end(JSON.stringify(body))
}

function parseJson(text) {
  if (!text) return undefined
  try {
    return JSON.parse(text)
  } catch {
    return undefined
  }
}

/** Read a request body, capped so a misbehaving caller cannot grow memory. */
function readBody(req, limit = 400) {
  return new Promise((resolve) => {
    let text = ''
    const done = () => resolve(text.slice(0, limit))
    req.setEncoding?.('utf8')
    req.on('data', (chunk) => {
      if (text.length > limit) return
      text += String(chunk)
    })
    req.on('end', done)
    req.on('error', done)
    setTimeout(done, 1000).unref?.()
  })
}

/**
 * Wait up to `wait` ms for a click to land in the hand-off file. `wait: 0`
 * answers immediately, which is what a plain `GET …/pending` has always done.
 */
async function waitForPending(wait, res, since, options = {}) {
  const settle = options.settle === true
  const others = () =>
    typeof options.focusedOthers === 'function'
      ? Number(options.focusedOthers()) || 0
      : Number(options.focusedOthers || 0)
  const mission = (extra = {}) => ({ focusedOthers: others(), ...extra })
  const immediate = await takePending()
  if (immediate.sessionId || immediate.action || immediate.call) {
    // Publish before answering: a second window must be able to pick the same
    // click up while this one is still switching conversation.
    return { ...immediate, click: publishClick(immediate), ...mission() }
  }
  // Another page may have picked the click up while this one was between
  // polls; it lives in the shared slot, not in the file.
  const shared = sharedClick(since)
  if (shared) return { ...shared, ...mission() }
  if (settle && clickSettled(since)) return mission({ settled: true })
  if (!wait) return mission()

  // The click handler drops one file, so watching that directory beats
  // re-statting the file: an idle wait burns no CPU instead of ~8 probes a
  // second, and the answer arrives the moment the file lands. When the OS
  // refuses the watch we fall back to the polling loop below.
  const watcher = await armPendingWatcher()
  const deadline = Date.now() + wait
  let grace = 0
  try {
    while (Date.now() < deadline + grace) {
      // The page closed the request (reload, navigation): stop holding it.
      if (res?.destroyed) return mission()
      const left = Math.max(0, deadline - Date.now())
      const step = watcher ? left + grace : Math.min(PENDING_WAIT_POLL_MS, Math.max(1, left))
      await waitForWake(watcher, step)
      const next = await takePending()
      if (next.sessionId || next.action || next.call) {
        return { ...next, click: publishClick(next), ...mission() }
      }
      const published = sharedClick(since)
      if (published) return { ...published, ...mission() }
      if (settle && clickSettled(since)) return mission({ settled: true })
      // A write we could not parse yet (the handler may still be flushing):
      // keep looking for a moment, then give the wait back to the page.
      if (watcher?.fired) {
        if (grace > 0) return mission()
        grace = PENDING_WATCH_GRACE_MS
      }
    }
    return mission()
  } finally {
    watcher?.dispose()
  }
}

/**
 * Resolve on the next file event, the next slot change (a click settled, a
 * stale click dropped, a new click published) or the timeout, whichever comes
 * first. Waking on the slot change is what lets a page that is giving way to
 * another window stop the moment that window acknowledges the click.
 */
function waitForWake(watcher, ms) {
  return new Promise((resolve) => {
    let done = false
    const finish = () => {
      if (done) return
      done = true
      clearTimeout(timer)
      off()
      resolve()
    }
    const timer = setTimeout(finish, Math.max(1, ms))
    timer.unref?.()
    const off = onSlotChange(finish)
    if (watcher) watcher.once(ms).then(finish)
  })
}

/** The process-wide click slot, created on first use. */
function clickSlot() {
  const state = (globalThis[CLICK_SLOT] ||= {
    nextId: 1,
    id: 0,
    at: 0,
    pending: undefined,
    listeners: new Set(),
  })
  if (!state.listeners) state.listeners = new Set()
  return state
}

/** Wake every request waiting on the slot: a click appeared or went away. */
function notifySlotChange() {
  const slot = clickSlot()
  const listeners = [...slot.listeners]
  slot.listeners.clear()
  for (const done of listeners) {
    try {
      done()
    } catch {
      // A broken waiter must not block the others.
    }
  }
}

/** Subscribe to the next slot change; returns the disposer. */
function onSlotChange(done) {
  clickSlot().listeners.add(done)
  return () => clickSlot().listeners.delete(done)
}

/** True when the click a page has already seen (`since`) is no longer held. */
function clickSettled(since) {
  const slot = clickSlot()
  const seen = Number(since)
  if (!slot.id || !Number.isFinite(seen) || seen <= 0) return false
  return slot.id >= seen && !slot.pending
}

/**
 * Pages that are currently holding a `GET …/pending` request. A page that just
 * received a click asks whether *another* focused page is waiting on it: only
 * then is it worth giving that page a moment before switching a conversation in
 * a window the user is not looking at.
 */
function pageWaiters() {
  return (globalThis[WAITER_SLOT] ||= new Map())
}

/**
 * Remember a click so every open page can act on it. The file has one
 * consumer, but several windows can be listening; without this the first
 * window to poll swallowed the click even when it was not the one on screen.
 */
function publishClick(pending) {
  const slot = clickSlot()
  slot.id = slot.nextId++
  slot.at = Date.now()
  slot.pending = pending
  notifySlotChange()
  return slot.id
}

/** Is there an unsettled click newer than what this page has already seen? */
function sharedClick(since) {
  const slot = clickSlot()
  if (!slot.pending || !slot.id) return undefined
  if (Date.now() - slot.at > CLICK_TTL_MS) {
    slot.pending = undefined
    slot.at = 0
    notifySlotChange()
    return undefined
  }
  const seen = Number(since)
  // A page that never reports what it saw must not be handed the same click
  // over and over, so it only gets one when the file produced it this turn.
  if (Number.isFinite(seen) && slot.id <= seen) return undefined
  return { ...slot.pending, click: slot.id }
}

/** One page opened the session: nobody else needs to. */
function settleClick() {
  const slot = clickSlot()
  slot.pending = undefined
  slot.at = 0
  notifySlotChange()
}

/**
 * Watch the directory that holds the hand-off file, filtering on that exact
 * name so unrelated temp writes never wake a held request. Resolves to
 * `undefined` when the watch could not be armed.
 */
function armPendingWatcher() {
  if (typeof watch !== 'function') return Promise.resolve(undefined)
  const wanted = basename(PENDING_FILE).toLowerCase()
  const state = {
    fired: false,
    waiters: [],
    once(ms) {
      return new Promise((resolve) => {
        const timer = setTimeout(resolve, Math.max(1, ms))
        timer.unref?.()
        this.waiters.push(() => {
          clearTimeout(timer)
          resolve()
        })
      })
    },
    fire() {
      if (this.fired) return
      this.fired = true
      const waiters = this.waiters
      this.waiters = []
      for (const done of waiters) done()
    },
    dispose() {
      try {
        watcher?.close()
      } catch {
        // Already closed.
      }
    },
  }
  let watcher
  try {
    watcher = watch(dirname(PENDING_FILE), { persistent: false }, (_event, filename) => {
      if (filename && String(filename).toLowerCase() !== wanted) return
      state.fire()
    })
    watcher.on?.('error', () => {
      state.dispose()
    })
  } catch {
    return Promise.resolve(undefined)
  }
  return Promise.resolve(state)
}

function delay(ms) {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms)
    timer.unref?.()
  })
}

/** Shared shape of a click, whichever handler wrote it. */
function normalizePending(fields) {
  const action = typeof fields.action === 'string' ? fields.action : ''
  const index = Number(fields.index)
  const step = Number(fields.step)
  const clamp = (value, max) => (Number.isFinite(value) ? Math.min(max, Math.max(0, Math.trunc(value))) : 0)
  return {
    sessionId: typeof fields.sessionId === 'string' ? fields.sessionId.slice(0, 200) : '',
    // Every action the toast can send: the three approval answers and the
    // question answer the option buttons carry.
    action: PENDING_ACTIONS.has(action) ? action : '',
    call: typeof fields.call === 'string' ? fields.call.slice(0, 200) : '',
    index: clamp(index, 8),
    // Which question of a batch the click belongs to.
    step: clamp(step, 11),
  }
}

/**
 * Parse a click straight from the protocol URL, e.g.
 * `dsh-session-toast:?session=session-1` or
 * `dsh-session-toast:?action=allow&call=call-7`.
 */
function parseClickUrl(text) {
  try {
    const query = new URL(text).searchParams
    return normalizePending({
      sessionId: query.get('session') || '',
      action: query.get('action') || '',
      call: query.get('call') || '',
      index: query.get('index') || '',
      step: query.get('step') || '',
    })
  } catch {
    return {}
  }
}

async function takePending() {
  // Claim the file with a rename before reading it: two requests that both
  // read and then delete would parse the same click twice and publish it as two
  // different click ids, so a single toast could switch twice.
  const claim = `${PENDING_FILE}.${process.pid}.${Date.now()}.${Math.random().toString(36).slice(2, 8)}.claim`
  let raw
  try {
    await rename(PENDING_FILE, claim)
  } catch (error) {
    if (error?.code === 'ENOENT') return {}
    // Windows can briefly refuse the rename while the writer is still closing;
    // retry a few times before falling back to the old read-then-delete.
    let moved = false
    for (let i = 0; i < 4 && !moved; i += 1) {
      await delay(15)
      try {
        await rename(PENDING_FILE, claim)
        moved = true
      } catch (again) {
        if (again?.code === 'ENOENT') return {}
      }
    }
    if (!moved) {
      try {
        raw = await readFile(PENDING_FILE, 'utf8')
        await rm(PENDING_FILE, { force: true })
      } catch {
        return {}
      }
    }
  }
  if (raw === undefined) {
    try {
      raw = await readFile(claim, 'utf8')
    } catch {
      raw = ''
    } finally {
      await rm(claim, { force: true }).catch(() => {})
    }
  }
  try {
    const text = String(raw).trim()
    if (!text) return {}
    // launch.vbs writes the raw protocol URL; parsing it here keeps the
    // handler's work to a single file write.
    if (text.toLowerCase().startsWith(`${PROTOCOL}:`)) return parseClickUrl(text)
    if (text.startsWith('{')) {
      const parsed = parseJson(text)
      if (parsed && typeof parsed === 'object') return normalizePending(parsed)
    }
    // Older jump scripts wrote the bare session id.
    return { sessionId: text.slice(0, 200) }
  } catch {
    return {}
  }
}

function isSubagent(header) {
  if (!header || typeof header !== 'object') return false
  if (header.origin === 'subagent') return true
  return Number(header.delegationDepth || 0) > 0
}

function resolveLanguage(language) {
  if (language === 'zh' || language === 'en') return language
  try {
    const locale = String(Intl.DateTimeFormat().resolvedOptions().locale || '')
    return locale.toLowerCase().startsWith('zh') ? 'zh' : 'en'
  } catch {
    return 'zh'
  }
}

function readTitle(ctx, session, agent, tracked) {
  if (typeof tracked === 'string' && tracked) return tracked
  try {
    const snapshot = lookupService(ctx, 'sessionTitle')?.get?.(session)
    const title = typeof snapshot?.title === 'string' ? snapshot.title.trim() : ''
    if (title) return title
  } catch {
    // A missing title service must not cost the notification.
  }
  try {
    // `sessionTitle.get()` only folds the in-memory window; the live projection
    // still holds the last title of a session that was reopened.
    const values = lookupService(ctx, 'sessionProjections')?.snapshot?.(session, ['title'])?.values
    const projected = values && typeof values.title === 'string' ? values.title.trim() : ''
    if (projected) return projected
  } catch {
    // Projection reads are best effort.
  }
  try {
    // The durable checkpoint answers for a session whose title event already
    // slid out of the live window, which is the usual case for a long session.
    const cache = lookupService(ctx, 'sessionProjectionCache')
    const cached = cache?.cachedSnapshot?.(session?.header, ['title'])
    const stored = cached?.values && typeof cached.values.title === 'string'
      ? cached.values.title.trim()
      : ''
    if (stored) return stored
  } catch {
    // A missing cache must not cost the notification.
  }
  const name = agent?.name
  return typeof name === 'string' ? name.trim() : ''
}

/**
 * Read one optional service without declaring it as a hard dependency.
 * `ctx.reflect.get(name)` is cordis' own resolution path and deliberately skips
 * the inject requirement, so an installation that simply lacks the service
 * answers `undefined` instead of throwing a missing-dependency error.
 */
function lookupService(ctx, name) {
  try {
    const found = ctx?.reflect?.get?.(name)
    if (found) return found
  } catch {
    // Not provided on this installation: fall through to the direct read.
  }
  try {
    return ctx?.[name]
  } catch {
    return undefined
  }
}

function messageText(message) {
  const content = message?.content
  if (typeof content === 'string') return clean(content)
  if (!Array.isArray(content)) return ''
  const parts = []
  for (const block of content) {
    if (block && block.type === 'text' && typeof block.text === 'string') parts.push(block.text)
  }
  return clean(parts.join(' '))
}

/** Collapse whitespace and drop the most distracting Markdown markers. */
function clean(text) {
  return String(text)
    .replace(/\r/g, '')
    .replace(/```[\s\S]*?```/g, ' ')
    .replace(/`([^`]*)`/g, '$1')
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[*_]+/g, '')
    .replace(/^[#>\s]+/gm, '')
    .replace(/\|/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

function truncate(text, limit) {
  const value = String(text)
  if (value.length <= limit) return value
  return `${value.slice(0, limit - 1).trimEnd()}…`
}

function shortenDirectory(cwd) {
  if (typeof cwd !== 'string' || cwd.trim() === '') return ''
  const parts = cwd.split(/[\\/]+/).filter(Boolean)
  if (parts.length === 0) return cwd
  // Keep the separator the working directory itself uses.
  const separator = /^[A-Za-z]:[\\/]|^\\\\/.test(cwd) ? '\\' : '/'
  return parts.slice(-2).join(separator)
}

function formatDuration(ms, language) {
  const total = Math.max(0, Math.round(ms / 1000))
  const chinese = language === 'zh'
  const seconds = chinese ? (value) => `${value} 秒` : (value) => `${value}s`
  const minutes = chinese ? (value) => `${value} 分` : (value) => `${value}m`
  if (total < 60) return seconds(total)
  const mins = Math.floor(total / 60)
  const restSeconds = total % 60
  if (mins < 60) {
    if (restSeconds === 0) return minutes(mins)
    return `${minutes(mins)} ${seconds(restSeconds)}`
  }
  const hours = Math.floor(mins / 60)
  const restMinutes = mins % 60
  const hourText = chinese ? `${hours} 小时` : `${hours}h`
  return restMinutes === 0 ? hourText : `${hourText} ${minutes(restMinutes)}`
}

function showToast(payload, report, messages = {}) {
  if (!existsSync(TOAST_SCRIPT)) {
    report(`toast script missing at ${TOAST_SCRIPT}`)
    return
  }
  if (!existsSync(POWERSHELL)) {
    report(`Windows PowerShell 5.1 missing at ${POWERSHELL}`)
    return
  }

  const encoded = Buffer.from(JSON.stringify(payload), 'utf8').toString('base64')
  const args = [
    '-NoProfile',
    '-NonInteractive',
    '-WindowStyle',
    'Hidden',
    '-ExecutionPolicy',
    'Bypass',
    '-File',
    TOAST_SCRIPT,
    '-Payload',
    encoded,
  ]

  let child
  try {
    child = spawn(POWERSHELL, args, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
  } catch (error) {
    report(`spawn failed ${describeError(error)}`)
    return
  }

  let stderr = ''
  const okMessage = typeof messages.ok === 'string' ? messages.ok : 'toast shown'
  const failMessage = typeof messages.failed === 'string' ? messages.failed : 'toast failed'
  child.stderr?.on('data', (chunk) => {
    stderr += chunk.toString('utf8')
  })
  child.stdout?.on('data', () => {})
  child.on('error', (error) => report(`toast process error ${describeError(error)}`))
  child.on('close', (code) => {
    if (code === 0) {
      report(okMessage)
      return
    }
    report(`${failMessage} exit=${code} ${stderr.trim().slice(0, 400)}`)
  })
}

function appendLine(path, line) {
  try {
    appendFile(path, `${line}\n`, 'utf8').catch(() => {})
  } catch {
    // Diagnostics must never break a session.
  }
}

function describeError(error) {
  if (error instanceof Error) return `${error.name}: ${error.message}`
  return String(error)
}
