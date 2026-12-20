/*
 * Session Toast — browser half.
 *
 * Two jobs:
 *  1. the toast a click activates cannot talk to the page directly, so the click
 *     handler records the session id and this module picks it up from the host
 *     route, then switches the workspace to that conversation;
 *  2. the plugin page gets its switches (`plugins.bundle.config`): which
 *     notifications fire, and which sound each one plays.
 *
 * Guest code: it is loaded by `window.__ModuleLoader__`, so it hands back a
 * module object with `name`, `inject` and `apply` instead of using ESM exports.
 * Nothing here may throw: a broken guest module fails the client boot audit.
 */
window.__ModuleLoader__.load({
  id: 'dsh-session-toast-notification',
  factory: function (require) {
    var module = { exports: {} }
    var exports = module.exports

    // Newest path first; the unversioned one is what 1.1.0 shipped and is still
    // served by the module generation that was loaded before an upgrade.
    var BASES = ['/dsh-session-toast-v2', '/dsh-session-toast']
    var INTERVAL_MS = 1500
    // The click hand-off is a long poll: the host answers the moment the toast
    // handler drops the file, so a click opens its conversation without waiting
    // for the next interval. Older hosts answer at once, which the tick loop
    // treats as a reason to back off rather than spin.
    var PENDING_WAIT_MS = 20000
    var PENDING_RETRY_MS = 800
    // One id per page (window or tab). The host counts *other* focused pages
    // holding a pending poll for the same click, so a background page only
    // gives way when there is really somebody to give way to.
    var PAGE_ID = Math.random().toString(36).slice(2, 10) + Date.now().toString(36)
    // Turning a quiet window on writes this window, so the switch alone is
    // enough; the pickers only ever refine it.
    var QUIET_DEFAULT_FROM = '22:00'
    var QUIET_DEFAULT_TO = '08:00'
    // Quarter-hour slots: fine enough for a mute window, short enough to scan.
    var TIME_OPTIONS = (function () {
      var slots = []
      for (var hour = 0; hour < 24; hour += 1) {
        for (var minute = 0; minute < 60; minute += 15) {
          slots.push((hour < 10 ? '0' : '') + hour + ':' + (minute < 10 ? '0' : '') + minute)
        }
      }
      return slots
    })()
    /** Package name is also the key of the bundle-configuration slot. */
    var BUNDLE = 'dsh-session-toast-notification'
    // How long a popup stays: any whole second the user types. Windows itself
    // only knows two spans, so the host withdraws the notice at that moment.
    var TOAST_SECONDS_DEFAULT = 5
    var TOAST_SECONDS_MIN = 5
    var TOAST_SECONDS_MAX = 25

    var React = null
    try {
      React = require('react')
    } catch (error) {
      React = null
    }
    var h = React ? React.createElement : null

    exports.name = 'dsh-session-toast-notification-client'
    // Cordis treats `inject` as a hard dependency: one service that is missing
    // in some host build keeps the whole page half from applying (the panel and
    // the settings page simply never appear). Only `slots` is needed to mount.
    // Optional services are declared on child fibers via `ctx.inject` below:
    // reading a property of a service from `ctx.get` still checks the calling
    // fiber's `inject`, so a soft read without that declaration throws
    // `cannot get property "…" without inject`.
    exports.inject = ['slots']

    exports.apply = function apply(ctx) {
      // The locale service is optional and may be provided after this plugin
      // applies (the locale plugin reads its stored language first), so it
      // must be declared on a child fiber. Reading it from the root fiber
      // without `inject` throws, which is why the page used to fall back to
      // guessing from the browser's language and showed the wrong one.
      withServices(ctx, ['locale'], function (scope) {
        attachLocale(scope)
      })
      refreshCopy()
      startClickWatcher(ctx)
      startPresence(ctx)
      startSessionBell(ctx)
      startMacNotifier(ctx)
      startGrantWatcher(ctx)
      registerSettings(ctx)
    }

    /**
     * Run `callback` on a child fiber that declares optional services. The
     * callback is skipped while a service is missing; when it is replaced the
     * child is rebuilt, and teardown of the root disposes it with everything
     * else. A minimal context without `inject` (unit harnesses) keeps working.
     */
    function withServices(ctx, deps, callback) {
      function guarded() {
        try {
          callback.apply(this, arguments)
        } catch (error) {
          console.warn('[session-toast] optional service setup failed', error)
        }
      }
      if (ctx && typeof ctx.inject === 'function') {
        try {
          ctx.inject(deps, guarded)
        } catch (error) {
          console.warn('[session-toast] optional service setup failed', error)
        }
        return
      }
      guarded(ctx)
    }

    /** The locale service, read softly so a page without it still boots. */
    function localeOf(ctx) {
      try {
        if (typeof ctx.get === 'function') return ctx.get('locale') || null
      } catch {
        return null
      }
      return null
    }

    /**
     * Follow the locale service DSH actually uses. Runs on the child fiber
     * declared in apply; Cordis calls it once the service is there (and again
     * if it is replaced). Every string that reads COPY follows it, so the UI
     * matches the language picked in DSH rather than the browser's.
     */
    function attachLocale(scope) {
      var runtime = localeOf(scope)
      if (!runtime) return
      localeRuntime = runtime
      try {
        if (typeof runtime.subscribe === 'function') {
          scope.effect(function () {
            var off = runtime.subscribe(function () { notifyPageLanguage() })
            return function () {
              try {
                if (typeof off === 'function') off()
              } catch {
                // Already unsubscribed.
              }
              if (localeRuntime === runtime) localeRuntime = null
            }
          })
        }
      } catch (error) {
        console.warn('[session-toast] locale subscription failed', error)
      }
      notifyPageLanguage()
    }

    // ---------------------------------------------------------------------
    // Answer a pending request from the notification button
    // ---------------------------------------------------------------------
    //
    // The page's own approval UI publishes each pending request through
    // `uiSession`, and that is also the object that settles the host waterfall.
    // A notification button therefore answers that object instead of trying to
    // claim the host request a second time.

    var sessionGrants = {}
    // call -> answers already picked for a batch of questions, keyed by question
    // index; dropped once the whole batch is submitted.
    var picks = {}

    function grantKey(toolName, reason) {
      return String(toolName || '') + '\n' + String(reason || '')
    }

    /**
     * The session UI service, read softly: the notification buttons are an
     * enhancement, so a page without that service still boots this module.
     */
    function uiSessionOf(ctx) {
      try {
        if (typeof ctx.get === 'function') return ctx.get('uiSession')
      } catch {
        return undefined
      }
      return undefined
    }

    function pendingList(ctx) {
      var out = []
      try {
        var ui = uiSessionOf(ctx)
        var store = ui && ui.sessionStatus
        var snapshot = store && typeof store.getSnapshot === 'function' ? store.getSnapshot() : undefined
        if (!snapshot || typeof snapshot.forEach !== 'function') return out
        snapshot.forEach(function (status) {
          var pending = status && status.pendingInteraction
          if (pending && pending.answerable !== false) out.push(pending)
        })
      } catch {
        // Without the status store notifications still work; only the buttons
        // would have nothing to answer.
      }
      return out
    }

    function findApproval(ctx, call) {
      var list = pendingList(ctx)
      var i
      for (i = 0; i < list.length; i += 1) {
        if (list[i].kind === 'approval' && call && String(list[i].callId || '') === call) return list[i]
      }
      return undefined
    }

    /** The question card of a tool call, so an option button can answer it. */
    function findQuestion(ctx, call) {
      var list = pendingList(ctx)
      var i
      for (i = 0; i < list.length; i += 1) {
        if (list[i].kind !== 'approval' && call && String(list[i].callId || '') === call) return list[i]
      }
      // A question card may not carry the tool call id at all; when the page is
      // showing exactly one question, that is the one the toast came from.
      var open = []
      for (i = 0; i < list.length; i += 1) {
        if (list[i].kind !== 'approval' && typeof list[i].answer === 'function') open.push(list[i])
      }
      return open.length === 1 ? open[0] : undefined
    }

    /**
     * Answer the question the page is showing from an option button on the
     * toast. A single question is submitted straight away; a batch of questions
     * is walked one question at a time - the pick is remembered here, the next
     * question is put on screen by the host, and the whole set is submitted once
     * every question has an answer.
     */
    async function answerFromToast(ctx, base, call, index, step) {
      var pending = findQuestion(ctx, call)
      if (!pending) return { ok: false, error: 'no open question card' }
      try {
        var questions = Array.isArray(pending.questions) ? pending.questions : []
        if (questions.length === 0) return { ok: false, error: 'card has no question' }
        var at = Math.max(0, Math.min(Number(step) || 0, questions.length - 1))
        var asked = questions[at]
        var options = asked && Array.isArray(asked.options) ? asked.options : []
        var option = options[Number(index) || 0]
        if (!option) return { ok: false, error: 'no option ' + index }
        var label = String(option.label)

        if (questions.length === 1) {
          await pending.answer({
            answers: [{ id: String(asked.id || '0'), selected: [label] }],
          })
          return { ok: true }
        }

        // Remember the pick for this question, then either move the toast on to
        // the next unanswered one or submit the finished batch.
        var draft = picks[call]
        if (!draft) {
          draft = new Map()
          picks[call] = draft
        }
        draft.set(at, label)
        var next = -1
        for (var i = 0; i < questions.length; i += 1) {
          if (draft.has(i)) continue
          var list = questions[i] && Array.isArray(questions[i].options) ? questions[i].options : []
          if (list.length === 0) return { ok: false, error: 'question ' + i + ' needs typing' }
          next = i
          break
        }
        if (next >= 0) {
          try {
            await fetch(base + '/step', {
              method: 'POST',
              headers: { 'content-type': 'application/json' },
              body: JSON.stringify({ call: call, step: next }),
              keepalive: true,
            })
          } catch (error) {
            console.warn('[session-toast] could not show the next question', error)
          }
          return { ok: true, error: 'next question' }
        }
        var answers = []
        for (var k = 0; k < questions.length; k += 1) {
          answers.push({ id: String(questions[k].id || String(k)), selected: [String(draft.get(k))] })
        }
        picks[call] = null
        await pending.answer({ answers: answers })
        return { ok: true }
      } catch (error) {
        console.warn('[session-toast] answering from the toast failed', error)
        return { ok: false, error: error && error.message ? String(error.message).slice(0, 120) : 'answer failed' }
      }
    }
    /** Auto-answer later requests covered by an "allow for this session" click. */
    function startGrantWatcher(ctx) {
      withServices(ctx, ['uiSession', 'uiSession.sessionStatus'], function (scope) {
        var ui = uiSessionOf(scope)
        var store = ui && ui.sessionStatus
        if (!store || typeof store.subscribe !== 'function') return
        try {
          scope.effect(function () {
            function check() {
              var list = pendingList(scope)
              for (var i = 0; i < list.length; i += 1) {
                var pending = list[i]
                if (pending.kind !== 'approval' || pending.answerable === false) continue
                var granted = sessionGrants[String(pending.sessionId || '')]
                if (!granted || granted[grantKey(pending.toolName, pending.reason)] !== true) continue
                try {
                  pending.answer('allowed-once')
                } catch {
                  // The request may have settled between the snapshot and here.
                }
              }
            }
            var dispose = store.subscribe(check)
            check()
            return dispose
          })
        } catch (error) {
          console.warn('[session-toast] grant watcher failed', error)
        }
      })
    }

    // ---------------------------------------------------------------------
    // Tell the host which conversation is on screen
    // ---------------------------------------------------------------------
    //
    // A session-scoped slot receives the rendered `sessionId`, so a component
    // that renders nothing at all is enough to learn "the user is looking at
    // this conversation" without reading any private state.

    function startPresence(ctx) {
      if (!React || !ctx.slots || typeof ctx.slots.inject !== 'function') return
      try {
        ctx.slots.inject('conversation.session.header.utilities', function () {
          return ctx.slots.register({
            name: 'conversation.session.header.utilities',
            id: 'session-toast-presence',
            order: 90,
            label: function () { return '' },
          }, PresenceReporter)
        })
      } catch (error) {
        console.warn('[session-toast] presence not registered', error)
      }
    }

    function PresenceReporter(props) {
      var sessionId = props && props.sessionId ? String(props.sessionId) : ''

      React.useEffect(function () {
        if (!sessionId) return undefined
        var alive = true

        function post(base, body) {
          return fetch(base + '/presence', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify(body),
            keepalive: true,
          }).catch(function () {})
        }

        function send() {
          if (!alive) return
          var focused = typeof document.hasFocus === 'function' ? document.hasFocus() : true
          var visible = document.hidden !== true
          for (var i = 0; i < BASES.length; i++) {
            try {
              post(BASES[i], { sessionId: sessionId, focused: focused && visible, visible: visible })
              return
            } catch {
              // Try the next path.
            }
          }
        }

        send()
        window.addEventListener('focus', send)
        window.addEventListener('blur', send)
        document.addEventListener('visibilitychange', send)
        return function () {
          alive = false
          window.removeEventListener('focus', send)
          window.removeEventListener('blur', send)
          document.removeEventListener('visibilitychange', send)
          // Leaving the conversation means it is no longer being watched.
          try {
            post(BASES[0], { sessionId: '', focused: false, visible: false })
          } catch {
            // Nothing to clean up.
          }
        }
      }, [sessionId])

      return null
    }

    // ---------------------------------------------------------------------
    // The two bells in the composer tool row
    // ---------------------------------------------------------------------
    //
    // Per-conversation, because the question "not this one" is asked while the
    // task is running and the composer is the only place the user is already
    // looking. The left bell drops the chime, the right one drops the popup
    // itself; both are remembered by the host for this session id.

    function startSessionBell(ctx) {
      if (!React || !ctx.slots || typeof ctx.slots.inject !== 'function') return
      try {
        ctx.slots.inject('conversation.input.left', function () {
          return ctx.slots.register({
            name: 'conversation.input.left',
            id: 'session-toast-bell',
            order: 31,
            label: function () { return prefersChinese() ? ZH.bellLabel : EN.bellLabel },
          }, SessionBells)
        })
      } catch (error) {
        console.warn('[session-toast] composer bells not registered', error)
      }
    }

    /** Read or flip the per-session switches; a failure leaves the bells alone. */
    async function readSessionMute(sessionId) {
      for (const base of BASES) {
        try {
          const response = await fetch(base + '/session-mute?session=' + encodeURIComponent(sessionId), {
            headers: { accept: 'application/json' },
            cache: 'no-store',
          })
          if (!response.ok) continue
          const body = await response.json()
          if (body && typeof body === 'object') return body
        } catch {
          // Try the next path.
        }
      }
      return null
    }

    async function writeSessionMute(sessionId, patch) {
      for (const base of BASES) {
        try {
          const response = await fetch(base + '/session-mute', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify(Object.assign({ sessionId: sessionId }, patch)),
          })
          if (!response.ok) continue
          const body = await response.json()
          if (body && typeof body === 'object') return body
        } catch {
          // Try the next path.
        }
      }
      return null
    }

    function SessionBells(props) {
      usePageLanguage()
      var sessionId = props && props.sessionId ? String(props.sessionId) : ''
      var loaded = React.useState({ sound: true, toast: true })
      var state = loaded[0]
      var setState = loaded[1]

      React.useEffect(function () {
        if (!sessionId) return undefined
        var alive = true
        readSessionMute(sessionId).then(function (body) {
          if (!alive || !body) return
          setState({ sound: body.sound !== false, toast: body.toast !== false })
        })
        return function () {
          alive = false
        }
      }, [sessionId])

      function flip(key) {
        if (!sessionId) return
        var next = Object.assign({}, state)
        next[key] = !state[key]
        setState(next)
        writeSessionMute(sessionId, next).then(function (body) {
          if (body) setState({ sound: body.sound !== false, toast: body.toast !== false })
        })
      }

      if (!sessionId) return null
      return h('div', { style: styleBellGroup },
        bellButton({
          key: 'sound',
          label: state.sound ? COPY.bellSoundOn : COPY.bellSoundOff,
          on: state.sound,
          onClick: function () { flip('sound') },
          quiet: !state.sound,
          kind: 'sound',
        }),
        bellButton({
          key: 'toast',
          label: state.toast ? COPY.bellToastOn : COPY.bellToastOff,
          on: state.toast,
          onClick: function () { flip('toast') },
          quiet: !state.toast,
          kind: 'toast',
        }),
      )
    }

    /** A bell at the composer's icon size; a slash through it when it is off. */
    function bellButton(options) {
      var size = 15
      // Glyph and the "off" slash share one svg so the slash is always drawn on
      // the icon itself, inside the glyph's own bounds — a second overlay svg
      // spanning the whole button reads as a stray line next to the icon.
      var slash = options.quiet
        ? h('path', {
          d: 'M4.6 11.4 11.4 4.6',
          stroke: 'currentColor',
          strokeWidth: 1.5,
          strokeLinecap: 'round',
        })
        : null
      return h('button', {
        type: 'button',
        title: options.label,
        'aria-label': options.label,
        'aria-pressed': options.on,
        onClick: options.onClick,
        style: styleBellButton,
      },
        h('svg', {
          width: size,
          height: size,
          viewBox: '0 0 16 16',
          fill: 'none',
          'aria-hidden': 'true',
          focusable: 'false',
          style: { opacity: options.on ? 1 : 0.5, display: 'block' },
        },
          // The body second button is drawn as a notification card so the two
          // bells are told apart at a glance: chime left, popup right.
          options.kind === 'toast'
            ? h('rect', {
              x: '1.8',
              y: '3.2',
              width: '12.4',
              height: '8.2',
              rx: '2',
              stroke: 'currentColor',
              strokeWidth: 1.3,
            })
            : h('path', {
              d: 'M8 2.6a3.9 3.9 0 0 0-3.9 3.9v2.3c0 .8-.3 1.5-.8 2.1l-.6.7h10.6l-.6-.7c-.5-.6-.8-1.3-.8-2.1V6.5A3.9 3.9 0 0 0 8 2.6Z',
              stroke: 'currentColor',
              strokeWidth: 1.3,
              strokeLinejoin: 'round',
            }),
          options.kind === 'sound'
            ? h('path', {
              d: 'M6.5 12.2h3a1.5 1.5 0 0 1-3 0Z',
              fill: 'currentColor',
            })
            : h('path', {
              d: 'M4.6 5.6h6.8M8 5.9v3.9M6.3 13.4l3.4-2.6',
              stroke: 'currentColor',
              strokeWidth: 1.2,
              strokeLinecap: 'round',
            }),
          slash,
        ),
      )
    }

    // ---------------------------------------------------------------------
    // Click a toast -> open that session
    // ---------------------------------------------------------------------
    //
    // `uiWorkspace.openSession()` is a synchronous one-shot: it calls
    // `sessions.retain(target, { source: 'mainView' })` and throws
    // `sessions.retain: unknown session <id>` when the target is not in the
    // conversation list the page has loaded yet. That list arrives over the
    // websocket, so right after the window comes forward from a click it can
    // still be loading, or the clicked session may sit in another workspace
    // whose group is collapsed. A single call therefore either switched
    // nothing or landed on whatever was selected before. Retrying over a
    // couple of seconds covers the load window; the caller only acks success
    // once a call stopped throwing.

    var OPEN_RETRY_MS = 250
    var OPEN_GIVE_UP_MS = 6000

    function unknownSession(error) {
      var text = String((error && error.message) || error || '')
      return text.indexOf('unknown session') !== -1
    }

    /**
     * Wait for the session list to change, or for `ms` to pass. `openSession`
     * only knows sessions already in the page's list, so waking on the list
     * update beats waiting out the retry timer after a reload.
     */
    function waitForSessionList(ctx, ms) {
      return new Promise(function (resolve) {
        var done = false
        var timer = null
        var off = null
        function finish() {
          if (done) return
          done = true
          clearTimeout(timer)
          if (typeof off === 'function') {
            try { off() } catch {}
          }
          resolve()
        }
        try {
          var sessions = (ctx && ctx.sessions) || (ctx && ctx.get ? ctx.get('sessions') : undefined)
          var list = sessions && sessions.list
          if (list && typeof list.subscribe === 'function') off = list.subscribe(finish)
        } catch {
          // The timer below still works as a retry clock.
        }
        timer = setTimeout(finish, Math.max(1, ms))
      })
    }

    async function openSessionWithRetry(ctx, sessionId) {
      // Soft read: the service is no longer a hard inject (a missing one used to
      // freeze the whole page half), so it can genuinely be absent.
      var workspace = ctx.get ? ctx.get('uiWorkspace') : ctx.uiWorkspace
      if (!workspace || typeof workspace.openSession !== 'function') {
        return { ok: false, error: 'uiWorkspace is not available' }
      }
      var deadline = Date.now() + OPEN_GIVE_UP_MS
      var lastError
      while (Date.now() < deadline) {
        try {
          await workspace.openSession(sessionId)
          // `openSession` returns nothing even when it did nothing useful, so
          // ask the session service whether the workspace really holds this
          // session as its main view. Without this check a half-applied switch
          // looked like success and the window stayed on the previous session.
          if (mainViewHolds(ctx, sessionId) === false) {
            lastError = new Error('the workspace did not switch')
          } else {
            return { ok: true }
          }
        } catch (error) {
          lastError = error
          // Anything except "the page does not know this session yet" is a real
          // failure and retrying would only delay the same answer.
          if (!unknownSession(error)) break
        }
        await waitForSessionList(ctx, OPEN_RETRY_MS)
      }
      return { ok: false, error: String((lastError && lastError.message) || lastError || 'open failed') }
    }

    /**
     * Is this session the workspace's main view right now? Returns `undefined`
     * when the answer cannot be read, so an unknown API never blocks a click.
     */
    function mainViewHolds(ctx, sessionId) {
      try {
        if (!ctx.sessions || typeof ctx.sessions.retainInfo !== 'function') return undefined
        var info = ctx.sessions.retainInfo(sessionId)
        if (!info) return undefined
        // `retainInfo()` hands back the retention observer itself
        // (`{ getSnapshot, subscribe }`); older shapes wrapped it in `.source`.
        var observer = typeof info.getSnapshot === 'function' ? info : info.source
        var snapshot = typeof observer?.getSnapshot === 'function'
          ? observer.getSnapshot()
          : (info.published && typeof info.published === 'object' ? info.published : undefined)
        // A missing shape is not evidence that the switch failed: report it as
        // unknown so the click still counts as done. Only a snapshot that says
        // "this session holds no main view" is a real miss.
        if (!snapshot || typeof snapshot !== 'object' || !snapshot.retainedBy) return undefined
        return Number(snapshot.retainedBy.mainView || 0) > 0
      } catch {
        return undefined
      }
    }

    function startClickWatcher(ctx) {
      withServices(ctx, ['uiSession', 'uiSession.sessionStatus', 'uiWorkspace', 'sessions'], function (scope) {
        startClickWatcherOn(scope)
      })
    }

    function startClickWatcherOn(ctx) {
      var stopped = false
      var timer
      // The host keeps a click alive until some page has actually opened the
      // session; this remembers how far this page has got so it is not handed
      // the same click again.
      var clickCursor = 0

      async function poll(base, since, options) {
        var opts = options || {}
        const cursor = typeof since === 'number' ? since : clickCursor
        const wait = typeof opts.wait === 'number' ? opts.wait : PENDING_WAIT_MS
        const url = base + '/pending?wait=' + wait + '&since=' + cursor +
          '&id=' + encodeURIComponent(PAGE_ID) +
          '&focused=' + (windowFocused() ? '1' : '0') +
          (opts.settle ? '&settle=1' : '')
        const request = {
          method: 'GET',
          headers: { accept: 'application/json' },
          cache: 'no-store',
        }
        if (opts.signal) request.signal = opts.signal
        const response = await fetch(url, request)
        if (!response.ok) return undefined
        const body = await response.json()
        if (!body || typeof body !== 'object') {
          return { settled: false, focusedOthers: 0 }
        }
        const click = Number(body.click || 0)
        if (opts.track !== false && click > clickCursor) clickCursor = click
        const others = Number(body.focusedOthers || 0)
        if (body.action && body.call) {
          return {
            action: String(body.action),
            call: String(body.call),
            index: Number(body.index || 0),
            step: Number(body.step || 0),
            click: click,
            focusedOthers: others,
          }
        }
        if (typeof body.sessionId === 'string') {
          return { sessionId: body.sessionId, click: click, focusedOthers: others }
        }
        return { settled: body.settled === true, focusedOthers: others }
      }

      async function takePending(since) {
        for (const base of BASES) {
          try {
            const pending = await poll(base, since)
            if (pending !== undefined) return Object.assign({ base }, pending)
          } catch {
            // Try the next path.
          }
        }
        return undefined
      }

      function ack(base, payload) {
        try {
          fetch(base + '/ack', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify(payload),
            keepalive: true,
          }).catch(function () {})
        } catch {
          // Diagnostics only; never let them break the page.
        }
      }

      async function decide(base, call, action) {
        var answered = false
        var sessionId = ''
        var toolName = ''
        var reason = ''
        try {
          var pending = findApproval(ctx, call)
          if (pending) {
            sessionId = String(pending.sessionId || '')
            toolName = String(pending.toolName || '')
            reason = String(pending.reason || '')
            await pending.answer(action === 'deny' ? 'rejected' : 'allowed-once')
            answered = true
            if (action === 'allow-session' && sessionId) {
              sessionGrants[sessionId] = sessionGrants[sessionId] || {}
              sessionGrants[sessionId][grantKey(toolName, reason)] = true
            }
          }
        } catch (error) {
          console.warn('[session-toast] answering from the notification failed', error)
        }
        try {
          const response = await fetch(base + '/decide', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify({ call: call, action: action, sessionId: sessionId, toolName: toolName, reason: reason }),
            keepalive: true,
          })
          let applied = answered
          try {
            const body = await response.json()
            applied = applied || !!(body && body.ok)
          } catch {
            // Keep whatever the in-page answer told us.
          }
          ack(base, { action: action, call: call, ok: applied })
        } catch (error) {
          ack(base, { action: action, call: call, ok: answered })
          console.warn('[session-toast] approval answer failed', error)
        }
      }

      // A click handed to a page that is in the background would switch the
      // conversation somewhere the user is not looking — that is the "it jumped
      // to another conversation" report. Give a focused window a moment to take
      // it first, but only when the host says another focused page is actually
      // waiting on this click: a single minimized window has nobody to wait for
      // and switches at once. The wait is event driven (the host answers the
      // moment the click is settled, and regaining focus ends it too), so no
      // throttled timer can stretch it while the page is hidden.
      var FOCUS_GRACE_MS = 1200

      function windowFocused() {
        try {
          return typeof document.hasFocus !== 'function' || document.hasFocus()
        } catch {
          return true
        }
      }

      function waitForFocus(ms) {
        return new Promise(function (resolve) {
          if (windowFocused()) {
            resolve(true)
            return
          }
          var done = false
          var timer = null
          function finish(focused) {
            if (done) return
            done = true
            clearTimeout(timer)
            if (typeof window.removeEventListener === 'function') window.removeEventListener('focus', onEvent)
            if (typeof document.removeEventListener === 'function') document.removeEventListener('visibilitychange', onEvent)
            resolve(focused)
          }
          function onEvent() {
            if (windowFocused()) finish(true)
          }
          timer = setTimeout(function () { finish(false) }, Math.max(1, ms))
          if (typeof window.addEventListener === 'function') window.addEventListener('focus', onEvent)
          if (typeof document.addEventListener === 'function') document.addEventListener('visibilitychange', onEvent)
        })
      }

      async function waitForFocusedWindow(base, click) {
        // Ask about this exact click (`since = click`): the host answers
        // `settled: true` the moment another page acknowledges it, and holds
        // the request until the grace deadline otherwise.
        var cursor = Number.isFinite(click) && click > 0 ? click : 0
        var deadline = Date.now() + FOCUS_GRACE_MS
        while (Date.now() < deadline && !stopped) {
          if (windowFocused()) return false
          var left = deadline - Date.now()
          if (left <= 0) break
          var controller = typeof AbortController === 'function' ? new AbortController() : null
          var request = poll(base, cursor, {
            settle: true,
            track: false,
            wait: left,
            signal: controller ? controller.signal : undefined,
          }).then(function (pending) { return { pending: pending } }, function () { return {} })
          var focus = waitForFocus(left).then(function (focused) { return { focused: focused } })
          var result = await Promise.race([request, focus])
          if (result.focused) {
            if (controller) controller.abort()
            return false
          }
          if (result.pending && result.pending.settled) return true
          if (result.pending && result.pending.sessionId) return false
        }
        return false
      }

      function scheduleTick() {
        Promise.resolve().then(tick)
      }

      function wake() {
        if (stopped) return
        clearTimeout(timer)
        if (!inFlight) scheduleTick()
      }

      var inFlight = false

      async function tick() {
        if (stopped || inFlight) return
        inFlight = true
        var started = Date.now()
        var handled = false
        try {
          const hit = await takePending()
          if (hit && hit.action === 'answer' && hit.call && !stopped) {
            handled = true
            const outcome = await answerFromToast(ctx, hit.base, hit.call, hit.index, hit.step)
            const report = { call: hit.call, action: 'answer', ok: outcome.ok }
            if (!outcome.ok && outcome.error) report.error = outcome.error
            ack(hit.base, report)
          } else if (hit && hit.action && hit.call && !stopped) {
            handled = true
            await decide(hit.base, hit.call, hit.action)
          } else if (hit && hit.sessionId && !stopped) {
            // Not being on screen is the condition that matters, not whether the
            // host managed to number the click.
            var background = !windowFocused()
            var others = Number(hit.focusedOthers || 0)
            if (background && others > 0 && await waitForFocusedWindow(hit.base, hit.click)) {
              handled = true
            } else if (!stopped) {
              handled = true
              var opened = await openSessionWithRetry(ctx, hit.sessionId)
              if (opened.ok) ack(hit.base, { sessionId: hit.sessionId, ok: true })
              else {
                ack(hit.base, { sessionId: hit.sessionId, ok: false, error: opened.error })
                console.warn('[session-toast] openSession failed', opened.error)
              }
            }
          }
        } catch {
          // The host may be restarting; the next tick retries.
        } finally {
          inFlight = false
        }
        if (stopped) return
        // A served long poll comes back at its deadline, so chaining the next
        // one through a microtask keeps a request always outstanding — a hidden
        // page cannot be left waiting for a throttled timer (~1 s, and up to a
        // minute after a few minutes hidden). A fast empty answer (an older
        // host, or one that is restarting) still needs a real timer backoff.
        var elapsed = Date.now() - started
        if (handled || elapsed > PENDING_RETRY_MS) scheduleTick()
        else timer = setTimeout(tick, PENDING_RETRY_MS)
      }

      if (typeof window.addEventListener === 'function') {
        window.addEventListener('focus', wake)
        if (typeof document.addEventListener === 'function') document.addEventListener('visibilitychange', wake)
      }
      ctx.effect(() => () => {
        stopped = true
        clearTimeout(timer)
        if (typeof window.removeEventListener === 'function') window.removeEventListener('focus', wake)
        if (typeof document.removeEventListener === 'function') document.removeEventListener('visibilitychange', wake)
      })

      void tick()
    }

    // ---------------------------------------------------------------------
    // macOS: show the notification here, where the app owns it
    // ---------------------------------------------------------------------
    //
    // There is no way for a plain process on macOS to post a notification that
    // belongs to the app, so the host parks each notice in a queue and this half
    // claims it: a real notification, with a click that opens the conversation
    // and a sound played at the requested volume. When no page claims in time the
    // host posts it through osascript instead.

    function isMacBrowser() {
      try {
        return /Mac/i.test(String(navigator.platform || '') + ' ' + String(navigator.userAgent || ''))
      } catch {
        return false
      }
    }

    function startMacNotifier(ctx) {
      if (!isMacBrowser()) return
      if (typeof Notification !== 'function') {
        console.warn('[session-toast] this window cannot show notifications')
        return
      }
      if (typeof Notification.requestPermission === 'function') {
        try {
          Notification.requestPermission().catch(function () {})
        } catch {
          // Older Safari-style signatures take a callback; ignoring is fine.
        }
      }

      var stopped = false
      var timer
      var cursor = 0
      var base = BASES[0]

      async function claim(id) {
        var response = await fetch(base + '/inbox/claim', {
          method: 'POST',
          headers: { 'content-type': 'application/json' },
          body: JSON.stringify({ id: id }),
          keepalive: true,
        })
        if (!response.ok) return null
        var body = await response.json()
        return body && body.item ? body.item : null
      }

      function play(base, item) {
        if (!item.sound || item.sound === 'silent' || !(item.volume > 0)) return
        try {
          var audio = new Audio(base + '/sound?name=' + encodeURIComponent(item.sound))
          audio.volume = Math.max(0, Math.min(1, Number(item.volume) / 100))
          var started = audio.play()
          if (started && typeof started.catch === 'function') started.catch(function () {})
        } catch (error) {
          console.warn('[session-toast] sound failed', error)
        }
      }

      function show(base, item) {
        var lines = Array.isArray(item.lines) ? item.lines : []
        var body = lines.slice(1).filter(function (line) { return line }).join(' · ')
        var notification
        try {
          notification = new Notification(String(lines[0] || 'DeepSeek Harness'), {
            body: body,
            silent: true,
            tag: String(item.sessionId || 'dsh-session-toast'),
          })
        } catch (error) {
          console.warn('[session-toast] notification failed', error)
          return
        }
        notification.onclick = function () {
          try {
            window.focus()
          } catch {
            // Focus is advisory.
          }
          if (item.clickToOpen && item.sessionId) {
            withServices(ctx, ['uiWorkspace', 'sessions'], function (scope) {
              Promise.resolve()
                .then(function () { return openSessionWithRetry(scope, item.sessionId) })
                .then(function (outcome) {
                  if (!outcome.ok) console.warn('[session-toast] openSession failed', outcome.error)
                })
                .catch(function (error) { console.warn('[session-toast] openSession failed', error) })
            })
          }
          try {
            notification.close()
          } catch {
            // Already gone.
          }
        }
        play(base, item)
      }

      async function tick() {
        try {
          var response = await fetch(base + '/inbox?since=' + cursor, {
            headers: { accept: 'application/json' },
            cache: 'no-store',
          })
          if (response.ok) {
            var listing = await response.json()
            if (listing && Array.isArray(listing.items)) {
              for (var i = 0; i < listing.items.length && !stopped; i++) {
                var queued = listing.items[i]
                // Claim first so the host does not also post it via osascript.
                var item = await claim(queued.id)
                if (item) show(base, item)
                cursor = Math.max(cursor, Number(queued.id) || 0)
              }
            }
          }
        } catch {
          // The host may be restarting; the next tick retries.
        }
        if (!stopped) timer = setTimeout(tick, INTERVAL_MS)
      }

      ctx.effect(() => () => {
        stopped = true
        clearTimeout(timer)
      })

      void tick()
    }

    // ---------------------------------------------------------------------
    // Settings panel on the plugin page
    // ---------------------------------------------------------------------

    function registerSettings(ctx) {
      if (!React || !ctx.slots || typeof ctx.slots.inject !== 'function') return
      // The full page, with the intro copy, lives on the plugin's own page.
      try {
        ctx.slots.inject('plugins.bundle.config', function () {
          return ctx.slots.register({
            name: 'plugins.bundle.config',
            key: BUNDLE,
            id: 'session-toast-settings',
            order: 10,
          }, SettingsPanel)
        })
      } catch (error) {
        console.warn('[session-toast] settings panel not registered', error)
      }
      // The settings dialog gets the same controls, minus the long description.
      try {
        ctx.slots.inject('settings.section', function () {
          return ctx.slots.register({
            name: 'settings.section',
            id: 'session-toast',
            order: 90,
            label: function () {
              // Read the live locale on every call: the settings shell redraws
              // its rows (and calls this) on a locale change, possibly before
              // this plugin's own subscription has refreshed COPY.
              return prefersChinese() ? ZH.nav : EN.nav
            },
          }, SettingsSection)
        })
      } catch (error) {
        console.warn('[session-toast] settings section not registered', error)
      }
      // The settings nav draws one icon per section id; without this it falls
      // back to a generic gear. The id must match the section registered above.
      try {
        ctx.slots.inject('settings.section.icon', function () {
          return ctx.slots.register({
            name: 'settings.section.icon',
            id: 'session-toast',
            order: 90,
          }, NavBell)
        })
      } catch (error) {
        console.warn('[session-toast] settings icon not registered', error)
      }
    }

    /** The bell beside the settings nav row, drawn at the icon size the nav asks for. */
    function NavBell(props) {
      const size = (props && props.size) || 16
      return React.createElement(
        'svg',
        {
          width: size,
          height: size,
          viewBox: '0 0 16 16',
          fill: 'none',
          'aria-hidden': 'true',
          focusable: 'false',
        },
        React.createElement('path', {
          d: 'M8 2.6a3.9 3.9 0 0 0-3.9 3.9v2.3c0 .8-.3 1.5-.8 2.1l-.6.7h10.6l-.6-.7c-.5-.6-.8-1.3-.8-2.1V6.5A3.9 3.9 0 0 0 8 2.6Z',
          stroke: 'currentColor',
          strokeWidth: 1.3,
          strokeLinejoin: 'round',
        }),
        React.createElement('path', {
          d: 'M8 1.3v1.1',
          stroke: 'currentColor',
          strokeWidth: 1.3,
          strokeLinecap: 'round',
        }),
        React.createElement('path', {
          d: 'M6.5 12.2h3a1.5 1.5 0 0 1-3 0Z',
          fill: 'currentColor',
        }),
      )
    }

    /** One settings row on the settings page: a heading, a hint, then the switches. */
    function SettingsSection() {
      // Follow the language the app settles on instead of the one it booted with.
      usePageLanguage()
      return React.createElement(
        'section',
        { style: { display: 'flex', flexDirection: 'column', gap: 14, paddingBottom: 24 } },
        React.createElement(
          'header',
          { style: { display: 'flex', flexDirection: 'column', gap: 4 } },
          React.createElement(
            'h2',
            { style: { margin: 0, fontSize: 18, fontWeight: 600 } },
            COPY.sectionTitle,
          ),
          React.createElement(
            'p',
            { style: { margin: 0, fontSize: 13, lineHeight: 1.6, opacity: 0.7 } },
            COPY.sectionHint,
          ),
        ),
        React.createElement(SettingsPanel),
      )
    }

    async function request(method, body) {
      for (const base of BASES) {
        try {
          const response = await fetch(base + '/settings', {
            method: method,
            headers: body ? { 'content-type': 'application/json' } : { accept: 'application/json' },
            body: body ? JSON.stringify(body) : undefined,
            cache: 'no-store',
          })
          if (!response.ok) continue
          return await response.json()
        } catch {
          // Try the next path.
        }
      }
      throw new Error('settings route unavailable')
    }

    function preview(sound) {
      for (const base of BASES) {
        try {
          fetch(base + '/preview', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify({ sound: sound }),
          }).catch(function () {})
          return
        } catch {
          // Fall through to the next path.
        }
      }
    }

    /** Ask the host for a native audio-file picker; resolves to '' when cancelled. */
    async function pickFile() {
      for (const base of BASES) {
        try {
          const response = await fetch(base + '/pick', { method: 'POST', cache: 'no-store' })
          if (!response.ok) continue
          const body = await response.json()
          return body && body.path ? String(body.path) : ''
        } catch {
          // Try the next path.
        }
      }
      throw new Error('pick route unavailable')
    }

    function shortPath(path) {
      var text = String(path || '')
      var parts = text.split(/[\\/]/).filter(Boolean)
      return parts.length > 2 ? '…\\' + parts.slice(-2).join('\\') : text
    }

    function SettingsPanel() {
      // Same reason as the section above: the panel is mounted before DSH has
      // necessarily switched to the stored language.
      usePageLanguage()
      var store = React.useState(null)
      var snapshot = store[0]
      var setSnapshot = store[1]
      var statusStore = React.useState('loading')
      var status = statusStore[0]
      var setStatus = statusStore[1]
      var draftStore = React.useState({ name: '', path: '' })
      var draft = draftStore[0]
      var setDraft = draftStore[1]

      React.useEffect(function () {
        var alive = true
        request('GET')
          .then(function (body) {
            if (!alive || !body) return
            setSnapshot(body)
            setStatus('ready')
          })
          .catch(function () {
            if (alive) setStatus('failed')
          })
        return function () {
          alive = false
        }
      }, [])

      function save(patch) {
        if (!snapshot) return
        // Optimistic: the switch must move under the pointer. A rejected write
        // is rolled back below.
        var previous = snapshot.values
        var next = Object.assign({}, previous, patch)
        setSnapshot(Object.assign({}, snapshot, { values: next }))
        setStatus('saving')
        request('POST', patch)
          .then(function (body) {
            setSnapshot(body)
            setStatus('saved')
          })
          .catch(function () {
            setSnapshot(Object.assign({}, snapshot, { values: previous }))
            setStatus('failed')
          })
      }

      if (!snapshot) {
        return h('div', { style: styleNote }, COPY.loading)
      }

      var values = snapshot.values || {}
      var sounds = (snapshot.sounds && snapshot.sounds.length ? snapshot.sounds : ['default', 'reminder', 'silent'])
      var custom = values.customSounds && typeof values.customSounds === 'object' ? values.customSounds : {}
      // The taskbar blink is a Windows-only trick (user32 FlashWindowEx); on a Mac
      // browser the switch is shown disabled with a note instead of silently doing nothing.
      var macBrowser = isMacBrowser()

      function writeCustom(next) {
        save({ customSounds: next })
      }

      function addCustom() {
        var name = String(draft.name || '').trim()
        var path = String(draft.path || '').trim()
        if (!name || !path) {
          setStatus('failed')
          return
        }
        var next = Object.assign({}, custom)
        next[name] = path
        setDraft({ name: '', path: '' })
        writeCustom(next)
      }

      function removeCustom(name) {
        var next = Object.assign({}, custom)
        delete next[name]
        writeCustom(next)
      }

      function browse() {
        pickFile()
          .then(function (file) {
            if (!file) return
            var base = String(file).split(/[\\/]/).pop().replace(/\.(wav|mp3)$/i, '')
            setDraft({ name: draft.name || base, path: file })
          })
          .catch(function () {
            setStatus('failed')
          })
      }

      return h('div', { style: styleRoot },
        h('div', { style: styleHeading }, COPY.notify),
        row(COPY.turn, COPY.turnHint, Toggle({
          checked: values.notifyTurn !== false,
          onChange: function (next) { save({ notifyTurn: next }) },
        })),
        row(COPY.question, COPY.questionHint, Toggle({
          checked: values.notifyQuestions !== false,
          onChange: function (next) { save({ notifyQuestions: next }) },
        })),
        row(COPY.approval, COPY.approvalHint, Toggle({
          checked: values.notifyApprovals !== false,
          onChange: function (next) { save({ notifyApprovals: next }) },
        })),
        row(COPY.flash, macBrowser ? COPY.flashHintMac : COPY.flashHint, Toggle({
          checked: values.flashTaskbar !== false,
          disabled: macBrowser,
          onChange: function (next) { save({ flashTaskbar: next }) },
        })),
        row(COPY.duration, COPY.durationHint, durationPicker(
          values.toastSeconds,
          function (next) { save({ toastSeconds: next }) },
        )),

        h('div', { style: styleHeading }, COPY.behavior),
        row(COPY.reply, macBrowser ? COPY.replyHintMac : COPY.replyHint, Toggle({
          checked: values.replyInToast !== false,
          disabled: macBrowser,
          onChange: function (next) { save({ replyInToast: next }) },
        })),
        row(COPY.click, COPY.clickHint, Toggle({
          checked: values.clickToOpen !== false,
          onChange: function (next) { save({ clickToOpen: next }) },
        })),
        row(COPY.trayHover, macBrowser ? COPY.trayHoverHintMac : COPY.trayHoverHint, Toggle({
          checked: values.trayHover !== false,
          disabled: macBrowser,
          onChange: function (next) { save({ trayHover: next }) },
        })),
        row(COPY.focus, COPY.focusHint, Toggle({
          checked: values.respectFocus !== false,
          onChange: function (next) { save({ respectFocus: next }) },
        })),
        row(COPY.goal, COPY.goalHint, Toggle({
          checked: values.suppressWhileGoal !== false,
          onChange: function (next) { save({ suppressWhileGoal: next }) },
        })),

        h('div', { style: styleHeading }, COPY.sound),
        row(COPY.soundComplete, COPY.soundHint, soundPicker(
          values.soundComplete,
          sounds,
          function (value) { save({ soundComplete: value }) },
        )),
        row(COPY.soundQuestion, COPY.soundHint, soundPicker(
          values.soundQuestion,
          sounds,
          function (value) { save({ soundQuestion: value }) },
        )),
        row(COPY.soundApproval, COPY.soundHint, soundPicker(
          values.soundApproval,
          sounds,
          function (value) { save({ soundApproval: value }) },
        )),

        h('div', { style: styleHeading }, COPY.customSounds),
        Object.keys(custom).map(function (name) {
          return row(name, shortPath(custom[name]), h('div', { style: styleCluster },
            h('button', {
              type: 'button',
              style: styleGhost,
              onClick: function () { preview('custom:' + name) },
            }, COPY.preview),
            h('button', {
              type: 'button',
              style: styleGhost,
              onClick: function () { removeCustom(name) },
            }, COPY.remove),
          ))
        }),
        row(COPY.addCustom, COPY.addCustomHint, h('div', { style: styleCluster },
          h('input', {
            value: draft.name,
            placeholder: COPY.soundName,
            onChange: function (event) { setDraft({ name: event.target.value, path: draft.path }) },
            style: styleInput,
          }),
          h('button', { type: 'button', style: styleGhost, onClick: browse }, COPY.browse),
          h('button', {
            type: 'button',
            style: styleGhost,
            disabled: !draft.name || !draft.path,
            onClick: addCustom,
          }, COPY.add),
        )),
        draft.path ? h('div', { style: styleNote }, draft.path) : null,

        h('div', { style: styleHeading }, COPY.volume),
        row(COPY.kindTurn, COPY.volumeHint, volumeSlider(values.volumeComplete, function (next) { save({ volumeComplete: next }) })),
        row(COPY.kindQuestion, COPY.volumeHint, volumeSlider(values.volumeQuestion, function (next) { save({ volumeQuestion: next }) })),
        row(COPY.kindApproval, COPY.volumeHint, volumeSlider(values.volumeApproval, function (next) { save({ volumeApproval: next }) })),

        h('div', { style: styleHeading }, COPY.quietTitle),
        quietNow(values).length > 0
          ? h('div', { style: styleQuietNow }, COPY.quietActive(quietNow(values).join(COPY.listJoin)))
          : null,
        row(COPY.kindTurn, COPY.quietHint, quietWindow(values.quietComplete, function (next) { save({ quietComplete: next }) })),
        row(COPY.kindQuestion, COPY.quietHint, quietWindow(values.quietQuestion, function (next) { save({ quietQuestion: next }) })),
        row(COPY.kindApproval, COPY.quietHint, quietWindow(values.quietApproval, function (next) { save({ quietApproval: next }) })),

        status === 'failed'
          ? h('div', { style: styleError }, COPY.failed)
          : h('div', { style: styleNote },
            status === 'saving' ? COPY.saving : status === 'saved' ? COPY.saved : COPY.auto),
      )
    }

    function soundPicker(value, sounds, onChange) {
      var current = typeof value === 'string' ? value : 'default'
      return h('div', { style: styleCluster },
        h('select', {
          value: current,
          onChange: function (event) { onChange(event.target.value) },
          style: styleSelect,
        }, sounds.map(function (id) {
          return h('option', { key: id, value: id }, labelFor(id))
        })),
        h('button', {
          type: 'button',
          onClick: function () { preview(current) },
          style: styleGhost,
        }, COPY.preview),
      )
    }

    // Any whole second from 5 to 25, typed by hand. Windows reads the session
    // message duration for plain notices; the host lends it around Show().
    function durationPicker(value, onChange) {
      var current = Number(value)
      if (!isFinite(current) || current <= 0) current = TOAST_SECONDS_DEFAULT
      current = Math.max(TOAST_SECONDS_MIN, Math.min(TOAST_SECONDS_MAX, Math.round(current)))
      return h('div', { style: styleCluster },
        h('input', {
          type: 'number',
          min: TOAST_SECONDS_MIN,
          max: TOAST_SECONDS_MAX,
          step: 1,
          defaultValue: String(current),
          style: styleSeconds,
          'aria-label': COPY.duration,
          title: COPY.durationHint,
          onBlur: function (event) { commit(event.target.value) },
          onKeyDown: function (event) {
            if (event.key === 'Enter') commit(event.target.value)
          },
        }),
        h('span', { style: styleMeter }, COPY.durationUnit),
      )

      function commit(raw) {
        var next = Math.round(Number(raw))
        if (!isFinite(next)) next = TOAST_SECONDS_DEFAULT
        next = Math.max(TOAST_SECONDS_MIN, Math.min(TOAST_SECONDS_MAX, next))
        if (next === current) return
        onChange(next)
      }
    }

    function volumeSlider(value, onChange) {
      var current = typeof value === 'number' ? value : 100
      return h('div', { style: styleCluster },
        h('input', {
          type: 'range',
          min: 0,
          max: 100,
          step: 5,
          value: current,
          style: styleRange,
          'aria-label': COPY.volume,
          onChange: function (event) { onChange(Number(event.target.value)) },
        }),
        h('span', { style: styleMeter }, current + '%'),
      )
    }

    // A quiet window is one switch plus two time pickers. The switch writes the
    // default window, so turning it on works without touching the pickers.
    function quietWindow(value, onChange) {
      var text = typeof value === 'string' ? value.trim() : ''
      var match = /^([01]?\d|2[0-3]):([0-5]\d)-([01]?\d|2[0-3]):([0-5]\d)$/.exec(text)
      var enabled = match !== null
      var from = enabled ? padHour(match[1]) + ':' + match[2] : QUIET_DEFAULT_FROM
      var to = enabled ? padHour(match[3]) + ':' + match[4] : QUIET_DEFAULT_TO
      // The switch keeps the same column in every row: the pickers sit in the
      // flexible middle and the switch is pushed to the right edge.
      return h('div', { style: styleQuietRow },
        enabled
          ? h('div', { style: styleCluster },
            timePicker(from, function (next) { onChange(next + '-' + to) }),
            h('span', { style: styleMeter }, '→'),
            timePicker(to, function (next) { onChange(from + '-' + next) }),
          )
          : null,
        h('div', { style: styleQuietSwitch },
          Toggle({
            checked: enabled,
            ariaLabel: COPY.quietTitle,
            onChange: function (next) { onChange(next ? QUIET_DEFAULT_FROM + '-' + QUIET_DEFAULT_TO : '') },
          }),
        ),
      )
    }

    function padHour(hour) {
      var text = String(hour)
      return text.length === 1 ? '0' + text : text
    }

    /** Minutes since midnight for "HH:MM", or -1 when the text is not a time. */
    function clockMinutes(text) {
      var match = /^([01]?\d|2[0-3]):([0-5]\d)$/.exec(String(text || '').trim())
      if (!match) return -1
      return Number(match[1]) * 60 + Number(match[2])
    }

    /**
     * Is this window running right now? `from === to` means the switch is off,
     * and `from > to` wraps past midnight (22:00 → 08:00).
     */
    function windowRunningNow(range) {
      var parts = String(range || '').split('-')
      if (parts.length !== 2) return false
      var from = clockMinutes(parts[0])
      var to = clockMinutes(parts[1])
      if (from < 0 || to < 0 || from === to) return false
      var now = new Date()
      var minutes = now.getHours() * 60 + now.getMinutes()
      return from < to ? minutes >= from && minutes < to : minutes >= from || minutes < to
    }

    /** The kinds whose quiet window covers this minute, for the note in the panel. */
    function quietNow(values) {
      var kinds = [
        { range: values.quietComplete, label: COPY.kindTurn },
        { range: values.quietQuestion, label: COPY.kindQuestion },
        { range: values.quietApproval, label: COPY.kindApproval },
      ]
      var running = []
      for (var i = 0; i < kinds.length; i += 1) {
        if (windowRunningNow(kinds[i].range)) running.push(kinds[i].label + ' ' + kinds[i].range.replace('-', '–'))
      }
      return running
    }

    function timePicker(value, onChange) {
      return h('select', {
        value: value,
        title: COPY.quietHint,
        style: styleTime,
        onChange: function (event) { onChange(event.target.value) },
      }, TIME_OPTIONS.map(function (slot) {
        return h('option', { key: slot, value: slot }, slot)
      }))
    }

    function labelFor(id) {
      if (String(id).indexOf('custom:') === 0) return COPY.customSoundPrefix + String(id).slice(7)
      return COPY.soundNames[id] || id
    }

    function Toggle(props) {
      var checked = props.checked !== false
      var disabled = props.disabled === true
      return h('button', {
        type: 'button',
        role: 'switch',
        'aria-checked': checked ? 'true' : 'false',
        'aria-label': props.ariaLabel,
        'aria-disabled': disabled ? 'true' : undefined,
        disabled: disabled || undefined,
        onClick: function () {
          if (disabled) return
          props.onChange(!checked)
        },
        style: {
          width: 36,
          height: 20,
          flex: '0 0 auto',
          padding: 0,
          position: 'relative',
          borderRadius: 999,
          cursor: disabled ? 'not-allowed' : 'pointer',
          opacity: disabled ? 0.5 : 1,
          border: '1px solid ' + (checked ? 'transparent' : 'rgba(128,128,128,0.45)'),
          background: checked ? '#3b82f6' : 'rgba(128,128,128,0.16)',
          transition: 'background 0.15s ease',
        },
      }, h('span', {
        style: {
          position: 'absolute',
          top: 2,
          left: checked ? 18 : 2,
          width: 14,
          height: 14,
          borderRadius: 7,
          background: checked ? '#fff' : 'rgba(128,128,128,0.75)',
          transition: 'left 0.15s ease',
        },
      }))
    }

    function row(label, hint, control) {
      return h('div', { style: styleRow },
        h('div', { style: styleLabel },
          h('div', null, label),
          hint ? h('div', { style: styleHint }, hint) : null,
        ),
        control,
      )
    }

    var styleRoot = { display: 'flex', flexDirection: 'column', gap: 2, fontSize: 13 }
    var styleHeading = {
      marginTop: 14,
      marginBottom: 4,
      fontSize: 12,
      fontWeight: 600,
      opacity: 0.55,
      letterSpacing: 0.3,
    }
    var styleRow = {
      display: 'flex',
      alignItems: 'center',
      justifyContent: 'space-between',
      gap: 12,
      padding: '8px 0',
      borderBottom: '1px solid rgba(128,128,128,0.18)',
    }
    var styleLabel = { display: 'flex', flexDirection: 'column', gap: 2, minWidth: 0 }
    var styleHint = { fontSize: 11.5, opacity: 0.55, lineHeight: 1.35 }
    var styleCluster = { display: 'flex', alignItems: 'center', gap: 8, flex: '0 0 auto' }
    // The two composer bells sit side by side with no frame of their own, like
    // every other control in that row.
    var styleBellGroup = { display: 'flex', alignItems: 'center', gap: 0 }
    var styleBellButton = {
      position: 'relative',
      display: 'inline-flex',
      alignItems: 'center',
      justifyContent: 'center',
      background: 'transparent',
      border: 'none',
      color: 'inherit',
      cursor: 'pointer',
      padding: '5px',
      borderRadius: 6,
      lineHeight: 0,
    }
    var styleSelect = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'rgba(128,128,128,0.12)',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 6px',
      cursor: 'pointer',
    }
    // A number box, not a slider: the point is typing an exact second.
    var styleSeconds = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'rgba(128,128,128,0.12)',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 6px',
      width: 64,
      textAlign: 'right',
    }
    var styleGhost = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'transparent',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 8px',
      cursor: 'pointer',
    }
    var styleNote = { marginTop: 10, fontSize: 11.5, opacity: 0.5 }
    var styleError = { marginTop: 10, fontSize: 11.5, color: '#e5534b' }
    var styleInput = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'rgba(128,128,128,0.1)',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 6px',
      width: 120,
    }
    var styleRange = { width: 96, accentColor: '#3b82f6' }
    var styleMeter = { fontSize: 11.5, opacity: 0.6, minWidth: 32, textAlign: 'right' }
    var styleQuiet = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'rgba(128,128,128,0.1)',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 6px',
      width: 108,
    }
    var styleQuietRow = { display: 'flex', alignItems: 'center', gap: 10, flex: '1 1 auto', minWidth: 0 }
    var styleQuietSwitch = { marginLeft: 'auto', display: 'flex', alignItems: 'center' }
    var styleQuietNow = { marginTop: 2, marginBottom: 6, fontSize: 11.5, lineHeight: 1.5, color: '#d97706' }
    var styleTime = {
      font: 'inherit',
      fontSize: 12,
      color: 'inherit',
      background: 'rgba(128,128,128,0.1)',
      border: '1px solid rgba(128,128,128,0.3)',
      borderRadius: 8,
      padding: '3px 4px',
      width: 78,
    }

    function detectZh() {
      try {
        var lang = String(document.documentElement && document.documentElement.lang || '').toLowerCase()
        if (lang) return lang.indexOf('zh') === 0
        var first = String((navigator.languages && navigator.languages[0]) || navigator.language || '')
        if (first) return first.toLowerCase().indexOf('zh') === 0
        return String(Intl.DateTimeFormat().resolvedOptions().locale || '').toLowerCase().indexOf('zh') === 0
      } catch {
        return true
      }
    }

    var ZH = {
      nav: '消息提醒',
      sectionTitle: '会话事件消息提醒',
      sectionHint: '这里只有开关和提示音；完整说明、通知样例和实现细节在「插件 → 会话事件消息提醒」的页面里。',
      notify: '通知',
      sound: '提示音',
      turn: '会话完成时弹窗',
      turnHint: '一轮回复结束时提醒',
      question: '中途提问时弹窗',
      questionHint: 'agent 需要你回答时提醒',
      approval: '等待授权时弹窗',
      approvalHint: '工具调用需要批准时提醒',
      flash: '任务栏图标闪烁',
      flashHint: '弹窗同时闪烁任务栏，直到窗口回到前台（仅 Windows）',
      flashHintMac: '仅 Windows 支持：macOS 不允许一个应用去闪烁别的应用的窗口，这个开关在 macOS 上不生效',
      duration: '弹窗停留时间',
      durationHint: `默认 ${TOAST_SECONDS_DEFAULT} 秒，可填 5–${TOAST_SECONDS_MAX} 之间的任意秒数；只影响右下角弹窗，通知中心里的记录会保留；带按钮的通知会停到 25 秒，方便点`,
      durationUnit: '秒',
      click: '点击通知返回该会话',
      clickHint: '关闭后通知只是提示，不再跳转',
      trayHover: '悬停托盘图标显示未处理会话',
      trayHoverHint: '鼠标停在 DSH 系统托盘图标上，按时间倒序列出还没处理的弹窗；点一条打开会话，点「暂不处理」收起',
      trayHoverHintMac: '仅 Windows 支持：悬停 DSH 系统托盘图标查看未处理的会话通知',
      soundComplete: '完成提示音',
      soundQuestion: '提问提示音',
      soundApproval: '授权提示音',
      soundHint: '试听一次，立即生效',
      behavior: '行为',
      reply: '弹窗内回复',
      replyHint: '通知里带上提问正文和它的选项，授权通知带「允许一次 / 拒绝」两个按钮（和卡片一致）；关掉则通知只提示，回到会话里再回',
    replyHintMac: '仅 Windows 支持：macOS 的系统通知没有按钮，mac 上只做简单提醒',
      focus: '当前会话已在前台时不打扰',
      focusHint: '只跳过你正开着的那个会话，其他会话照常弹',
      goal: 'goal 连续多轮只提醒一次',
      goalHint: 'goal 模式会自动接着跑，逐轮弹会刷屏',
      volume: '音量',
      quietTitle: '静音时段',
      volumeHint: '每种提示单独设音量',
      kindTurn: '完成通知',
      kindQuestion: '提问通知',
      kindApproval: '授权通知',
      quietHint: '开启后这段时间不响，默认 22:00 → 08:00；跨午夜也支持',
      quietActive: function (list) { return '现在正处于静音时段（' + list + '），这段时间不响' },
      listJoin: '、',
      // The two composer bells act on this conversation only, so every string
      // says so; each one also states what a click will do.
      bellLabel: '本会话通知',
      bellSoundOn: '本会话提示音：开（点击静音）',
      bellSoundOff: '本会话提示音：已静音（点击恢复）',
      bellToastOn: '本会话弹窗：开（点击关闭）',
      bellToastOff: '本会话弹窗：已关闭（点击恢复）',
      customSounds: '自定义提示音',
      customSoundPrefix: '自定义：',
      addCustom: '添加提示音',
      addCustomHint: '选一个 .wav 或 .mp3 并命名，就能在上面三个下拉里选到',
      soundName: '名称',
      browse: '选择文件',
      add: '添加',
      remove: '删除',
      preview: '试听',
      loading: '读取设置…',
      saving: '保存中…',
      saved: '已保存，立即生效',
      auto: '改动会立即生效',
      failed: '设置服务不可用，请确认插件已启用并刷新页面',
      soundNames: {
        default: '默认',
        reminder: '提醒',
        mail: '邮件',
        silent: '无声',
        'terminal-bell': '终端响铃',
        'edits-undone': '编辑撤回',
        'zcode-pop': 'ZCode 弹窗',
        'apple-sms': '苹果短信',
        'apple-received': '苹果来信',
        'apple-sent': '苹果发送',
        success: '成功',
        'task-completed': '任务完成',
      },
    }

    var EN = {
      nav: 'Message reminders',
      sectionTitle: 'Session event reminders',
      sectionHint: 'Only switches and sounds here; the full write-up with notification samples lives on the Plugins page for this bundle.',
      notify: 'Notifications',
      sound: 'Sounds',
      turn: 'Popup when a turn finishes',
      turnHint: 'Remind me once the reply is done',
      question: 'Popup when the agent asks',
      questionHint: 'Remind me when an answer is needed',
      approval: 'Popup while approval is pending',
      approvalHint: 'Remind me when a tool call needs a decision',
      flash: 'Blink the taskbar icon',
      flashHint: 'Flash the taskbar button too, until the window comes forward (Windows only)',
      flashHintMac: 'Windows only: macOS does not let one app flash another app\'s window, so this switch does nothing on macOS',
      duration: 'How long a popup stays',
      durationHint: `Five seconds by default; type any whole number of seconds from 5 to ${TOAST_SECONDS_MAX}. Only the corner popup is timed; the notification-center entry stays. A popup with buttons stays for 25 seconds so it can be clicked`,
      durationUnit: 's',
      click: 'Click a notification to open that session',
      clickHint: 'Off leaves the notification informational only',
      trayHover: 'List unhandled notices on tray hover',
      trayHoverHint: 'Hover the DSH tray icon to see unhandled popups newest first; click a row to open it, or "Dismiss for now" to hide the card',
      trayHoverHintMac: 'Windows only: hover the DSH tray icon to see unhandled notifications',
      soundComplete: 'Turn-finished sound',
      soundQuestion: 'Question sound',
      soundApproval: 'Approval sound',
      soundHint: 'Preview once; changes apply immediately',
      behavior: 'Behavior',
      reply: 'Reply right in the popup',
      replyHint: 'Puts the question and its options in the notice, and gives an approval the same two buttons the card has (allow once / deny); off leaves it informational and you answer in the app',
    replyHintMac: 'Windows only: macOS notifications carry no buttons, so the app only reminds you there',
      focus: 'Stay quiet for the conversation on screen',
      focusHint: 'Only the open session is skipped; every other session still pops',
      goal: 'One reminder per goal, not per round',
      goalHint: 'Goal mode keeps continuing by itself, so every round would spam',
      volume: 'Volume',
      quietTitle: 'Quiet hours',
      volumeHint: 'Each notice has its own level',
      kindTurn: 'Finish notice',
      kindQuestion: 'Question notice',
      kindApproval: 'Approval notice',
      quietHint: 'Turn it on to stay silent in that window; defaults to 22:00 → 08:00 and crosses midnight',
      quietActive: function (list) { return 'Quiet hours are active right now (' + list + ') - those notices stay silent' },
      listJoin: ', ',
      // The two composer bells act on this conversation only, so every string
      // says so; each one also states what a click will do.
      bellLabel: 'Notifications for this session',
      bellSoundOn: 'Sound for this session: on (click to mute)',
      bellSoundOff: 'Sound for this session: muted (click to unmute)',
      bellToastOn: 'Popup for this session: on (click to turn off)',
      bellToastOff: 'Popup for this session: off (click to turn on)',
      customSounds: 'Custom sounds',
      customSoundPrefix: 'Custom: ',
      addCustom: 'Add a sound',
      addCustomHint: 'Pick a .wav or .mp3, name it, and it becomes selectable above',
      soundName: 'Name',
      browse: 'Choose file',
      add: 'Add',
      remove: 'Remove',
      preview: 'Preview',
      loading: 'Reading settings…',
      saving: 'Saving…',
      saved: 'Saved, applied immediately',
      auto: 'Changes apply immediately',
      failed: 'Settings service unavailable — enable the plugin and reload the page',
      soundNames: {
        default: 'Default',
        reminder: 'Reminder',
        mail: 'Mail',
        silent: 'Silent',
        'terminal-bell': 'Terminal bell',
        'edits-undone': 'Edits undone',
        'zcode-pop': 'ZCode pop',
        'apple-sms': 'Apple SMS',
        'apple-received': 'Apple received',
        'apple-sent': 'Apple sent',
        success: 'Success',
        'task-completed': 'Task complete',
      },
    }

    var COPY = detectZh() ? ZH : EN

    /** The locale service of this page, when the frame it runs in has one. */
    var localeRuntime = null

    /** Mounted components that render COPY and need a re-render on a switch. */
    var pageLanguageListeners = []

    /** The locale id the app is actually showing right now, '' when unknown. */
    function activeLocaleId() {
      try {
        if (localeRuntime && typeof localeRuntime.getSnapshot === 'function') {
          var snapshot = localeRuntime.getSnapshot()
          var active = snapshot && snapshot.active
          if (active) return String(active)
        }
      } catch {
        // Fall through to the document.
      }
      return ''
    }

    /**
     * The locale service knows the stored preference; the document only knows
     * what the page got at boot. Both are consulted, the service first.
     */
    function prefersChinese() {
      var active = activeLocaleId().toLowerCase()
      if (active) return active.indexOf('zh') === 0
      return detectZh()
    }

    /**
     * The window can still be in English while DSH boots and only switch to the
     * chosen language a moment later, so the panel has to follow the page
     * instead of freezing whatever the document said at module load.
     */
    function refreshCopy() {
      var next = prefersChinese() ? ZH : EN
      if (next === COPY) return false
      COPY = next
      return true
    }

    /** Refresh COPY and re-render every mounted component that reads it. */
    function notifyPageLanguage() {
      if (!refreshCopy()) return
      var listeners = pageLanguageListeners.slice()
      for (var i = 0; i < listeners.length; i += 1) {
        try {
          listeners[i]()
        } catch {
          // A component may have unmounted between the snapshot and here.
        }
      }
    }

    /** Re-render whenever the language the app shows changes. */
    function usePageLanguage() {
      var state = React.useState(0)
      var bump = state[1]
      React.useEffect(function () {
        var disposed = false
        function update() {
          if (disposed) return
          bump(function (value) { return value + 1 })
        }
        pageLanguageListeners.push(update)
        // One shared locale subscription (attachLocale) pushes to every mounted
        // component. The document `lang` attribute the shell writes and the
        // browser's language event remain fallbacks for a shell without the
        // service; the slow poll is only armed when none of them exists.
        var watched = !!(localeRuntime && typeof localeRuntime.subscribe === 'function')
        var observer
        try {
          if (typeof MutationObserver === 'function' && document.documentElement) {
            observer = new MutationObserver(notifyPageLanguage)
            observer.observe(document.documentElement, { attributes: true, attributeFilter: ['lang'] })
            watched = true
          }
        } catch {
          // Falls through to the poll.
        }
        // Last resort for a shell that changes language silently; guarded
        // because tests run in a bare sandbox.
        var timer = null
        if (!watched) {
          try {
            timer = setInterval(notifyPageLanguage, 1500)
          } catch {
            timer = null
          }
        }
        try {
          window.addEventListener('languagechange', notifyPageLanguage)
        } catch {
          // Older engines only fire on window.
        }
        notifyPageLanguage()
        return function () {
          disposed = true
          var index = pageLanguageListeners.indexOf(update)
          if (index >= 0) pageLanguageListeners.splice(index, 1)
          if (timer !== null) clearInterval(timer)
          try { observer && observer.disconnect() } catch {}
          try { window.removeEventListener('languagechange', notifyPageLanguage) } catch {}
        }
      }, [])
    }

    return module.exports
  },
})
