import { execFile } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdtemp, rm } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { chromium, type Browser, type Page, type Route } from 'playwright'
import { preview, type PreviewServer } from 'vite'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'

const browserPath = [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync)
const mePath = '/api/v1/auth/me'
const reminderPath = '/api/v1/calendar/reminders'
const deliveryPath = `${reminderPath}/delivery-log`
// A real second API origin for the server-switch probe. Every request is
// fulfilled by the local Playwright fixture; nothing is sent to this address.
const secondaryOrigin = 'http://localhost:65002'
const users = {
  a: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', username: 'a', displayName: 'L06 甲', role: 'user' },
  b: { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', username: 'b', displayName: 'L06 乙', role: 'user' },
  secondary: { id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', username: 'a', displayName: 'L06 甲（二级）', role: 'user' },
} as const
const credentials = {
  a: 'l06-fixture-a',
  b: 'l06-fixture-b',
  renewal: 'l06-fixture-a-renewed',
  loginA: 'l06-fixture-a-second-login',
  secondaryA: 'l06-fixture-secondary-a',
} as const
const refreshTokens = {
  a: 'l06-fixture-refresh-a',
  b: 'l06-fixture-refresh-b',
  renewal: 'l06-fixture-refresh-a-renewed',
  loginA: 'l06-fixture-refresh-a-second-login',
  secondaryA: 'l06-fixture-refresh-secondary-a',
} as const
type Account = keyof typeof users
type Session = keyof typeof credentials
type RequestTab = 'retained' | 'peer'
type ApiRequestRead = {
  tab: RequestTab
  origin: string
  method: string
  path: string
  session: Session | undefined
  at: number
}
type DeliveryRead = {
  tab: RequestTab
  origin: string
  path: string
  session: Session | undefined
  status: 401 | 200
  at: number
}
type IdentityRead = {
  tab: RequestTab
  origin: string
  session: Session
  account: Account
  at: number
}
type ServerSwitchFrame = {
  at: number
  path: string
  address: boolean
  addressValue: string | null
  addressEditable: boolean
  draftVisible: boolean
  dialog: boolean
  login: boolean
  base: string | null
  tokenPresent: boolean
}
type ServerSwitchEvent = { at: number; key: string | null; value: string | null }
type SharedStorageGate = {
  hold: boolean
  release: () => { count: number; errors: string[] }
}
type SharedRecorder = {
  record: () => void
  snapshot: () => {
    coverAt: number | null
    confirmedAt: number | null
    delivered: boolean
    firstEventAt: number | null
    frames: { at: number; a: boolean; late: boolean; actions: string[]; cover: boolean }[]
    marks: Record<string, number>
    now: { a: boolean; late: boolean; actions: string[] }
    uncoverAt: number | null
  }
  mark: (name: string) => void
}
const titles = { a: 'L06 甲的忽略项', b: 'L06 乙的忽略项', late: 'L06 甲的迟到项', secondary: 'L06 甲的二级服务项' }
const deliveryLabels = { a: 'L06 甲的发送渠道', b: 'L06 乙的发送渠道', secondary: 'L06 甲的二级发送渠道' }

function sessionAccount(session: Session): Account {
  if (session === 'secondaryA') return 'secondary'
  if (session === 'b') return 'b'
  return 'a'
}

function sessionMatchesOrigin(session: Session, requestOrigin: string, primaryOrigin: string): boolean {
  return session === 'secondaryA' ? requestOrigin === secondaryOrigin : requestOrigin === primaryOrigin
}

function reminder(account: Account, title: string) {
  return {
    id: `${users[account].id.slice(0, -1)}1`,
    relatedObjectType: 'task',
    relatedObjectId: '11111111-1111-4111-8111-111111111111',
    title,
    body: `${title}正文`,
    triggerReason: '',
    riskLevel: 'L1LowRiskAction',
    channels: ['AndroidNotification'],
    doNotDisturbStart: null,
    doNotDisturbEnd: null,
    scheduledAt: '2026-12-10T03:36:55.000Z',
    status: 'Dismissed',
    isMissed: false,
  }
}

function delayResponse() {
  let release!: () => void
  const pending = new Promise<void>(resolve => { release = resolve })
  return { pending, release }
}

async function fixture(browser: Browser, origin: string) {
  const context = await browser.newContext({
    baseURL: origin,
    serviceWorkers: 'block',
    viewport: { width: 1440, height: 900 },
    reducedMotion: 'reduce',
  })
  const retained = await context.newPage()
  const peer = await context.newPage()
  const reads: { tab: RequestTab; origin: string; path: string; session: Session | undefined; at: number }[] = []
  const requests: ApiRequestRead[] = []
  const deliveryReads: DeliveryRead[] = []
  const identityReads: IdentityRead[] = []
  let holdMe: Session | undefined
  let holdBList = false
  let holdBDelivery = false
  let lateA = false
  let renewA = false
  let failRenewalMe = 0
  let failRenewalNetwork = 0
  let renewalMe503Served = 0
  let rotateLoginA = false
  let expireRetainedDelivery = false
  let refreshRetainedA = false
  const me = delayResponse()
  const renewalFailure = delayResponse()
  const bList = delayResponse()
  const bDelivery = delayResponse()
  const refreshReads: { tab: RequestTab; origin: string; session: Session | undefined; at: number }[] = []
  const corsHeaders = {
    'access-control-allow-origin': origin,
    'access-control-allow-methods': 'GET, POST, OPTIONS',
    'access-control-allow-headers': 'authorization, content-type',
    'access-control-max-age': '600',
  }
  const ok = (route: Route, data: unknown) => route.fulfill({ json: { code: 0, data }, headers: corsHeaders })
  const fail = (route: Route, status: number, body: unknown = { code: status }) =>
    route.fulfill({ status, json: body, headers: corsHeaders })

  await context.route('**/*', async route => {
    const request = route.request()
    const url = new URL(request.url())
    if (url.origin !== origin && url.origin !== secondaryOrigin) return route.abort()
    if (!url.pathname.startsWith('/api/')) {
      return url.origin === origin ? route.continue() : route.abort()
    }
    if (request.method() === 'OPTIONS') return route.fulfill({ status: 204, headers: corsHeaders })
    const tab = request.frame().page() === retained ? 'retained' : 'peer'
    const session = (Object.keys(credentials) as Session[]).find(
      name => request.headers().authorization === `Bearer ${credentials[name]}`,
    )
    requests.push({
      tab,
      origin: url.origin,
      method: request.method(),
      path: url.pathname,
      session,
      at: Date.now(),
    })
    switch (url.pathname) {
      case '/api/setup/status':
        return ok(route, { needsSetup: false })
      case '/api/version':
        return route.fulfill({ json: { version: 'L06-fixture' }, headers: corsHeaders })
      case '/api/v1/auth/login': {
        const { username } = request.postDataJSON() as { username: Account }
        const loginAccount: Account = url.origin === secondaryOrigin ? 'secondary' : username
        const rotated = url.origin === origin && rotateLoginA && username === 'a'
        const primarySession = username as Session
        return ok(route, {
          user: users[loginAccount],
          accessToken: url.origin === secondaryOrigin
            ? credentials.secondaryA
            : rotated ? credentials.loginA : credentials[primarySession],
          refreshToken: url.origin === secondaryOrigin
            ? refreshTokens.secondaryA
            : rotated ? refreshTokens.loginA : refreshTokens[primarySession],
        })
      }
      case '/api/v1/auth/refresh': {
        const { refreshToken } = request.postDataJSON() as { refreshToken?: string }
        const refreshSession = (Object.keys(refreshTokens) as Session[]).find(
          name => refreshTokens[name] === refreshToken,
        )
        refreshReads.push({ tab, origin: url.origin, session: refreshSession, at: Date.now() })
        if (url.origin === secondaryOrigin) {
          if (refreshSession === 'secondaryA') {
            return ok(route, {
              accessToken: credentials.secondaryA,
              refreshToken: refreshTokens.secondaryA,
            })
          }
          return fail(route, 401)
        }
        if (tab === 'retained' && refreshSession === 'a' && refreshRetainedA) {
          return ok(route, {
            accessToken: credentials.renewal,
            refreshToken: refreshTokens.renewal,
          })
        }
        if (tab === 'peer' && refreshSession === 'a' && renewA) return ok(route, {
          accessToken: credentials.renewal,
          refreshToken: refreshTokens.renewal,
        })
        return fail(route, 401)
      }
      case mePath:
      case reminderPath:
      case deliveryPath:
        if (request.method() !== 'GET') return fail(route, 405)
        if (!session || !sessionMatchesOrigin(session, url.origin, origin)) {
          if (url.pathname === deliveryPath) {
            deliveryReads.push({
              tab,
              origin: url.origin,
              path: url.pathname,
              session,
              status: 401,
              at: Date.now(),
            })
          }
          return fail(route, 401)
        }
        reads.push({ tab, origin: url.origin, path: url.pathname, session, at: Date.now() })
        if (url.pathname === mePath) {
          if (tab === 'retained' && session === holdMe) {
            if (holdMe === 'renewal' && failRenewalMe > 0) {
              failRenewalMe -= 1
              await renewalFailure.pending
              await fail(route, 503, { code: 503, message: 'L06 fixture transient identity failure' })
              renewalMe503Served += 1
              return
            }
            if (holdMe === 'renewal' && failRenewalNetwork > 0) {
              failRenewalNetwork -= 1
              return route.abort('failed')
            }
            await me.pending
          }
          identityReads.push({
            tab,
            origin: url.origin,
            session,
            account: sessionAccount(session),
            at: Date.now(),
          })
          return ok(route, users[sessionAccount(session)])
        }
        if (url.pathname === deliveryPath) {
          if (tab === 'retained' && session === 'a' && expireRetainedDelivery) {
            deliveryReads.push({
              tab,
              origin: url.origin,
              path: url.pathname,
              session,
              status: 401,
              at: Date.now(),
            })
            return fail(route, 401)
          }
          deliveryReads.push({
            tab,
            origin: url.origin,
            path: url.pathname,
            session,
            status: 200,
            at: Date.now(),
          })
          if (tab === 'retained' && session === 'b' && holdBDelivery) await bDelivery.pending
          return ok(route, [{
            id: users[sessionAccount(session)].id,
            channel: deliveryLabels[sessionAccount(session)],
            status: 'Created',
            createdAt: '2026-12-10T03:36:55.000Z',
          }])
        }
        if (tab === 'peer' && session === 'a' && renewA) {
          return fail(route, 401)
        }
        if (tab === 'retained' && session === 'b' && holdBList) await bList.pending
        const account = sessionAccount(session)
        return ok(route, [reminder(account, tab === 'retained' && account === 'a' && lateA ? titles.late : titles[account])])
      default:
        return ok(route, [])
    }
  })

  return {
    retained,
    peer,
    reads,
    requests,
    deliveryReads,
    identityReads,
    holdLateA: () => { lateA = true },
    waitOnB: () => { holdMe = 'b'; holdBList = true; holdBDelivery = true },
    holdIdentity: (session: Session) => { holdMe = session },
    renewPeer: (hold = true) => { holdMe = hold ? 'renewal' : undefined; renewA = true },
    failNextRenewalMe: (count = 1) => { failRenewalMe = count },
    failNextRenewalNetwork: (count = 1) => { failRenewalNetwork = count },
    rotateLogin: () => { rotateLoginA = true },
    expireRetainedDelivery: () => { expireRetainedDelivery = true; refreshRetainedA = true },
    refreshReads,
    secondaryOrigin,
    renewalMe503Served: () => renewalMe503Served,
    me,
    renewalFailure,
    bList,
    bDelivery,
    close: async () => {
      me.release()
      renewalFailure.release()
      bList.release()
      bDelivery.release()
      await context.close()
    },
  }
}

async function login(page: Page, account: Account) {
  await page.getByLabel('用户名或邮箱').fill(users[account].username)
  await page.getByLabel('密码', { exact: true }).fill('l06-fixture-value')
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL(url => url.pathname !== '/login')
}

async function dismissed(page: Page) {
  await page.getByRole('button', { name: '已忽略', exact: true }).click()
}

function logout(page: Page) {
  return page.locator('button[title^="退出登录"]:visible').click()
}

function storedSession(page: Page) {
  return page.evaluate(keys => ({
    access: localStorage.getItem(keys.access),
    refresh: localStorage.getItem(keys.refresh),
    base: localStorage.getItem(keys.base),
  }), {
    access: STORAGE_KEYS.accessToken,
    refresh: STORAGE_KEYS.refreshToken,
    base: STORAGE_KEYS.apiBase,
  })
}

function sessionLabel(session: { access: string | null; refresh: string | null }) {
  return (Object.keys(credentials) as Session[]).find(name =>
    credentials[name] === session.access && refreshTokens[name] === session.refresh) ?? null
}

// Frames and storage events around a cross-tab server switch. The retained
// document is never reloaded, so this captures the exact moment the old draft
// disappears relative to the apiBase event, token removal, and new identity.
async function observeServerSwitch(page: Page, draft: string) {
  return page.evaluateHandle(({ draft, keys }) => {
    const frames: ServerSwitchFrame[] = []
    const events: ServerSwitchEvent[] = []
    const marks: Record<string, number> = {}
    const sample = () => {
      const input = document.querySelector<HTMLInputElement>('#api-base')
      const visible = Boolean(input && input.getClientRects().length > 0 &&
        getComputedStyle(input).visibility !== 'hidden')
      const values = Array.from(document.querySelectorAll<HTMLInputElement>('input, textarea'))
        .map(field => field.value)
      return {
        at: performance.now(),
        path: location.pathname,
        address: visible,
        addressValue: visible ? input?.value ?? null : null,
        addressEditable: Boolean(visible && input && !input.disabled && !input.readOnly),
        draftVisible: values.includes(draft) || document.body.innerText.includes(draft),
        dialog: Boolean(document.querySelector('dialog[aria-label="正在确认登录身份"]')),
        login: Boolean(document.querySelector('#login-username')),
        base: localStorage.getItem(keys.base),
        tokenPresent: Boolean(localStorage.getItem(keys.access)),
      }
    }
    const onStorage = (event: StorageEvent) => {
      if (!event.isTrusted || event.key === null) return
      if (event.key !== keys.base && event.key !== keys.access && event.key !== keys.refresh) return
      events.push({
        at: performance.now(),
        key: event.key,
        value: event.key === keys.base ? event.newValue : event.newValue ? 'present' : 'removed',
      })
    }
    window.addEventListener('storage', onStorage)
    let frame: number
    const paint = () => {
      frames.push(sample())
      frame = requestAnimationFrame(paint)
    }
    frame = requestAnimationFrame(paint)
    const recorder = {
      snapshot: () => ({ frames, events, marks, now: sample() }),
      mark: (name: string) => { marks[name] = performance.now() },
      stop: () => {
        cancelAnimationFrame(frame)
        window.removeEventListener('storage', onStorage)
      },
    }
    ;(window as Window & { __l06ServerSwitch?: typeof recorder }).__l06ServerSwitch = recorder
    return recorder
  }, {
    draft,
    keys: {
      base: STORAGE_KEYS.apiBase,
      access: STORAGE_KEYS.accessToken,
      refresh: STORAGE_KEYS.refreshToken,
    },
  })
}

function frameTransitions(frames: ServerSwitchFrame[]) {
  return frames.filter((frame, index) => {
    if (index === 0) return true
    const previous = frames[index - 1]
    return frame.path !== previous.path ||
      frame.address !== previous.address ||
      frame.addressValue !== previous.addressValue ||
      frame.draftVisible !== previous.draftVisible ||
      frame.dialog !== previous.dialog ||
      frame.login !== previous.login ||
      frame.base !== previous.base ||
      frame.tokenPresent !== previous.tokenPresent
  })
}

const nextPaint = (page: Page) => page.evaluate(() =>
  new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))

async function coverState(page: Page) {
  return page.evaluate(() => {
    let root: Element | null = document.querySelector('main')
    while (root && root !== document.body && !(root instanceof HTMLElement && root.classList.contains('hidden'))) {
      root = root.parentElement
    }
    if (!root || root === document.body) root = null
    const dialog = document.querySelector('dialog[aria-label="正在确认登录身份"]')
    return {
      backgroundHidden: root instanceof HTMLElement && getComputedStyle(root).display === 'none',
      backgroundInert: root?.hasAttribute('inert') ?? false,
      backgroundAriaHidden: root?.getAttribute('aria-hidden') ?? null,
      dialogOpen: dialog instanceof HTMLDialogElement && dialog.open,
    }
  })
}

async function activeInsideIdentityDialog(page: Page) {
  return page.evaluate(() => {
    const dialog = document.querySelector('dialog[aria-label="正在确认登录身份"]')
    const active = document.activeElement
    return Boolean(dialog && active && (dialog === active || dialog.contains(active)))
  })
}

// Buffer a successful A response before delaying its delivery to the app, so
// it can still finish with 200 even when the original request is cancelled.
async function delayLateList(page: Page) {
  return page.evaluateHandle(({ reminderPath, access }) => {
    const original = window.fetch
    let buffered = false
    let delivered = false
    let aborted = false
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    window.fetch = async (input, init) => {
      const response = await original(input, init)
      if (new URL(response.url).pathname !== reminderPath ||
          new Headers(init?.headers).get('Authorization') !== `Bearer ${access}`) return response
      const body = await response.text()
      buffered = true
      await wait
      delivered = true
      aborted = init?.signal?.aborted ?? false
      return new Response(body, { status: response.status, headers: response.headers })
    }
    return {
      state: () => ({ buffered, delivered, aborted }),
      release: () => { window.fetch = original; release() },
    }
  }, { reminderPath, access: credentials.a })
}

// Same buffering technique for /auth/me: the response is already a complete
// 200 before the retained tab cancels it, so only the app-side fence can stop
// the old identity from landing after a replacement identity is confirmed.
async function delayLateMe(page: Page, access: string) {
  return page.evaluateHandle(({ mePath, access }) => {
    const original = window.fetch
    let buffered = false
    let delivered = false
    let aborted = false
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    window.fetch = async (input, init) => {
      const response = await original(input, init)
      if (new URL(response.url).pathname !== mePath ||
          new Headers(init?.headers).get('Authorization') !== `Bearer ${access}`) return response
      const body = await response.text()
      buffered = true
      await wait
      delivered = true
      aborted = init?.signal?.aborted ?? false
      return new Response(body, { status: response.status, headers: response.headers })
    }
    return {
      state: () => ({ buffered, delivered, aborted }),
      release: () => { window.fetch = original; release() },
    }
  }, { mePath, access })
}

// Buffer a successful refresh before the transport unwraps it. The refresh fetch
// itself has no AbortSignal, so only the app's credential-session fence can stop
// its already-issued 200 from replacing a newer account's tokens.
async function delayLateRefresh(page: Page, refreshToken: string) {
  return page.evaluateHandle(({ refreshPath, refreshToken }) => {
    const original = window.fetch
    let buffered = false
    let delivered = false
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    window.fetch = async (input, init) => {
      const response = await original(input, init)
      if (new URL(response.url).pathname !== refreshPath ||
          !String(init?.body ?? '').includes(refreshToken)) return response
      const body = await response.text()
      buffered = true
      await wait
      delivered = true
      return new Response(body, { status: response.status, headers: response.headers })
    }
    return {
      state: () => ({ buffered, delivered }),
      release: () => { window.fetch = original; release() },
    }
  }, { refreshPath: '/api/v1/auth/refresh', refreshToken })
}

async function observeSharedChange(page: Page) {
  return page.evaluateHandle(({ key, oldTitle, lateTitle }) => {
    let delivered = false
    let confirmed = false
    let firstEventAt: number | null = null
    let confirmedAt: number | null = null
    let coverAt: number | null = null
    let uncoverAt: number | null = null
    const marks: Record<string, number> = {}
    const frames: { at: number; a: boolean; late: boolean; actions: string[]; cover: boolean }[] = []
    const visible = (element: Element) =>
      element.getClientRects().length > 0 && getComputedStyle(element).visibility === 'visible' && !element.closest('[inert]')
    const covered = () => {
      const dialog = document.querySelector('dialog[aria-label="正在确认登录身份"]')
      return dialog instanceof HTMLDialogElement && dialog.open &&
        Boolean(document.querySelector('main')?.closest('[inert]'))
    }
    function sample() {
      const visibleText = Array.from(document.querySelectorAll('main span, main p, main button'))
        .filter(visible).map(element => element.textContent?.trim())
      return {
        a: visibleText.includes(oldTitle) || visibleText.includes(`${oldTitle}正文`),
        late: visibleText.includes(lateTitle) || visibleText.includes(`${lateTitle}正文`),
        actions: ['恢复', '稍后提醒', '忽略'].filter(label => visibleText.includes(label)),
      }
    }
    function record() {
      if (!delivered || confirmed) return
      const at = performance.now()
      const cover = covered()
      if (cover && coverAt === null) coverAt = at
      if (!cover && coverAt !== null && uncoverAt === null) uncoverAt = at
      frames.push({ at, cover, ...sample() })
    }
    const onStorage = (event: StorageEvent) => {
      if (!event.isTrusted || event.key !== key) return
      delivered = true
      if (firstEventAt === null) firstEventAt = performance.now()
    }
    window.addEventListener('storage', onStorage)
    let frame: number
    function paint() {
      record()
      frame = requestAnimationFrame(paint)
    }
    frame = requestAnimationFrame(paint)
    const recorder = {
      snapshot: () => ({ coverAt, delivered, firstEventAt, confirmedAt, frames, marks, now: sample(), uncoverAt }),
      record,
      mark: (name: string) => { marks[name] = performance.now() },
      markConfirmed: () => {
        confirmedAt = performance.now()
        confirmed = true
      },
      stop: () => { cancelAnimationFrame(frame); window.removeEventListener('storage', onStorage) },
    }
    ;(window as Window & { __l06SharedRecorder?: typeof recorder }).__l06SharedRecorder = recorder
    return recorder
  }, { key: STORAGE_KEYS.accessToken, oldTitle: titles.a, lateTitle: titles.late })
}

// Hold the browser's storage notifications until the peer has finished writing
// the replacement credential pair. Replaying the native events afterwards
// models a background tab that only processes its queued notification late.
async function queueSharedStorage(page: Page) {
  await page.addInitScript(() => {
    const nativeAdd = EventTarget.prototype.addEventListener
    const queued: { event: Event; listener: EventListenerOrEventListenerObject }[] = []
    const gate = {
      hold: false,
      release: () => {
        gate.hold = false
        const pending = queued.splice(0)
        const errors: string[] = []
        for (const { event, listener } of pending) {
          try {
            if (typeof listener === 'function') listener.call(window, event)
            else listener.handleEvent(event)
          } catch (error) {
            errors.push(error instanceof Error ? error.message : String(error))
          }
        }
        return { count: pending.length, errors }
      },
    }
    ;(window as Window & { __l06SharedStorage?: typeof gate }).__l06SharedStorage = gate
    EventTarget.prototype.addEventListener = function (
      this: EventTarget,
      type: string,
      listener: EventListenerOrEventListenerObject | null,
      options?: boolean | AddEventListenerOptions,
    ) {
      if (type !== 'storage' || listener === null) {
        return nativeAdd.call(this, type, listener, options)
      }
      const deliver = (event: Event) => {
        if (gate.hold) {
          queued.push({ event, listener })
          return
        }
        if (typeof listener === 'function') listener.call(this, event)
        else listener.handleEvent(event)
      }
      return nativeAdd.call(this, type, deliver, options)
    } as typeof EventTarget.prototype.addEventListener
  })
}

describe.skipIf(!browserPath && !process.env.CI)('L06 跨标签提醒会话 Chromium', () => {
  let outDir: string | undefined
  let server: PreviewServer | undefined
  let browser: Browser
  let origin: string

  beforeAll(async () => {
    if (!browserPath) throw new Error('Chromium is required for the cross-tab reminder checks in CI')
    outDir = await mkdtemp(join(tmpdir(), 'l06-reminders-browser-'))
    const root = fileURLToPath(new URL('../../../../', import.meta.url))
    const vite = createRequire(import.meta.url).resolve('vite/package.json')
    await promisify(execFile)(process.execPath, [
      join(dirname(vite), 'bin/vite.js'), 'build', '--mode', 'production',
      '--outDir', outDir, '--logLevel', 'error',
    ], { cwd: root, env: { ...process.env, NODE_ENV: 'production' } })
    server = await preview({ root, build: { outDir }, logLevel: 'error',
      preview: { host: '127.0.0.1', port: 0 } })
    origin = new URL(server.resolvedUrls!.local[0]!).origin
    browser = await chromium.launch({ executablePath: browserPath })
  }, 120_000)

  afterAll(async () => {
    await browser?.close()
    await server?.close()
    if (outDir) await rm(outDir, { recursive: true, force: true })
  })

  it('hides A on a native shared change, confirms B before GET, and drops A’s late 200', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.clock.install()
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '待提醒' }).click()
      await retained.getByRole('button', { name: '恢复', exact: true }).waitFor()
      const retainedDocument = await retained.evaluate(() => performance.timeOrigin)

      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      const peerDocument = await peer.evaluate(() => performance.timeOrigin)

      await retained.bringToFront()
      app.holdLateA()
      const late = await delayLateList(retained)
      await retained.clock.fastForward(31 * 60_000)
      await expect.poll(() => late.evaluate(gate => gate.state().buffered), { timeout: 8000 }).toBe(true)
      const recorder = await observeSharedChange(retained)
      app.waitOnB()
      await logout(peer)
      await login(peer, 'b')
      await retained.bringToFront()
      await expect.poll(() => recorder.evaluate(rec => rec.snapshot().delivered && rec.snapshot().frames.length > 0),
        { timeout: 8000 }).toBe(true)
      await nextPaint(retained)
      const pending = await recorder.evaluate(rec => rec.snapshot())
      console.info('L06 shared change before confirmation', JSON.stringify({ ...pending.now, frames: pending.frames.length,
        oldHistoryPainted: pending.frames.some(frame => frame.a), reads: reads.filter(read => read.tab === 'retained') }))
      expect.soft(pending.now).toEqual({ a: false, late: false, actions: [] })
      expect.soft(pending.frames.every(frame => !frame.a && !frame.late && frame.actions.length === 0)).toBe(true)
      const bReads = () => reads.filter(read => read.tab === 'retained' && read.session === 'b').map(read => read.path)
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath])

      app.me.release()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath])
      await dismissed(retained)
      await nextPaint(retained)
      const waitingForList = await recorder.evaluate(rec => rec.snapshot().now)
      expect(waitingForList).toEqual({ a: false, late: false, actions: [] })
      app.bList.release()
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await late.evaluate(gate => gate.release())
      await expect.poll(() => late.evaluate(gate => gate.state().delivered)).toBe(true)
      await nextPaint(retained)
      const complete = await recorder.evaluate(rec => rec.snapshot())
      expect(complete.frames.every(frame => !frame.a && !frame.late)).toBe(true)
      expect(await retained.getByText(titles.b, { exact: true }).isVisible()).toBe(true)
      const lateState = await late.evaluate(gate => gate.state())
      expect(lateState.aborted).toBe(true)
      await recorder.evaluate(rec => rec.stop())
      await late.dispose()

      await retained.getByRole('radio', { name: '发送历史' }).click()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath, deliveryPath])
      expect(await retained.getByText(deliveryLabels.a, { exact: true }).isVisible()).toBe(false)
      app.bDelivery.release()
      await retained.getByText(deliveryLabels.b, { exact: true }).waitFor()
      expect(await retained.evaluate(() => performance.timeOrigin)).toBe(retainedDocument)
      expect(await peer.evaluate(() => performance.timeOrigin)).toBe(peerDocument)
      console.info('L06 shared session readback', JSON.stringify({ bReads: bReads(), lateState, delivery: deliveryLabels.b,
        firstList: waitingForList, noOldHistoryInFrames: complete.frames.length, sameDocuments: true }))
    } finally {
      await app.close()
    }
  }, 75_000)

  it('covers the live draft during a peer renewal and restores it when A is confirmed', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06.invalid'
      await address.fill(draft)
      const document = await retained.evaluate(() => performance.timeOrigin)
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()
      app.renewPeer()
      await peer.locator('nav a[href="/reminders"]:visible').click()
      await expect.poll(() => reads.some(read => read.tab === 'peer' && read.session === 'renewal' && read.path === reminderPath),
        { timeout: 8000 }).toBe(true)
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      await expect.poll(() => reads.some(read => read.tab === 'retained' && read.session === 'renewal' && read.path === mePath),
        { timeout: 8000 }).toBe(true)
      await confirmation.waitFor()
      expect(await address.isVisible()).toBe(false)
      await retained.keyboard.press('Escape')
      expect(await confirmation.isVisible()).toBe(true)
      app.me.release()
      await address.waitFor()
      expect(await address.inputValue()).toBe(draft)
      expect(await retained.evaluate(() => performance.timeOrigin)).toBe(document)
      expect(await retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase)).toBeNull()
      console.info('L06 same identity renewal', JSON.stringify({ draftPreserved: true, overlayBlockedEscape: true,
        confirmedWithRenewedSession: true, sameDocument: true }))
    } finally {
      await app.close()
    }
  }, 55_000)

  it('hides A when a queued shared change arrives after B credentials are written', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await queueSharedStorage(retained)
      await retained.clock.install()
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '待提醒' }).click()
      await retained.getByRole('button', { name: '恢复', exact: true }).waitFor()

      app.holdLateA()
      const late = await delayLateList(retained)
      await retained.clock.fastForward(31 * 60_000)
      await expect.poll(() => late.evaluate(gate => gate.state().buffered), { timeout: 8000 }).toBe(true)

      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      const recorder = await observeSharedChange(retained)
      await retained.bringToFront()
      await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        gate.hold = true
      })
      app.waitOnB()
      await logout(peer)
      await login(peer, 'b')
      const written = await peer.evaluate(keys => ({
        access: localStorage.getItem(keys.access),
        refresh: localStorage.getItem(keys.refresh),
      }), { access: STORAGE_KEYS.accessToken, refresh: STORAGE_KEYS.refreshToken })
      expect(written).toEqual({ access: credentials.b, refresh: 'l06-fixture-refresh-b' })
      const before = await recorder.evaluate(rec => rec.snapshot())
      expect(before.delivered).toBe(false)
      expect(before.now.a).toBe(true)
      expect(before.now.actions).toContain('恢复')

      const released = await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        const result = gate.release()
        const recorder = (window as Window & { __l06SharedRecorder?: SharedRecorder }).__l06SharedRecorder
        recorder?.record()
        const snapshot = recorder?.snapshot()
        return { ...result, coverAt: snapshot?.coverAt, firstEventAt: snapshot?.firstEventAt, sample: snapshot?.now }
      })
      expect(released.count).toBeGreaterThan(0)
      expect(released.errors).toEqual([])
      const coverAtDelivery = await coverState(retained)
      expect(coverAtDelivery).toMatchObject({
        backgroundHidden: true,
        backgroundInert: true,
        dialogOpen: true,
      })
      await nextPaint(retained)
      const pending = await recorder.evaluate(rec => rec.snapshot())
      const bReads = () => reads.filter(read => read.tab === 'retained' && read.session === 'b').map(read => read.path)
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath])
      const readTimeline = reads.filter(read => read.tab === 'retained').map(({ path, session, at }) => ({ path, session, at }))
      console.info('L06 queued shared change', JSON.stringify({
        queued: released.count,
        sampleAtDelivery: released.sample,
        frames: pending.frames.length,
        firstEventAt: pending.firstEventAt,
        coverAt: pending.coverAt,
        coverDelayMs: pending.coverAt === null || pending.firstEventAt === null
          ? null
          : pending.coverAt - pending.firstEventAt,
        coveredFrames: pending.frames.filter(frame => frame.cover).length,
        dirtyFrames: pending.frames.filter(frame => frame.a || frame.late || frame.actions.length > 0).length,
        bReads: bReads(),
        readTimeline,
      }))
      expect.soft(released.sample).toEqual({ a: false, late: false, actions: [] })
      expect.soft(pending.frames.length).toBeGreaterThan(0)
      expect.soft(pending.frames.every(frame => !frame.a && !frame.late && frame.actions.length === 0)).toBe(true)
      expect.soft(pending.frames.every(frame => frame.cover)).toBe(true)
      expect.soft(pending.coverAt).not.toBeNull()

      app.me.release()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath])
      await retained.getByRole('dialog', { name: '正在确认登录身份' }).waitFor({ state: 'hidden' })
      const uncovered = await coverState(retained)
      expect(uncovered).toEqual({
        backgroundHidden: false,
        backgroundInert: false,
        backgroundAriaHidden: null,
        dialogOpen: false,
      })
      await recorder.evaluate(rec => rec.mark('dialogHidden'))
      await dismissed(retained)
      await recorder.evaluate(rec => rec.mark('dismissedSelected'))
      app.bList.release()
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await recorder.evaluate(rec => rec.mark('bTitleVisible'))
      await late.evaluate(gate => gate.release())
      await expect.poll(() => late.evaluate(gate => gate.state().delivered)).toBe(true)
      await nextPaint(retained)
      const complete = await recorder.evaluate(rec => rec.snapshot())
      const lateState = await late.evaluate(gate => gate.state())
      expect(await retained.getByText(titles.b, { exact: true }).isVisible()).toBe(true)
      expect(await retained.getByText(titles.a, { exact: true }).isVisible()).toBe(false)
      expect(complete.frames.every(frame => !frame.a && !frame.late)).toBe(true)
      expect(lateState.aborted).toBe(true)
      console.info('L06 queued shared change confirmed', JSON.stringify({
        firstEventAt: complete.firstEventAt,
        coverAt: complete.coverAt,
        uncoverAt: complete.uncoverAt,
        marks: complete.marks,
        frames: complete.frames.length,
        coveredFrames: complete.frames.filter(frame => frame.cover).length,
        dirtyFrames: complete.frames.filter(frame => frame.a || frame.late || frame.actions.length > 0).length,
        bReads: bReads(),
        readTimeline,
        lateState,
        bVisible: true,
        aVisible: false,
      }))
      await recorder.evaluate(rec => rec.stop())
      await late.dispose()
    } finally {
      await app.close()
    }
  }, 75_000)

  it('keeps the server settings draft covered through a 503 retry and same-identity confirmation', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.setViewportSize({ width: 390, height: 844 })
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06.invalid'
      const readBase = () => retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase)
      expect(await readBase()).toBeNull()
      await address.fill(draft)
      const initialDocument = await retained.evaluate(() => performance.timeOrigin)

      // The mobile navigation drawer portals outside the hidden page wrapper.
      // It must stay behind the identity dialog and lose pointer/focus access.
      await retained.getByRole('button', { name: '打开导航' }).click()
      const drawerPointerState = () => retained.evaluate(() => {
        const button = document.querySelector<HTMLElement>('.pim-drawer-left button[aria-label="关闭"]')
        if (!button) return { present: false, receivesPointer: false }
        const rect = button.getBoundingClientRect()
        return {
          present: true,
          receivesPointer: button.contains(document.elementFromPoint(
            rect.left + rect.width / 2,
            rect.top + rect.height / 2,
          )),
        }
      })
      const drawerReceivesPointer = async () => (await drawerPointerState()).receivesPointer
      await expect.poll(drawerReceivesPointer).toBe(true)

      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()
      app.failNextRenewalMe(3)
      app.renewPeer()
      await peer.locator('nav a[href="/reminders"]:visible').click()

      const renewalReads = () =>
        reads.filter(read => read.tab === 'retained' && read.session === 'renewal' && read.path === mePath)
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(1)
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      await confirmation.waitFor()
      expect(await address.isVisible()).toBe(false)
      expect(await address.inputValue()).toBe(draft)
      expect(await coverState(retained)).toMatchObject({
        backgroundHidden: true,
        backgroundInert: true,
        dialogOpen: true,
      })
      expect(await drawerReceivesPointer()).toBe(false)
      expect(await drawerPointerState()).toEqual({ present: true, receivesPointer: false })

      app.renewalFailure.release()
      await expect.poll(() => app.renewalMe503Served(), { timeout: 8000 }).toBe(1)
      const retry = confirmation.getByRole('button', { name: '重试', exact: true })
      await retry.waitFor()
      const retryFocused = () => retry.evaluate(button => document.activeElement === button)
      await expect.poll(retryFocused).toBe(true)
      await nextPaint(retained)
      const afterFailure = {
        dialog: await confirmation.isVisible(),
        bootFailurePage: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        inputAttached: await address.count(),
        draft: await address.inputValue(),
        drawerReceivesPointer: await drawerReceivesPointer(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === initialDocument,
      }
      console.info('L06 identity 503 state', JSON.stringify(afterFailure))
      expect(afterFailure).toEqual({
        dialog: true,
        bootFailurePage: false,
        inputAttached: 1,
        draft,
        drawerReceivesPointer: false,
        sameDocument: true,
      })
      expect(await activeInsideIdentityDialog(retained)).toBe(true)

      await retained.keyboard.press('Tab')
      await expect.poll(retryFocused).toBe(true)
      expect(await activeInsideIdentityDialog(retained)).toBe(true)
      await retained.keyboard.press('Shift+Tab')
      await expect.poll(retryFocused).toBe(true)
      expect(await activeInsideIdentityDialog(retained)).toBe(true)
      const backgroundFocusBlocked = await address.evaluate(input => {
        input.focus()
        return document.activeElement !== input
      })
      expect(backgroundFocusBlocked).toBe(true)
      await expect.poll(retryFocused).toBe(true)

      // Mouse retry receives a second transient failure.
      await retry.click()
      await expect.poll(() => app.renewalMe503Served(), { timeout: 8000 }).toBe(2)
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(2)
      await retry.waitFor()
      await expect.poll(retryFocused).toBe(true)
      await nextPaint(retained)
      const afterMouseRetry = {
        dialog: await confirmation.isVisible(),
        bootFailurePage: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        inputAttached: await address.count(),
        draft: await address.inputValue(),
        drawerReceivesPointer: await drawerReceivesPointer(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === initialDocument,
      }
      console.info('L06 identity mouse retry 503 state', JSON.stringify(afterMouseRetry))
      expect(afterMouseRetry).toEqual({
        dialog: true,
        bootFailurePage: false,
        inputAttached: 1,
        draft,
        drawerReceivesPointer: false,
        sameDocument: true,
      })

      // Keyboard Enter receives the third transient failure; Space then retries
      // the same identity successfully while the page stays mounted and covered.
      await retained.keyboard.press('Enter')
      await expect.poll(() => app.renewalMe503Served(), { timeout: 8000 }).toBe(3)
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(3)
      await retry.waitFor()
      await expect.poll(retryFocused).toBe(true)
      await retained.keyboard.press('Tab')
      await expect.poll(retryFocused).toBe(true)

      await retained.keyboard.press('Space')
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(4)
      await nextPaint(retained)
      const duringRetry = {
        dialog: await confirmation.isVisible(),
        bootFailurePage: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        inputAttached: await address.count(),
        draft: await address.inputValue(),
        covered: await coverState(retained),
        drawerReceivesPointer: await drawerReceivesPointer(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === initialDocument,
      }
      console.info('L06 identity keyboard retry state', JSON.stringify(duringRetry))
      expect(duringRetry).toMatchObject({
        dialog: true,
        bootFailurePage: false,
        inputAttached: 1,
        draft,
        covered: {
          backgroundHidden: true,
          backgroundInert: true,
          dialogOpen: true,
        },
        drawerReceivesPointer: false,
        sameDocument: true,
      })

      app.me.release()
      await confirmation.waitFor({ state: 'hidden' })
      await address.waitFor()
      const drawerAfter = await drawerPointerState()
      const afterRetry = {
        attempts: renewalReads().length,
        transientFailures: app.renewalMe503Served(),
        draft: await address.inputValue(),
        effective: await readBase(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === initialDocument,
        restored: await coverState(retained),
        drawerPresent: drawerAfter.present,
        drawerReceivesPointer: drawerAfter.receivesPointer,
      }
      console.info('L06 identity retry confirmed', JSON.stringify(afterRetry))
      expect(afterRetry.attempts).toBe(4)
      expect(afterRetry.transientFailures).toBe(3)
      expect(afterRetry.draft).toBe(draft)
      expect(afterRetry.effective).toBeNull()
      expect(afterRetry.sameDocument).toBe(true)
      expect(afterRetry.restored).toEqual({
        backgroundHidden: false,
        backgroundInert: false,
        backgroundAriaHidden: null,
        dialogOpen: false,
      })
      expect(await retained.getByText('服务器连接', { exact: true }).isVisible()).toBe(true)
    } finally {
      await app.close()
    }
  }, 120_000)

  /*
   * Post-merge baseline probes for 06fb477a. They exercise the merged L06
   * behavior without product changes; a failure here is baseline evidence,
   * not a candidate verdict. Each case logs its request/screen timeline.
   */
  it('[L06-ADV-1] batches a rotated same-account pair, keeps the retained draft, then clears it on logout', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await queueSharedStorage(retained)
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06-adv1.invalid'
      await address.fill(draft)
      const documentStart = await retained.evaluate(() => performance.timeOrigin)
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()

      await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        gate.hold = true
      })
      app.rotateLogin()
      await logout(peer)
      await login(peer, 'a')
      expect(await storedSession(peer)).toMatchObject({
        access: credentials.loginA,
        refresh: refreshTokens.loginA,
      })

      app.holdIdentity('loginA')
      const released = await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        return gate.release()
      })
      expect(released.errors).toEqual([])
      expect(released.count).toBeGreaterThanOrEqual(4)
      expect(await coverState(retained)).toMatchObject({
        backgroundHidden: true,
        backgroundInert: true,
        dialogOpen: true,
      })
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      app.me.release()
      await confirmation.waitFor({ state: 'hidden' })
      await address.waitFor()
      const rotated = {
        draft: await address.inputValue(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: await storedSession(retained),
        retainedMeSessions: reads
          .filter(read => read.tab === 'retained' && read.path === mePath)
          .map(read => read.session),
      }
      console.info('L06 ADV-1 batched rotated shared credentials', JSON.stringify({
        queued: released.count,
        rotated,
      }))
      expect(rotated.draft).toBe(draft)
      expect(rotated.sameDocument).toBe(true)
      expect(rotated.session).toMatchObject({
        access: credentials.loginA,
        refresh: refreshTokens.loginA,
        base: null,
      })
      expect(rotated.retainedMeSessions.at(-1)).toBe('loginA')
      expect(rotated.retainedMeSessions).not.toContain('b')

      await logout(peer)
      await retained.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      const cleared = {
        dialogCount: await confirmation.count(),
        addressCount: await address.count(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: await storedSession(retained),
      }
      console.info('L06 ADV-1 logout cleanup', JSON.stringify(cleared))
      expect(cleared.session).toEqual({ access: null, refresh: null, base: null })
      expect(cleared.dialogCount).toBe(0)
      expect(cleared.addressCount).toBe(0)
      expect(cleared.sameDocument).toBe(true)
    } finally {
      await app.close()
    }
  }, 90_000)

  it('[L06-ADV-2] a buffered A refresh cannot overwrite B or replay the 401 request', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer } = app
    try {
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()

      const lateRefresh = await delayLateRefresh(retained, refreshTokens.a)
      app.expireRetainedDelivery()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await expect.poll(
        () => app.refreshReads.some(read => read.tab === 'retained' && read.session === 'a'),
        { timeout: 8000 },
      ).toBe(true)
      await expect.poll(() => lateRefresh.evaluate(gate => gate.state().buffered), { timeout: 8000 }).toBe(true)
      const beforeRelease = {
        deliveryReads: app.deliveryReads.map(read => ({
          tab: read.tab,
          origin: read.origin,
          session: read.session,
          status: read.status,
        })),
        retainedRefreshSessions: app.refreshReads
          .filter(read => read.tab === 'retained')
          .map(read => read.session),
      }
      expect(beforeRelease.deliveryReads).toEqual([{
        tab: 'retained',
        origin,
        session: 'a',
        status: 401,
      }])
      expect(beforeRelease.retainedRefreshSessions).toEqual(['a'])

      await logout(peer)
      await login(peer, 'b')
      await dismissed(retained)
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await nextPaint(retained)
      const bConfirmedAt = Date.now()
      const bSession = await storedSession(retained)
      const bIdentity = app.identityReads.filter(read => read.tab === 'retained').at(-1)
      expect(bSession).toMatchObject({
        access: credentials.b,
        refresh: refreshTokens.b,
      })
      expect(bIdentity).toMatchObject({ origin, session: 'b', account: 'b' })

      await lateRefresh.evaluate(gate => gate.release())
      await expect.poll(() => lateRefresh.evaluate(gate => gate.state().delivered), { timeout: 8000 }).toBe(true)
      await retained.waitForTimeout(100)
      await nextPaint(retained)
      const legacyAssertions = {
        bVisible: await retained.getByText(titles.b, { exact: true }).isVisible(),
        aCount: await retained.getByText(titles.a, { exact: true }).count(),
        retainedRefreshSessions: app.refreshReads
          .filter(read => read.tab === 'retained')
          .map(read => read.session),
      }
      const afterReleaseSession = await storedSession(retained)
      const afterReleaseIdentity = app.identityReads.filter(read => read.tab === 'retained').at(-1)
      const afterRelease = {
        deliveryReads: app.deliveryReads.map(read => ({
          tab: read.tab,
          origin: read.origin,
          session: read.session,
          status: read.status,
        })),
        deliveryRequestCount: app.requests.filter(request => request.path === deliveryPath).length,
        deliveryRequestsAfterBConfirmed: app.requests.filter(request =>
          request.path === deliveryPath && request.at >= bConfirmedAt).length,
        replayCount: app.deliveryReads.filter(read => read.at >= bConfirmedAt).length,
        finalIdentity: afterReleaseIdentity
          ? {
              origin: afterReleaseIdentity.origin,
              session: afterReleaseIdentity.session,
              account: afterReleaseIdentity.account,
            }
          : null,
        storedSession: sessionLabel(afterReleaseSession),
        requestSequence: app.requests.map(request => ({
          tab: request.tab,
          origin: request.origin,
          method: request.method,
          path: request.path,
          session: request.session,
        })),
      }
      console.info('L06 ADV-2 legacy assertions and new evidence', JSON.stringify({
        beforeRelease,
        legacyAssertions,
        afterRelease,
      }))
      // The old assertions alone still pass with the buffered refresh released.
      expect(legacyAssertions).toEqual({ bVisible: true, aCount: 0, retainedRefreshSessions: ['a'] })
      expect(afterReleaseSession).toMatchObject({ access: credentials.b, refresh: refreshTokens.b })

      // New evidence: the original A delivery GET was the only request before
      // B's explicit history click, and it was not replayed after B confirmed.
      expect(afterRelease.deliveryReads).toEqual([{
        tab: 'retained',
        origin,
        session: 'a',
        status: 401,
      }])
      expect(afterRelease.deliveryRequestCount).toBe(1)
      expect(afterRelease.deliveryRequestsAfterBConfirmed).toBe(0)
      expect(afterRelease.replayCount).toBe(0)
      expect(afterRelease.finalIdentity).toEqual({ origin, session: 'b', account: 'b' })
      expect(afterRelease.storedSession).toBe('b')

      const bHistoryClickAt = Date.now()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.b, { exact: true }).waitFor()
      const afterBHistory = {
        aReads: app.deliveryReads.filter(read => read.session === 'a').length,
        bReads: app.deliveryReads.filter(read =>
          read.at >= bHistoryClickAt && read.session === 'b' && read.status === 200),
        finalStored: sessionLabel(await storedSession(retained)),
      }
      console.info('L06 ADV-2 B history read', JSON.stringify({
        bHistoryClickAt,
        afterBHistory: {
          aReads: afterBHistory.aReads,
          bReads: afterBHistory.bReads.map(read => ({
            tab: read.tab,
            origin: read.origin,
            session: read.session,
            status: read.status,
          })),
          finalStored: afterBHistory.finalStored,
        },
      }))
      expect(afterBHistory.aReads).toBe(1)
      expect(afterBHistory.bReads).toHaveLength(1)
      expect(afterBHistory.bReads[0]).toMatchObject({ tab: 'retained', origin, session: 'b', status: 200 })
      expect(afterBHistory.finalStored).toBe('b')
    } finally {
      await app.close()
    }
  }, 90_000)

  it('[L06-ADV-3] a network failure during same-identity renewal keeps the retry layer and draft', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06-adv3.invalid'
      await address.fill(draft)
      const documentStart = await retained.evaluate(() => performance.timeOrigin)
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()

      app.failNextRenewalNetwork(1)
      app.renewPeer()
      await peer.locator('nav a[href="/reminders"]:visible').click()
      const renewalReads = () => reads.filter(
        read => read.tab === 'retained' && read.session === 'renewal' && read.path === mePath,
      )
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(1)
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      await confirmation.waitFor()
      const retry = confirmation.getByRole('button', { name: '重试', exact: true })
      await retry.waitFor()
      await expect.poll(
        () => retry.evaluate(button => document.activeElement === button),
        { timeout: 8000 },
      ).toBe(true)
      const failed = {
        draft: await address.inputValue(),
        bootFailurePage: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        covered: await coverState(retained),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
      }
      console.info('L06 ADV-3 network failure state', JSON.stringify(failed))
      expect(failed).toMatchObject({
        draft,
        bootFailurePage: false,
        covered: { backgroundHidden: true, backgroundInert: true, dialogOpen: true },
        sameDocument: true,
      })

      app.me.release()
      await retained.keyboard.press('Enter')
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(2)
      await confirmation.waitFor({ state: 'hidden' })
      await address.waitFor()
      const recovered = {
        attempts: renewalReads().length,
        draft: await address.inputValue(),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: await storedSession(retained),
      }
      console.info('L06 ADV-3 network retry recovered', JSON.stringify(recovered))
      expect(recovered.attempts).toBe(2)
      expect(recovered.draft).toBe(draft)
      expect(recovered.sameDocument).toBe(true)
      expect(recovered.session).toMatchObject({
        access: credentials.renewal,
        refresh: refreshTokens.renewal,
      })
    } finally {
      await app.close()
    }
  }, 90_000)

  it('[L06-ADV-4] a buffered A /auth/me 200 cannot revive A after B is confirmed', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()

      const lateMe = await delayLateMe(retained, credentials.renewal)
      app.renewPeer(false)
      await peer.locator('nav a[href="/reminders"]:visible').click()
      await expect.poll(() => lateMe.evaluate(gate => gate.state().buffered), { timeout: 8000 }).toBe(true)

      await logout(peer)
      await login(peer, 'b')
      await dismissed(retained)
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await nextPaint(retained)

      await lateMe.evaluate(gate => gate.release())
      await expect.poll(() => lateMe.evaluate(gate => gate.state().delivered), { timeout: 8000 }).toBe(true)
      await retained.waitForTimeout(100)
      await nextPaint(retained)
      const after = {
        aCount: await retained.getByText(titles.a, { exact: true }).count(),
        bVisible: await retained.getByText(titles.b, { exact: true }).isVisible(),
        lateMe: await lateMe.evaluate(gate => gate.state()),
        session: await storedSession(retained),
        retainedMeSessions: reads
          .filter(read => read.tab === 'retained' && read.path === mePath)
          .map(read => read.session),
      }
      console.info('L06 ADV-4 late identity response', JSON.stringify(after))
      expect(after.session).toMatchObject({ access: credentials.b, refresh: refreshTokens.b })
      expect(after.bVisible).toBe(true)
      expect(after.aCount).toBe(0)
      expect(after.lateMe).toMatchObject({ buffered: true, delivered: true, aborted: true })
      expect(after.retainedMeSessions.at(-1)).toBe('b')
    } finally {
      await app.close()
    }
  }, 90_000)

  it('[L06-ADV-5] switching the server binding drops the old draft before confirming the new identity', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer } = app
    try {
      expect(app.secondaryOrigin).not.toBe(origin)
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06-adv5.invalid'
      await address.fill(draft)
      const documentStart = await retained.evaluate(() => performance.timeOrigin)
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()
      const recorder = await observeServerSwitch(retained, draft)
      const switchAt = Date.now()
      await recorder.evaluate(rec => rec.mark('switchStart'))

      await peer.evaluate(({ key, value }) => localStorage.setItem(key, value), {
        key: STORAGE_KEYS.apiBase,
        value: app.secondaryOrigin,
      })
      await expect.poll(
        () => retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase),
        { timeout: 8000 },
      ).toBe(app.secondaryOrigin)
      await expect.poll(() => address.count(), { timeout: 8000 }).toBe(0)
      await retained.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      await nextPaint(retained)
      await recorder.evaluate(rec => rec.mark('stage1'))
      const stage1Snapshot = await recorder.evaluate(rec => rec.snapshot())
      const baseEvent = stage1Snapshot.events.find(event =>
        event.key === STORAGE_KEYS.apiBase && event.value === app.secondaryOrigin)
      expect(baseEvent).toBeTruthy()
      const stage1Session = await storedSession(retained)
      const stage1Frames = stage1Snapshot.frames.filter(frame =>
        baseEvent !== undefined && frame.at >= baseEvent.at && frame.at <= stage1Snapshot.marks.stage1)
      const stage1 = {
        path: await retained.evaluate(() => location.pathname),
        addressCount: await address.count(),
        draftVisible: await retained.evaluate(value =>
          Array.from(document.querySelectorAll<HTMLInputElement>('input, textarea'))
            .some(field => field.value === value), draft),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: stage1Session,
        frames: stage1Frames,
        events: stage1Snapshot.events,
      }
      console.info('L06 ADV-5 stage 1 server switch', JSON.stringify({
        path: stage1.path,
        addressCount: stage1.addressCount,
        draftVisible: stage1.draftVisible,
        sameDocument: stage1.sameDocument,
        session: sessionLabel(stage1Session),
        base: stage1Session.base,
        frames: frameTransitions(stage1.frames),
        events: stage1.events,
      }))
      // The apiBase storage event alone unmounts the old draft and redirects
      // to login while the old A tokens are still present: this is a server
      // switch cleanup, not a logout cleanup.
      expect(stage1.path).toBe('/login')
      expect(stage1.addressCount).toBe(0)
      expect(stage1.draftVisible).toBe(false)
      expect(stage1.sameDocument).toBe(true)
      expect(stage1.session).toMatchObject({
        access: credentials.a,
        refresh: refreshTokens.a,
        base: app.secondaryOrigin,
      })
      expect(stage1.frames.length).toBeGreaterThan(0)
      expect(stage1.frames.every(frame => !frame.address && !frame.draftVisible)).toBe(true)
      expect(stage1.events.some(event =>
        (event.key === STORAGE_KEYS.accessToken || event.key === STORAGE_KEYS.refreshToken) &&
        event.value === 'removed')).toBe(false)

      await recorder.evaluate(rec => rec.mark('peerReload'))
      await peer.reload()
      await peer.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      await expect.poll(async () => (await storedSession(peer)).access, { timeout: 8000 }).toBeNull()

      app.holdIdentity('secondaryA')
      await login(peer, 'a')
      const retainedSecondaryMe = () => app.reads.filter(read =>
        read.tab === 'retained' && read.path === mePath &&
        read.origin === app.secondaryOrigin && read.session === 'secondaryA')
      await expect.poll(() => retainedSecondaryMe().length, { timeout: 8000 }).toBe(1)
      await nextPaint(retained)
      await recorder.evaluate(rec => rec.mark('mePending'))
      const stage2Snapshot = await recorder.evaluate(rec => rec.snapshot())
      const stage2Session = await storedSession(retained)
      const stage2Frames = stage2Snapshot.frames.filter(frame =>
        baseEvent !== undefined && frame.at >= baseEvent.at && frame.at <= stage2Snapshot.marks.mePending)
      const stage2 = {
        path: await retained.evaluate(() => location.pathname),
        addressCount: await address.count(),
        draftVisible: await retained.evaluate(value =>
          Array.from(document.querySelectorAll<HTMLInputElement>('input, textarea'))
            .some(field => field.value === value), draft),
        pendingIdentityReads: retainedSecondaryMe().length,
        session: stage2Session,
        frames: stage2Frames,
        events: stage2Snapshot.events,
      }
      const events = stage2.events
      const removedAt = events.findIndex(event =>
        event.key === STORAGE_KEYS.accessToken && event.value === 'removed')
      const presentAt = events.findIndex((event, index) =>
        index > removedAt && event.key === STORAGE_KEYS.accessToken && event.value === 'present')
      const baseAt = events.findIndex(event =>
        event.key === STORAGE_KEYS.apiBase && event.value === app.secondaryOrigin)
      console.info('L06 ADV-5 stage 2 identity pending', JSON.stringify({
        path: stage2.path,
        addressCount: stage2.addressCount,
        draftVisible: stage2.draftVisible,
        pendingIdentityReads: stage2.pendingIdentityReads,
        session: sessionLabel(stage2Session),
        base: stage2Session.base,
        eventOrder: { baseAt, removedAt, presentAt },
        events,
        frames: frameTransitions(stage2.frames),
      }))
      // Before the new identity is confirmed, the old draft is already gone
      // and the pending /auth/me is bound to the second origin, not the first.
      expect(stage2.path).toBe('/login')
      expect(stage2.addressCount).toBe(0)
      expect(stage2.draftVisible).toBe(false)
      expect(stage2.pendingIdentityReads).toBe(1)
      expect(stage2.session).toMatchObject({
        access: credentials.secondaryA,
        refresh: refreshTokens.secondaryA,
        base: app.secondaryOrigin,
      })
      expect(baseAt).toBeGreaterThanOrEqual(0)
      expect(removedAt).toBeGreaterThan(baseAt)
      expect(presentAt).toBeGreaterThan(removedAt)
      expect(stage2.frames.length).toBeGreaterThan(0)
      expect(stage2.frames.every(frame => !frame.address && !frame.draftVisible)).toBe(true)
      const pendingMe = retainedSecondaryMe()[0]
      expect(pendingMe).toMatchObject({ origin: app.secondaryOrigin, session: 'secondaryA' })

      await recorder.evaluate(rec => rec.mark('release'))
      app.me.release()
      await address.waitFor()
      await expect.poll(() => address.inputValue(), { timeout: 8000 }).toBe(app.secondaryOrigin)
      await nextPaint(retained)
      await recorder.evaluate(rec => rec.mark('confirmed'))
      const stage3Snapshot = await recorder.evaluate(rec => rec.snapshot())
      const stage3Session = await storedSession(retained)
      const firstFormFrame = stage3Snapshot.frames.find(frame =>
        frame.at >= stage3Snapshot.marks.release && frame.address)
      const stage3Identity = app.identityReads.filter(read =>
        read.tab === 'retained' && read.origin === app.secondaryOrigin).at(-1)
      const stage3 = {
        addressValue: await address.inputValue(),
        addressEditable: await address.isEditable(),
        firstFormFrame,
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: stage3Session,
        identity: stage3Identity,
        meReads: app.reads
          .filter(read => read.tab === 'retained' && read.path === mePath && read.origin === app.secondaryOrigin)
          .map(read => read.session),
        identityReadsAfterSwitch: app.reads.filter(read =>
          read.tab === 'retained' && read.at >= switchAt),
      }
      console.info('L06 ADV-5 stage 3 confirmed', JSON.stringify({
        addressValue: stage3.addressValue,
        addressEditable: stage3.addressEditable,
        firstFormFrame: stage3.firstFormFrame,
        sameDocument: stage3.sameDocument,
        session: sessionLabel(stage3Session),
        base: stage3Session.base,
        identity: stage3.identity,
        meReads: stage3.meReads,
        requestOrigins: stage3.identityReadsAfterSwitch.map(read => ({
          path: read.path,
          origin: read.origin,
          session: read.session,
        })),
      }))
      expect(stage3.addressValue).toBe(app.secondaryOrigin)
      expect(stage3.addressEditable).toBe(true)
      expect(stage3.firstFormFrame).toBeTruthy()
      expect(stage3.firstFormFrame).toMatchObject({
        address: true,
        addressValue: app.secondaryOrigin,
        addressEditable: true,
        draftVisible: false,
        base: app.secondaryOrigin,
      })
      expect(stage3.sameDocument).toBe(true)
      expect(stage3.session).toMatchObject({
        access: credentials.secondaryA,
        refresh: refreshTokens.secondaryA,
        base: app.secondaryOrigin,
      })
      expect(stage3.identity).toMatchObject({
        origin: app.secondaryOrigin,
        session: 'secondaryA',
        account: 'secondary',
      })
      expect(stage3.meReads.at(-1)).toBe('secondaryA')
      expect(stage3.identityReadsAfterSwitch.every(read => read.origin === app.secondaryOrigin)).toBe(true)

      await retained.locator('nav a[href="/reminders"]:visible').click()
      await retained.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      await dismissed(retained)
      await retained.getByText(titles.secondary, { exact: true }).waitFor()
      const secondaryTitle = await retained.getByText(titles.secondary, { exact: true }).isVisible()
      const oldTitleCounts = [
        await retained.getByText(titles.a, { exact: true }).count(),
        await retained.getByText(titles.b, { exact: true }).count(),
      ]
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.secondary, { exact: true }).waitFor()
      const scopeSession = await storedSession(retained)
      const scope = {
        secondaryTitle,
        oldTitleCounts,
        secondaryDelivery: await retained.getByText(deliveryLabels.secondary, { exact: true }).isVisible(),
        oldDeliveryCounts: [
          await retained.getByText(deliveryLabels.a, { exact: true }).count(),
          await retained.getByText(deliveryLabels.b, { exact: true }).count(),
        ],
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === documentStart,
        session: scopeSession,
        reads: app.reads.filter(read =>
          read.tab === 'retained' && read.origin === app.secondaryOrigin &&
          (read.path === reminderPath || read.path === deliveryPath)),
      }
      console.info('L06 ADV-5 final account scope', JSON.stringify({
        secondaryTitle: scope.secondaryTitle,
        oldTitleCounts: scope.oldTitleCounts,
        secondaryDelivery: scope.secondaryDelivery,
        oldDeliveryCounts: scope.oldDeliveryCounts,
        sameDocument: scope.sameDocument,
        session: sessionLabel(scopeSession),
        base: scopeSession.base,
        reads: scope.reads.map(read => ({ path: read.path, origin: read.origin, session: read.session })),
        finalRequests: app.requests
          .filter(request => request.tab === 'retained' && request.at >= switchAt)
          .map(request => ({
            origin: request.origin,
            method: request.method,
            path: request.path,
            session: request.session,
          })),
      }))
      expect(scope.secondaryTitle).toBe(true)
      expect(scope.oldTitleCounts).toEqual([0, 0])
      expect(scope.secondaryDelivery).toBe(true)
      expect(scope.oldDeliveryCounts).toEqual([0, 0])
      expect(scope.sameDocument).toBe(true)
      expect(scope.session).toMatchObject({
        access: credentials.secondaryA,
        refresh: refreshTokens.secondaryA,
        base: app.secondaryOrigin,
      })
      expect(scope.reads.length).toBeGreaterThanOrEqual(2)
      expect(scope.reads.every(read => read.session === 'secondaryA')).toBe(true)
      await recorder.evaluate(rec => rec.stop())
    } finally {
      await app.close()
    }
  }, 90_000)
})
